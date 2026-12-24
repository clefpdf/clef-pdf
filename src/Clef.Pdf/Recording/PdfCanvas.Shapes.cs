using System;
using Clef.Pdf.Native;

namespace Clef.Pdf;

public abstract unsafe partial class PdfCanvas
{
    private const int PathHead = 48;

    /// <summary>Fills a rectangle. Nothing is drawn if a side is 0 or negative.</summary>
    /// <param name="x">The left side.</param>
    /// <param name="y">The top side.</param>
    /// <param name="width">The width.</param>
    /// <param name="height">The height.</param>
    /// <param name="color">The color.</param>
    public void FillRectangle(float x, float y, float width, float height, PdfColor color)
    {
        if (!Check.IsFinite(x, y, width, height))
            Check.NotFinite();

        if (color.A == 0)
            return;

        var r = Enter();

        try
        {
            var body = (float*)r.Add(Op.Rectangle, 20);
            body[0] = x;
            body[1] = y;
            body[2] = width;
            body[3] = height;
            ((uint*)body)[4] = color.Value;
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Fills a rectangle. Nothing is drawn if a side is 0 or negative.</summary>
    /// <param name="rectangle">The rectangle.</param>
    /// <param name="color">The color.</param>
    public void FillRectangle(in PdfRect rectangle, PdfColor color) => FillRectangle(rectangle.X, rectangle.Y, rectangle.Width, rectangle.Height, color);

    /// <summary>Fills a path and draws its line.</summary>
    /// <param name="path">The path. It is copied, and can be changed afterwards.</param>
    /// <param name="fill">The inside. With the same paint as <paramref name="stroke"/>, both are one shape: half transparent colors do not show the overlap.</param>
    /// <param name="stroke">The line.</param>
    /// <param name="rule">What is inside of the path.</param>
    public void DrawPath(PdfPath path, in PdfFill fill, in PdfStroke stroke, PdfFillRule rule = PdfFillRule.NonZero)
    {
        Check.NotNull(path, nameof(path));
        CheckRule(rule);
        stroke.Validate();

        // From here on the path is not read a second time, so its counts fit its content.
        var verbs = path.Verbs;
        var numbers = path.Numbers;

        if (verbs.IsEmpty)
            return;

        var r = Enter();

        try
        {
            var together = stroke.IsSet && fill.IsSet && fill.SamePaint(stroke.Fill);

            if (fill.IsSet)
                AddPath(r, verbs, numbers, fill, together ? stroke : default, true, together, rule);

            if (stroke.IsSet && !together)
                AddPath(r, verbs, numbers, stroke.Fill, stroke, false, true, rule);
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Fills a path.</summary>
    /// <param name="path">The path. It is copied, and can be changed afterwards.</param>
    /// <param name="fill">Color or gradient.</param>
    /// <param name="rule">What is inside of the path.</param>
    public void FillPath(PdfPath path, in PdfFill fill, PdfFillRule rule = PdfFillRule.NonZero) => DrawPath(path, fill, default, rule);

    /// <summary>Draws the line of a path.</summary>
    /// <param name="path">The path. It is copied, and can be changed afterwards.</param>
    /// <param name="stroke">The line.</param>
    public void StrokePath(PdfPath path, in PdfStroke stroke) => DrawPath(path, default, stroke);

    /// <summary>Draws a straight line.</summary>
    /// <param name="x1">Where it starts.</param>
    /// <param name="y1">Where it starts.</param>
    /// <param name="x2">Where it ends.</param>
    /// <param name="y2">Where it ends.</param>
    /// <param name="stroke">Color, width and dashes.</param>
    public void DrawLine(float x1, float y1, float x2, float y2, in PdfStroke stroke)
    {
        if (!Check.IsFinite(x1, y1, x2, y2))
            Check.NotFinite();

        stroke.Validate();

        if (!stroke.IsSet)
            return;

        ReadOnlySpan<PdfPathVerb> verbs = [PdfPathVerb.Move, PdfPathVerb.Line];

        // Not [..], which is an array on netstandard2.0.
        var numbers = stackalloc float[] { x1, y1, x2, y2 };
        var r = Enter();

        try
        {
            AddPath(r, verbs, new ReadOnlySpan<float>(numbers, 4), stroke.Fill, stroke, false, true, PdfFillRule.NonZero);
        }
        finally
        {
            Exit();
        }
    }

    private static void AddPath(Recording r, ReadOnlySpan<PdfPathVerb> verbs, ReadOnlySpan<float> numbers, in PdfFill paint, in PdfStroke stroke, bool fill, bool line, PdfFillRule rule)
    {
        var dashes = line ? stroke.Dashes.Span : default;
        CheckDashes(dashes);

        // The writer wants pairs of lines and gaps.
        var repeat = 1 + (dashes.Length & 1);
        var gradient = r.Number(paint.Gradient);
        var body = r.Add(Op.Path, Check.Length(PathHead + 4L * dashes.Length * repeat + PathLength(verbs, numbers)));
        var integers = (uint*)body;
        var floats = (float*)body;
        WritePaint(integers, paint, gradient);
        integers[3] = (fill ? 1u : 0) | (line ? 2u : 0) | (rule == PdfFillRule.EvenOdd ? 4u : 0);
        floats[4] = stroke.Width;
        floats[5] = stroke.EffectiveMiterLimit;
        integers[6] = (uint)stroke.Cap;
        integers[7] = (uint)stroke.Join;
        floats[8] = stroke.DashOffset;
        integers[9] = (uint)(dashes.Length * repeat);
        integers[10] = (uint)verbs.Length;
        integers[11] = (uint)numbers.Length;
        body += PathHead;

        for (var i = 0; i < repeat; i++, body += 4 * dashes.Length)
            dashes.CopyTo(new Span<float>(body, dashes.Length));

        WritePath(body, verbs, numbers);
    }

    private static void CheckDashes(ReadOnlySpan<float> dashes)
    {
        if (dashes.IsEmpty)
            return;

        var sum = 0f;
        var negative = false;

        foreach (var dash in dashes)
        {
            sum += dash;
            negative |= dash < 0;
        }

        if (negative || !(sum > 0) || !Check.IsFinite(sum))
            throw new ArgumentException("The lengths of dashes are not negative, and not all 0.");
    }
}
