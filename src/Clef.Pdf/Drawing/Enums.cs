namespace Clef.Pdf;

/// <summary>What is inside of a path that crosses itself or has several contours.</summary>
public enum PdfFillRule
{
    /// <summary>Wherever the contours do not cancel each other out by their direction.</summary>
    NonZero = 0,

    /// <summary>Wherever a line to the outside crosses an odd number of edges.</summary>
    EvenOdd = 1,
}

/// <summary>The ends of open lines and of dashes.</summary>
public enum PdfLineCap
{
    /// <summary>The line stops at its end point.</summary>
    Butt = 0,

    /// <summary>A half circle around the end point.</summary>
    Round = 1,

    /// <summary>Half the line width beyond the end point.</summary>
    Square = 2,
}

/// <summary>The corners of lines.</summary>
public enum PdfLineJoin
{
    /// <summary>A sharp corner, up to <see cref="PdfStroke.MiterLimit"/>.</summary>
    Miter = 0,

    /// <summary>A round corner.</summary>
    Round = 1,

    /// <summary>The corner is cut off.</summary>
    Bevel = 2,
}

/// <summary>How a color mixes with what is below it, as defined by PDF.</summary>
public enum PdfBlendMode
{
    /// <summary>Covers what is below.</summary>
    Normal = 0,

    /// <summary>Multiplies; never lighter than either.</summary>
    Multiply = 1,

    /// <summary>The opposite of <see cref="Multiply"/>; never darker than either.</summary>
    Screen = 2,

    /// <summary>Multiplies dark and screens light colors of what is below.</summary>
    Overlay = 3,

    /// <summary>The darker of both.</summary>
    Darken = 4,

    /// <summary>The lighter of both.</summary>
    Lighten = 5,

    /// <summary>Brightens what is below.</summary>
    ColorDodge = 6,

    /// <summary>Darkens what is below.</summary>
    ColorBurn = 7,

    /// <summary>Like <see cref="Overlay"/>, decided by the new color.</summary>
    HardLight = 8,

    /// <summary>A weaker <see cref="HardLight"/>.</summary>
    SoftLight = 9,

    /// <summary>The difference of both.</summary>
    Difference = 10,

    /// <summary>A weaker <see cref="Difference"/>.</summary>
    Exclusion = 11,

    /// <summary>The hue of the new color.</summary>
    Hue = 12,

    /// <summary>The saturation of the new color.</summary>
    Saturation = 13,

    /// <summary>Hue and saturation of the new color.</summary>
    Color = 14,

    /// <summary>The luminosity of the new color.</summary>
    Luminosity = 15,
}

/// <summary>What a mask means, for <see cref="PdfCanvas.BeginMask"/>.</summary>
public enum PdfMaskKind
{
    /// <summary>The layer is shown where the mask is opaque.</summary>
    Alpha = 0,

    /// <summary>The layer is shown where the mask is light; what the mask does not paint counts as black.</summary>
    Luminosity = 1,
}
