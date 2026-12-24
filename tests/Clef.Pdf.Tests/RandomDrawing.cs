using System.Numerics;

namespace Clef.Pdf.Tests;

/// <summary>Draws something from every part of the API. The same seed gives the same calls.</summary>
internal sealed class RandomDrawing(int seed, PdfImage[] images, Func<PdfBlock> createBlock)
{
    private static readonly string[] Words = ["Hamburg", "office", "AVATAR", "waffle fjord", "12,345.67", "x", "Überfluß", "To be"];

    private readonly Random random = new(seed);
    private int names;

    public static PdfImage[] AddImages(PdfWriter pdf) =>
    [
        pdf.AddImage(TestData.Png(8, 6, (x, y) => 0xFF000000 | (uint)(x * 30 + (y * 40 << 8)))),
        pdf.AddImage(TestData.Png(5, 5, (x, y) => (uint)(x * 60) << 24 | 0x2040E0)),
        pdf.AddImage(TestData.ImageFile("mixed.jpg")),
    ];

    public void Draw(PdfCanvas canvas, int count, int depth = 0)
    {
        for (var i = 0; i < count; i++)
            Step(canvas, depth);
    }

    private void Step(PdfCanvas c, int depth)
    {
        switch (random.Next(depth > 2 ? 14 : 20))
        {
            case 0 or 1:
                c.FillRectangle(X(), Y(), F(1, 80), F(1, 60), Color());
                break;
            case 2:
                c.DrawText(random.Next(2) == 0 ? TestData.Regular : TestData.Bold, F(6, 30), X(), Y(), Words[random.Next(Words.Length)], Color());
                break;
            case 3:
                c.DrawGlyphs(TestData.Regular, F(8, 30), X(), Y(), [new(TestData.Regular.GetGlyph('A'), 0, 0, 0), new(TestData.Regular.GetGlyph('b'), 1, -.3f, 1)], "Ab", Style());
                break;
            case 4:
                c.FillPath(Shape(), Fill(), random.Next(2) == 0 ? PdfFillRule.NonZero : PdfFillRule.EvenOdd);
                break;
            case 5:
                c.StrokePath(Shape(), Stroke());
                break;
            case 6:
                c.DrawPath(Shape(), Fill(), Stroke());
                break;
            case 7:
                c.DrawLine(X(), Y(), X(), Y(), Stroke());
                break;
            case 8 or 9:
                c.DrawImage(images[random.Next(images.Length)], X(), Y(), F(5, 90), F(5, 90), random.Next(2) == 0 ? 1 : F(0, 1), Blend());
                break;
            case 10:
                c.Transform(Matrix());
                break;
            case 11:
                c.LinkToUri(new PdfRect(X(), Y(), F(5, 50), F(5, 50)), "https://example.com/" + random.Next(100));
                break;
            case 12:
                var name = $"d{seed}-{names++}";
                c.AddDestination(name, X(), Y());
                c.LinkToDestination(new PdfRect(X(), Y(), F(5, 50), F(5, 50)), name);
                break;
            case 13:
                var glyphs = c.AddGlyphs(TestData.Bold, F(8, 30), X(), Y(), 3, "abc", Style());

                for (var i = 0; i < glyphs.Length; i++)
                    glyphs[i] = new PdfGlyph(TestData.Bold.GetGlyph('a' + i), i * .6f, 0, i);

                break;
            case 14 or 15:
                var saved = c.Save();

                if (random.Next(2) == 0)
                    c.ClipRectangle(new PdfRect(X(), Y(), F(50, 300), F(50, 300)));
                else
                    c.ClipPath(Shape());

                Draw(c, random.Next(5), depth + 1);

                if (random.Next(2) == 0)
                    c.Save();

                c.RestoreTo(saved);
                break;
            case 16 or 17:
                c.BeginLayer(F(.2f, 1), Blend(), random.Next(2) == 0 ? null : new PdfRect(X() - 100, Y() - 100, 300, 300), random.Next(4) > 0);
                Draw(c, random.Next(5), depth + 1);

                if (random.Next(3) == 0)
                {
                    c.BeginMask(random.Next(2) == 0 ? PdfMaskKind.Alpha : PdfMaskKind.Luminosity);
                    Draw(c, random.Next(1, 4), depth + 1);
                }

                c.EndLayer();
                break;
            default:
                using (var block = createBlock())
                {
                    Draw(block, random.Next(5), depth + 1);

                    if (random.Next(2) == 0)
                        c.DrawBlock(block, X(), Y());
                    else
                        c.DrawBlock(block, Matrix());
                }

                break;
        }
    }

    private float F(float from, float to) => from + (to - from) * (float)random.NextDouble();

    private float X() => F(-20, 280);

    private float Y() => F(-20, 280);

    private Matrix3x2 Matrix() => random.Next(3) switch
    {
        0 => Matrix3x2.CreateTranslation(F(-40, 40), F(-40, 40)),
        1 => Matrix3x2.CreateScale(F(.6f, 1.4f), F(.6f, 1.4f), new Vector2(150, 150)),
        _ => Matrix3x2.CreateRotation(F(-1, 1), new Vector2(150, 150)),
    };

    private PdfColor Color() => PdfColor.FromRgba((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256), random.Next(3) > 0 ? (byte)255 : (byte)random.Next(256));

    private PdfBlendMode Blend() => random.Next(3) > 0 ? PdfBlendMode.Normal : (PdfBlendMode)random.Next(16);

    private PdfFill Fill() => random.Next(3) switch
    {
        0 => new PdfFill(PdfGradient.Linear(new Vector2(X(), Y()), new Vector2(X(), Y()), [new(0, Color()), new(.4f, Color()), new(1, Color())])),
        1 => new PdfFill(PdfGradient.Radial(new Vector2(X(), Y()), F(10, 100), [new(0, Color()), new(1, Color())]), F(.3f, 1)),
        _ => new PdfFill(Color(), Blend()),
    };

    private PdfStroke Stroke() => new(Fill(), F(.5f, 8))
    {
        Cap = (PdfLineCap)random.Next(3), Join = (PdfLineJoin)random.Next(3), Dashes = random.Next(3) == 0 ? new[] { F(1, 9), F(1, 9) } : default, DashOffset = F(0, 5),
    };

    private PdfTextStyle Style() => random.Next(3) switch
    {
        0 => new PdfTextStyle(Fill()),
        1 => new PdfTextStyle(Color()) { Skew = .2f, BoldWidth = .03f, ScaleX = F(.7f, 1.3f) },
        _ => new PdfTextStyle(Color()) { Outline = Stroke() },
    };

    private PdfPath Shape()
    {
        var path = new PdfPath();

        switch (random.Next(4))
        {
            case 0:
                path.AddEllipse(X(), Y(), F(10, 120), F(10, 120));
                break;
            case 1:
                path.AddRoundedRectangle(X(), Y(), F(20, 120), F(20, 120), F(0, 20));
                break;
            default:
                path.MoveTo(X(), Y()).LineTo(X(), Y()).QuadTo(X(), Y(), X(), Y()).CurveTo(X(), Y(), X(), Y(), X(), Y());

                if (random.Next(2) == 0)
                    path.Close();

                break;
        }

        return path;
    }
}
