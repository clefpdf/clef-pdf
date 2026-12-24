using System;
using System.Globalization;

namespace Clef.Pdf;

/// <summary>A rectangle in points. The origin is top left, and y goes down.</summary>
public readonly struct PdfRect : IEquatable<PdfRect>
{
    /// <summary>The left side.</summary>
    public float X { get; }

    /// <summary>The top side.</summary>
    public float Y { get; }

    /// <summary>The width.</summary>
    public float Width { get; }

    /// <summary>The height.</summary>
    public float Height { get; }

    /// <summary>X + Width.</summary>
    public float Right => X + Width;

    /// <summary>Y + Height.</summary>
    public float Bottom => Y + Height;

    /// <summary>Creates a rectangle from its corner and size.</summary>
    /// <param name="x">The left side.</param>
    /// <param name="y">The top side.</param>
    /// <param name="width">The width.</param>
    /// <param name="height">The height.</param>
    public PdfRect(float x, float y, float width, float height)
    {
        X = x;
        Y = y;
        Width = width;
        Height = height;
    }

    internal bool IsFinite => Check.IsFinite(X, Y, Width, Height);

    /// <inheritdoc/>
    public bool Equals(PdfRect other) => X.Equals(other.X) && Y.Equals(other.Y) && Width.Equals(other.Width) && Height.Equals(other.Height);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is PdfRect other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => (X, Y, Width, Height).GetHashCode();

    /// <summary>Whether all four numbers are the same.</summary>
    public static bool operator ==(PdfRect left, PdfRect right) => left.Equals(right);

    /// <summary>Whether a number differs.</summary>
    public static bool operator !=(PdfRect left, PdfRect right) => !left.Equals(right);

    /// <summary>The corner and the size.</summary>
    public override string ToString() => string.Format(CultureInfo.InvariantCulture, "({0}, {1}) {2} x {3}", X, Y, Width, Height);
}
