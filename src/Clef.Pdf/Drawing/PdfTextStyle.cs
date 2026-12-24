using System;
using System.Runtime.InteropServices;

namespace Clef.Pdf;

/// <summary>A glyph at a place, for text that the caller has laid out.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly struct PdfGlyph
{
    // The layout of clefw_glyph.
    private readonly uint id;
    private readonly float x;
    private readonly float y;
    private readonly int cluster;

    /// <summary>The glyph id in the font.</summary>
    public uint Id => id;

    /// <summary>To the right of the start of the run, in points.</summary>
    public float X => x;

    /// <summary>Below the baseline of the run, in points.</summary>
    public float Y => y;

    /// <summary>The first UTF-16 unit in the text of the run that the glyph belongs to.</summary>
    public int Cluster => cluster;

    /// <summary>Creates a glyph.</summary>
    /// <param name="id">The glyph id in the font.</param>
    /// <param name="x">To the right of the start of the run, in points.</param>
    /// <param name="y">Below the baseline of the run, in points.</param>
    /// <param name="cluster">The first UTF-16 unit in the text of the run that the glyph belongs to; 0 for a run without text.</param>
    public PdfGlyph(uint id, float x, float y, int cluster)
    {
        this.id = id;
        this.x = x;
        this.y = y;
        this.cluster = cluster;
    }
}

/// <summary>How glyphs are painted. A <see cref="PdfColor"/> can be given in its place.</summary>
/// <remarks>Glyphs with colors of their own, such as emoji, take the color and its opacity, <see cref="Skew"/> and <see cref="ScaleX"/>, and nothing else.</remarks>
public readonly struct PdfTextStyle
{
    /// <summary>Color or gradient of the letters. The default value paints only <see cref="Outline"/>.</summary>
    public PdfFill Fill { get; init; }

    /// <summary>A line along the edges of the letters; no dashes. The default value draws none.</summary>
    public PdfStroke Outline { get; init; }

    /// <summary>Leans the letters: a point at height h moves by -h times this number. -0.25 leans to the right.</summary>
    public float Skew { get; init; }

    /// <summary>For bold letters from a font without bold ones: the width in points of a line along the edges in the color of the letters.</summary>
    public float BoldWidth { get; init; }

    /// <summary>Makes glyphs wider or narrower, not the distances between them. 0 means 1.</summary>
    public float ScaleX { get; init; }

    /// <summary>Plain text.</summary>
    /// <param name="fill">Color or gradient of the letters.</param>
    public PdfTextStyle(PdfFill fill) : this() => Fill = fill;

    /// <summary>Plain text in one color.</summary>
    /// <param name="color">The color.</param>
    public static implicit operator PdfTextStyle(PdfColor color) => new(color);

    /// <summary>The short record is enough.</summary>
    internal bool IsPlain => Fill.IsPlain && Fill.IsSet && !Outline.IsSet && ScaleX is 0 or 1;

    /// <summary>Nothing but a color.</summary>
    internal bool IsColor => IsPlain && Skew == 0 && BoldWidth == 0;

    internal void Validate()
    {
        if (!Check.IsFinite(Skew, BoldWidth, ScaleX, 0))
            Check.NotFinite();

        if (BoldWidth < 0)
            throw new ArgumentOutOfRangeException(nameof(BoldWidth), BoldWidth, "A line width is not negative.");

        if (Outline.IsSet)
            Outline.Validate();
    }
}
