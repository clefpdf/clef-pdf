// Compares the font calls with the C# code that they replaced (Managed/): the same files refused for the same reason, and the same faces,
// names, styles, metrics, characters, widths, face files, XPS subsets and scans. For whole files, and for seeded damage to them.
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using Managed;

static unsafe class ManagedCheck
{
    public static long Files, Refused, Faces, Subsets, SubsetsCopied, OtherReason, DamageBehind, WrongOffsets, Differences;
    private static readonly List<string> Report = [];

    public static void Run(string name, byte[] data, bool whole, int seed)
    {
        Interlocked.Increment(ref Files);
        try
        {
            CompareFaces(name, data, whole, seed);
            CompareScan(name, data, seed);
        }
        catch (Exception e) { Differ($"{name}: {e}"); }
    }

    public static void Print()
    {
        foreach (var line in Report.Take(60)) Console.WriteLine("DIFFERENT FROM C#: " + line);
        Console.WriteLine($"C# code: files {Files}, refused by both {Refused} ({OtherReason} WOFF files of unknown type for another reason), opened by us only {DamageBehind}, faces {Faces}, XPS subsets {Subsets} ({SubsetsCopied} are copies, {WrongOffsets} wrong in C#), differences {Differences}");
    }

    private static void Differ(string text)
    {
        lock (Report)
        {
            Differences++;
            Report.Add(text);
        }
    }

    private static void Same<T>(string name, T ours, T theirs)
    {
        if (!EqualityComparer<T>.Default.Equals(ours, theirs)) Differ($"{name}: {ours}, C# {theirs}");
    }

    private static string GetError()
    {
        var text = new byte[200];
        fixed (byte* p = text) return Encoding.UTF8.GetString(text, 0, (int)Clef.clefw_font_error(p, 200));
    }

    private static void CompareFaces(string name, byte[] data, bool whole, int seed)
    {
        IReadOnlyList<SfntTypeface> expected = [];
        string? reason = null;
        var file = data;
        try
        {
            if (WoffFile.HasSignature(data)) file = WoffFile.Unpack(data);
            expected = SfntTypeface.Load(file);
        }
        catch (InvalidDataException e) { reason = e.Message; }

        // DeflateStream refuses a table whose bytes are all there when it finds damage behind the last one. We do not read that far.
        if (reason != null && WoffFile.HasSignature(data) && !reason.StartsWith("The font is damaged", StringComparison.Ordinal))
        {
            WoffFile.ByteByByte = true;
            try
            {
                file = WoffFile.Unpack(data);
                expected = SfntTypeface.Load(file);
                reason = null;
                Interlocked.Increment(ref DamageBehind);
            }
            catch (InvalidDataException e) { reason = e.Message; }
            finally { WoffFile.ByteByByte = false; }
        }

        fixed (byte* p = data)
        {
            uint count;
            var status = Clef.clefw_face_count(p, (uint)data.Length, &count);
            var faces = new List<nint>();
            for (uint i = 0; i < count && status == 0; i++)
            {
                nint face;
                status = Clef.clefw_face_open(p, (uint)data.Length, i, 512, &face);
                if (status == 0) faces.Add(face);
            }
            var error = status != 0 ? GetError() : null;
            if (status is not (0 or 7)) Differ($"{name}: status {status}");
            if (reason != null)
            {
                Interlocked.Increment(ref Refused);
                // The type of the font inside and its compressed data are both damaged. Refused by both, but we do not unpack a file of an unknown type.
                if (error == "The data is not a font." && WoffFile.HasSignature(data) && !SfntFace.HasSignature(data, 4)) Interlocked.Increment(ref OtherReason);
                // .NET has a text of its own for bad deflate data.
                else if (error == null || reason.StartsWith("The font is damaged", StringComparison.Ordinal) && error != reason) Differ($"{name}: '{error}', C# '{reason}'");
            }
            else if (faces.Count != expected.Count || expected.Count > 0 && status != 0) Differ($"{name}: {faces.Count} faces, {error}; C# {expected.Count}");
            else
            {
                for (var i = 0; i < faces.Count; i++)
                    CompareFace($"{name}#{i}", faces[i], expected[i], whole, seed + i, faces.Count == 1 && SfntFace.HasSignature(file) && SfntFace.HasLostTables(file));
            }
            foreach (var face in faces) Clef.clefw_face_close(face);
        }
    }

    private static string GetName(nint face, uint kind, uint index)
    {
        char* text;
        uint length;
        Clef.Check(Clef.clefw_face_name(face, kind, index, &text, &length));
        return new string(text, 0, (int)length);
    }

    private static string List(Func<uint, string> get)
    {
        var names = new List<string>();
        for (uint i = 0; get(i) is { Length: > 0 } name; i++) names.Add(name);
        return string.Join("|", names);
    }

    private static string Describe(SfntNames n) => $"{n.Family}/{n.Subfamily}/{string.Join("|", n.Families)}/{string.Join("|", n.LegacyFamilies)}/{n.IsPlainStyle}";

    private static void CompareFace(string name, nint ours, SfntTypeface theirs, bool whole, int seed, bool hasLostTables)
    {
        Interlocked.Increment(ref Faces);
        var random = new Random(seed);
        var face = theirs.Face;
        var info = new Clef.Info { Size = (uint)sizeof(Clef.Info) };
        Clef.Check(Clef.clefw_face_get_info(ours, &info));
        Same($"{name} size", (info.UnitsPerEm, info.GlyphCount), ((uint)face.UnitsPerEm, (uint)face.GlyphCount));
        Same($"{name} style", (info.StyleWeight, info.StyleWidth, info.StyleSlant), ((uint)theirs.Style.Weight, (uint)theirs.Style.Width, (uint)theirs.Style.Slant));
        Same($"{name} lost tables", (info.Flags & 64) != 0, hasLostTables);
        Same($"{name} names", $"{GetName(ours, 0, 0)}/{GetName(ours, 1, 0)}/{List(i => GetName(ours, 2, i))}/{List(i => GetName(ours, 3, i))}/{(info.Flags & 128) != 0}", Describe(face.Names));

        foreach (var size in new[] { 1f, 10.5f, 37.3f })
        {
            var m = new Clef.Metrics { Size = (uint)sizeof(Clef.Metrics) };
            Clef.Check(Clef.clefw_face_get_metrics(ours, size, &m));
            var e = theirs.GetMetrics(size);
            // The fallbacks are those of FontManager.
            Same($"{name} metrics {size}", (m.Ascent, m.Descent, m.XHeight, m.UnderlineThickness, m.UnderlinePosition, m.StrikeoutThickness, m.StrikeoutPosition, (m.Flags & 1) != 0),
                (e.Ascent, e.Descent, e.XHeight, e.UnderlineThickness ?? e.XHeight * 0.15f, e.UnderlinePosition ?? e.XHeight * 0.2f, e.StrikeoutThickness ?? e.XHeight * 0.15f,
                    e.StrikeoutPosition ?? -e.XHeight * 0.6f, e.UnderlineThickness != null));
        }

        var codes = whole
            ? Enumerable.Range(0, 0x30000).Concat([0xE0100, 0x10FFFF, int.MaxValue]).Select(x => (uint)x).ToArray()
            : Enumerable.Range(0, 300).Concat(Enumerable.Range(0, 300).Select(_ => random.Next(0x20000))).Concat([0xF020, 0xF041, 0x10FFFF]).Select(x => (uint)x).ToArray();
        var ids = new uint[codes.Length];
        fixed (uint* c = codes, i = ids) Clef.Check(Clef.clefw_face_glyphs(ours, c, (uint)codes.Length, i));
        for (var i = 0; i < codes.Length; i++)
        {
            if (ids[i] == theirs.GetGlyph((int)codes[i])) continue;
            Differ($"{name}: U+{codes[i]:X4} is glyph {ids[i]}, C# {theirs.GetGlyph((int)codes[i])}");
            break;
        }

        var glyphs = Enumerable.Range(0, Math.Min(face.GlyphCount + 5, 70000)).Select(x => (uint)x).ToArray();
        var widths = new uint[glyphs.Length];
        fixed (uint* g = glyphs, w = widths) Clef.Check(Clef.clefw_face_widths(ours, g, (uint)glyphs.Length, w));
        for (var i = 0; i < glyphs.Length; i++)
        {
            if (widths[i] == face.GetAdvance(i)) continue;
            Differ($"{name}: width of {i} is {widths[i]}, C# {face.GetAdvance(i)}");
            break;
        }

        byte* bytes;
        uint length;
        Clef.Check(Clef.clefw_face_data(ours, &bytes, &length));
        if (!new ReadOnlySpan<byte>(bytes, (int)length).SequenceEqual(theirs.FaceData)) Differ($"{name}: face data");

        nint buffer;
        Clef.Check(Clef.clefw_buffer_create(&buffer));
        foreach (var number in new[] { 0, 1, 30, 400 })
        {
            var used = Enumerable.Range(0, number).Select(_ => (uint)random.Next(face.GlyphCount)).ToArray();
            fixed (uint* u = used) Clef.Check(Clef.clefw_face_subset(ours, buffer, u, (uint)used.Length, 1, &bytes, &length));
            var subset = FontSubset.Create(theirs.FaceData, new HashSet<int>(used.Select(x => (int)x)));
            Interlocked.Increment(ref Subsets);
            if (subset.Length == theirs.FaceData.Length && subset.AsSpan().SequenceEqual(theirs.FaceData)) Interlocked.Increment(ref SubsetsCopied);
            var same = new ReadOnlySpan<byte>(bytes, (int)length).SequenceEqual(subset);
            // The C# code wrote a wrong `loca` when the outlines no longer fit into its 16 bits. We return the font whole.
            if (!same && HasWrongOffsets(subset) && new ReadOnlySpan<byte>(bytes, (int)length).SequenceEqual(theirs.FaceData)) Interlocked.Increment(ref WrongOffsets);
            else if (!same) Differ($"{name}: XPS subset of {number}: {length} bytes, C# {subset.Length}");
        }
        Clef.Check(Clef.clefw_buffer_destroy(buffer));
    }

    private static bool HasWrongOffsets(byte[] font)
    {
        int glyf = 0, isLong = 1;
        for (var i = 0; i < (font[4] << 8 | font[5]); i++)
        {
            var tag = Encoding.ASCII.GetString(font, 12 + 16 * i, 4);
            if (tag == "glyf") glyf = (int)Get(font, 12 + 16 * i + 12);
            if (tag == "head") isLong = font[Get(font, 12 + 16 * i + 8) + 50] << 8 | font[Get(font, 12 + 16 * i + 8) + 51];
        }
        return isLong == 0 && glyf > 2 * 0xFFFF;
    }

    // ---- Scans

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int Read(void* context, ulong offset, byte* target, uint length)
    {
        var data = (byte[])GCHandle.FromIntPtr((nint)context).Target!;
        if (offset + length > (ulong)data.Length) Environment.FailFast("read outside of the file");
        data.AsSpan((int)offset, (int)length).CopyTo(new Span<byte>(target, (int)length));
        return 0;
    }

    private static void CompareScan(string name, byte[] data, int seed)
    {
        using var stream = new MemoryStream(data);
        var expected = SystemFonts.ReadFile(stream);
        var handle = GCHandle.Alloc(data);
        var context = (void*)GCHandle.ToIntPtr(handle);
        nint opened;
        Clef.Check(Clef.clefw_scan_open(&Read, context, (ulong)data.Length, &opened));
        var scan = opened;
        var count = Clef.clefw_scan_count(scan);
        Same($"{name} scan count", (int)count, expected.Count);
        var random = new Random(seed);

        for (uint i = 0; i < Math.Min(count, expected.Count); i++)
        {
            uint* style = stackalloc uint[4];
            Clef.Check(Clef.clefw_scan_style(scan, i, style));
            var e = expected[(int)i];
            Same($"{name} scan style", (style[0], style[1], style[2]), ((uint)e.Style.Weight, (uint)e.Style.Width, (uint)e.Style.Slant));
            string Name(uint kind, uint index)
            {
                char* text;
                uint length;
                Clef.Check(Clef.clefw_scan_name(scan, i, kind, index, &text, &length));
                return new string(text, 0, (int)length);
            }
            Same($"{name} scan names", $"{Name(0, 0)}/{Name(1, 0)}/{List(x => Name(2, x))}/{List(x => Name(3, x))}/{(style[3] & 128) != 0}", Describe(e.Names));

            foreach (var codepoint in new[] { 'A', 0x4E2D, random.Next(0x3000) })
            {
                uint glyph;
                var status = Clef.clefw_scan_glyph(&Read, context, (ulong)data.Length, i, (uint)codepoint, &glyph);
                bool? has = status == 0 ? glyph != 0 : status == 7 ? null : throw new Exception($"status {status}");
                Same($"{name} scan glyph {codepoint:X}", has, SystemFonts.HasGlyph(stream, e, codepoint));
            }
        }
        Clef.clefw_scan_close(scan);
        handle.Free();
    }

    // ---- Files

    public static byte[] Damage(byte[] original, Random random)
    {
        var file = (byte[])original.Clone();
        for (var n = 1 << random.Next(4); n > 0; n--)
        {
            var tables = file.Length > 12 ? 12 + 16 * Math.Min(40, file[4] << 8 | file[5]) : 12;
            // The start of the file and of each table says how everything else is read.
            var at = random.Next(4) switch
            {
                0 => random.Next(Math.Min(file.Length, tables)),
                1 => random.Next(file.Length),
                _ => (int)Math.Min(file.Length - 1, ReadTableStart(file, random) + random.Next(random.Next(2) == 0 ? 16 : 200))
            };
            switch (random.Next(7))
            {
                case 0: file[at] = (byte)random.Next(256); break;
                case 1: file[at] ^= (byte)(1 << random.Next(8)); break;
                case 2: file[at] = 0xFF; break;
                case 3: file[at] = 0; break;
                case 4: for (var i = at; i < Math.Min(at + 4, file.Length); i++) file[i] = (byte)random.Next(256); break;
                case 5: file[at] = (byte)(file[at] + random.Next(-3, 4)); break;
                case 6 when random.Next(3) == 0: Array.Resize(ref file, Math.Max(1, at)); break;
            }
        }
        return file;
    }

    private static long ReadTableStart(byte[] file, Random random)
    {
        var count = file.Length > 12 ? file[4] << 8 | file[5] : 0;
        var record = count == 0 ? 0 : 12 + 16 * random.Next(count);
        return record + 16 > file.Length ? 0 : (long)file[record + 8] << 24 | (long)file[record + 9] << 16 | (long)file[record + 10] << 8 | file[record + 11];
    }

    private static void Put(Stream s, params uint[] values)
    {
        foreach (var v in values) s.Write([(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v]);
    }

    private static uint Get(byte[] d, int at) => (uint)d[at] << 24 | (uint)d[at + 1] << 16 | (uint)d[at + 2] << 8 | d[at + 3];

    public static byte[] ToWoff(byte[] font)
    {
        var count = font[4] << 8 | font[5];
        MemoryStream directory = new(), body = new(), result = new();
        for (var i = 0; i < count; i++)
        {
            var record = 12 + 16 * i;
            var data = font.AsSpan((int)Get(font, record + 8), (int)Get(font, record + 12)).ToArray();
            var packed = new MemoryStream();
            using (var zlib = new ZLibStream(packed, i % 2 == 0 ? CompressionLevel.Optimal : CompressionLevel.Fastest, true)) zlib.Write(data);
            var stored = packed.Length < data.Length ? packed.ToArray() : data;
            directory.Write(font, record, 4);
            Put(directory, (uint)(44 + 20 * count + body.Length), (uint)stored.Length, (uint)data.Length, Get(font, record + 4));
            body.Write(stored);
            body.Write(new byte[-body.Length & 3]);
        }
        Put(result, 0x774F4646, Get(font, 0), (uint)(44 + 20 * count + body.Length), (uint)count << 16, (uint)font.Length, 0, 0, 0, 0, 0, 0);
        directory.WriteTo(result);
        body.WriteTo(result);
        return result.ToArray();
    }

    public static byte[] ToCollection(params byte[][] fonts)
    {
        MemoryStream result = new();
        Put(result, 0x74746366, 0x00010000, (uint)fonts.Length);
        var start = 12 + 4 * fonts.Length;
        foreach (var font in fonts)
        {
            Put(result, (uint)start);
            start += (font.Length + 3) & ~3;
        }
        foreach (var font in fonts)
        {
            var moved = (byte[])font.Clone();
            for (var i = 0; i < (font[4] << 8 | font[5]); i++)
            {
                var offset = Get(font, 12 + 16 * i + 8) + (uint)result.Length;
                for (var b = 0; b < 4; b++) moved[12 + 16 * i + 8 + b] = (byte)(offset >> 24 - 8 * b);
            }
            result.Write(moved);
            result.Write(new byte[-result.Length & 3]);
        }
        return result.ToArray();
    }
}
