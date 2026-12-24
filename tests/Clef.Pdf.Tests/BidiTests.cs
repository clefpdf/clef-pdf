namespace Clef.Pdf.Tests;

public class BidiTests
{
    private const float Size = 20;

    /// <summary>Draws the parts next to each other from left to right, each with one direction.</summary>
    private static void DrawParts(PdfPage page, PdfFont font, float x, float y, params (string Text, bool IsRightToLeft)[] parts)
    {
        using var shaper = new TextShaper();

        foreach (var (text, isRightToLeft) in parts)
        {
            // Numbers and marks belong to the Arabic words around them: some fonts have another full stop for them.
            var script = text.Any(char.IsLetter) ? null : "Arab";
            var part = shaper.Shape(font, text, new ShapingOptions { Direction = isRightToLeft ? TextDirection.RightToLeft : TextDirection.LeftToRight, IsSingleRun = true, Script = script });
            page.DrawGlyphs(part, 0, part.Count, Size, x, y, PdfColor.Black);
            x += part.GetWidth(Size);
        }
    }

    private static void AreAlike(byte[] actual, byte[] expected, string what)
    {
        var picture = Mutool.Draw(expected, 144)[0];
        Assert.That(picture.IsBlank, Is.False);
        Assert.That(Mutool.Draw(actual, 144)[0].Compare(picture).Many, Is.LessThan(20), what);
    }

    [Test]
    public void WordsOfBothDirectionsStandInTheRightOrder()
    {
        using var font = TestData.OtherFont("Amiri-Regular.ttf");

        foreach (var (text, parts) in new (string, (string, bool)[])[]
        {
            ("abc سلام xyz", [("abc ", false), ("سلام", true), (" xyz", false)]),
            ("سلام abc عالم", [("عالم", true), (" ", true), ("abc", false), (" ", true), ("سلام", true)]),
            ("سلام 12.5 عالم.", [(".", true), ("عالم", true), (" ", true), ("12.5", false), (" ", true), ("سلام", true)]),
            ("abc سلام 12 عالم xyz", [("abc ", false), (" عالم", true), ("12", false), ("سلام ", true), (" xyz", false)]),
            ("سلام (abc)", [(")", true), ("abc", false), ("سلام (", true)]),
        })
        {
            var expected = TestData.Page(page => DrawParts(page, font, 10, 50, parts));
            AreAlike(TestData.Page(page => page.DrawText(font, Size, 10, 50, text, PdfColor.Black)), expected, text);
            AreAlike(TestData.Page(page =>
            {
                using var shaper = new TextShaper();
                var shaped = shaper.Shape(font, text);
                Assert.That(shaped.IsRightToLeft, Is.EqualTo(text[0] == 'س'));
                page.DrawGlyphs(shaped, 0, shaped.Count, Size, 10, 50, new PdfTextStyle(PdfColor.Black));
            }), expected, text);
        }
    }

    [Test]
    public void EachLineHasItsOwnOrder()
    {
        using var font = TestData.OtherFont("Amiri-Regular.ttf");
        using var shaper = new TextShaper();
        const string Text = "سلام one two عالم";
        var width = shaper.Shape(font, "سلام one ").GetWidth(Size);
        var pdf = TestData.Page(page =>
        {
            var text = shaper.Shape(font, Text);
            var first = text.FitLine(0, Size, width);
            page.DrawGlyphs(text, first, Size, 10, 50, PdfColor.Black);
            var second = text.FitLine(first.Next, Size, 1000);
            page.DrawGlyphs(text, second, Size, 10, 100, PdfColor.Black);
            Assert.That(second.Next, Is.EqualTo(text.Count));
        });
        AreAlike(pdf, TestData.Page(page =>
        {
            DrawParts(page, font, 10, 50, ("one", false), ("سلام ", true));
            DrawParts(page, font, 10, 100, (" عالم", true), ("two", false));
        }), Text);
    }

    [Test]
    public void TheGlyphsRunFromLeftToRight()
    {
        using var font = TestData.OtherFont("Amiri-Regular.ttf");
        using var shaper = new TextShaper();
        var text = shaper.Shape(font, "اب cd 12");
        Assert.That(text.Glyphs.ToArray().Select(x => x.Cluster), Is.EqualTo(new[] { 3, 4, 5, 6, 7, 2, 1, 0 }));
        text = shaper.Shape(font, "اب cd 12", new ShapingOptions { Direction = TextDirection.LeftToRight });
        Assert.That(text.Glyphs.ToArray().Select(x => x.Cluster), Is.EqualTo(new[] { 1, 0, 2, 3, 4, 5, 6, 7 }));
        Assert.That(text.IsRightToLeft, Is.False);
        text = shaper.Shape(font, "cd!", new ShapingOptions { Direction = TextDirection.RightToLeft });
        Assert.That(text.Glyphs.ToArray().Select(x => x.Cluster), Is.EqualTo(new[] { 2, 0, 1 }), "the end of the sentence is on the left");
        Assert.That(text.IsRightToLeft);
    }

    [Test]
    public void EachScriptIsShapedByItsRules()
    {
        using var font = TestData.OtherFont("NotoSansDevanagari-Regular.ttf");
        using var shaper = new TextShaper();
        const string Hindi = "हिन्दी क्षत्रिय";
        var alone = shaper.Shape(font, Hindi).Glyphs.ToArray();
        var mixed = shaper.Shape(font, "PDF: " + Hindi + " (abc)").Glyphs.ToArray();
        Assert.That(mixed.Skip(5).Take(alone.Length).Select(x => (x.Id, x.XAdvance, x.XOffset, x.Cluster - 5)), Is.EqualTo(alone.Select(x => (x.Id, x.XAdvance, x.XOffset, x.Cluster))));
    }

    [Test]
    public void FeaturesReachTheirPartOfTheText()
    {
        using var font = TestData.OtherFont("Amiri-Regular.ttf");
        using var shaper = new TextShaper();
        const string Text = "ffi سلام ffi ffi";
        var usual = shaper.Shape(font, Text).Count;
        ReadOnlyMemory<FontFeature> Off(int start, int end) => new[] { new FontFeature("liga", 0, start, end) };
        var none = shaper.Shape(font, Text, new ShapingOptions { Features = Off(0, -1) }).Count;
        Assert.That(none, Is.GreaterThan(usual));
        Assert.That(shaper.Shape(font, Text, new ShapingOptions { Features = Off(9, 12) }).Count, Is.EqualTo(usual + (none - usual) / 3));
        Assert.That(shaper.Shape(font, Text, new ShapingOptions { Features = Off(4, 8) }).Count, Is.EqualTo(usual));
    }

    /// <summary>What is copied out of the file, with the order of its words.</summary>
    [Test]
    public void TheTextOfAFileIsInReadingOrder()
    {
        using var font = TestData.OtherFont("Amiri-Regular.ttf");
        const string Text = "abc سلام 12 عالم xyz";
        Assert.That(Mutool.Text(TestData.Page(page => page.DrawText(font, Size, 10, 50, Text, PdfColor.Black))).Replace("\n", "").Trim(), Is.EqualTo(Text));
    }

    [Test]
    public void TabsAndLineBreaksAreSpaces()
    {
        const string Text = "one\ttwo\r\nthree\u2028four";
        var options = new PdfWriterOptions { PdfA = true };
        byte[] Draw(string text) => TestData.Pdf(pdf =>
        {
            var page = pdf.BeginPage(300, 100);
            page.DrawText(TestData.Regular, Size, 10, 50, text, PdfColor.Black);
            page.Finish();
        }, options);
        var pdf = Draw(Text);
        AreAlike(pdf, Draw("one two  three four"), Text);
        Assert.That(Mutool.Text(pdf).Trim(), Is.EqualTo("one two  three four").Or.EqualTo("one two three four"));
    }

    [Test]
    public void AFontThatIsDisposedCannotShape()
    {
        using var shaper = new TextShaper();
        var fonts = Enumerable.Range(0, 7).Select(_ => TestData.Font("Lato-Regular.ttf")).ToArray();

        for (var round = 0; round < 3; round++)
        {
            foreach (var font in fonts)
                Assert.That(shaper.Shape(font, "abc").Count, Is.EqualTo(3));
        }

        fonts[6].Dispose();
        Assert.That(() => shaper.Shape(fonts[6], "abc").Count, Throws.InstanceOf<ObjectDisposedException>());
        Assert.That(shaper.Shape(fonts[0], "abc").Count, Is.EqualTo(3));

        using (var other = new TextShaper())
        {
            Assert.That(other.Shape(fonts[1], "abc").Count, Is.EqualTo(3));
            fonts[1].Dispose();
        }

        foreach (var font in fonts)
            font.Dispose();

        Assert.That(shaper.Shape(TestData.Regular, "abc").Count, Is.EqualTo(3));
    }

    /// <summary>Where one letter is made of two glyphs, or two letters of one, a reader still finds the letters.</summary>
    [Test]
    public void ArabicIsFoundAsItWasWritten([Values("Amiri-Regular.ttf", "NotoNaskhArabic-Regular.ttf")] string name)
    {
        // 1.23 shows U+FFFD for a glyph that has no letter of its own.
        Mutool.Require(new Version(1, 28));
        using var font = TestData.OtherFont(name);

        foreach (var word in new[] { "الكرامة", "الله", "مُحَمَّد" })
        {
            var pdf = TestData.Page(page => page.DrawText(font, 20, 10, 50, word, PdfColor.Black));
            var text = Mutool.Text(pdf);
            Assert.That(text, Does.Not.Contain("\uFFFD"), word);
            Assert.That(text.Where(char.IsLetter).Order(), Is.EqualTo(word.Where(char.IsLetter).Order()), word);
        }
    }
}
