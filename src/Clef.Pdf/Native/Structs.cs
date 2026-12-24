using System;
using System.Runtime.InteropServices;

namespace Clef.Pdf.Native;

/// <summary>CLEFW_*, CLEFI_*: results of all native calls.</summary>
internal enum Status
{
    Ok = 0,
    Trap = 1,
    Poisoned = 2,
    Busy = 3,
    Argument = 4,
    Memory = 5,
    Cpu = 6,
    Format = 7,
    State = 8,
    Version = 9,
    Unsupported = 10,
    Limit = 11,
    Handle = 12,
}

/// <summary>CLEFW_FLAG_*</summary>
[Flags]
internal enum WriterFlags : uint
{
    None = 0,
    Raster = 1,
    PdfA = 2,
}

/// <summary>CLEFW_FONT_*</summary>
[Flags]
internal enum FontFlags : uint
{
    Color = 2,
}

/// <summary>CLEFW_IMAGE_*</summary>
[Flags]
internal enum ImageFlags : uint
{
    Repeat = 1,
    Reencode = 2,
    Refer = 4,
}

/// <summary>CLEFW_ZIP_*</summary>
[Flags]
internal enum ZipFlags : uint
{
    Utf16 = 2,
    Refer = 4,
}

/// <summary>CLEFW_FACE_*</summary>
[Flags]
internal enum FaceFlags : uint
{
    TrueType = 1,
    Cff = 2,
    Variable = 8,
    Color = 16,
    Os2 = 32,
    LostTables = 64,
    PlainStyle = 128,
    Xps = 256,
}

/// <summary>CLEFW_NAME_*</summary>
internal enum FaceName : uint
{
    Family = 0,
    Subfamily = 1,
    Families = 2,
    LegacyFamilies = 3,
    PostScript = 4,
}

/// <summary>CLEFW_INFO_*</summary>
internal enum InfoKey : uint
{
    Title = 0,
    Author = 1,
    Subject = 2,
    Keywords = 3,
    Creator = 4,
    Producer = 5,
    CreationDate = 6,
    ModificationDate = 7,
    Language = 8,
}

/// <summary>CLEFW_OP_*</summary>
internal enum Op : uint
{
    Matrix = 1,
    Rectangle = 2,
    Glyphs = 3,
    Image = 4,
    LinkUri = 5,
    LinkDestination = 6,
    Destination = 7,
    Save = 8,
    Restore = 9,
    Clip = 10,
    Path = 11,
    Gradient = 12,
    Text = 13,
    ImageBlend = 14,
    Layer = 15,
    LayerMask = 16,
    LayerEnd = 17,
    Template = 18,
}

/// <summary>clefw_options</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct WriterOptions
{
    public uint Size;
    public WriterFlags Flags;
}

/// <summary>clefw_image_options</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ImageOptions
{
    public uint Size;
    public ImageFlags Flags;
    public uint MaxPixels;
    public uint JpegQuality;
}

/// <summary>clefw_image_info</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ImageResult
{
    public const uint Referred = 1;

    public uint Size;
    public uint Flags;
    public uint Image;
    public uint Width, Height;
    public uint Orientation;
}

/// <summary>clefw_face_info</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct FaceInfo
{
    public uint Size;
    public FaceFlags Flags;
    public uint GlyphCount;
    public uint UnitsPerEm;
    public int XMin, YMin, XMax, YMax;
    public int MacStyle;
    public int Ascent, Descent, LineGap;
    public int TypoAscent, TypoDescent, TypoLineGap;
    public int WinAscent, WinDescent;
    public int XHeight, CapHeight;
    public int StrikeoutPosition, StrikeoutSize;
    public int Weight, Width;
    public int Selection;
    public int Embedding;
    public int UnderlinePosition, UnderlineSize;
    public int ItalicAngle;
    public int FixedPitch;
    public uint StyleWeight, StyleWidth, StyleSlant;
}

/// <summary>clefw_face_metrics</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct FaceMetrics
{
    public const uint Underline = 1;

    public uint Size;
    public uint Flags;
    public float Ascent, Descent, XHeight;
    public float UnderlineThickness, UnderlinePosition;
    public float StrikeoutThickness, StrikeoutPosition;
    public float Leading;
    public float Top, Bottom, XMin, XMax;
    public float AverageWidth;
    public float MaximumWidth;
    public float CapHeight;
}

/// <summary>clefw_axis_info</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct AxisInfo
{
    public uint Tag;
    public float Minimum, Standard, Maximum;
    public uint NameLength;
    public fixed ushort Name[59];
}

/// <summary>clefw_style</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct FaceStyle
{
    public uint Weight, Width, Slant;
    public FaceFlags Flags;
}

/// <summary>clefw_shape_options</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct ShapeOptions
{
    public const uint SingleRun = 1;

    public uint Size;
    public uint Flags;
    public uint Direction;
    public uint Script;
    public byte* Language;
    public FontFeature* Features;
    public uint LanguageLength;
    public uint FeatureCount;
}

/// <summary>CLEFW_TEXT_*</summary>
[Flags]
internal enum TextFlags : uint
{
    /// <summary>The glyphs lie from left to right, and the text runs the other way. Otherwise they lie in reading order.</summary>
    Reversed = 1,

    /// <summary>The direction of the text as a whole.</summary>
    RightToLeft = 2,

    /// <summary>There are tabs or line breaks in the text, which are shown as spaces.</summary>
    Blanks = 4,
}

/// <summary>clefw_text_run: a part of a shaped text that runs in one direction.</summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly struct TextRun
{
    /// <summary>In glyphs.</summary>
    public readonly int End;

    /// <summary>As in UAX 9: odd from right to left.</summary>
    public readonly int Level;
}

/// <summary>clefw_text_result</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct TextResult
{
    public ShapedGlyph* Glyphs;
    public TextRun* Runs;
    public int Count, RunCount;
    public TextFlags Flags;
    public uint Script;
}

/// <summary>clefw_outline</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Outline
{
    public byte* Verbs;
    public float* Numbers;
    public uint VerbCount;
    public uint NumberCount;
}

/// <summary>clefw_painting</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Painting
{
    public byte* Records;
    public byte* Image;
    public uint Length;
    public uint ImageLength;
}

/// <summary>clefi_gradient_info</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct PixelGradient
{
    public uint Kind;
    public uint Tile;
    public fixed double Matrix[6];
    public fixed double Geometry[6];
}

/// <summary>clefi_info</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ImageFileInfo
{
    public const uint HasAlpha = 1;
    public const uint Embeddable = 2;

    public uint Format;
    public uint StoredWidth;
    public uint StoredHeight;
    public uint Orientation;
    public uint Channels;
    public uint Flags;
}
