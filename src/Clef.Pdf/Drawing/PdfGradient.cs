using System;
using System.Collections.Generic;
using System.Numerics;

namespace Clef.Pdf;

/// <summary>A color at a place of a gradient.</summary>
public readonly struct PdfGradientStop
{
    /// <summary>The place, from 0 (start) to 1 (end).</summary>
    public float Offset { get; }

    /// <summary>The color there.</summary>
    public PdfColor Color { get; }

    /// <summary>Creates a stop.</summary>
    /// <param name="offset">The place, from 0 (start) to 1 (end).</param>
    /// <param name="color">The color there.</param>
    public PdfGradientStop(float offset, PdfColor color)
    {
        Offset = offset;
        Color = color;
    }
}

/// <summary>What a gradient paints before its start and after its end.</summary>
[Flags]
public enum PdfGradientExtend
{
    /// <summary>Nothing.</summary>
    None = 0,

    /// <summary>The first color goes on before the start.</summary>
    Start = 1,

    /// <summary>The last color goes on after the end.</summary>
    End = 2,

    /// <summary>Both colors go on.</summary>
    Both = 3,
}

/// <summary>The shape of a gradient.</summary>
public enum PdfGradientKind
{
    /// <summary>Along a line.</summary>
    Linear = 1,

    /// <summary>From one circle to another.</summary>
    Radial = 2,

    /// <summary>Around a point.</summary>
    Sweep = 3,
}

/// <summary>
/// A gradient. It never changes, so any number of documents and threads can use it; keep the object, because a page writes the same one
/// only once. Its coordinates are those of the place where it is used.
/// </summary>
public sealed class PdfGradient
{
    private const int HeadLength = 60;

    // Linear: two points. Radial: two circles. Sweep: a point and two angles.
    private readonly float a, b, c, d, e, f;
    private readonly PdfGradientStop[] stops;

    /// <summary>Its shape.</summary>
    public PdfGradientKind Kind { get; }

    /// <summary>What is painted beyond the ends.</summary>
    public PdfGradientExtend Extend { get; }

    /// <summary>From the coordinates of the gradient to those of the place where it is used.</summary>
    public Matrix3x2 Transform { get; }

    /// <summary>The place of the first color, or the center of its circle; the center of a sweep.</summary>
    public Vector2 Start => new(a, b);

    /// <summary>The place of the last color, or the center of its circle; the center of a sweep.</summary>
    public Vector2 End => Kind switch
    {
        PdfGradientKind.Linear => new(c, d),
        PdfGradientKind.Radial => new(d, e),
        _ => Start,
    };

    /// <summary>The radius of the first circle of a radial gradient, otherwise 0.</summary>
    public float StartRadius => Kind == PdfGradientKind.Radial ? c : 0;

    /// <summary>The radius of the last circle of a radial gradient, otherwise 0.</summary>
    public float EndRadius => Kind == PdfGradientKind.Radial ? f : 0;

    /// <summary>The first angle of a sweep in degrees, clockwise from the right, otherwise 0.</summary>
    public float StartAngle => Kind == PdfGradientKind.Sweep ? c : 0;

    /// <summary>The last angle of a sweep, otherwise 0.</summary>
    public float EndAngle => Kind == PdfGradientKind.Sweep ? d : 0;

    /// <summary>The colors: at least two, with the first at 0 and the last at 1.</summary>
    public ReadOnlySpan<PdfGradientStop> Stops => stops;

    private PdfGradient(PdfGradientKind kind, ReadOnlySpan<PdfGradientStop> stops, PdfGradientExtend extend, in Matrix3x2? transform, float a, float b, float c, float d, float e = 0, float f = 0)
    {
        if (stops.Length < 2)
            throw new ArgumentException("A gradient needs two stops.", nameof(stops));

        var last = 0f;

        foreach (var stop in stops)
        {
            if (!(stop.Offset >= last && stop.Offset <= 1))
                throw new ArgumentException("The offsets of the stops rise from 0 to 1.", nameof(stops));

            last = stop.Offset;
        }

        if ((extend & ~PdfGradientExtend.Both) != 0)
            throw new ArgumentOutOfRangeException(nameof(extend));

        if (!Check.IsFinite(a, b, c, d) || !Check.IsFinite(e, f))
            Check.NotFinite();

        Transform = transform ?? Matrix3x2.Identity;

        // The writer multiplies in double precision; a product of two small floats is 0 only if one of them is.
        var determinant = (double)Transform.M11 * Transform.M22 - (double)Transform.M12 * Transform.M21;

        if (!Check.IsFinite(Transform) || determinant == 0)
            throw new ArgumentException("The transform cannot be inverted.", nameof(transform));

        Kind = kind;
        Extend = extend;
        (this.a, this.b, this.c, this.d, this.e, this.f) = (a, b, c, d, e, f);

        // The first and the last color also stand at 0 and 1.
        var padFront = stops[0].Offset > 0 ? 1 : 0;
        var padBack = stops[stops.Length - 1].Offset < 1 ? 1 : 0;
        this.stops = new PdfGradientStop[padFront + stops.Length + padBack];
        this.stops[0] = new PdfGradientStop(0, stops[0].Color);
        this.stops[this.stops.Length - 1] = new PdfGradientStop(1, stops[stops.Length - 1].Color);
        stops.CopyTo(this.stops.AsSpan(padFront));
    }

    /// <summary>A gradient along a line.</summary>
    /// <param name="start">The place of the first color.</param>
    /// <param name="end">The place of the last color.</param>
    /// <param name="stops">At least two, with rising offsets.</param>
    /// <param name="extend">What is painted beyond the ends.</param>
    /// <param name="transform">From the coordinates of the gradient to those of the place where it is used.</param>
    public static PdfGradient Linear(Vector2 start, Vector2 end, ReadOnlySpan<PdfGradientStop> stops, PdfGradientExtend extend = PdfGradientExtend.Both, Matrix3x2? transform = null) =>
        new(PdfGradientKind.Linear, stops, extend, transform, start.X, start.Y, end.X, end.Y);

    /// <summary>A gradient along a line, from one color to another.</summary>
    /// <param name="start">The place of the first color.</param>
    /// <param name="end">The place of the last color.</param>
    /// <param name="from">The first color.</param>
    /// <param name="to">The last color.</param>
    public static PdfGradient Linear(Vector2 start, Vector2 end, PdfColor from, PdfColor to) =>
        Linear(start, end, [new PdfGradientStop(0, from), new PdfGradientStop(1, to)]);

    /// <summary>A gradient from the center of a circle to its edge.</summary>
    /// <param name="center">The place of the first color.</param>
    /// <param name="radius">The distance of the last color.</param>
    /// <param name="stops">At least two, with rising offsets.</param>
    /// <param name="extend">What is painted beyond the ends.</param>
    /// <param name="transform">From the coordinates of the gradient to those of the place where it is used.</param>
    public static PdfGradient Radial(Vector2 center, float radius, ReadOnlySpan<PdfGradientStop> stops, PdfGradientExtend extend = PdfGradientExtend.Both, Matrix3x2? transform = null) =>
        Radial(center, 0, center, radius, stops, extend, transform);

    /// <summary>A gradient from one circle to another.</summary>
    /// <param name="startCenter">The center of the circle with the first color.</param>
    /// <param name="startRadius">Its radius.</param>
    /// <param name="endCenter">The center of the circle with the last color.</param>
    /// <param name="endRadius">Its radius.</param>
    /// <param name="stops">At least two, with rising offsets.</param>
    /// <param name="extend">What is painted beyond the ends.</param>
    /// <param name="transform">From the coordinates of the gradient to those of the place where it is used.</param>
    public static PdfGradient Radial(Vector2 startCenter, float startRadius, Vector2 endCenter, float endRadius, ReadOnlySpan<PdfGradientStop> stops, PdfGradientExtend extend = PdfGradientExtend.Both, Matrix3x2? transform = null)
    {
        if (startRadius < 0 || endRadius < 0)
            throw new ArgumentOutOfRangeException(startRadius < 0 ? nameof(startRadius) : nameof(endRadius), "A radius is not negative.");

        return new(PdfGradientKind.Radial, stops, extend, transform, startCenter.X, startCenter.Y, startRadius, endCenter.X, endCenter.Y, endRadius);
    }

    /// <summary>A gradient around a point.</summary>
    /// <param name="center">The point.</param>
    /// <param name="startAngle">The angle of the first color in degrees, clockwise from the right; at least 0.</param>
    /// <param name="endAngle">The angle of the last color; greater than <paramref name="startAngle"/>, at most 360.</param>
    /// <param name="stops">At least two, with rising offsets.</param>
    /// <param name="extend">What is painted beyond the ends.</param>
    /// <param name="transform">From the coordinates of the gradient to those of the place where it is used.</param>
    public static PdfGradient Sweep(Vector2 center, float startAngle, float endAngle, ReadOnlySpan<PdfGradientStop> stops, PdfGradientExtend extend = PdfGradientExtend.Both, Matrix3x2? transform = null)
    {
        if (!(startAngle >= 0 && startAngle < endAngle && endAngle <= 360))
            throw new ArgumentOutOfRangeException(nameof(startAngle), "The angles are 0 <= start < end <= 360.");

        return new(PdfGradientKind.Sweep, stops, extend, transform, center.X, center.Y, startAngle, endAngle);
    }

    /// <summary>For <see cref="PdfPixels.Gradient"/>: x, y and radius of the start, then of the end; or x, y, 0, two angles, 0.</summary>
    internal unsafe void CopyGeometry(double* to)
    {
        (to[0], to[1], to[2]) = (a, b, StartRadius);
        (to[3], to[4], to[5]) = Kind == PdfGradientKind.Sweep ? (c, d, 0) : (End.X, End.Y, EndRadius);
    }

    /// <summary>From the body of a record that the library has made, for the colors of a glyph.</summary>
    internal static unsafe PdfGradient Read(byte* body) => new(body);

    private unsafe PdfGradient(byte* body)
    {
        var integers = (uint*)body;
        var numbers = (float*)body;
        Kind = (PdfGradientKind)integers[0];
        Extend = (PdfGradientExtend)integers[1];
        Transform = *(Matrix3x2*)(numbers + 2);
        (a, b, c, d, e, f) = (numbers[8], numbers[9], numbers[10], numbers[11], numbers[12], numbers[13]);
        stops = new PdfGradientStop[integers[14]];

        for (var i = 0; i < stops.Length; i++)
            stops[i] = new PdfGradientStop(numbers[15 + 2 * i], *(PdfColor*)(integers + 16 + 2 * i));
    }

    /// <summary>Of the body of a GRADIENT record.</summary>
    internal int RecordLength => HeadLength + 8 * stops.Length;

    internal unsafe void Write(byte* body)
    {
        var integers = (uint*)body;
        var numbers = (float*)body;
        integers[0] = (uint)Kind;
        integers[1] = (uint)Extend;
        *(Matrix3x2*)(numbers + 2) = Transform;
        numbers[8] = a;
        numbers[9] = b;
        numbers[10] = c;
        numbers[11] = d;
        numbers[12] = e;
        numbers[13] = f;
        integers[14] = (uint)stops.Length;

        for (var i = 0; i < stops.Length; i++)
        {
            numbers[15 + 2 * i] = stops[i].Offset;
            integers[16 + 2 * i] = stops[i].Color.Value;
        }
    }
}
