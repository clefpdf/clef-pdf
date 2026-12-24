namespace Clef.Pdf.Tests;

public class FlowTests
{
    private static readonly PdfFlowOptions Small = new() { PageWidth = 300, PageHeight = 200, Margin = 20 };

    private static string[] Words(string page) => page.Split([' ', '\n'], StringSplitOptions.RemoveEmptyEntries);

    [Test]
    public void AParagraphGoesOnOverThreePages()
    {
        var words = Enumerable.Range(1, 220).Select(x => $"w{x}").ToArray();
        var pdf = TestData.Pdf(pdf =>
        {
            using var shaper = new TextShaper();
            var flow = new PdfFlow(pdf, new PdfFlowOptions
            {
                PageWidth = 300, PageHeight = 200, Margin = 20,

                // They shape other text with the same shaper in the middle of the paragraph.
                OnPageStart = (page, number) => page.DrawText(TestData.Bold, 8, 20, 12, shaper.Shape(TestData.Bold, $"Page").Text, PdfColor.Black),
                OnPageEnd = (page, number) => page.DrawText(TestData.Bold, 8, 20, 192, $"{number}", PdfColor.Black),
            });
            flow.DrawParagraph(shaper, TestData.Regular, 12, string.Join(" ", words), PdfColor.Black);
            Assert.That(flow.PageNumber, Is.EqualTo(3));
            flow.Finish();
        });
        var pages = Mutool.Pages(pdf);
        Assert.That(pages, Has.Length.EqualTo(3));
        var all = new List<string>();

        for (var i = 0; i < 3; i++)
        {
            var page = Words(pages[i]).ToList();
            Assert.That(page.Remove("Page") && page.Remove($"{i + 1}"));
            all.AddRange(page);
        }

        Assert.That(all, Is.EqualTo(words));
    }

    /// <summary>Nothing may stand below the bottom margin or right of the right one.</summary>
    [Test]
    public void TheTextStaysInsideOfTheMargins()
    {
        var pictures = Mutool.Draw(TestData.Pdf(pdf =>
        {
            using var shaper = new TextShaper();
            var flow = new PdfFlow(pdf, Small);
            flow.DrawParagraph(shaper, TestData.Regular, 12, string.Join(" ", Enumerable.Repeat("Hamburg gypsy (ÄÅ)", 80)), PdfColor.Black);
            flow.Finish();
        }));
        Assert.That(pictures, Has.Length.GreaterThan(2));

        foreach (var picture in pictures)
        {
            for (var y = 0; y < 200; y++)
            {
                for (var x = 0; x < 300; x++)
                {
                    if (x is < 19 or > 281 || y is < 19 or > 181)
                        Assert.That(picture[x, y].R, Is.EqualTo(255), $"{x}, {y}");
                }
            }
        }
    }

    [Test]
    public void ABlockThatDoesNotFitGoesToTheNextPage()
    {
        var pages = Mutool.Pages(TestData.Pdf(pdf =>
        {
            using var block = pdf.CreateBlock();
            var flow = new PdfFlow(pdf, Small);

            for (var i = 0; i < 9; i++)
            {
                block.Clear();
                block.DrawText(TestData.Regular, 12, 0, 12, $"b{i}", PdfColor.Black);
                flow.Place(block, 40);
            }

            Assert.That(flow.PageNumber, Is.EqualTo(3));
            Assert.That(flow.Remaining, Is.EqualTo(120).Within(.01));
            flow.Finish();
        }));
        Assert.That(pages.Select(Words), Is.EqualTo(new[] { new[] { "b0", "b1", "b2", "b3" }, ["b4", "b5", "b6", "b7"], ["b8"] }));
    }

    [Test]
    public void ABlockHigherThanAPageIsAClearError()
    {
        using var pdf = new PdfWriter(Stream.Null);
        using var block = pdf.CreateBlock();
        block.FillRectangle(0, 0, 10, 500, PdfColor.Black);
        var flow = new PdfFlow(pdf, Small);
        var exception = Assert.Throws<ArgumentException>(() => flow.Place(block, 500));
        Assert.That(exception!.Message, Does.Contain("500").And.Contain("160"));
        flow.RepeatHeader(block, 20);
        Assert.That(() => flow.Place(block, 150), Throws.Nothing, "there is no header on the first page");
        Assert.That(() => flow.Place(block, 150), Throws.ArgumentException, "but on the second one");
        Assert.That(() => flow.Place(block, -1), Throws.InstanceOf<ArgumentException>());
        Assert.That(() => flow.Place(block, float.NaN), Throws.InstanceOf<ArgumentException>());
        flow.Place(block, 140);
        Assert.That(flow.PageNumber, Is.EqualTo(2));
        flow.Finish();
        Assert.That(() => flow.Page, Throws.InvalidOperationException);
        pdf.Finish();
        Assert.That(pdf.PageCount, Is.EqualTo(2));
    }

    [Test]
    public void TheHeaderIsRepeated()
    {
        var pages = Mutool.Pages(TestData.Pdf(pdf =>
        {
            using var header = pdf.CreateBlock();
            using var row = pdf.CreateBlock();
            header.DrawText(TestData.Bold, 12, 0, 12, "Head", PdfColor.Black);
            row.DrawText(TestData.Regular, 12, 0, 12, "row", PdfColor.Black);
            var flow = new PdfFlow(pdf, Small);
            flow.Place(header, 20);
            flow.RepeatHeader(header, 20);

            for (var i = 0; i < 16; i++)
                flow.Place(row, 20);

            flow.RepeatHeader(null);
            flow.NewPage();
            flow.Place(row, 20);
            flow.Finish();
        }));
        Assert.That(pages.Select(x => $"{Words(x).Count(w => w == "Head")} {Words(x).Count(w => w == "row")}"), Is.EqualTo(new[] { "1 7", "1 7", "1 2", "0 1" }));
        Assert.That(Words(pages[1])[0], Is.EqualTo("Head"));
    }

    [Test]
    public void SumsOfHeightsThatAreExactFit()
    {
        using var pdf = new PdfWriter(Stream.Null);
        using var row = pdf.CreateBlock();
        row.FillRectangle(0, 0, 10, 10, PdfColor.Black);
        var flow = new PdfFlow(pdf, new PdfFlowOptions { PageHeight = 100 + 20 * 37.1f, Margin = 50 });

        for (var i = 0; i < 20; i++)
            flow.Place(row, 37.1f);

        Assert.That(flow.PageNumber, Is.EqualTo(1));
        flow.Place(row, 37.1f);
        Assert.That(flow.PageNumber, Is.EqualTo(2));
    }

    [Test]
    public void TextFromRightToLeftStandsAtTheRight()
    {
        using var font = TestData.OtherFont("NotoSansHebrew-Regular.ttf");
        var picture = Mutool.Draw(TestData.Pdf(pdf =>
        {
            using var shaper = new TextShaper();
            var flow = new PdfFlow(pdf, Small);
            flow.DrawParagraph(shaper, font, 20, "שלום", PdfColor.Black);
            flow.Finish();
        }))[0];
        var dark = Enumerable.Range(0, 300).Where(x => Enumerable.Range(0, 200).Any(y => picture[x, y].R < 128)).ToArray();
        Assert.That(dark.Max(), Is.InRange(274, 280));
        Assert.That(dark.Min(), Is.GreaterThan(200));
    }

    [Test]
    public void WrongMarginsAreRefused()
    {
        using var pdf = new PdfWriter(Stream.Null);
        Assert.That(() => new PdfFlow(pdf, new PdfFlowOptions { Margin = 300 }), Throws.ArgumentException);
        Assert.That(() => new PdfFlow(pdf, new PdfFlowOptions { Margin = float.NaN }), Throws.InstanceOf<ArgumentException>());
        Assert.That(() => new PdfFlow(null!), Throws.ArgumentNullException);
    }

    [Test]
    public void Alignment()
    {
        using var hebrew = TestData.OtherFont("NotoSansHebrew-Regular.ttf");
        const string Text = "one two three four five six seven eight nine ten eleven twelve thirteen";

        foreach (var (font, text, isRightToLeft) in new[] { (TestData.Regular, Text, false), (hebrew, "שלום עולם טוב שלום עולם טוב שלום עולם טוב שלום עולם טוב", true) })
        {
            foreach (var alignment in Enum.GetValues<PdfTextAlignment>())
            {
                var pdf = TestData.Pdf(pdf =>
                {
                    using var shaper = new TextShaper();
                    var flow = new PdfFlow(pdf, Small);
                    flow.DrawParagraph(shaper, font, 14, text, new PdfParagraphStyle(PdfColor.Black) { Alignment = alignment, LineHeight = 40 });
                    Assert.That(flow.Y, Is.EqualTo(100));
                    flow.Finish();
                });
                var picture = Mutool.Draw(pdf)[0];
                var lines = new[] { (20, 60), (60, 100) }.Select(y => Enumerable.Range(0, 300).Where(x => Enumerable.Range(y.Item1, 40).Any(i => picture[x, i].R < 128)).ToArray()).Select(x => (Left: x.Min() - 20, Right: 280 - x.Max())).ToArray();
                Assert.That(lines[0].Left + lines[0].Right, Is.LessThan(80));

                foreach (var (left, right) in lines)
                {
                    var isLast = (left, right) == lines[1];
                    var expected = alignment == PdfTextAlignment.Start || alignment == PdfTextAlignment.Justify && isLast ? isRightToLeft ? PdfTextAlignment.Right : PdfTextAlignment.Left : alignment;
                    Assert.That((expected != PdfTextAlignment.Left && expected != PdfTextAlignment.Justify || left < 4) && (expected != PdfTextAlignment.Right && expected != PdfTextAlignment.Justify || right < 4)
                        && (expected != PdfTextAlignment.Center || Math.Abs(left - right) < 4 && (!isLast || left > 30)), $"{font.FamilyName} {alignment}: {left}, {right}");
                }
            }
        }
    }

    [Test]
    public void TheStyleOfAParagraph()
    {
        var pdf = TestData.Pdf(pdf =>
        {
            using var shaper = new TextShaper();
            var flow = new PdfFlow(pdf, Small);
            var top = flow.Y;
            flow.DrawParagraph(shaper, TestData.Regular, 10, "", PdfColor.Black);
            Assert.That(flow.Y - top, Is.EqualTo(TestData.Regular.Metrics.LineHeight * 10).Within(.001), "an empty text takes a line");
            top = flow.Y;
            flow.DrawParagraph(shaper, TestData.Regular, 10, "a\n\nb\n", PdfColor.Black, 10);
            Assert.That(flow.Y - top, Is.EqualTo(30).Within(.001));
            flow.DrawParagraph(shaper, TestData.Regular, 20, "office", new PdfParagraphStyle(new PdfTextStyle { Outline = new PdfStroke(PdfColor.FromRgb(255, 0, 0), 1) })
            {
                Shaping = new ShapingOptions { Features = new FontFeature[] { new("liga", 0), new("dlig", 0), new("clig", 0) } },
            });
            Assert.That(() => flow.DrawParagraph(shaper, TestData.Regular, 10, "a", new PdfParagraphStyle(PdfColor.Black) { Alignment = (PdfTextAlignment)9 }), Throws.InstanceOf<ArgumentException>());
            Assert.That(() => flow.DrawParagraph(shaper, TestData.Regular, 10, "a", new PdfParagraphStyle(PdfColor.Black) { LineHeight = -1 }), Throws.InstanceOf<ArgumentException>());
            flow.Finish();
        });
        Assert.That(Words(Mutool.Text(pdf)), Is.EqualTo(new[] { "a", "b", "office" }));
        var picture = Mutool.Draw(pdf)[0];
        Assert.That(Enumerable.Range(0, picture.Rgb.Length / 3).Any(i => picture.Rgb[3 * i] > 240 && picture.Rgb[3 * i + 1] < 60));
    }

    /// <summary>It would call itself without an end, and a full stack ends the whole program.</summary>
    [Test]
    public void AHandlerThatNeedsAnotherPageThrows([Values] bool atTheEnd, [Values] bool text)
    {
        TestData.Pdf(pdf =>
        {
            using var shaper = new TextShaper();
            PdfFlow flow = null!;
            var calls = 0;
            void Handler(PdfPage page, int number)
            {
                calls++;

                if (calls > 1)
                    return;

                if (text)
                    flow.DrawParagraph(shaper, TestData.Regular, 12, string.Concat(Enumerable.Repeat("Far too long. ", 2000)), PdfColor.Black);
                else
                    flow.NewPage();
            }

            flow = new PdfFlow(pdf, new PdfFlowOptions { OnPageStart = atTheEnd ? null : Handler, OnPageEnd = atTheEnd ? Handler : null });
            Assert.That(() => { _ = flow.Page; flow.Finish(); }, Throws.InvalidOperationException.With.Message.Contains("OnPageStart"));
            Assert.That(calls, Is.EqualTo(1));

            // The page is still there, and the flow can go on.
            flow.Place(pdf.CreateBlock(), 10);
            flow.Finish();
        });
    }
}
