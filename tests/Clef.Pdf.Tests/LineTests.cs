namespace Clef.Pdf.Tests;

public class LineTests
{
    private const float Size = 10;

    /// <summary>The lines, with "~" for a hyphen that is added and "|" for a line break of the text.</summary>
    private static string[] Lines(PdfFont font, string text, float width, bool anywhere = true)
    {
        using var shaper = new TextShaper();
        var shaped = shaper.Shape(font, text);
        var lines = new List<string>();
        var glyphs = shaped.Glyphs.ToArray();

        for (var next = 0; next < shaped.Count;)
        {
            var line = shaped.FitLine(next, Size, width, anywhere);
            Assert.That(line.Start, Is.EqualTo(next));
            Assert.That(line.Next, Is.GreaterThan(next), "no progress");
            Assert.That(line.End, Is.InRange(line.Start, line.Next));
            var hyphen = line.HasHyphen ? font.GetAdvance(font.GetGlyph('-')) * Size : 0;
            Assert.That(line.Width, Is.EqualTo(shaped.GetWidth(Size, line.Start, line.End) + hyphen).Within(.001f));

            var isRightToLeft = shaped.IsRightToLeft;
            int At(int index) => index >= glyphs.Length ? text.Length : glyphs[isRightToLeft ? glyphs.Length - 1 - index : index].Cluster;

            // One cluster is never cut, however narrow the line is.
            if (anywhere && Enumerable.Range(line.Start, line.End - line.Start).Select(At).Distinct().Count() > 1)
                Assert.That(line.Width, Is.LessThanOrEqualTo(width + .01f), text);

            lines.Add(text[At(line.Start)..At(line.End)] + (line.HasHyphen ? "~" : "") + (line.IsForced ? "|" : ""));
            next = line.Next;
        }

        return [.. lines];
    }

    private static float Width(PdfFont font, string text)
    {
        using var shaper = new TextShaper();
        return shaper.Shape(font, text).GetWidth(Size);
    }

    private static string[] Lines(string text, string widest, bool anywhere = true) => Lines(TestData.Regular, text, Width(TestData.Regular, widest) + .5f, anywhere);

    [Test]
    public void BreaksAfterSpaces()
    {
        Assert.That(Lines("The quick brown fox jumps", "brown fox"), Is.EqualTo(new[] { "The quick", "brown fox", "jumps" }));
        Assert.That(Lines("one   two", "two"), Is.EqualTo(new[] { "one", "two" }), "several spaces");
        Assert.That(Lines("one two ", "one two"), Is.EqualTo(new[] { "one two" }), "a space at the end");
        Assert.That(Lines("The", "The"), Is.EqualTo(new[] { "The" }));
        Assert.That(Lines("", "x"), Is.Empty);
    }

    [Test]
    public void EveryWidthOfAWholeTextIsEnoughForIt()
    {
        using var shaper = new TextShaper();
        var random = new Random(1);

        for (var i = 0; i < 2000; i++)
        {
            var text = shaper.Shape(TestData.Regular, "Affluent office waffles in Toyota, AVATAR and 1/2"[..random.Next(1, 49)].Trim());
            var size = 1 + (float)random.NextDouble() * 100;
            Assert.That(text.FitLine(0, size, text.GetWidth(size)).Next, Is.EqualTo(text.Count));
        }
    }

    [Test]
    public void BreaksAfterHyphens()
    {
        Assert.That(Lines("a well-known-thing", "known-"), Is.EqualTo(new[] { "a well-", "known-", "thing" }));
        Assert.That(Lines("first–second", "second"), Is.EqualTo(new[] { "first–", "second" }), "en dash");
        Assert.That(Lines("it is -5 now", "it is -"), Is.EqualTo(new[] { "it is", "-5", "now" }), "a minus stays with its number");
    }

    [Test]
    public void SoftHyphensShowOnlyAtTheEnd()
    {
        Assert.That(Lines("Donau\u00ADdampf\u00ADschiff", "Donaudampf-"), Is.EqualTo(new[] { "Donau\u00ADdampf~", "schiff" }).Or.EqualTo(new[] { "Donau\u00ADdampf\u00AD~", "schiff" }));
        Assert.That(Lines("Donau\u00ADdampf", "Donaudampf-"), Has.Length.EqualTo(1));

        // Without room for the hyphen the line ends earlier.
        var narrow = Lines(TestData.Regular, "Donau\u00ADdampf\u00ADschiff", Width(TestData.Regular, "Donaudampf") + .2f);
        Assert.That(narrow[0].Replace("\u00AD", ""), Is.EqualTo("Donau~"));
        Assert.That(narrow, Has.Length.EqualTo(2));

        var pdf = TestData.Page(page =>
        {
            using var shaper = new TextShaper();
            var text = shaper.Shape(TestData.Regular, "Donau\u00ADdampf\u00ADschiff");
            var first = text.FitLine(0, Size, Width(TestData.Regular, "Donaudampf-") + .5f);
            page.DrawGlyphs(text, first, Size, 10, 50, PdfColor.Black);
            page.DrawGlyphs(text, text.FitLine(first.Next, Size, 100), Size, 10, 70, PdfColor.Black);
        });
        Assert.That(Mutool.Text(pdf).Replace("\u00AD", "-").Split('\n', StringSplitOptions.RemoveEmptyEntries), Is.EqualTo(new[] { "Donaudampf-", "schiff" }));
    }

    [Test]
    public void NoBreakSpacesHold()
    {
        Assert.That(Lines("weight 10\u00A0kg net", "weight"), Is.EqualTo(new[] { "weight", "10\u00A0kg", "net" }));
        Assert.That(Lines("weight 10\u202Fkg net", "weight"), Is.EqualTo(new[] { "weight", "10\u202Fkg", "net" }));
    }

    [Test]
    public void ALongWordIsCut()
    {
        var lines = Lines("a Donaudampfschifffahrt b", "Donaudam");
        Assert.That(string.Concat(lines), Is.EqualTo("aDonaudampfschifffahrtb").Or.EqualTo("a Donaudampfschifffahrtb").Or.EqualTo("aDonaudampfschifffahrt b"));
        Assert.That(lines, Has.Length.GreaterThan(3));
        Assert.That(Lines("a Donaudampfschifffahrt b", "Donaudam", anywhere: false), Is.EqualTo(new[] { "a", "Donaudampfschifffahrt", "b" }));
        Assert.That(Lines(TestData.Regular, "abc", 0), Is.EqualTo(new[] { "a", "b", "c" }), "no room at all");
        Assert.That(Lines(TestData.Regular, "abc", -5), Is.EqualTo(new[] { "a", "b", "c" }));
        Assert.That(Lines(TestData.Regular, "abc", float.PositiveInfinity), Is.EqualTo(new[] { "abc" }));
    }

    [Test]
    public void LineBreaksOfTheTextCount()
    {
        Assert.That(Lines("one\ntwo\r\nthree\n\nfour", "one two three four"), Is.EqualTo(new[] { "one|", "two|", "three|", "|", "four" }));
        Assert.That(Lines("one\n", "one two"), Is.EqualTo(new[] { "one|" }));
        Assert.That(Lines("one two\nthree", "one two"), Is.EqualTo(new[] { "one two|", "three" }));
    }

    [Test]
    public void IdeographsBreakAnywhereButNotBeforePunctuation()
    {
        using var font = TestData.OtherFont("NotoSansJP-Regular.otf");
        Assert.That(Lines(font, "日本語の文章", 30.1f), Is.EqualTo(new[] { "日本語", "の文章" }));
        Assert.That(Lines(font, "日本語。文章", 30.1f), Is.EqualTo(new[] { "日本", "語。文", "章" }), "not before a full stop");
        Assert.That(Lines(font, "日本「文章」", 30.1f), Is.EqualTo(new[] { "日本", "「文", "章」" }).Or.EqualTo(new[] { "日本", "「文章", "」" }), "not after an opening bracket");
        Assert.That(Lines(font, "日本 PDF 文章", 30.1f)[0], Is.EqualTo("日本"));
    }

    [Test]
    public void RightToLeft()
    {
        using var hebrew = TestData.OtherFont("NotoSansHebrew-Regular.ttf");
        const string Text = "שלום עולם טוב";
        Assert.That(Lines(hebrew, Text, Width(hebrew, "שלום עולם") + .5f), Is.EqualTo(new[] { "שלום עולם", "טוב" }));

        using var arabic = TestData.OtherFont("NotoNaskhArabic-Regular.ttf");
        const string Arabic = "مرحبا بالعالم الجميل";
        Assert.That(Lines(arabic, Arabic, Width(arabic, "مرحبا بالعالم") + .5f), Is.EqualTo(new[] { "مرحبا بالعالم", "الجميل" }));

        using var shaper = new TextShaper();
        Assert.That(shaper.Shape(hebrew, Text).IsRightToLeft);
        Assert.That(shaper.Shape(hebrew, "abc").IsRightToLeft, Is.False);
        Assert.That(shaper.Shape(hebrew, "abc", new ShapingOptions { Direction = TextDirection.RightToLeft }).IsRightToLeft);
    }

    /// <summary>The first line is the part that is read first, which stands at the right end of the text.</summary>
    [Test]
    public void ALineFromRightToLeftIsDrawnInTheRightOrder()
    {
        using var font = TestData.OtherFont("NotoSansHebrew-Regular.ttf");
        var pdf = TestData.Page(page =>
        {
            using var shaper = new TextShaper();
            var text = shaper.Shape(font, "אבג דהו");
            var line = text.FitLine(0, 20, text.GetWidth(20) * .7f);
            page.DrawGlyphs(text, line, 20, 10, 50, PdfColor.Black);
            page.DrawText(font, 20, 100, 50, "אבג", PdfColor.Black);
            page.DrawGlyphs(text, text.FitLine(line.Next, 20, 1000), 20, 10, 100, PdfColor.Black);
            page.DrawText(font, 20, 100, 100, "דהו", PdfColor.Black);
        });
        var picture = Mutool.Draw(pdf)[0];

        for (var y = 0; y < 120; y++)
        {
            for (var x = 0; x < 80; x++)
                Assert.That(picture[x, y], Is.EqualTo(picture[x + 90, y]), $"{x}, {y}");
        }

        Assert.That(picture.IsBlank, Is.False);
    }

    /// <summary>Whatever the text and the width: all of it, in its order, nothing twice.</summary>
    [Test]
    public void LinesTogetherAreTheText()
    {
        var random = new Random(7);
        const string Letters = "abc fi ffl -\u00AD\u00A0\u200B\n\t(1).,–日AV";

        for (var i = 0; i < 3000; i++)
        {
            var text = new string(Enumerable.Range(0, random.Next(1, 40)).Select(_ => Letters[random.Next(Letters.Length)]).ToArray());
            var lines = Lines(TestData.Regular, text, random.Next(0, 80), random.Next(4) > 0);
            var all = string.Concat(lines).Replace("|", "").Replace("~", "");
            string Dense(string x) => string.Concat(x.Where(c => c is not (' ' or '\n' or '\t' or '\u200B' or '\u00AD')));
            Assert.That(Dense(all), Is.EqualTo(Dense(text)), text);
        }
    }

    [Test]
    public void WidthsOfPartsAddUp()
    {
        using var shaper = new TextShaper();
        var text = shaper.Shape(TestData.Regular, "AVATAR office");
        Assert.That(text.GetWidth(12, 0, 4) + text.GetWidth(12, 4, text.Count), Is.EqualTo(text.GetWidth(12)).Within(.001f));
        var sum = 0f;

        foreach (var glyph in text.Glyphs)
            sum += glyph.XAdvance;

        Assert.That(sum / TestData.Regular.ShapingScale * 12, Is.EqualTo(text.GetWidth(12)).Within(.001f));
        var kerned = TestData.Regular.GetAdvance(TestData.Regular.GetGlyph('A')) + TestData.Regular.GetAdvance(TestData.Regular.GetGlyph('V'));
        Assert.That(shaper.Shape(TestData.Regular, "AV").GetWidth(1), Is.LessThan(kerned));
    }

    /// <summary>Whatever the letters look like, the hyphen is there.</summary>
    [Test]
    public void AStyledLineHasItsHyphen()
    {
        PdfTextStyle[] styles = [PdfColor.Black, new(PdfColor.Black) { Skew = -.2f }, new() { Outline = new PdfStroke(PdfColor.Black, .3f) }, new(PdfGradient.Linear(default, new(100, 0), PdfColor.Black, PdfColor.Black))];
        var pictures = styles.Select(style =>
        {
            var pdf = TestData.Page(page =>
            {
                using var shaper = new TextShaper();
                var text = shaper.Shape(TestData.Regular, "incomprehen\u00ADsibilities");
                var line = text.FitLine(0, 20, 130);
                Assert.That(line.HasHyphen);
                page.DrawGlyphs(text, line, 20, 10, 50, style);
            });
            Assert.That(Mutool.Text(pdf), Is.EqualTo("incomprehen-"));
            return Mutool.Draw(pdf)[0];
        }).ToArray();
        Assert.That(pictures[3].Rgb.Zip(pictures[0].Rgb, (a, b) => Math.Abs(a - b)).Max(), Is.LessThan(8));
    }

    [Test]
    public void AJustifiedLineIsAsWideAsItShouldBe()
    {
        using var hebrew = TestData.OtherFont("NotoSansHebrew-Regular.ttf");

        foreach (var (font, words) in new[] { (TestData.Regular, "III III III III"), (hebrew, "םםם םםם םםם םםם") })
        {
            var pdf = TestData.Page(page =>
            {
                using var shaper = new TextShaper();
                var text = shaper.Shape(font, words + " next");
                var line = text.FitLine(0, 20, text.GetWidth(20, 0, 15) + 1);
                Assert.That(line.End, Is.EqualTo(15));
                page.DrawJustified(text, line, 20, 20, 50, 250, PdfColor.Black);

                // Without a space, nothing can become wider.
                text = shaper.Shape(font, words.AsSpan(0, 3));
                page.DrawJustified(text, text.FitLine(0, 20, 100), 20, 20, 100, 250, PdfColor.Black);
                Assert.That(() =>
                {
                    var other = shaper.Shape(font, "a");
                    page.DrawJustified(other, other.FitLine(0, 20, 100), 20, 20, 100, float.NaN, PdfColor.Black);
                }, Throws.ArgumentException);
            });
            var picture = Mutool.Draw(pdf)[0];
            int[] Dark(int from, int to) => Enumerable.Range(0, 300).Where(x => Enumerable.Range(from, to - from).Any(y => picture[x, y].R < 128)).ToArray();
            var line = Dark(20, 60);
            Assert.That(line.Min(), Is.InRange(20, 24), font.FamilyName);
            Assert.That(line.Max(), Is.InRange(265, 270), font.FamilyName);
            Assert.That(Dark(70, 110).Max(), Is.LessThan(70));

            // The three gaps are equally wide.
            var gaps = line.Skip(1).Zip(line, (b, a) => b - a).Where(x => x > 20).ToArray();
            Assert.That(gaps, Has.Length.EqualTo(3).And.All.InRange(gaps[0] - 1, gaps[0] + 1));
            Assert.That(Mutool.Text(pdf).Split([' ', '\n'], StringSplitOptions.RemoveEmptyEntries), Has.Length.EqualTo(5).And.All.Length.EqualTo(3));
        }
    }
}
