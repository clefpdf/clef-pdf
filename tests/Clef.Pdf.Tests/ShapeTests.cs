using System.Numerics;

namespace Clef.Pdf.Tests;

public class ShapeTests
{
    private static readonly PdfColor Red = PdfColor.FromRgb(255, 0, 0), Blue = PdfColor.FromRgb(0, 0, 255);

    private static Mutool.Picture Draw(Action<PdfPage> draw) => Mutool.Draw(TestData.Page(draw))[0];

    private static readonly (byte, byte, byte) IsRed = (255, 0, 0), IsBlue = (0, 0, 255), IsWhite = (255, 255, 255);

    [Test]
    public void ColorsAreParsed()
    {
        Assert.That(PdfColor.Parse("#123"), Is.EqualTo(PdfColor.FromRgb(0x11, 0x22, 0x33)));
        Assert.That(PdfColor.Parse("a1B2c3"), Is.EqualTo(PdfColor.FromRgb(0xA1, 0xB2, 0xC3)));
        Assert.That(PdfColor.Parse("#80FF0000"), Is.EqualTo(PdfColor.FromRgba(255, 0, 0, 0x80)));
        Assert.That(PdfColor.TryParse("#12", out _), Is.False);
        Assert.That(PdfColor.TryParse("#GGGGGG", out _), Is.False);
        Assert.That(() => PdfColor.Parse(""), Throws.InstanceOf<FormatException>());
        Assert.That(PdfColor.Black.WithOpacity(.5f).A, Is.EqualTo(128));
        Assert.That(PdfColor.Parse(PdfColor.FromRgba(1, 2, 3, 4).ToString()), Is.EqualTo(PdfColor.FromRgba(1, 2, 3, 4)));
    }

    [Test]
    public void RectanglesMatricesAndClips()
    {
        var picture = Draw(page =>
        {
            page.FillRectangle(10, 10, 30, 30, Red);
            page.FillRectangle(60, 10, 30, 30, Red);
            page.FillRectangle(190, 40, -30, -30, Red);
            page.Save();
            page.Translate(100, 100);
            page.Transform(Matrix3x2.CreateScale(2));
            page.ClipRectangle(new PdfRect(0, 0, 10, 10));
            page.FillRectangle(0, 0, 100, 100, Blue);
            page.Restore();
            page.FillRectangle(200, 100, 10, 10, Blue);
        });
        Assert.That((picture[11, 11], picture[41, 11], picture[61, 11], picture[89, 39]), Is.EqualTo((IsRed, IsWhite, IsRed, IsRed)));
        Assert.That(picture[175, 25], Is.EqualTo(IsWhite), "a negative size draws nothing");
        Assert.That((picture[101, 101], picture[119, 119], picture[121, 119], picture[205, 105]), Is.EqualTo((IsBlue, IsBlue, IsWhite, IsBlue)));
    }

    [Test]
    public void PathsStrokesAndRules()
    {
        var picture = Draw(page =>
        {
            var ring = new PdfPath().AddRectangle(10, 10, 60, 60).AddRectangle(30, 30, 20, 20);
            page.FillPath(ring, Red);
            page.Translate(100, 0);
            page.FillPath(ring, Red, PdfFillRule.EvenOdd);
            page.Translate(100, 0);
            page.StrokePath(new PdfPath().AddEllipse(10, 10, 60, 60), new PdfStroke(Blue, 10));
            page.DrawLine(0, 100, 50, 100, new PdfStroke(Blue, 10) { Dashes = new float[] { 10, 10 } });
            page.DrawLine(20, 150, 50, 150, new PdfStroke(Blue, 10) { Cap = PdfLineCap.Square });
        });
        Assert.That((picture[40, 40], picture[140, 40], picture[115, 15]), Is.EqualTo((IsRed, IsWhite, IsRed)));
        Assert.That((picture[210, 40], picture[240, 40], picture[212, 12]), Is.EqualTo((IsBlue, IsWhite, IsWhite)));
        Assert.That((picture[205, 100], picture[215, 100], picture[225, 100], picture[217, 150], picture[213, 150]), Is.EqualTo((IsBlue, IsWhite, IsBlue, IsBlue, IsWhite)));
    }

    [Test]
    public void GradientsAndLayers()
    {
        var picture = Draw(page =>
        {
            page.FillPath(new PdfPath().AddRectangle(0, 0, 100, 50), PdfGradient.Linear(new(0, 0), new(100, 0), Red, Blue));

            // Two rectangles over each other on one sheet: no darker where they overlap.
            page.BeginLayer(.5f);
            page.FillRectangle(0, 100, 40, 40, PdfColor.Black);
            page.FillRectangle(20, 100, 40, 40, PdfColor.Black);
            page.EndLayer();

            // The mask shows the left half.
            page.BeginLayer();
            page.FillRectangle(100, 100, 40, 40, Red);
            page.BeginMask();
            page.FillRectangle(100, 100, 20, 40, PdfColor.Black);
            page.EndLayer();

            page.BeginLayer(blend: PdfBlendMode.Multiply);
            page.FillRectangle(0, 0, 100, 20, PdfColor.Black);
            page.EndLayer();
        });
        Assert.That(picture[2, 40].R, Is.GreaterThan(240));
        Assert.That(picture[98, 40].B, Is.GreaterThan(240));
        Assert.That(picture[50, 40].R, Is.InRange(120, 136));
        Assert.That(picture[10, 120], Is.EqualTo(picture[30, 120]));
        Assert.That(picture[30, 120].R, Is.InRange(126, 129));
        Assert.That((picture[110, 120], picture[130, 120]), Is.EqualTo((IsRed, IsWhite)));
        Assert.That(picture[50, 10], Is.EqualTo(((byte)0, (byte)0, (byte)0)));
    }

    [Test]
    public void TextStyles()
    {
        int Dark(PdfTextStyle style) => Draw(page => page.DrawGlyphs(TestData.Regular, 80, 20, 120, [new(TestData.Regular.GetGlyph('H'), 0, 0, 0)], "H", style)).Rgb.Count(x => x < 128);
        var plain = Dark(PdfColor.Black);
        Assert.That(plain, Is.GreaterThan(1000));
        Assert.That(Dark(new PdfTextStyle(PdfColor.Black) { BoldWidth = 4 }), Is.GreaterThan(plain * 1.2));
        Assert.That(Dark(new PdfTextStyle(PdfColor.Black) { ScaleX = 2 }), Is.GreaterThan(plain * 1.4));
        Assert.That(Dark(new PdfTextStyle(PdfColor.Black) { Skew = .3f }), Is.InRange(plain * .9, plain * 1.1));
        Assert.That(Dark(new PdfTextStyle { Outline = new PdfStroke(PdfColor.Black, 1) }), Is.LessThan(plain * .8).And.GreaterThan(100));
        Assert.That(Dark(new PdfTextStyle(PdfColor.Black) { Outline = new PdfStroke(PdfColor.White, 4) }), Is.LessThan(plain * .8));
        Assert.That(Dark(new PdfTextStyle(PdfGradient.Linear(new(0, 0), new(300, 0), PdfColor.Black, PdfColor.Black))), Is.InRange(plain * .98, plain * 1.02));
    }

    [Test]
    public void BoundsOfPaths()
    {
        Assert.That(new PdfPath().Bounds, Is.EqualTo(default(PdfRect)));
        Assert.That(new PdfPath().MoveTo(5, 5).CurveTo(5, 25, 25, 25, 25, 5).Bounds, Is.EqualTo(new PdfRect(5, 5, 20, 15)), "not the control points");
        Assert.That(new PdfPath().AddRectangle(1, 2, 3, 4).Transform(Matrix3x2.CreateScale(2)).Bounds, Is.EqualTo(new PdfRect(2, 4, 6, 8)));
        var arc = new PdfPath().Arc(new(50, 50), 20, 20, 0, 360).Bounds;
        Assert.That(new[] { arc.X, arc.Y, arc.Right, arc.Bottom }, Is.EqualTo(new[] { 30f, 30, 70, 70 }).Within(.01));
        Assert.That(new PdfPath().Clear().IsEmpty);
        Assert.That(() => new PdfPath().LineTo(1, 1), Throws.InvalidOperationException);
    }

    [Test]
    public void Links()
    {
        var plain = Mutool.Plain(TestData.Page(page =>
        {
            page.Translate(10, 0);
            page.LinkToUri(new PdfRect(0, 0, 50, 20), "https://example.com/a?b=ä(1)");
            page.LinkToDestination(new PdfRect(0, 30, 50, 20), "kapitel 1");
            page.AddDestination("kapitel 1", 0, 100);
        }));
        Assert.That(plain, Does.Contain("https://example.com/a?b="));
        Assert.That(plain, Does.Match(@"/Rect\s*\[\s*10 180 60 200\s*\]"));
        Assert.That(plain, Does.Contain("kapitel 1"));
    }

    [Test]
    public void APathCanBeReadAndAdded()
    {
        var path = new PdfPath().MoveTo(1, 2).LineTo(3, 4).CurveTo(5, 6, 7, 8, 9, 10).Close();
        Assert.That(path.Verbs.ToArray(), Is.EqualTo(new[] { PdfPathVerb.Move, PdfPathVerb.Line, PdfPathVerb.Cubic, PdfPathVerb.Close }));
        Assert.That(path.Points.ToArray(), Is.EqualTo(new Vector2[] { new(1, 2), new(3, 4), new(5, 6), new(7, 8), new(9, 10) }));
        var other = new PdfPath().MoveTo(20, 20).LineTo(30, 30);
        path.AddPath(other).LineTo(40, 40);
        Assert.That(path.Verbs.Length, Is.EqualTo(7));
        Assert.That((path.Points[^1], path.CurrentPoint, path.Bounds), Is.EqualTo((new Vector2(40, 40), new Vector2(40, 40), new PdfRect(1, 2, 39, 38))));
        Assert.That(other.Verbs.Length, Is.EqualTo(2));

        for (var i = 0; i < 6; i++)
            path.AddPath(path);

        Assert.That((path.Verbs.Length, path.Points.Length), Is.EqualTo((7 * 64, 8 * 64)));
        Assert.That(path.Points[^1], Is.EqualTo(new Vector2(40, 40)));
        Assert.That(path.AddPath(new PdfPath()).Verbs.Length, Is.EqualTo(7 * 64));
        Assert.That(() => path.AddPath(null!), Throws.ArgumentNullException);
    }
}
