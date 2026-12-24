using System;
using System.Globalization;

namespace Clef.Pdf;

/// <summary>A color in sRGB with opacity. The parts are not premultiplied.</summary>
public readonly struct PdfColor : IEquatable<PdfColor>
{
    /// <summary>r | g &lt;&lt; 8 | b &lt;&lt; 16 | a &lt;&lt; 24, as in the page stream.</summary>
    internal readonly uint Value;

    internal PdfColor(uint value) => Value = value;

    /// <summary>Red, 0 to 255.</summary>
    public byte R => (byte)Value;

    /// <summary>Green, 0 to 255.</summary>
    public byte G => (byte)(Value >> 8);

    /// <summary>Blue, 0 to 255.</summary>
    public byte B => (byte)(Value >> 16);

    /// <summary>Opacity, from 0 (nothing is seen) to 255.</summary>
    public byte A => (byte)(Value >> 24);

    /// <summary>Opaque black.</summary>
    public static PdfColor Black => new(0xFF000000);

    /// <summary>Opaque white.</summary>
    public static PdfColor White => new(0xFFFFFFFF);

    /// <summary>Paints nothing. The default value.</summary>
    public static PdfColor Transparent => default;

    /// <summary>An opaque color.</summary>
    /// <param name="r">Red.</param>
    /// <param name="g">Green.</param>
    /// <param name="b">Blue.</param>
    public static PdfColor FromRgb(byte r, byte g, byte b) => FromRgba(r, g, b, 255);

    /// <summary>A color with opacity.</summary>
    /// <param name="r">Red.</param>
    /// <param name="g">Green.</param>
    /// <param name="b">Blue.</param>
    /// <param name="a">Opacity.</param>
    public static PdfColor FromRgba(byte r, byte g, byte b, byte a) => new((uint)(r | g << 8 | b << 16) | (uint)a << 24);

    /// <summary>Reads #RGB, #RRGGBB or #AARRGGBB. The # may be missing.</summary>
    /// <param name="hex">The text.</param>
    /// <exception cref="FormatException">The text has another form.</exception>
    public static PdfColor Parse(ReadOnlySpan<char> hex) =>
        TryParse(hex, out var color) ? color : throw new FormatException($"\"{hex.ToString()}\" is not a color like #RGB, #RRGGBB or #AARRGGBB.");

    /// <summary>Reads #RGB, #RRGGBB or #AARRGGBB. The # may be missing.</summary>
    /// <param name="hex">The text.</param>
    /// <param name="color">The color, or <see cref="Transparent"/> when the text has another form.</param>
    /// <returns>Whether the text is a color.</returns>
    public static bool TryParse(ReadOnlySpan<char> hex, out PdfColor color)
    {
        color = default;

        if (hex.Length > 0 && hex[0] == '#')
            hex = hex.Slice(1);

        if (hex.Length is not (3 or 6 or 8))
            return false;

        uint argb = 0;

        foreach (var c in hex)
        {
            var digit = c is >= '0' and <= '9' ? c - '0' : (c | 32) is >= 'a' and <= 'f' ? (c | 32) - 'a' + 10 : -1;

            if (digit < 0)
                return false;

            argb = argb << 4 | (uint)digit;

            if (hex.Length == 3)
                argb = argb << 4 | (uint)digit;
        }

        if (hex.Length != 8)
            argb |= 0xFF000000;

        color = new PdfColor(argb & 0xFF00FF00 | (argb & 0xFF) << 16 | argb >> 16 & 0xFF);
        return true;
    }

    /// <summary>The same color with another opacity.</summary>
    /// <param name="opacity">From 0 to 1.</param>
    /// <exception cref="ArgumentOutOfRangeException">Not from 0 to 1.</exception>
    public PdfColor WithOpacity(float opacity) => new(Value & 0xFFFFFF | Check.Opacity(opacity) << 24);

    /// <inheritdoc/>
    public bool Equals(PdfColor other) => Value == other.Value;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is PdfColor other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => (int)Value;

    /// <summary>Whether both are the same color and opacity.</summary>
    public static bool operator ==(PdfColor left, PdfColor right) => left.Value == right.Value;

    /// <summary>Whether the colors or opacities differ.</summary>
    public static bool operator !=(PdfColor left, PdfColor right) => left.Value != right.Value;

    /// <summary>The color as #AARRGGBB.</summary>
    public override string ToString() => string.Format(CultureInfo.InvariantCulture, "#{0:X2}{1:X2}{2:X2}{3:X2}", A, R, G, B);
}
