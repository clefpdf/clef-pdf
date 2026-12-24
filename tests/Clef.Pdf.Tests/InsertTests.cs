using System.Numerics;

namespace Clef.Pdf.Tests;

/// <summary>Blocks that go below what is drawn already.</summary>
public class InsertTests
{
    private static readonly PdfGradient Shared = PdfGradient.Linear(new Vector2(0, 0), new Vector2(200, 0), PdfColor.Black, PdfColor.White);

    /// <summary>
    /// One random program in two ways: a block is drawn before what lies above it, or it is inserted later, at any time and in any order. The two files are equal, byte for byte.
    /// </summary>
    private sealed class Drawer(int seed, PdfWriter pdf, PdfImage[] images, bool isLate)
    {
        // Both ways take the same numbers from these two.
        private readonly Random random = new(seed);
        private readonly RandomDrawing drawing = new(seed, images, pdf.CreateBlock);

        // When and in which order blocks are inserted.
        private readonly Random order = new(seed + 1);
        private readonly List<(PdfMark Mark, PdfBlock Block, float X, float Y)> waiting = [];
        private int blocks;

        public int Inserted { get; private set; }

        public void Draw(PdfCanvas c)
        {
            Steps(c, 0);
            Insert(c, all: true, 0);
        }

        private void Steps(PdfCanvas c, int depth)
        {
            for (var i = random.Next(1, 7); i > 0; i--)
            {
                switch (random.Next(9))
                {
                    case 0 or 1:
                        drawing.Draw(c, random.Next(4));
                        break;
                    case 2:
                        c.FillRectangle(random.Next(200), 10, 50, 50, PdfColor.Black);
                        Letter(c, random.Next(200));
                        break;
                    case 3:
                        c.Save();
                        c.Translate(random.Next(20), 5);

                        // What it moves may come before a mark or after it.
                        if (random.Next(2) == 0)
                            c.ClipRectangle(new PdfRect(0, 0, 250, 250));

                        break;
                    case 4 when depth < 3:
                        c.BeginLayer(.5f);
                        Steps(c, depth + 1);

                        if (isLate)
                            TakeBack(c, canHaveMask: true);

                        if (random.Next(2) == 0)
                        {
                            c.BeginMask();
                            Steps(c, depth + 1);
                        }

                        c.EndLayer();
                        break;
                    case 5 when depth < 3:
                        if (isLate)
                            TakeBack(c);

                        break;
                    default:
                        var (x, y) = (random.Next(50), random.Next(50));
                        var block = Block();

                        if (isLate)
                        {
                            waiting.Add((c.Mark(), block, x, y));
                        }
                        else
                        {
                            c.DrawBlock(block, x, y);
                            block.Dispose();
                        }

                        break;
                }

                Insert(c, all: false, 0);
            }
        }

        private PdfBlock Block()
        {
            var block = pdf.CreateBlock();
            var number = seed * 1000 + blocks++;

            if (number % 3 == 0)
                block.ClipRectangle(new PdfRect(0, 0, 200, 200));

            if (number % 4 == 0)
                Letter(block, 30);

            if (number % 7 != 0)
                new RandomDrawing(number, images, pdf.CreateBlock).Draw(block, number % 5);

            return block;
        }

        /// <summary>With a gradient that other blocks and the canvas have too.</summary>
        private static void Letter(PdfCanvas c, float y) =>
            c.DrawGlyphs(TestData.Bold, 30, 10, y, [new PdfGlyph(TestData.Bold.GetGlyph('S'), 0, 0, 0)], "S", new PdfTextStyle(new PdfFill(Shared)));

        /// <summary>Only the late way draws something here, and takes it back. Blocks that it has inserted at earlier marks meanwhile stay.</summary>
        private void TakeBack(PdfCanvas c, bool canHaveMask = false)
        {
            var mark = c.Mark();
            var first = order.Next(2) == 0 ? 0 : waiting.Count;
            new RandomDrawing(seed + 5000, images, pdf.CreateBlock).Draw(c, order.Next(5));

            if (canHaveMask && order.Next(2) == 0)
                c.BeginMask();

            // The clip belongs to what was saved before the mark.
            c.ClipRectangle(new PdfRect(0, 0, 100, 100));
            c.Save();
            var gone = pdf.CreateBlock();
            gone.FillPath(new PdfPath().AddRectangle(0, 0, 9, 9), new PdfFill(PdfGradient.Radial(default, 50, [new(0, PdfColor.Black), new(1, PdfColor.White)])));
            waiting.Add((c.Mark(), gone, 0, 0));
            c.BeginLayer();
            Letter(c, 0);
            Insert(c, all: false, first);
            waiting.RemoveAll(x => x.Block == gone);
            c.RollBack(mark);
        }

        private void Insert(PdfCanvas c, bool all, int from)
        {
            while (waiting.Count > from && (all || order.Next(3) == 0))
            {
                var next = order.Next(from, waiting.Count);
                var (mark, block, x, y) = waiting[next];
                waiting.RemoveAt(next);
                var before = c.CurrentTransform;
                c.InsertBlock(mark, block, x, y);
                Assert.That(c.CurrentTransform, Is.EqualTo(before));
                block.Dispose();
                Inserted++;
            }
        }
    }

    [Test]
    public void TheFileIsThatOfTheDirectWay([Values] bool onBlock)
    {
        var inserted = 0;

        byte[] Make(int seed, bool isLate) => TestData.Pdf(pdf =>
        {
            var images = RandomDrawing.AddImages(pdf);
            using var block = pdf.CreateBlock();
            var page = pdf.BeginPage(300, 300);
            var drawer = new Drawer(seed, pdf, images, isLate);
            drawer.Draw(onBlock ? block : page);
            inserted += drawer.Inserted;

            if (onBlock)
            {
                page.DrawBlock(block, 10, 10);
                page.DrawBlock(block, Matrix3x2.CreateRotation(.2f));
            }

            page.Finish();
        });

        for (var seed = 0; seed < 1000; seed++)
            Assert.That(Make(seed, true).AsSpan().SequenceEqual(Make(seed, false)), $"seed {seed}");

        Assert.That(inserted, Is.GreaterThan(1500));
    }

    /// <summary>A page that is as high as its content, on a color that is known last, with a link in the block.</summary>
    [Test]
    public void ABackgroundOfUnknownHeight([Values(1, 4)] int threads)
    {
        var pdf = TestData.Pdf(pdf =>
        {
            for (var i = 1; i <= 3; i++)
            {
                var page = pdf.BeginPage(100, 1);
                page.Translate(10, 10);
                var mark = page.Mark();
                page.Translate(0, 7);

                for (var k = 0; k < i; k++, page.Translate(0, 20))
                    page.FillRectangle(0, 0, 80, 10, PdfColor.Black);

                using var block = pdf.CreateBlock();
                block.FillRectangle(0, 0, 80, 20 * i, PdfColor.FromRgb(255, 0, 0));
                block.LinkToUri(new PdfRect(0, 0, 80, 20 * i), "https://example.com/");
                page.InsertBlock(mark, block, 0, 0);
                page.Height = 20 * i + 20;
                page.Finish();
            }
        }, new PdfWriterOptions { MaxParallelism = threads });
        var pictures = Mutool.Draw(pdf);
        Assert.That(pictures.Select(x => x.Height), Is.EqualTo(new[] { 40, 60, 80 }));
        Assert.That(Enumerable.Range(0, 8).Select(i => pictures[2][50, 5 + 10 * i]), Is.EqualTo(new (byte, byte, byte)[]
        {
            (255, 255, 255), (255, 0, 0), (0, 0, 0), (255, 0, 0), (0, 0, 0), (255, 0, 0), (0, 0, 0), (255, 255, 255),
        }).Or.Property("Length").EqualTo(0));
        Assert.That(Mutool.Plain(pdf), Does.Contain("https://example.com/"));
    }

    /// <summary>The matrix, the clip and the layer are those at the mark, whatever has ended or begun since.</summary>
    [Test]
    public void TheStateIsThatOfTheMark()
    {
        var picture = Mutool.Draw(TestData.Pdf(pdf =>
        {
            using var block = pdf.CreateBlock();
            block.FillRectangle(0, 0, 100, 100, PdfColor.Black);
            var page = pdf.BeginPage(300, 200);
            page.Save();
            page.Translate(50, 50);
            page.ClipRectangle(new PdfRect(0, 0, 40, 40));
            page.BeginLayer(.5f);
            var mark = page.Mark();
            page.FillRectangle(0, 0, 10, 10, PdfColor.White);
            page.EndLayer();
            page.Restore();
            page.ClipRectangle(new PdfRect(0, 0, 60, 60));
            page.InsertBlock(mark, block, 5, 5);

            // It leaves nothing behind.
            page.FillRectangle(0, 0, 100, 20, PdfColor.Black);
            page.Finish();
        }))[0];

        // White, white over the block, the block at half opacity, its clipped corner, and nothing. Half of something is rounded.
        Assert.That(new[] { picture[52, 57].R, picture[58, 58].R, picture[62, 62].R, picture[89, 89].R, picture[91, 91].R }, Is.EqualTo(new[] { 255, 255, 127, 127, 255 }).Within(1));
        Assert.That(new[] { picture[59, 19].R, picture[61, 19].R, picture[59, 21].R }, Is.EqualTo(new[] { 0, 255, 255 }));
    }

    [Test]
    public void MarksStayGood()
    {
        using var pdf = new PdfWriter(Stream.Null);
        var page = pdf.BeginPage(300, 200);
        using var block = pdf.CreateBlock();
        block.LinkToUri(new PdfRect(0, 0, 5, 5), "https://example.com/");
        var first = page.Mark();
        page.FillRectangle(0, 0, 1, 1, PdfColor.Black);
        var plain = page.Records;
        var second = page.Mark();
        page.FillRectangle(0, 0, 2, 2, PdfColor.Black);
        var all = page.Records;
        page.InsertBlock(first, block, 0, 0);
        var one = page.Records.Length;
        Assert.That(one, Is.GreaterThan(all.Length));
        page.RollBack(second);
        Assert.That(page.Records, Has.Length.EqualTo(one - all.Length + plain.Length), "the block is still there");
        Assert.That(page.Records.AsSpan(^plain.Length..).SequenceEqual(plain));
        page.InsertBlock(second, block, 0, 0);
        page.InsertBlock(first, block, 0, 0);
        page.RollBack(first);
        Assert.That(page.IsEmpty);
        Assert.That(() => page.InsertBlock(second, block, 0, 0), Throws.InvalidOperationException);
        Assert.That(() => page.InsertBlock(default, block, 0, 0), Throws.ArgumentException);
        Assert.That(() => page.InsertBlock(block.Mark(), block, 0, 0), Throws.ArgumentException);
        Assert.That(page.IsEmpty);
        page.Finish();
    }

    /// <summary>A block that is refused leaves everything as it was: too deep, out of range, with an open layer, or with links on a template.</summary>
    [Test]
    public void WhatIsRefusedLeavesNoTrace()
    {
        using var pdf = new PdfWriter(Stream.Null);
        var page = pdf.BeginPage(300, 200);
        using var deep = pdf.CreateBlock();
        var outside = page.Mark();
        page.FillPath(new PdfPath().AddRectangle(0, 0, 5, 5), new PdfFill(Shared));

        for (var i = 0; i < 60; i++)
            page.BeginLayer();

        var inside = page.Mark();

        for (var i = 0; i < 5; i++)
            deep.BeginLayer();

        deep.FillPath(new PdfPath().AddRectangle(0, 0, 5, 5), new PdfFill(PdfGradient.Linear(default, Vector2.One, PdfColor.Black, PdfColor.White)));
        Assert.That(() => page.InsertBlock(outside, deep, 0, 0), Throws.InvalidOperationException, "an open layer");

        for (var i = 0; i < 5; i++)
            deep.EndLayer();

        // Only the layers around the mark count, not those that are open now.
        page.EndLayer();
        page.EndLayer();
        page.EndLayer();
        page.FillPath(new PdfPath().AddRectangle(0, 0, 5, 5), new PdfFill(Shared));
        var before = page.Records;
        Assert.That(() => page.InsertBlock(inside, deep, 0, 0), Throws.InvalidOperationException.With.Message.Contain("64"));
        Assert.That(() => page.InsertBlock(outside, deep, float.NaN, 0), Throws.ArgumentException);
        using var far = pdf.CreateBlock();
        far.Transform(Matrix3x2.CreateTranslation(3e38f, 0));
        far.FillPath(new PdfPath().AddRectangle(0, 0, 5, 5), new PdfFill(PdfGradient.Linear(default, Vector2.One, PdfColor.Black, PdfColor.White)));
        Assert.That(() => page.InsertBlock(outside, far, 3e38f, 0), Throws.ArgumentException);
        Assert.That(page.Records, Is.EqualTo(before));
        page.InsertBlock(outside, deep, 0, 0);

        for (var i = 0; i < 57; i++)
            page.EndLayer();

        page.Finish();

        var template = pdf.CreateTemplate();
        using var link = pdf.CreateBlock();
        link.LinkToUri(new PdfRect(0, 0, 5, 5), "https://example.com/");
        Assert.That(() => template.Content.InsertBlock(template.Content.Mark(), link, 0, 0), Throws.InvalidOperationException);
        template.Content.InsertBlock(template.Content.Mark(), deep, 0, 0);
        template.Finish();
        pdf.Finish();
    }

    /// <summary>A block that got one with a link inserted has a link, also after it was rolled back to a later mark. The same for deep ones.</summary>
    [Test]
    public void WhatAnInsertedBlockHasCounts()
    {
        using var pdf = new PdfWriter(Stream.Null);
        using var deep = pdf.CreateBlock();
        using var block = pdf.CreateBlock();

        for (var i = 0; i < 40; i++)
            deep.BeginLayer();

        for (var i = 0; i < 40; i++)
            deep.EndLayer();

        deep.LinkToUri(new PdfRect(0, 0, 5, 5), "https://example.com/");
        var first = block.Mark();
        var second = block.Mark();
        block.InsertBlock(first, deep, 0, 0);
        block.RollBack(second);
        var page = pdf.BeginPage(300, 200);

        for (var i = 0; i < 25; i++)
            page.BeginLayer();

        Assert.That(() => page.DrawBlock(block, 0, 0), Throws.InvalidOperationException);
        page.EndLayer();
        page.DrawBlock(block, 0, 0);
        var template = pdf.CreateTemplate();
        Assert.That(() => template.Content.DrawBlock(block, 0, 0), Throws.InvalidOperationException);
        block.RollBack(first);
        Assert.That(() => template.Content.DrawBlock(block, 0, 0), Throws.Nothing);
    }
}
