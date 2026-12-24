using System;
using System.Collections.Generic;
using System.Threading;
using Clef.Pdf.Native;

namespace Clef.Pdf;

/// <summary>What the maker of a font allows for documents that contain it, as in the table OS/2. The library does not enforce it.</summary>
[Flags]
public enum PdfEmbeddingRights
{
    /// <summary>Documents may contain it, and it may be installed from them.</summary>
    Installable = 0,

    /// <summary>Only with a permission of the maker.</summary>
    Restricted = 2,

    /// <summary>Documents that contain it may be read and printed.</summary>
    PreviewAndPrint = 4,

    /// <summary>Documents that contain it may also be edited.</summary>
    Editable = 8,

    /// <summary>Only as a whole. PDF files always contain a part.</summary>
    NoSubsetting = 0x100,

    /// <summary>Only its bitmaps.</summary>
    BitmapsOnly = 0x200,
}

/// <summary>
/// A font: TrueType, OpenType, WOFF, or one face of a collection. It never changes, so any number of documents and threads can use it at the
/// same time. Open it once and keep it. Documents that have used it are not affected when it is disposed.
/// </summary>
public sealed unsafe class PdfFont : IDisposable
{
    private readonly FaceHandle face;

    /// <summary>Lengths in <see cref="ShapedGlyph"/> are in 1/<see cref="ShapingScale"/> em.</summary>
    public int ShapingScale { get; }

    /// <summary>The name of the family, such as "Inter". English, when the font has an English name.</summary>
    public string FamilyName { get; }

    /// <summary>The name of the style, such as "Bold Italic".</summary>
    public string StyleName { get; }

    /// <summary>
    /// All names that programs know the family by: <see cref="FamilyName"/> in every language of the font, then the names from before families had more than four fonts, such
    /// as "Lato Light".
    /// </summary>
    public IReadOnlyList<string> FamilyNames { get; }

    /// <summary>A name without spaces that belongs to one font only, such as "Lato-Bold". Empty when the font has none.</summary>
    public string PostScriptName { get; }

    /// <summary>From 1 to 1000: 400 is regular, 700 bold.</summary>
    public int Weight { get; }

    /// <summary>From 1 (very narrow) to 9 (very wide); 5 is normal.</summary>
    public int Width { get; }

    /// <summary>Whether the letters lean.</summary>
    public PdfFontSlant Slant { get; }

    /// <summary>The font's own units in one em.</summary>
    public int UnitsPerEm { get; }

    /// <summary>The number of glyphs. All glyph ids are smaller.</summary>
    public int GlyphCount { get; }

    /// <summary>Whether some glyphs have colors of their own, such as emoji.</summary>
    public bool HasColorGlyphs { get; }

    /// <summary>What can be changed with <see cref="CreateInstance"/>. Empty when the font is not variable.</summary>
    public IReadOnlyList<FontAxis> Axes { get; }

    /// <summary>What the maker allows. Null when the font does not say.</summary>
    public PdfEmbeddingRights? EmbeddingRights { get; }

    /// <summary>The file is cut off or damaged: some glyphs may be missing.</summary>
    public bool IsIncomplete { get; }

    /// <summary>
    /// Whether the font has all tables that other programs want, such as names and a character map. Fonts taken out of a PDF file often do not have them.
    /// </summary>
    public bool HasAllTables { get; }

    /// <summary>Heights, in em.</summary>
    public PdfFontMetrics Metrics { get; }

    /// <summary>
    /// Whether text can be drawn with it: it has outlines of the kinds TrueType or CFF, and they are not damaged. Reads the font at the first question.
    /// </summary>
    public bool CanEmbed => FindFault() is null;

    private volatile Fault? fault;

    private sealed class Fault(PdfError error, string? text)
    {
        public static readonly Fault None = new(default, null);
        public readonly PdfError Error = error;
        public readonly string? Text = text;
    }

    private readonly bool hasOutlines;

    /// <summary>The next question costs nothing.</summary>
    internal bool IsChecked => fault != null;

    /// <summary>For drawing: says why a document cannot take the font.</summary>
    internal void CheckEmbedding()
    {
        if (FindFault() is { } found)
            throw new PdfException(found.Error, found.Text!);
    }

    private Fault? FindFault()
    {
        fault ??= Ask();
        return ReferenceEquals(fault, Fault.None) ? null : fault;

        // The engine reads more of the file than the calls for shaping do. Otherwise a damaged font would be found when a page is finished, and end the document.
        Fault Ask()
        {
            if (!hasOutlines)
                return new Fault(PdfError.NotSupported, $"The font {this} has no outlines of a kind that a PDF file can contain.");

            try
            {
                NativeError.Check(NativeMethods.clefw_face_check(Face));
                return Fault.None;
            }
            catch (PdfException exception) when (exception.Error is PdfError.InvalidData or PdfError.NotSupported or PdfError.TooLarge)
            {
                return new Fault(exception.Error, $"The font {this} cannot be used: {exception.Message}");
            }
        }
    }

    /// <summary>What HarfBuzz puts in place of characters that are not seen; its width is then 0.</summary>
    internal uint SpaceGlyph { get; }

    /// <summary>For the end of a line inside of a word.</summary>
    internal uint HyphenGlyph { get; }

    /// <summary>In 1/<see cref="ShapingScale"/> em.</summary>
    internal int HyphenAdvance { get; }

    /// <param name="face">Belongs to the new object, also when this fails.</param>
    /// <param name="shapingScale">0 for the units of the font.</param>
    /// <param name="isInstance">Of a variable font.</param>
    private PdfFont(FaceHandle face, int shapingScale, bool isInstance = false)
    {
        this.face = face;
        this.isInstance = isInstance;

        // Its file was made for it.
        if (isInstance)
        {
            NativeError.Check(NativeMethods.clefw_face_data(face, out _, out var length));
            face.AddMemory(length);
        }

        var info = new FaceInfo { Size = (uint)sizeof(FaceInfo) };
        NativeError.Check(NativeMethods.clefw_face_get_info(face, ref info));

        FamilyName = ReadName(FaceName.Family);
        StyleName = ReadName(FaceName.Subfamily);
        PostScriptName = ReadName(FaceName.PostScript);
        FamilyNames = ReadFamilyNames();
        Weight = (int)info.StyleWeight;
        Width = (int)info.StyleWidth;
        Slant = (PdfFontSlant)info.StyleSlant;
        UnitsPerEm = (int)info.UnitsPerEm;
        ShapingScale = shapingScale == 0 ? UnitsPerEm : shapingScale;
        GlyphCount = (int)info.GlyphCount;
        HasColorGlyphs = (info.Flags & FaceFlags.Color) != 0;
        hasOutlines = (info.Flags & (FaceFlags.TrueType | FaceFlags.Cff)) != 0;
        IsIncomplete = (info.Flags & FaceFlags.LostTables) != 0;
        HasAllTables = (info.Flags & FaceFlags.Xps) != 0;
        EmbeddingRights = (info.Flags & FaceFlags.Os2) != 0 ? (PdfEmbeddingRights)(info.Embedding & 0x30E) : null;
        Axes = (info.Flags & FaceFlags.Variable) != 0 ? ReadAxes() : [];
        Metrics = ReadMetrics(info);
        SpaceGlyph = GetGlyph(' ');
        HyphenGlyph = GetGlyph('-');
        HyphenAdvance = HyphenGlyph == 0 ? 0 : (int)Math.Round(GetAdvance(HyphenGlyph) * ShapingScale);
    }

    /// <summary>Opens a font. The library keeps a copy of the file.</summary>
    /// <param name="file">The whole file.</param>
    /// <param name="faceIndex">Which font of a collection, from 0.</param>
    /// <param name="shapingScale">
    /// Lengths of shaped text are whole numbers of 1/<paramref name="shapingScale"/> em. 0 takes the units of the font, which is exact.
    /// </param>
    /// <exception cref="PdfException">The file is not a font, or damaged.</exception>
    public static PdfFont Open(ReadOnlySpan<byte> file, int faceIndex = 0, int shapingScale = 0)
    {
        CheckScale(shapingScale);
        NativeError.EnsureLibrary();

        fixed (byte* data = file)
        {
            var status = NativeMethods.clefw_face_open(data, (uint)file.Length, (uint)faceIndex, (uint)shapingScale, out var face);
            return Create(status, face, file.Length, faceIndex, shapingScale);
        }
    }

    /// <summary>The same for a file that the library reads itself, straight into its own memory.</summary>
    internal static PdfFont OpenFile(nint read, nint context, ulong length, int faceIndex, int shapingScale)
    {
        CheckScale(shapingScale);
        var status = NativeMethods.clefw_face_open_read(read, context, length, (uint)faceIndex, (uint)shapingScale, out var face);
        return Create(status, face, (long)length, faceIndex, shapingScale);
    }

    /// <summary>Opens all fonts of a file. They share one copy of it.</summary>
    /// <param name="file">The whole file.</param>
    /// <param name="shapingScale">As in <see cref="Open"/>.</param>
    /// <returns>At least one, in the order of the file. Each is disposed on its own.</returns>
    /// <exception cref="PdfException">The file is not a font, or one of its fonts is damaged.</exception>
    public static PdfFont[] OpenAll(ReadOnlySpan<byte> file, int shapingScale = 0)
    {
        var fonts = new PdfFont[CountFaces(file)];

        try
        {
            fonts[0] = Open(file, 0, shapingScale);

            for (var i = 1; i < fonts.Length; i++)
                fonts[i] = fonts[0].OpenFace(i, shapingScale);

            return fonts;
        }
        catch
        {
            foreach (var font in fonts)
                font?.Dispose();

            throw;
        }
    }

    /// <summary>Opens another font of the same file, or the same one with another shaping scale, without a second copy of the file.</summary>
    /// <param name="faceIndex">Which font of the file, from 0.</param>
    /// <param name="shapingScale">As in <see cref="Open"/>.</param>
    /// <exception cref="InvalidOperationException">This font comes from <see cref="CreateInstance"/>. Make another instance.</exception>
    /// <exception cref="PdfException">That font is damaged.</exception>
    public PdfFont OpenFace(int faceIndex, int shapingScale = 0)
    {
        CheckScale(shapingScale);

        if (isInstance)
            throw new InvalidOperationException("An instance of a variable font has no file of its own. Make another instance with that shaping scale.");

        var status = NativeMethods.clefw_face_sibling(Face, (uint)faceIndex, (uint)shapingScale, out var sibling);
        return Create(status, sibling, 0, faceIndex, shapingScale);
    }

    /// <summary>
    /// Makes a font from a place in a variable font, such as its bold weight. It has the same glyph ids, and stays when this font is disposed. Only for fonts with TrueType
    /// outlines.
    /// </summary>
    /// <param name="values">Places on some of the <see cref="Axes"/>. The others are at their default, and tags that the font does not have do nothing.</param>
    /// <param name="shapingScale">As in <see cref="Open"/>.</param>
    /// <exception cref="PdfException">The font has no instances, or is damaged.</exception>
    public PdfFont CreateInstance(ReadOnlySpan<FontAxisValue> values, int shapingScale = 0)
    {
        CheckScale(shapingScale);

        if (Axes.Count == 0)
            throw new PdfException(PdfError.NotSupported, $"The font {this} is not variable.");

        FaceHandle instance;

        fixed (FontAxisValue* axes = values)
            NativeError.Check(NativeMethods.clefw_face_instance(Face, axes, (uint)values.Length, (uint)shapingScale, out instance));

        return Create(instance, shapingScale, isInstance: true);
    }

    private readonly bool isInstance;

    /// <param name="status">Of the call that has opened the face.</param>
    /// <param name="face">The face.</param>
    /// <param name="memory">Its own: the length of the file, or 0 for another face of the same file.</param>
    /// <param name="faceIndex">A negative one is larger than all, for the library.</param>
    /// <param name="shapingScale">As in <see cref="Open"/>.</param>
    private static PdfFont Create(int status, FaceHandle face, long memory, int faceIndex, int shapingScale)
    {
        if (status == (int)Status.Argument)
            throw new ArgumentOutOfRangeException(nameof(faceIndex), faceIndex, "The file has no font with this index.");

        NativeError.Check(status);
        face.AddMemory(memory);
        return Create(face, shapingScale);
    }

    private static PdfFont Create(FaceHandle face, int shapingScale, bool isInstance = false)
    {
        try
        {
            return new PdfFont(face, shapingScale, isInstance);
        }
        catch
        {
            face.Dispose();
            throw;
        }
    }

    private static void CheckScale(int shapingScale)
    {
        if (shapingScale is < 0 or > 1 << 20)
            throw new ArgumentOutOfRangeException(nameof(shapingScale), shapingScale, "From 0 to 1048576.");
    }

    /// <summary>The number of fonts in a file: 1, or more for a collection.</summary>
    /// <param name="file">The file; only its beginning is read.</param>
    /// <exception cref="PdfException">The file is not a font.</exception>
    public static int CountFaces(ReadOnlySpan<byte> file)
    {
        NativeError.EnsureLibrary();

        fixed (byte* data = file)
        {
            NativeError.Check(NativeMethods.clefw_face_count(data, (uint)file.Length, out var count));
            return (int)count;
        }
    }

    /// <summary>For native calls.</summary>
    internal FaceHandle Face => !disposed ? face : throw new ObjectDisposedException(nameof(PdfFont));

    // This object. The handle stays open while a document uses the font.
    private volatile bool disposed;

    /// <summary>The glyph for a character, 0 when the font has none.</summary>
    /// <param name="codepoint">The Unicode number of the character.</param>
    public uint GetGlyph(int codepoint)
    {
        uint glyph;
        NativeError.Check(NativeMethods.clefw_face_glyphs(Face, &codepoint, 1, &glyph));
        return glyph;
    }

    /// <summary>The glyphs for characters, 0 for those that the font does not have.</summary>
    /// <param name="codepoints">The Unicode numbers of the characters.</param>
    /// <param name="glyphs">Receives one glyph for each; at least as long as <paramref name="codepoints"/>.</param>
    public void GetGlyphs(ReadOnlySpan<int> codepoints, Span<uint> glyphs)
    {
        if (glyphs.Length < codepoints.Length)
            throw new ArgumentException("There is less room than characters.", nameof(glyphs));

        fixed (int* from = codepoints)
        fixed (uint* to = glyphs)
            NativeError.Check(NativeMethods.clefw_face_glyphs(Face, from, (uint)codepoints.Length, to));
    }

    /// <summary>
    /// Heights for text of one size, in the units of the size. Unlike in <see cref="Metrics"/>, what the font does not say is measured or estimated. Only the height of
    /// capital letters can be missing: see <see cref="PdfLineMetrics.CapHeight"/>.
    /// </summary>
    /// <param name="size">The font size.</param>
    public PdfLineMetrics GetMetrics(float size)
    {
        Check.FontSize(size);
        return new PdfLineMetrics(ReadMetrics(Face, size));
    }

    private static FaceMetrics ReadMetrics(FaceHandle face, float size)
    {
        var metrics = new FaceMetrics { Size = (uint)sizeof(FaceMetrics) };
        NativeError.Check(NativeMethods.clefw_face_get_metrics(face, size, ref metrics));
        return metrics;
    }

    /// <summary>The width of a glyph in em, 0 for an id that does not exist.</summary>
    /// <param name="glyph">The glyph id.</param>
    public float GetAdvance(uint glyph)
    {
        uint width;
        NativeError.Check(NativeMethods.clefw_face_widths(Face, &glyph, 1, &width));
        return (float)width / UnitsPerEm;
    }

    /// <summary>Whether a glyph has colors of its own. All ways to draw text use them. Glyphs in SVG are not supported.</summary>
    /// <param name="glyph">The glyph id.</param>
    public bool HasColorGlyph(uint glyph)
    {
        if (!HasColorGlyphs)
            return false;

        byte color;
        NativeError.Check(NativeMethods.clefw_face_has_color(Face, &glyph, 1, &color));
        return color != 0;
    }

    // One byte for each glyph, made at the first question.
    private byte[]? colorGlyphs;

    /// <summary>The same for the drawing of text, without a native call for each glyph.</summary>
    internal bool HasColorGlyph(ReadOnlySpan<PdfGlyph> glyphs)
    {
        foreach (var glyph in glyphs)
        {
            if (IsColorGlyph(glyph.Id))
                return true;
        }

        return false;
    }

    internal bool IsColorGlyph(uint glyph)
    {
        var known = Volatile.Read(ref colorGlyphs);

        if (known is null)
        {
            known = new byte[GlyphCount];
            var ids = new uint[GlyphCount];

            for (var i = 0; i < ids.Length; i++)
                ids[i] = (uint)i;

            fixed (uint* id = ids)
            fixed (byte* has = known)
                NativeError.Check(NativeMethods.clefw_face_has_color(Face, id, (uint)ids.Length, has));

            Volatile.Write(ref colorGlyphs, known);
        }

        return glyph < (uint)known.Length && known[glyph] != 0;
    }

    /// <summary>The outline of a glyph in em, y down, to be filled with <see cref="PdfFillRule.NonZero"/>.</summary>
    /// <param name="glyph">The glyph id.</param>
    /// <param name="path">Its content is replaced. Empty for a blank glyph.</param>
    public void GetOutline(uint glyph, PdfPath path)
    {
        Check.NotNull(path, nameof(path));

        if (glyph >= (uint)GlyphCount)
            throw new ArgumentOutOfRangeException(nameof(glyph), glyph, "The font has no such glyph.");

        using var buffer = BufferHandle.Create();
        NativeError.Check(NativeMethods.clefw_face_outline(Face, buffer, glyph, out var outline));
        path.Set(new ReadOnlySpan<PdfPathVerb>(outline.Verbs, (int)outline.VerbCount), new ReadOnlySpan<float>(outline.Numbers, (int)outline.NumberCount));
    }

    /// <summary>
    /// Draws a glyph with colors of its own on something that is not a <see cref="PdfCanvas"/>. Glyphs without them, for which <see cref="HasColorGlyph(uint)"/> is false,
    /// give no calls.
    /// </summary>
    /// <param name="glyph">The glyph id.</param>
    /// <param name="color">The color of the text, for the parts that the font leaves to it. Its opacity applies to the whole glyph.</param>
    /// <param name="visitor">Receives the parts.</param>
    public void VisitColorGlyph(uint glyph, PdfColor color, ColorGlyphVisitor visitor)
    {
        Check.NotNull(visitor, nameof(visitor));

        if (!HasColorGlyphs)
            return;

        using var buffer = BufferHandle.Create();
        NativeError.Check(NativeMethods.clefw_face_paint(Face, buffer, glyph, color.Value, 0, out var painted));
        visitor.Visit(painted.Records, Check.Length(painted.Length), new ReadOnlySpan<byte>(painted.Image, Check.Length(painted.ImageLength)));
    }

    /// <summary>
    /// A smaller font file with some of the glyphs, for other kinds of documents. A <see cref="PdfWriter"/> does this by itself. Glyph ids stay the same, and other glyphs
    /// become empty.
    /// </summary>
    /// <param name="glyphs">The ids, in any order.</param>
    /// <param name="keepTables">
    /// Keeps the number of glyphs, the names and the character map as they are, which some kinds of documents ask for, such as XPS. A font that cannot be made smaller safely
    /// comes back whole.
    /// </param>
    /// <exception cref="PdfException">The font has no outlines of the kinds TrueType or CFF, or they are damaged.</exception>
    public byte[] CreateSubset(ReadOnlySpan<uint> glyphs, bool keepTables = false)
    {
        foreach (var glyph in glyphs)
        {
            if (glyph >= (uint)GlyphCount)
                throw new ArgumentOutOfRangeException(nameof(glyphs), glyph, "The font has no such glyph.");
        }

        if (!hasOutlines)
            throw new PdfException(PdfError.NotSupported, $"The font {this} has no outlines of the kinds TrueType or CFF.");

        using var buffer = BufferHandle.Create();

        fixed (uint* ids = glyphs)
        {
            NativeError.Check(NativeMethods.clefw_face_subset(Face, buffer, ids, (uint)glyphs.Length, keepTables ? 1u : 0, out var data, out var length));
            return new ReadOnlySpan<byte>(data, Check.Length(length)).ToArray();
        }
    }

    /// <summary>A copy of the font file, with this face only.</summary>
    public byte[] ToArray()
    {
        // The memory belongs to the face, which another thread may dispose.
        NativeError.Check(NativeMethods.clefw_face_data(Face, out var data, out var length));
        using var view = new NativeView(face, data, length);
        return view.Span.ToArray();
    }

    /// <summary>Frees the font as soon as no document and no <see cref="TextShaper"/> uses it.</summary>
    public void Dispose()
    {
        disposed = true;
        face.Dispose();
    }

    /// <summary>Family and style.</summary>
    public override string ToString() => $"{FamilyName} {StyleName}";

    private string ReadName(FaceName kind, int index = 0)
    {
        NativeError.Check(NativeMethods.clefw_face_name(face, kind, (uint)index, out var text, out var length));
        return length == 0 ? "" : new string(text, 0, (int)length);
    }

    private IReadOnlyList<string> ReadFamilyNames()
    {
        var names = new List<string>();
        Add(FaceName.Families);
        Add(FaceName.LegacyFamilies);
        return names.AsReadOnly();

        void Add(FaceName kind)
        {
            for (var i = 0; ReadName(kind, i) is { Length: > 0 } name; i++)
            {
                if (!names.Contains(name))
                    names.Add(name);
            }
        }
    }

    private IReadOnlyList<FontAxis> ReadAxes()
    {
        var axes = new List<FontAxis>();

        for (var i = 0u; ; i++)
        {
            var status = NativeMethods.clefw_face_axis(face, i, out var info);

            // There are no more.
            if (status == (int)Status.Argument)
                return axes.AsReadOnly();

            NativeError.Check(status);
            axes.Add(new FontAxis(ShapingOptions.WriteTag(info.Tag), new string((char*)info.Name, 0, (int)info.NameLength), info.Minimum, info.Standard, info.Maximum));
        }
    }

    private PdfFontMetrics ReadMetrics(in FaceInfo info)
    {
        var em = (float)info.UnitsPerEm;
        var (ascent, descent, gap) = (info.Ascent, info.Descent, info.LineGap);

        if (ascent == 0 && descent == 0)
            (ascent, descent, gap) = (info.TypoAscent, info.TypoDescent, info.TypoLineGap);

        if (ascent == 0 && descent == 0)
            (ascent, descent, gap) = (info.WinAscent, -info.WinDescent, 0);

        var more = ReadMetrics(face, 1);

        return new PdfFontMetrics
        {
            AverageWidth = more.AverageWidth,
            HasUnderline = (more.Flags & FaceMetrics.Underline) != 0,
            HasStrikeout = (info.Flags & FaceFlags.Os2) != 0,
            Ascent = -ascent / em,
            Descent = -descent / em,
            LineGap = gap / em,
            TypographicAscent = -info.TypoAscent / em,
            TypographicDescent = -info.TypoDescent / em,
            TypographicLineGap = info.TypoLineGap / em,
            PrefersTypographic = (info.Selection & 1 << 7) != 0,
            WindowsAscent = -info.WinAscent / em,
            WindowsDescent = info.WinDescent / em,
            XHeight = info.XHeight / em,
            CapHeight = info.CapHeight / em,
            UnderlinePosition = -info.UnderlinePosition / em,
            UnderlineThickness = info.UnderlineSize / em,
            StrikeoutPosition = -info.StrikeoutPosition / em,
            StrikeoutThickness = info.StrikeoutSize / em,
            ItalicAngle = -info.ItalicAngle / 65536f,
            Bounds = new PdfRect(info.XMin / em, -info.YMax / em, (info.XMax - info.XMin) / em, (info.YMax - info.YMin) / em),
            IsMonospaced = info.FixedPitch != 0,
        };
    }
}
