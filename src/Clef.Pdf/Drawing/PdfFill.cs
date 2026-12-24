using System;

namespace Clef.Pdf;

/// <summary>The inside of a shape or text: a color or a gradient. The default value fills nothing.</summary>
public readonly struct PdfFill
{
    /// <summary>The color. With a gradient only its opacity counts, and multiplies that of the gradient.</summary>
    public PdfColor Color { get; }

    /// <summary>The gradient, or null for one color.</summary>
    public PdfGradient? Gradient { get; }

    /// <summary>How it mixes with what is below.</summary>
    public PdfBlendMode Blend { get; }

    /// <summary>False for the default value.</summary>
    internal bool IsSet { get; }

    /// <summary>Fills with one color.</summary>
    /// <param name="color">The color.</param>
    /// <param name="blend">How it mixes with what is below.</param>
    public PdfFill(PdfColor color, PdfBlendMode blend = PdfBlendMode.Normal)
    {
        Color = color;
        Blend = CheckBlend(blend);
        IsSet = true;
    }

    /// <summary>Fills with a gradient.</summary>
    /// <param name="gradient">The gradient.</param>
    /// <param name="opacity">From 0 to 1.</param>
    /// <param name="blend">How it mixes with what is below.</param>
    public PdfFill(PdfGradient gradient, float opacity = 1, PdfBlendMode blend = PdfBlendMode.Normal)
    {
        Check.NotNull(gradient, nameof(gradient));
        Gradient = gradient;
        Color = PdfColor.Black.WithOpacity(opacity);
        Blend = CheckBlend(blend);
        IsSet = true;
    }

    /// <summary>Fills with one color.</summary>
    /// <param name="color">The color.</param>
    public static implicit operator PdfFill(PdfColor color) => new(color);

    /// <summary>Fills with a gradient.</summary>
    /// <param name="gradient">The gradient.</param>
    public static implicit operator PdfFill(PdfGradient gradient) => new(gradient);

    internal bool IsPlain => Gradient is null && Blend == PdfBlendMode.Normal;

    internal bool SamePaint(in PdfFill other) => Color == other.Color && ReferenceEquals(Gradient, other.Gradient) && Blend == other.Blend;

    internal static PdfBlendMode CheckBlend(PdfBlendMode blend) =>
        (uint)blend <= (uint)PdfBlendMode.Luminosity ? blend : throw new ArgumentOutOfRangeException(nameof(blend), blend, "There is no such blend mode.");
}

/// <summary>The line around a shape or text. The default value draws none.</summary>
public readonly struct PdfStroke
{
    /// <summary>Color or gradient, and blend mode, of the line.</summary>
    public PdfFill Fill { get; }

    /// <summary>In points; 0 is the thinnest line of the device.</summary>
    public float Width { get; }

    /// <summary>The ends of open lines and of dashes.</summary>
    public PdfLineCap Cap { get; init; }

    /// <summary>The corners.</summary>
    public PdfLineJoin Join { get; init; }

    /// <summary>Length of a sharp corner in line widths, from which on it is cut off. At least 1; 0 means 4.</summary>
    public float MiterLimit { get; init; }

    /// <summary>Lengths in points: a line, a gap, and so on. Empty for a solid line. An odd number of lengths is used twice.</summary>
    public ReadOnlyMemory<float> Dashes { get; init; }

    /// <summary>Where in <see cref="Dashes"/> the line starts, in points; not negative.</summary>
    public float DashOffset { get; init; }

    /// <summary>A line.</summary>
    /// <param name="fill">Color or gradient, and blend mode.</param>
    /// <param name="width">In points; 0 is the thinnest line of the device.</param>
    public PdfStroke(PdfFill fill, float width) : this()
    {
        if (!(width >= 0) || !Check.IsFinite(width))
            throw new ArgumentOutOfRangeException(nameof(width), width, "A line width is not negative.");

        Fill = fill;
        Width = width;
    }

    internal bool IsSet => Fill.IsSet;

    internal float EffectiveMiterLimit => MiterLimit == 0 ? 4 : MiterLimit;

    /// <summary>The init properties are checked here, when the line is drawn.</summary>
    internal void Validate()
    {
        if (!(MiterLimit >= 1 || MiterLimit == 0) || !(DashOffset >= 0) || !Check.IsFinite(MiterLimit, DashOffset))
            throw new ArgumentOutOfRangeException(MiterLimit >= 1 || MiterLimit == 0 ? nameof(DashOffset) : nameof(MiterLimit), "A miter limit is at least 1, and a dash offset is not negative.");

        if ((uint)Cap > 2 || (uint)Join > 2)
            throw new ArgumentOutOfRangeException((uint)Cap > 2 ? nameof(Cap) : nameof(Join), "There is no such line cap or join.");
    }
}
