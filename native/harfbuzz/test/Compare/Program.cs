// Compares the font calls of clef_writer with HarfBuzzSharp 7.3.0: every glyph id, cluster, advance and offset.
// usage: Compare <library> <corpus.txt> <random texts per face> <font file or directory>...
//        Compare <library> managed <damaged files per font> <seed> <font file or directory>...     with the C# code before, see ManagedCheck.cs
//        Compare <library> pictures <directory for PNG files or -> <font file or directory>...       with SkiaSharp, see PictureCheck.cs
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using HarfBuzzSharp;
using Buffer = HarfBuzzSharp.Buffer;

var library = NativeLibrary.Load(Path.GetFullPath(args[0]));
NativeLibrary.SetDllImportResolver(typeof(Clef).Assembly, (name, _, _) => name == "clef_writer" ? library : 0);
Clef.Check(Clef.clefw_init(1));

string[] FindFiles(int skip) => args.Skip(skip).SelectMany(p => Directory.Exists(p)
        ? Directory.EnumerateFiles(p, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
        : [p])
    .Where(p => Path.GetExtension(p).ToLowerInvariant() is ".ttf" or ".otf" or ".ttc" or ".otc" or ".dfont")
    .Distinct().Order(StringComparer.Ordinal).ToArray();

if (args[1] == "managed")
{
    var (damaged, seed) = (int.Parse(args[2]), int.Parse(args[3]));
    Parallel.ForEach(FindFiles(4), new ParallelOptions { MaxDegreeOfParallelism = 8 }, path =>
    {
        byte[] data;
        try { data = File.ReadAllBytes(path); }
        catch (Exception) { return; }
        var name = Path.GetFileName(path);
        ManagedCheck.Run(name, data, true, seed);
        if (damaged == 0) return;
        var originals = new List<(string, byte[])> { (name, data) };
        if (Managed.SfntFace.HasSignature(data))
        {
            originals.Add((name + " as WOFF", ManagedCheck.ToWoff(data)));
            originals.Add((name + " in a collection", ManagedCheck.ToCollection(data, data)));
            foreach (var (n, d) in originals.Skip(1)) ManagedCheck.Run(n, d, true, seed);
        }
        for (var i = 0; i < damaged; i++)
        {
            var random = new Random(seed + i);
            var (n, d) = originals[random.Next(originals.Count)];
            ManagedCheck.Run($"{n} seed {seed + i}", ManagedCheck.Damage(d, random), false, i);
        }
    });
    ManagedCheck.Print();
    return ManagedCheck.Differences == 0 ? 0 : 1;
}
if (args[1] == "pictures") return PictureCheck.Run(args[2], FindFiles(3));

var lines = File.ReadAllLines(args[1]).Where(l => l.Length > 0 && l[0] != '#').Select(Line.Parse).ToArray();
var randomTexts = int.Parse(args[2]);
var files = FindFiles(3);

long faces = 0, texts = 0, glyphs = 0, notdef = 0, moved = 0, differences = 0, lookups = 0, advances = 0;
var skipped = new ConcurrentBag<string>();
var report = new ConcurrentBag<string>();
Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = 8 }, Compare);

foreach (var s in skipped.Order()) Console.WriteLine($"skipped: {s}");
foreach (var s in report.Order().Take(200)) Console.WriteLine($"DIFFERENT: {s}");
Console.WriteLine($"files {files.Length} (skipped {skipped.Count}), faces {faces}, texts {texts}, glyphs {glyphs} " +
    $"(missing-glyph boxes {notdef}, with an offset {moved}), character lookups {lookups}, advances {advances}");
Console.WriteLine($"differences: {differences}");
return differences == 0 ? 0 : 1;

unsafe void Compare(string path)
{
    byte[] data;
    try { data = File.ReadAllBytes(path); }
    catch (Exception e) { skipped.Add($"{Path.GetFileName(path)}: {e.GetType().Name}"); return; }

    using var blob = new Blob(Marshal.UnsafeAddrOfPinnedArrayElement(Pin(data, out var pin), 0), data.Length, MemoryMode.ReadOnly);
    fixed (byte* p = data)
    {
        uint count;
        var status = Clef.clefw_face_count(p, (uint)data.Length, &count);
        // HarfBuzz also opens old Mac resource files, which QuestPDF has never read itself.
        if (status == 0 && count != blob.FaceCount) Differ($"{Path.GetFileName(path)}: face count {count}, HarfBuzzSharp {blob.FaceCount}");
        if (status != 0) skipped.Add($"{Path.GetFileName(path)}: status {status}, HarfBuzzSharp sees {blob.FaceCount} faces");
        for (uint index = 0; index < count; index++)
            foreach (var scale in new[] { 512u, 0u })
                CompareFace($"{Path.GetFileName(path)}#{index} scale {scale}", p, data.Length, blob, index, scale);
    }
    pin.Free();
}

static byte[] Pin(byte[] data, out GCHandle pin)
{
    pin = GCHandle.Alloc(data, GCHandleType.Pinned);
    return data;
}

unsafe void CompareFace(string name, byte* data, int length, Blob blob, uint index, uint scale)
{
    using var face = new Face(blob, (int)index);
    nint ours, buffer;
    var status = Clef.clefw_face_open(data, (uint)length, index, scale, &ours);
    if (status != 0)
    {
        // The managed check compares what is refused.
        skipped.Add($"{name}: status {status}, HarfBuzzSharp has {face.GlyphCount} glyphs");
        return;
    }
    Clef.Check(Clef.clefw_buffer_create(&buffer));
    using var font = new Font(face);
    var em = scale == 0 ? face.UnitsPerEm : (int)scale;
    font.SetScale(em, em);
    font.SetFunctionsOpenType();
    if (scale != 0) Interlocked.Increment(ref faces);

    // Character lookup for all of planes 0 and 1, and the ideographs of plane 2; advances of all glyphs.
    var codes = Enumerable.Range(0, 0x30000).Select(c => (uint)c).ToArray();
    var ids = new uint[codes.Length];
    fixed (uint* c = codes, i = ids) Clef.Check(Clef.clefw_face_glyphs(ours, c, (uint)codes.Length, i));
    var known = new List<int>();
    for (var c = 0; c < codes.Length; c++)
    {
        font.TryGetNominalGlyph((uint)c, out var expected);
        if (expected != ids[c]) Differ($"{name}: U+{c:X4} is glyph {ids[c]}, HarfBuzzSharp {expected}");
        if (ids[c] != 0 && (c & 0xFFFFF800) != 0xD800) known.Add(c);
    }
    Interlocked.Add(ref lookups, codes.Length);
    var all = Enumerable.Range(0, face.GlyphCount).Select(g => (uint)g).ToArray();
    var widths = new int[all.Length];
    fixed (uint* a = all) fixed (int* w = widths) Clef.Check(Clef.clefw_face_advances(ours, a, (uint)all.Length, w));
    var theirs = font.GetHorizontalGlyphAdvances(all);
    for (var g = 0; g < all.Length; g++)
        if (theirs[g] != widths[g]) Differ($"{name}: advance of glyph {g} is {widths[g]}, HarfBuzzSharp {theirs[g]}");
    Interlocked.Add(ref advances, all.Length);

    for (var i = 0; i < lines.Length; i++) CompareText($"{name} line {i}", font, ours, buffer, lines[i]);

    var random = new Random(20261222 + (int)index);
    for (var i = 0; known.Count > 0 && i < randomTexts; i++)
    {
        var text = new StringBuilder();
        var near = random.Next(known.Count);
        for (var n = random.Next(1, 40); n > 0; n--) text.Append(char.ConvertFromUtf32(known[(near + random.Next(60)) % known.Count]));
        CompareText($"{name} random {i}", font, ours, buffer, new Line(0, "", "", [], text.ToString()));
    }
    Clef.Check(Clef.clefw_buffer_destroy(buffer));
    Clef.clefw_face_close(ours);
}

unsafe void CompareText(string name, Font font, nint ours, nint buffer, Line line)
{
    // As HarfBuzzShaper does it: guess, then set the direction.
    using var expected = new Buffer();
    expected.AddUtf16(line.Text);
    if (line.Script.Length > 0) expected.Script = Script.Parse(line.Script);
    if (line.Language.Length > 0) expected.Language = new Language(line.Language);
    expected.GuessSegmentProperties();
    if (line.Direction == 1) expected.Direction = Direction.LeftToRight;
    if (line.Direction == 2) expected.Direction = Direction.RightToLeft;
    font.Shape(expected, line.Features.Select(f => new Feature((Tag)f.Tag, f.Value, f.Start, f.End)).ToArray());

    var language = Encoding.ASCII.GetBytes(line.Language);
    Clef.Result result;
    int status;
    fixed (char* t = line.Text) fixed (byte* l = language) fixed (Clef.Feature* f = line.Features)
    {
        var options = new Clef.Options
        {
            Size = (uint)sizeof(Clef.Options), Direction = line.Direction, Script = line.Script.Length > 0 ? (uint)Script.Parse(line.Script) : 0,
            Language = l, LanguageLength = (uint)language.Length, Features = f, FeatureCount = (uint)line.Features.Length
        };
        status = Clef.clefw_shape(ours, buffer, t, (uint)line.Text.Length, &options, &result);
    }
    var infos = expected.GetGlyphInfoSpan();
    var positions = expected.GetGlyphPositionSpan();
    Interlocked.Increment(ref texts);
    if (status != 0) { Differ($"{name}: status {status}, HarfBuzzSharp gives {infos.Length} glyphs"); return; }
    if (result.Count != infos.Length) { Differ($"{name}: {result.Count} glyphs, HarfBuzzSharp {infos.Length}"); return; }
    if (infos.Length > 0 && (result.Direction == 2) != (expected.Direction == Direction.RightToLeft)) Differ($"{name}: direction");
    for (var i = 0; i < infos.Length; i++)
    {
        ref readonly var e = ref positions[i];
        var g = result.Glyphs[i];
        if (g.Id != infos[i].Codepoint || g.Cluster != infos[i].Cluster || g.XAdvance != e.XAdvance || g.YAdvance != e.YAdvance ||
            g.XOffset != e.XOffset || g.YOffset != e.YOffset)
        {
            Differ($"{name} glyph {i}: {g.Id}@{g.Cluster} {g.XAdvance},{g.YAdvance},{g.XOffset},{g.YOffset}, " +
                $"HarfBuzzSharp {infos[i].Codepoint}@{infos[i].Cluster} {e.XAdvance},{e.YAdvance},{e.XOffset},{e.YOffset}");
            break;
        }
        if (g.Id == 0) Interlocked.Increment(ref notdef);
        if (g.XOffset != 0 || g.YOffset != 0) Interlocked.Increment(ref moved);
    }
    Interlocked.Add(ref glyphs, infos.Length);
}

void Differ(string text)
{
    Interlocked.Increment(ref differences);
    report.Add(text);
}

record Line(uint Direction, string Script, string Language, Clef.Feature[] Features, string Text)
{
    public static Line Parse(string line)
    {
        var f = line.Split('|', 5);
        var text = new StringBuilder();
        for (var i = 0; i < f[4].Length; i++)
        {
            if (f[4][i] == '\\' && f[4][i + 1] == 'u') { text.Append((char)ushort.Parse(f[4].AsSpan(i + 2, 4), NumberStyles.HexNumber)); i += 5; }
            else if (f[4][i] == '\\' && f[4][i + 1] == 't') { text.Append('\t'); i++; }
            else text.Append(f[4][i]);
        }
        return new Line(f[0] switch { "ltr" => 1u, "rtl" => 2u, _ => 0u }, f[1], f[2],
            f[3].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(ParseFeature).ToArray(), text.ToString());
    }

    static Clef.Feature ParseFeature(string s)
    {
        var feature = new Clef.Feature { Value = 1, End = uint.MaxValue };
        if (s[0] == '-') { feature.Value = 0; s = s[1..]; }
        var range = s.IndexOf('[');
        if (range >= 0)
        {
            var parts = s[(range + 1)..s.IndexOf(']')].Split(':');
            (feature.Start, feature.End) = (uint.Parse(parts[0]), uint.Parse(parts[1]));
            s = s.Remove(range, s.IndexOf(']') + 1 - range);
        }
        var value = s.IndexOf('=');
        if (value >= 0) { feature.Value = uint.Parse(s[(value + 1)..]); s = s[..value]; }
        foreach (var c in s.PadRight(4)) feature.Tag = feature.Tag << 8 | c;
        return feature;
    }
}

static unsafe class Clef
{
    [StructLayout(LayoutKind.Sequential)] public struct Feature { public uint Tag, Value, Start, End; }
    [StructLayout(LayoutKind.Sequential)] public struct Glyph { public uint Id, Cluster; public int XAdvance, YAdvance, XOffset, YOffset; }
    [StructLayout(LayoutKind.Sequential)] public struct Result { public Glyph* Glyphs; public uint Count, Direction, Script, Reserved; }
    [StructLayout(LayoutKind.Sequential)] public struct Options
    {
        public uint Size, Flags, Direction, Script;
        public byte* Language;
        public Feature* Features;
        public uint LanguageLength, FeatureCount;
    }

    [StructLayout(LayoutKind.Sequential)] public struct Info
    {
        public uint Size, Flags, GlyphCount, UnitsPerEm;
        public fixed int Numbers[25];
        public uint StyleWeight, StyleWidth, StyleSlant;
    }
    [StructLayout(LayoutKind.Sequential)] public struct Metrics
    {
        public uint Size, Flags;
        public float Ascent, Descent, XHeight, UnderlineThickness, UnderlinePosition, StrikeoutThickness, StrikeoutPosition, Leading, Top, Bottom, XMin, XMax,
            AverageWidth, MaximumWidth, CapHeight;
    }
    [StructLayout(LayoutKind.Sequential)] public struct Outline { public byte* Verbs; public float* Numbers; public uint VerbCount, NumberCount; }
    [StructLayout(LayoutKind.Sequential)] public struct Painting { public byte* Records; public byte* Image; public uint Length, ImageLength; }

    [DllImport("clef_writer")] public static extern int clefw_init(uint version);
    [DllImport("clef_writer")] public static extern uint clefw_font_error(byte* utf8, uint capacity);
    [DllImport("clef_writer")] public static extern int clefw_face_get_info(nint face, Info* info);
    [DllImport("clef_writer")] public static extern int clefw_face_get_metrics(nint face, float em, Metrics* metrics);
    [DllImport("clef_writer")] public static extern int clefw_face_name(nint face, uint kind, uint index, char** text, uint* length);
    [DllImport("clef_writer")] public static extern int clefw_face_data(nint face, byte** data, uint* length);
    [DllImport("clef_writer")] public static extern int clefw_face_widths(nint face, uint* glyphs, uint count, uint* widths);
    [DllImport("clef_writer")] public static extern int clefw_face_subset(nint face, nint buffer, uint* glyphs, uint count, uint flags, byte** data, uint* length);
    [DllImport("clef_writer")] public static extern int clefw_face_outline(nint face, nint buffer, uint glyph, Outline* outline);
    [DllImport("clef_writer")] public static extern int clefw_face_has_color(nint face, uint* glyphs, uint count, byte* hasColor);
    [DllImport("clef_writer")] public static extern int clefw_face_paint(nint face, nint buffer, uint glyph, uint foreground, uint gradients, Painting* painting);
    [DllImport("clef_writer")] public static extern int clefw_scan_open(delegate* unmanaged[Cdecl]<void*, ulong, byte*, uint, int> read, void* context, ulong length, nint* scan);
    [DllImport("clef_writer")] public static extern void clefw_scan_close(nint scan);
    [DllImport("clef_writer")] public static extern uint clefw_scan_count(nint scan);
    [DllImport("clef_writer")] public static extern int clefw_scan_style(nint scan, uint face, uint* style);
    [DllImport("clef_writer")] public static extern int clefw_scan_name(nint scan, uint face, uint kind, uint index, char** text, uint* length);
    [DllImport("clef_writer")] public static extern int clefw_scan_glyph(delegate* unmanaged[Cdecl]<void*, ulong, byte*, uint, int> read, void* context, ulong length, uint face,
        uint codepoint, uint* glyph);
    [DllImport("clef_writer")] public static extern int clefw_face_count(byte* data, uint length, uint* count);
    [DllImport("clef_writer")] public static extern int clefw_face_open(byte* data, uint length, uint index, uint scale, nint* face);
    [DllImport("clef_writer")] public static extern void clefw_face_close(nint face);
    [DllImport("clef_writer")] public static extern int clefw_face_glyphs(nint face, uint* codepoints, uint count, uint* glyphs);
    [DllImport("clef_writer")] public static extern int clefw_face_advances(nint face, uint* glyphs, uint count, int* advances);
    [DllImport("clef_writer")] public static extern int clefw_buffer_create(nint* buffer);
    [DllImport("clef_writer")] public static extern int clefw_buffer_destroy(nint buffer);
    [DllImport("clef_writer")] public static extern int clefw_shape(nint face, nint buffer, char* text, uint length, Options* options, Result* result);

    public static void Check(int status) { if (status != 0) throw new Exception($"status {status}"); }
}
