using System;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Clef.Pdf;

/// <summary>A step of a <see cref="PdfPath"/>.</summary>
public enum PdfPathVerb : byte
{
    /// <summary>Begins a contour at a point.</summary>
    Move = 0,

    /// <summary>A straight line to a point.</summary>
    Line = 1,

    /// <summary>A cubic Bezier curve with three points: two control points, and its end.</summary>
    Cubic = 2,

    /// <summary>Leads back to the start of the contour and ends it. Has no point.</summary>
    Close = 3,
}

/// <summary>
/// Lines and curves. Can be used again after <see cref="Clear"/> and keeps its memory, so one object is enough for many shapes. Used by one
/// thread at a time.
/// </summary>
public sealed class PdfPath
{
    private PdfPathVerb[] verbs = new PdfPathVerb[16];
    private float[] numbers = new float[32];
    private int verbCount;
    private int numberCount;
    private Vector2 start;

    // Whether the last contour can go on. After Close a new one begins at the same point.
    private bool open;

    /// <summary>Creates an empty path.</summary>
    public PdfPath()
    {
    }

    /// <summary>Whether there is nothing in the path.</summary>
    public bool IsEmpty => verbCount == 0;

    /// <summary>The point where the next line begins; the origin for an empty path.</summary>
    public Vector2 CurrentPoint => !open ? start : new Vector2(numbers[numberCount - 2], numbers[numberCount - 1]);

    /// <summary>The steps of the path. Quadratic curves, arcs and rectangles have become lines and cubic curves. Valid until the path changes.</summary>
    public ReadOnlySpan<PdfPathVerb> Verbs => verbs.AsSpan(0, verbCount);

    /// <summary>The points of all <see cref="Verbs"/>, one after the other. Valid until the path changes.</summary>
    public ReadOnlySpan<Vector2> Points => MemoryMarshal.Cast<float, Vector2>(Numbers);

    internal ReadOnlySpan<float> Numbers => numbers.AsSpan(0, numberCount);

    /// <summary>Removes everything and keeps the memory.</summary>
    /// <returns>This path.</returns>
    public PdfPath Clear()
    {
        verbCount = 0;
        numberCount = 0;
        start = default;
        open = false;
        return this;
    }

    /// <summary>Begins a contour.</summary>
    /// <param name="x">Where.</param>
    /// <param name="y">Where.</param>
    /// <returns>This path.</returns>
    public PdfPath MoveTo(float x, float y)
    {
        if (!Check.IsFinite(x, y))
            Check.NotFinite();

        var to = Add(PdfPathVerb.Move, 2);
        to[0] = x;
        to[1] = y;
        start = new Vector2(x, y);
        open = true;
        return this;
    }

    /// <summary>Adds a straight line.</summary>
    /// <param name="x">Where it ends.</param>
    /// <param name="y">Where it ends.</param>
    /// <returns>This path.</returns>
    /// <exception cref="InvalidOperationException">There is no <see cref="MoveTo"/> before.</exception>
    public PdfPath LineTo(float x, float y)
    {
        if (!Check.IsFinite(x, y))
            Check.NotFinite();

        Continue();
        var to = Add(PdfPathVerb.Line, 2);
        to[0] = x;
        to[1] = y;
        return this;
    }

    /// <summary>Adds a cubic Bezier curve.</summary>
    /// <param name="x1">The first control point.</param>
    /// <param name="y1">The first control point.</param>
    /// <param name="x2">The second control point.</param>
    /// <param name="y2">The second control point.</param>
    /// <param name="x">Where it ends.</param>
    /// <param name="y">Where it ends.</param>
    /// <returns>This path.</returns>
    /// <exception cref="InvalidOperationException">There is no <see cref="MoveTo"/> before.</exception>
    public PdfPath CurveTo(float x1, float y1, float x2, float y2, float x, float y)
    {
        if (!Check.IsFinite(x1, y1, x2, y2) || !Check.IsFinite(x, y))
            Check.NotFinite();

        Continue();
        var to = Add(PdfPathVerb.Cubic, 6);
        to[0] = x1;
        to[1] = y1;
        to[2] = x2;
        to[3] = y2;
        to[4] = x;
        to[5] = y;
        return this;
    }

    /// <summary>Adds a quadratic Bezier curve.</summary>
    /// <param name="x1">The control point.</param>
    /// <param name="y1">The control point.</param>
    /// <param name="x">Where it ends.</param>
    /// <param name="y">Where it ends.</param>
    /// <returns>This path.</returns>
    /// <exception cref="InvalidOperationException">There is no <see cref="MoveTo"/> before.</exception>
    public PdfPath QuadTo(float x1, float y1, float x, float y)
    {
        var from = CurrentPoint;
        const float k = 2f / 3;
        return CurveTo(from.X + k * (x1 - from.X), from.Y + k * (y1 - from.Y), x + k * (x1 - x), y + k * (y1 - y), x, y);
    }

    /// <summary>
    /// Adds a part of an ellipse. A line leads to its start; without a contour to continue, it begins one.
    /// </summary>
    /// <param name="center">The center of the ellipse.</param>
    /// <param name="radiusX">Half of its width.</param>
    /// <param name="radiusY">Half of its height.</param>
    /// <param name="startAngle">In degrees, clockwise from the right.</param>
    /// <param name="sweepAngle">In degrees, clockwise; negative the other way. At most a full turn.</param>
    /// <returns>This path.</returns>
    public PdfPath Arc(Vector2 center, float radiusX, float radiusY, float startAngle, float sweepAngle)
    {
        if (!Check.IsFinite(center.X, center.Y, radiusX, radiusY) || !Check.IsFinite(startAngle, sweepAngle))
            Check.NotFinite();

        var sweep = Math.Min(360.0, Math.Max(-360.0, sweepAngle)) * (Math.PI / 180);
        var angle = startAngle % 360.0 * (Math.PI / 180);
        var parts = Math.Max(1, (int)Math.Ceiling(Math.Abs(sweep) / (Math.PI / 2) - 1e-9));
        var step = sweep / parts;

        // The usual length of the tangents, so that the middle of the curve lies on the ellipse.
        var k = 4.0 / 3 * Math.Tan(step / 4);
        var (sin, cos) = (Math.Sin(angle), Math.Cos(angle));
        var x = (float)(center.X + radiusX * cos);
        var y = (float)(center.Y + radiusY * sin);

        if (!open)
            MoveTo(x, y);
        else if (CurrentPoint != new Vector2(x, y))
            LineTo(x, y);

        for (var i = 1; i <= parts; i++)
        {
            var next = angle + step * i;
            var (sin2, cos2) = (Math.Sin(next), Math.Cos(next));
            CurveTo(
                (float)(center.X + radiusX * (cos - k * sin)), (float)(center.Y + radiusY * (sin + k * cos)),
                (float)(center.X + radiusX * (cos2 + k * sin2)), (float)(center.Y + radiusY * (sin2 - k * cos2)),
                (float)(center.X + radiusX * cos2), (float)(center.Y + radiusY * sin2));
            (sin, cos) = (sin2, cos2);
        }

        return this;
    }

    /// <summary>Leads back to the start of the contour and ends it.</summary>
    /// <returns>This path.</returns>
    public PdfPath Close()
    {
        if (open)
        {
            Add(PdfPathVerb.Close, 0);
            open = false;
        }

        return this;
    }

    /// <summary>Adds a rectangle as a closed contour.</summary>
    /// <param name="x">The left side.</param>
    /// <param name="y">The top side.</param>
    /// <param name="width">The width.</param>
    /// <param name="height">The height.</param>
    /// <returns>This path.</returns>
    public PdfPath AddRectangle(float x, float y, float width, float height) =>
        MoveTo(x, y).LineTo(x + width, y).LineTo(x + width, y + height).LineTo(x, y + height).Close();

    /// <summary>Adds a rectangle with round corners as a closed contour.</summary>
    /// <param name="x">The left side.</param>
    /// <param name="y">The top side.</param>
    /// <param name="width">The width, not negative.</param>
    /// <param name="height">The height, not negative.</param>
    /// <param name="radius">Of the corners; at most half of the shorter side is used.</param>
    /// <returns>This path.</returns>
    public PdfPath AddRoundedRectangle(float x, float y, float width, float height, float radius)
    {
        if (!(width >= 0 && height >= 0 && radius >= 0))
            throw new ArgumentOutOfRangeException(width >= 0 ? height >= 0 ? nameof(radius) : nameof(height) : nameof(width), "A size is not negative.");

        var r = Math.Min(radius, Math.Min(width, height) / 2);

        if (r == 0)
            return AddRectangle(x, y, width, height);

        MoveTo(x + r, y).LineTo(x + width - r, y);
        Arc(new Vector2(x + width - r, y + r), r, r, -90, 90);
        Arc(new Vector2(x + width - r, y + height - r), r, r, 0, 90);
        Arc(new Vector2(x + r, y + height - r), r, r, 90, 90);
        Arc(new Vector2(x + r, y + r), r, r, 180, 90);
        return Close();
    }

    /// <summary>Adds an ellipse as a closed contour.</summary>
    /// <param name="x">The left side of the box around it.</param>
    /// <param name="y">The top side.</param>
    /// <param name="width">The width of the box.</param>
    /// <param name="height">The height of the box.</param>
    /// <returns>This path.</returns>
    public PdfPath AddEllipse(float x, float y, float width, float height)
    {
        open = false;
        return Arc(new Vector2(x + width / 2, y + height / 2), width / 2, height / 2, 0, 360).Close();
    }

    /// <summary>Adds everything that is in another path.</summary>
    /// <param name="path">The other path. It does not change.</param>
    /// <returns>This path.</returns>
    public PdfPath AddPath(PdfPath path)
    {
        Check.NotNull(path, nameof(path));
        var (moreVerbs, moreNumbers) = (path.verbCount, path.numberCount);

        if (moreVerbs == 0)
            return this;

        // Also right for the path itself, whose arrays Reserve may replace.
        Reserve(moreVerbs, moreNumbers);
        path.verbs.AsSpan(0, moreVerbs).CopyTo(verbs.AsSpan(verbCount));
        path.numbers.AsSpan(0, moreNumbers).CopyTo(numbers.AsSpan(numberCount));
        verbCount += moreVerbs;
        numberCount += moreNumbers;
        (start, open) = (path.start, path.open);
        return this;
    }

    /// <summary>Moves, scales or turns everything in the path.</summary>
    /// <param name="matrix">The change.</param>
    /// <returns>This path.</returns>
    /// <exception cref="ArgumentException">A point would become infinite. The path is unchanged.</exception>
    public PdfPath Transform(in Matrix3x2 matrix)
    {
        var points = MemoryMarshal.Cast<float, Vector2>(numbers.AsSpan(0, numberCount));
        var sum = Vector2.Transform(start, matrix) * 0;

        foreach (var point in points)
            sum += Vector2.Transform(point, matrix) * 0;

        if (sum != Vector2.Zero)
            Check.NotFinite();

        for (var i = 0; i < points.Length; i++)
            points[i] = Vector2.Transform(points[i], matrix);

        start = Vector2.Transform(start, matrix);
        return this;
    }

    /// <summary>The smallest box around all lines and curves, without line widths. Empty at the origin for an empty path.</summary>
    public PdfRect Bounds
    {
        get
        {
            if (numberCount == 0)
                return default;

            var points = Points;
            var (min, max) = (points[0], points[0]);
            var last = points[0];
            var at = 0;

            foreach (var verb in Verbs)
            {
                if (verb == PdfPathVerb.Close)
                    continue;

                if (verb == PdfPathVerb.Cubic)
                {
                    var (p1, p2, p3) = (points[at], points[at + 1], points[at + 2]);
                    at += 2;

                    // The control points decide only when they are outside.
                    if (Vector2.Min(p1, p2) != Vector2.Max(min, Vector2.Min(p1, p2)) || Vector2.Max(p1, p2) != Vector2.Min(max, Vector2.Max(p1, p2)))
                    {
                        (min.X, max.X) = Extend(min.X, max.X, last.X, p1.X, p2.X, p3.X);
                        (min.Y, max.Y) = Extend(min.Y, max.Y, last.Y, p1.Y, p2.Y, p3.Y);
                    }
                }

                last = points[at++];
                min = Vector2.Min(min, last);
                max = Vector2.Max(max, last);
            }

            return new PdfRect(min.X, min.Y, max.X - min.X, max.Y - min.Y);
        }
    }

    /// <summary>Adds the places where the curve turns back.</summary>
    private static (float Min, float Max) Extend(float min, float max, double p0, double p1, double p2, double p3)
    {
        // The derivative is 3 (a t² + 2 b t + c).
        var a = p3 - p0 + 3 * (p1 - p2);
        var b = p0 - 2 * p1 + p2;
        var c = p1 - p0;

        if (Math.Abs(a) < 1e-12)
        {
            At(-c / (2 * b));
        }
        else
        {
            var root = Math.Sqrt(b * b - a * c);
            At((-b - root) / a);
            At((-b + root) / a);
        }

        return (min, max);

        void At(double t)
        {
            // Also false when there is no such place.
            if (!(t > 0 && t < 1))
                return;

            var s = 1 - t;
            var value = (float)(s * s * s * p0 + 3 * s * s * t * p1 + 3 * s * t * t * p2 + t * t * t * p3);
            min = Math.Min(min, value);
            max = Math.Max(max, value);
        }
    }

    /// <summary>Replaces the content.</summary>
    internal void Set(ReadOnlySpan<PdfPathVerb> newVerbs, ReadOnlySpan<float> newNumbers)
    {
        Clear();
        Reserve(newVerbs.Length, newNumbers.Length);
        newVerbs.CopyTo(verbs);
        newNumbers.CopyTo(numbers);
        verbCount = newVerbs.Length;
        numberCount = newNumbers.Length;
        open = verbCount > 0 && verbs[verbCount - 1] != PdfPathVerb.Close;

        for (int i = 0, at = 0; i < verbCount; i++)
        {
            if (verbs[i] == PdfPathVerb.Move)
                start = new Vector2(numbers[at], numbers[at + 1]);

            at += verbs[i] == PdfPathVerb.Cubic ? 6 : verbs[i] == PdfPathVerb.Close ? 0 : 2;
        }
    }

    private void Continue()
    {
        if (open)
            return;

        if (verbCount == 0)
            throw new InvalidOperationException("A path begins with MoveTo.");

        MoveTo(start.X, start.Y);
    }

    private Span<float> Add(PdfPathVerb verb, int count)
    {
        if (verbCount == verbs.Length || numbers.Length - numberCount < count)
            Reserve(1, count);

        verbs[verbCount++] = verb;
        numberCount += count;
        return numbers.AsSpan(numberCount - count, count);
    }

    private void Reserve(int moreVerbs, int moreNumbers)
    {
        if (verbs.Length - verbCount < moreVerbs)
            Array.Resize(ref verbs, Math.Max(verbs.Length * 2, verbCount + moreVerbs));

        if (numbers.Length - numberCount < moreNumbers)
            Array.Resize(ref numbers, Math.Max(numbers.Length * 2, numberCount + moreNumbers));
    }
}
