using Clef.Pdf.Native;

namespace Clef.Pdf;

/// <summary>Whether the letters of a font lean.</summary>
public enum PdfFontSlant
{
    /// <summary>They do not.</summary>
    Upright = 0,

    /// <summary>They lean and have forms of their own.</summary>
    Italic = 1,

    /// <summary>They lean and have the upright forms.</summary>
    Oblique = 2,
}

/// <summary>
/// Heights of a font as they stand in the file, in em: multiply them by the font size. y goes down from the baseline, so what is above the
/// baseline is negative. A value that the font does not have is 0.
/// </summary>
public readonly struct PdfFontMetrics
{
    /// <summary>Top of a line: from the table hhea; when that is 0, the typographic one, then the one for Windows. Normally negative.</summary>
    public float Ascent { get; init; }

    /// <summary>Bottom of a line, from the same table as <see cref="Ascent"/>. Normally positive.</summary>
    public float Descent { get; init; }

    /// <summary>Extra space between lines, from the same table.</summary>
    public float LineGap { get; init; }

    /// <summary>Distance of two baselines: from the top of a line to its bottom, and the gap.</summary>
    public float LineHeight => Descent - Ascent + LineGap;

    /// <summary>Top of a line in the table OS/2.</summary>
    public float TypographicAscent { get; init; }

    /// <summary>Bottom of a line in the table OS/2.</summary>
    public float TypographicDescent { get; init; }

    /// <summary>Extra space between lines in the table OS/2.</summary>
    public float TypographicLineGap { get; init; }

    /// <summary>The font asks to use the typographic heights.</summary>
    public bool PrefersTypographic { get; init; }

    /// <summary>What Windows shows above the baseline. Negative.</summary>
    public float WindowsAscent { get; init; }

    /// <summary>What Windows shows below the baseline. Positive.</summary>
    public float WindowsDescent { get; init; }

    /// <summary>Height of the small x. Positive.</summary>
    public float XHeight { get; init; }

    /// <summary>Height of capital letters. Positive.</summary>
    public float CapHeight { get; init; }

    /// <summary>The average of the widths of all glyphs, as the font states it in the table OS/2; without that, the width of <see cref="Bounds"/>.</summary>
    public float AverageWidth { get; init; }

    /// <summary>Whether the font says where the underline is. Without that, the two values are 0.</summary>
    public bool HasUnderline { get; init; }

    /// <summary>Where the underline is, as in the table post. Normally positive.</summary>
    public float UnderlinePosition { get; init; }

    /// <summary>Thickness of the underline.</summary>
    public float UnderlineThickness { get; init; }

    /// <summary>Whether the font says where the line through the text is. Without that, the two values are 0.</summary>
    public bool HasStrikeout { get; init; }

    /// <summary>Top of the line through the text. Normally negative.</summary>
    public float StrikeoutPosition { get; init; }

    /// <summary>Thickness of the line through the text.</summary>
    public float StrikeoutThickness { get; init; }

    /// <summary>In degrees; positive when the letters lean to the right.</summary>
    public float ItalicAngle { get; init; }

    /// <summary>The box around all glyphs put on top of each other.</summary>
    public PdfRect Bounds { get; init; }

    /// <summary>All letters have the same width.</summary>
    public bool IsMonospaced { get; init; }
}

/// <summary>Heights of a font for text of one size: see <see cref="PdfFont.GetMetrics"/>. y goes down from the baseline, so what is above the baseline is negative.</summary>
public readonly struct PdfLineMetrics
{
    private readonly FaceMetrics metrics;

    internal PdfLineMetrics(in FaceMetrics metrics) => this.metrics = metrics;

    /// <summary>Top of a line. Normally negative.</summary>
    public float Ascent => metrics.Ascent;

    /// <summary>Bottom of a line. Normally positive.</summary>
    public float Descent => metrics.Descent;

    /// <summary>Extra space between lines.</summary>
    public float LineGap => metrics.Leading;

    /// <summary>Height of the small x. When the font does not say it, that of its glyphs x and o; without them, half of the size. Positive.</summary>
    public float XHeight => metrics.XHeight;

    /// <summary>Height of capital letters. When the font does not say it, that of its glyph H; without it 0.</summary>
    public float CapHeight => metrics.CapHeight;

    /// <summary>Whether the font says where the underline is. Without that, the two values follow from <see cref="XHeight"/>.</summary>
    public bool HasUnderline => (metrics.Flags & FaceMetrics.Underline) != 0;

    /// <summary>Where the underline is. Normally positive.</summary>
    public float UnderlinePosition => metrics.UnderlinePosition;

    /// <summary>Thickness of the underline.</summary>
    public float UnderlineThickness => metrics.UnderlineThickness;

    /// <summary>The average of the widths of all glyphs, as the font says it; without that, from <see cref="Left"/> to <see cref="Right"/>.</summary>
    public float AverageWidth => metrics.AverageWidth;

    /// <summary>The left side of a box around all glyphs put on top of each other.</summary>
    public float Left => metrics.XMin;

    /// <summary>The top side of that box. Normally negative.</summary>
    public float Top => metrics.Top;

    /// <summary>The right side of that box.</summary>
    public float Right => metrics.XMax;

    /// <summary>The bottom side of that box. Normally positive.</summary>
    public float Bottom => metrics.Bottom;
}
