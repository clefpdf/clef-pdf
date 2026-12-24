namespace Clef.Pdf.Tests;

public class MarkTests
{
    /// <summary>The whole file is compared, so also fonts, glyphs, gradients, images and names leave no trace.</summary>
    [Test]
    public void RollingBackLeavesNoTrace([Values] bool onBlock)
    {
        byte[] Make(int seed, bool withMore) => TestData.Pdf(pdf =>
        {
            var images = RandomDrawing.AddImages(pdf);
            using var block = pdf.CreateBlock();
            var page = pdf.BeginPage(300, 300);
            PdfCanvas canvas = onBlock ? block : page;
            var random = new Random(seed);
            var inLayer = random.Next(3) == 0;

            if (inLayer)
                canvas.BeginLayer(.5f);

            new RandomDrawing(seed, images, pdf.CreateBlock).Draw(canvas, random.Next(8));

            if (random.Next(2) == 0)
                canvas.Save();

            if (withMore)
            {
                var mark = canvas.Mark();

                for (var k = 0; k < 2; k++)
                {
                    new RandomDrawing(seed + 10_000 + k, images, pdf.CreateBlock).Draw(canvas, random.Next(12));

                    // Everything may be open.
                    canvas.Save();
                    canvas.BeginLayer();
                    canvas.Translate(3, 4);

                    if (k == 0)
                        canvas.BeginMask();
                    else
                        canvas.AddGlyphs(TestData.Bold, 10, 0, 0, 5, "x", PdfColor.Black);

                    canvas.RollBack(mark);
                }
            }

            new RandomDrawing(seed + 20_000, images, pdf.CreateBlock).Draw(canvas, 5);

            if (inLayer)
                canvas.EndLayer();

            if (onBlock)
                page.DrawBlock(block, 10, 10);

            page.Finish();
        });

        for (var seed = 0; seed < 300; seed++)
            Assert.That(Make(seed, true).AsSpan().SequenceEqual(Make(seed, false)), $"seed {seed}");
    }

    [Test]
    public void TheStateComesBack()
    {
        TestData.Page(page =>
        {
            page.Save();
            page.Translate(1, 2);
            var before = page.CurrentTransform;
            var mark = page.Mark();
            page.Restore();
            page.Translate(5, 5);
            page.Save();
            page.RollBack(mark);
            Assert.That(page.CurrentTransform, Is.EqualTo(before));
            page.Restore();
            Assert.That(page.CurrentTransform.IsIdentity);
            Assert.That(page.Restore, Throws.InvalidOperationException);
        });
    }

    [Test]
    public void AMaskThatWasTakenBackCanBeginAgain()
    {
        using var pdf = new PdfWriter(Stream.Null);
        var page = pdf.BeginPage(300, 200);
        page.BeginLayer();
        page.FillRectangle(0, 0, 10, 10, PdfColor.Black);
        var mark = page.Mark();
        page.BeginMask();
        page.RollBack(mark);
        page.BeginMask();
        page.FillRectangle(0, 0, 5, 5, PdfColor.Black);
        Assert.That(() => page.BeginMask(), Throws.InvalidOperationException);
        page.EndLayer();
        page.Finish();
        pdf.Finish();
    }

    /// <summary>A clip outside of all Saves makes a block need one more record on the page.</summary>
    [Test]
    public void AClipThatWasTakenBackLeavesNoTraceInABlock()
    {
        byte[] Make(bool clip)
        {
            using var pdf = new PdfWriter(Stream.Null);
            using var block = pdf.CreateBlock();
            var mark = block.Mark();

            if (clip)
                block.ClipRectangle(new PdfRect(0, 0, 5, 5));

            block.RollBack(mark);
            block.FillRectangle(0, 0, 10, 10, PdfColor.Black);
            var page = pdf.BeginPage(300, 200);
            page.DrawBlock(block, 0, 0);
            return page.Records;
        }

        Assert.That(Make(true), Is.EqualTo(Make(false)));
    }

    [Test]
    public void OldMarksAreRefused()
    {
        using var pdf = new PdfWriter(Stream.Null);
        var page = pdf.BeginPage(300, 200);
        var other = pdf.BeginPage(300, 200);
        var first = page.Mark();
        page.FillRectangle(0, 0, 1, 1, PdfColor.Black);
        var second = page.Mark();
        page.RollBack(second);
        page.RollBack(first);
        page.RollBack(first);
        Assert.That(() => page.RollBack(second), Throws.InvalidOperationException);
        page.FillRectangle(0, 0, 1, 1, PdfColor.Black);
        var third = page.Mark();
        Assert.That(() => page.RollBack(second), Throws.InvalidOperationException, "another mark is at its place");
        page.RollBack(third);
        Assert.That(() => other.RollBack(first), Throws.ArgumentException);
        Assert.That(() => page.RollBack(default), Throws.ArgumentException);
        using var block = pdf.CreateBlock();
        var old = block.Mark();
        block.Clear();
        Assert.That(() => block.RollBack(old), Throws.InvalidOperationException);
    }
}
