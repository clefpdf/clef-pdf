namespace Clef.Pdf.Tests;

/// <summary>Drawing allocates nothing that the garbage collector would have to collect.</summary>
public class AllocationTests
{
    private static long Allocated(Action action)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        action();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    [Test]
    public void DrawingAllocatesNothing()
    {
        using var pdf = new PdfWriter(Stream.Null);
        using var shaper = new TextShaper();
        var image = pdf.AddImage([0, 0, 0, 255], 1, 1);
        var font = TestData.Regular;
        var path = new PdfPath();
        var gradient = PdfGradient.Linear(new(0, 0), new(100, 0), PdfColor.Black, PdfColor.White);
        float[] dashes = [3, 2];
        using var block = pdf.CreateBlock();
        using var row = pdf.CreateBlock();
        block.DrawText(font, 10, 0, 0, "block", gradientColor);
        using var colors = pdf.CreateBlock();
        PdfGradient[] later = [.. Enumerable.Range(1, 3).Select(i => PdfGradient.Linear(new(0, 0), new(i, 0), PdfColor.Black, PdfColor.White))];
        colors.FillPath(new PdfPath().AddRectangle(0, 0, 5, 5), PdfGradient.Linear(new(0, 0), new(50, 0), PdfColor.Black, PdfColor.White));

        void Draw(PdfCanvas c)
        {
            for (var i = 0; i < 300; i++)
            {
                var depth = c.Save();
                c.Translate(1, 1);
                c.ClipRectangle(new PdfRect(0, 0, 500, 500));
                c.FillRectangle(0, 0, 10, 10, PdfColor.Black);
                c.DrawText(font, 12, 0, 20, "Hamburg office", PdfColor.Black);
                c.DrawText(font, 12, 0, 20, "Hamburg\t\u05D0\u05D1 12 \u05D2 office", PdfColor.Black);
                var text = shaper.Shape(font, "A longer text that is broken into lines, with a soft\u00ADhyphen in it.");

                for (var next = 0; next < text.Count;)
                {
                    var line = text.FitLine(next, 12, 100);
                    c.DrawGlyphs(text, line, 12, 0, 40, PdfColor.Black);
                    next = line.Next;
                }

                c.DrawGlyphs(text, 0, 5, 12, 0, 0, new PdfTextStyle(PdfColor.Black) { Outline = new PdfStroke(PdfColor.White, 1), Skew = .2f });
                var glyphs = c.AddGlyphs(font, 12, 0, 60, 3, "abc", PdfColor.Black);

                for (var k = 0; k < 3; k++)
                    glyphs[k] = new PdfGlyph(5, 7 * k, 0, k);

                path.Clear().AddRoundedRectangle(0, 0, 50, 50, 5).AddEllipse(0, 0, 10, 10);
                c.DrawPath(path, gradient, new PdfStroke(PdfColor.Black, 1) { Dashes = dashes });
                c.DrawLine(0, 0, 5, 5, new PdfStroke(PdfColor.Black, 1));
                c.DrawImage(image, 0, 0, 20, 20, .5f);
                c.LinkToUri(new PdfRect(0, 0, 10, 10), "https://example.com/ä");
                c.BeginLayer(.5f);
                c.EndLayer();
                var mark = c.Mark();
                c.DrawBlock(block, 5, 5);
                c.RollBack(mark);
                c.DrawBlock(block, 5, 5);
                c.InsertBlock(mark, block, 5, 5);
                c.RestoreTo(depth);
                mark = c.Mark();
                c.FillPath(path, new PdfFill(later[i % 3]));
                c.InsertBlock(mark, colors, 5, 5);
            }
        }

        // The first page makes the buffers as large as they need to be.
        for (var i = 0; i < 2; i++)
        {
            var warm = pdf.BeginPage(500, 500);
            Draw(warm);
            Draw(row);
            row.Clear();
            warm.Finish();
        }

        var page = pdf.BeginPage(500, 500);
        Assert.That(Allocated(() => Draw(page)), Is.Zero);
        Assert.That(Allocated(() => Draw(row)), Is.Zero);
        Assert.That(Allocated(row.Clear), Is.Zero);
    }

    private static readonly PdfColor gradientColor = PdfColor.FromRgb(1, 2, 3);

    /// <summary>One small object, whatever is on the page.</summary>
    [Test]
    public void APageIsOneSmallObject()
    {
        using var pdf = new PdfWriter(Stream.Null);

        void Pages(int count)
        {
            for (var i = 0; i < count; i++)
            {
                var page = pdf.BeginPage(500, 500);

                for (var k = 0; k < 50; k++)
                    page.DrawText(TestData.Regular, 12, 0, 12 * k, "Hamburg office", PdfColor.Black);

                page.Finish();
            }
        }

        Pages(100);
        var perPage = Allocated(() => Pages(100)) / 100.0;
        TestContext.WriteLine($"{perPage} bytes for a page");
        Assert.That(perPage, Is.LessThan(200));
    }
}
