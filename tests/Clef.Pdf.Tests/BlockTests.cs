using System.Numerics;

namespace Clef.Pdf.Tests;

public class BlockTests
{
    private const int Drawings = 300;

    private static Matrix3x2 Place(int seed)
    {
        var random = new Random(seed);
        var move = Matrix3x2.CreateTranslation(random.Next(-50, 150), random.Next(-50, 150));
        return (seed % 3) switch
        {
            0 => move,
            1 => Matrix3x2.CreateScale(.5f + (float)random.NextDouble()) * move,
            _ => Matrix3x2.CreateRotation((float)random.NextDouble() * 6) * move,
        };
    }

    [Test]
    public void ABlockLooksLikeDrawingThereDirectly()
    {
        var direct = Mutool.Draw(TestData.Pdf(pdf =>
        {
            var images = RandomDrawing.AddImages(pdf);

            for (var seed = 0; seed < Drawings; seed++)
            {
                var page = pdf.BeginPage(300, 300);
                page.FillRectangle(0, 0, 150, 300, PdfColor.FromRgb(220, 240, 200));
                page.Save();
                page.Transform(Place(seed));
                new RandomDrawing(seed, images, pdf.CreateBlock).Draw(page, 12);
                page.Restore();
                page.FillRectangle(100, 100, 5, 5, PdfColor.Black);
                page.Finish();
            }
        }));
        var blocks = Mutool.Draw(TestData.Pdf(pdf =>
        {
            var images = RandomDrawing.AddImages(pdf);

            for (var seed = 0; seed < Drawings; seed++)
            {
                using var block = pdf.CreateBlock();
                new RandomDrawing(seed, images, pdf.CreateBlock).Draw(block, 12);
                var page = pdf.BeginPage(300, 300);
                page.FillRectangle(0, 0, 150, 300, PdfColor.FromRgb(220, 240, 200));
                page.DrawBlock(block, Place(seed));
                page.FillRectangle(100, 100, 5, 5, PdfColor.Black);
                page.Finish();
            }
        }));

        Assert.That(direct, Has.Length.EqualTo(Drawings));
        var worst = Enumerable.Range(0, Drawings).Select(i => (i, difference: direct[i].Compare(blocks[i]))).OrderByDescending(x => x.difference.Many).ToArray();
        TestContext.WriteLine($"pages with any difference: {worst.Count(x => x.difference.Greatest > 0)}, worst: {string.Join(", ", worst.Take(5))}");
        Assert.That(direct.Count(x => !x.IsBlank), Is.EqualTo(Drawings));

        // The matrices are multiplied in another order, so the last digit of a number may differ, and with it a pixel at an edge.
        Assert.That(worst.Where(x => x.difference.Many > 60), Is.Empty);
    }

    /// <summary>Where the numbers are exact the page has the same bytes, with links and destinations.</summary>
    [Test]
    public void AMovedBlockGivesTheSameBytes()
    {
        static void Draw(PdfCanvas c)
        {
            c.FillRectangle(8, 16, 32, 64, PdfColor.Black);
            c.Save();
            c.ClipRectangle(new PdfRect(0, 0, 64, 64));
            c.DrawText(TestData.Regular, 16, 4, 32, "Office", PdfColor.FromRgb(1, 2, 3));
            c.Translate(2, 4);
            c.LinkToUri(new PdfRect(1, 2, 3, 4), "https://example.com");
            c.AddDestination("here", 8, 8);
            c.FillPath(new PdfPath().AddRectangle(0, 0, 32, 32), PdfGradient.Linear(new(0, 0), new(32, 0), PdfColor.Black, PdfColor.White));
            c.Restore();
            c.LinkToDestination(new PdfRect(1, 2, 3, 4), "here");
        }

        var direct = TestData.Page(page =>
        {
            page.Save();
            page.Translate(32, 64);
            Draw(page);
        });
        var block = TestData.Pdf(pdf =>
        {
            using var block = pdf.CreateBlock();
            Draw(block);
            var page = pdf.BeginPage(300, 200);
            page.DrawBlock(block, 32, 64);
            page.Finish();
        });
        Assert.That(block, Is.EqualTo(direct));
    }

    [Test]
    public void ABlockCanBeDrawnOftenChangedAndCleared()
    {
        var text = Mutool.Pages(TestData.Pdf(pdf =>
        {
            using var block = pdf.CreateBlock();
            block.DrawText(TestData.Regular, 12, 0, 0, "one", PdfColor.Black);
            var first = pdf.BeginPage(300, 200);
            first.DrawBlock(block, 10, 50);
            first.DrawBlock(block, 10, 100);
            block.DrawText(TestData.Bold, 12, 100, 0, "two", PdfColor.Black);
            var second = pdf.BeginPage(300, 200);
            second.DrawBlock(block, 10, 50);
            block.Clear();
            Assert.That(block.IsEmpty);
            block.DrawText(TestData.Bold, 12, 0, 0, "three", PdfColor.Black);
            second.DrawBlock(block, 10, 100);
            first.Finish();
            second.Finish();
        }));
        Assert.That(text.Select(x => x.Split(['\n', ' '], StringSplitOptions.RemoveEmptyEntries)), Is.EqualTo(new[] { new[] { "one", "one" }, ["one", "two", "three"] }));
    }

    /// <summary>What is left open in a block ends with it.</summary>
    [Test]
    public void ABlockLeavesNothingOpen()
    {
        var picture = Mutool.Draw(TestData.Pdf(pdf =>
        {
            using var block = pdf.CreateBlock();
            block.Save();
            block.Translate(1000, 0);
            block.ClipRectangle(new PdfRect(0, 0, 1, 1));
            var page = pdf.BeginPage(300, 200);
            page.DrawBlock(block, 0, 0);
            page.FillRectangle(0, 0, 100, 100, PdfColor.Black);
            page.Finish();
        }))[0];
        Assert.That(picture[50, 50], Is.EqualTo(((byte)0, (byte)0, (byte)0)));
    }

    /// <summary>Also when it never saved anything, and in a template and another block.</summary>
    [Test]
    public void AClipOfABlockEndsWithIt()
    {
        var picture = Mutool.Draw(TestData.Pdf(pdf =>
        {
            using var block = pdf.CreateBlock();
            block.ClipRectangle(new PdfRect(0, 0, 10, 10));
            block.FillRectangle(0, 0, 50, 50, PdfColor.Black);
            using var outer = pdf.CreateBlock();
            var template = pdf.CreateTemplate();
            var page = pdf.BeginPage(300, 200);

            foreach (var canvas in new[] { page, outer, template.Content })
            {
                canvas.DrawBlock(block, 0, 0);
                canvas.FillRectangle(40, 0, 10, 10, PdfColor.Black);
            }

            template.Finish();
            page.DrawBlock(outer, 100, 0);
            page.DrawTemplate(template, 200, 0);
            page.Finish();
        }))[0];
        Assert.That(new[] { 5, 25, 45, 105, 125, 145, 205, 225, 245 }.Select(x => picture[x, 5].R), Is.EqualTo(new byte[] { 0, 255, 0, 0, 255, 0, 0, 255, 0 }));
    }

    [Test]
    public void SeveralThreadsCopyOneBlock()
    {
        var pdf = new PdfWriter(Stream.Null);
        using var header = pdf.CreateBlock();
        header.DrawText(TestData.Bold, 12, 0, 0, "Header", PdfColor.Black);
        var pages = Enumerable.Range(0, 16).Select(_ => pdf.BeginPage(300, 200)).ToArray();
        Parallel.ForEach(pages, page =>
        {
            for (var i = 0; i < 2000; i++)
                page.DrawBlock(header, 10, i % 100);
        });

        foreach (var page in pages)
            page.Finish();

        pdf.Finish();
        Assert.That(pdf.PageCount, Is.EqualTo(16));
    }
}
