using System.Numerics;
using System.Runtime.InteropServices;

namespace Clef.Pdf.Tests;

/// <summary>
/// The writer leaves out corrections between glyphs that are smaller than 0.05/1000 em. Errors must not add up, however long a line is. The widths are those that the file
/// gives a viewer, not those of the font.
/// </summary>
public sealed class GlyphPlaceTests
{
    private const float Page = 14000;

    private readonly record struct Wanted(uint Id, double X, double Y, double Size, double ScaleX);

    /// <summary>What the records of a canvas ask for.</summary>
    private static List<Wanted> Read(PdfCanvas canvas)
    {
        var records = canvas.Records;
        var wanted = new List<Wanted>();
        var (moveX, moveY) = (0.0, 0.0);

        for (int at = 0, length; at < records.Length; at += length)
        {
            var numbers = MemoryMarshal.Cast<byte, float>(records.AsSpan(at));
            var integers = MemoryMarshal.Cast<byte, uint>(records.AsSpan(at));
            length = 8 + (int)integers[1];

            switch (integers[0])
            {
                case 1:
                    // Only moves become part of the coordinates.
                    var moves = numbers[2] == 1 && numbers[3] == 0 && numbers[4] == 0 && numbers[5] == 1;
                    (moveX, moveY) = moves ? (numbers[6], numbers[7]) : (0, 0);
                    break;
                case 3:
                    Add(integers, numbers, head: 11, count: 9, place: 4, size: numbers[3], scale: 1);
                    break;
                case 13:
                    Add(integers, numbers, head: 18, count: 16, place: 11, size: numbers[10], scale: numbers[13]);
                    break;
            }
        }

        return wanted;

        void Add(ReadOnlySpan<uint> integers, ReadOnlySpan<float> numbers, int head, int count, int place, double size, double scale)
        {
            for (var i = 0; i < integers[count]; i++)
            {
                var glyph = head + 4 * i;
                wanted.Add(new Wanted(integers[glyph], (double)numbers[place] + moveX + numbers[glyph + 1], (double)numbers[place + 1] + moveY + numbers[glyph + 2], size, scale));
            }
        }
    }

    /// <summary>Compares a content stream with what was asked for, and returns the number of corrections in it.</summary>
    private static int Compare(PdfReader file, byte[] content, string resources, List<Wanted> wanted, Func<uint, int>? codeOf = null, bool hasOwnCodes = false)
    {
        var (shown, corrections) = file.Text(content, resources);
        Assert.That(shown, Has.Count.EqualTo(wanted.Count));
        var worst = 0.0;
        var codes = new Dictionary<uint, int>();

        for (var i = 0; i < shown.Count; i++)
        {
            var (actual, expected) = (shown[i], wanted[i]);

            if (hasOwnCodes)
                codes.TryAdd(expected.Id, actual.Code);

            Assert.That(actual.Code, Is.EqualTo(hasOwnCodes ? codes[expected.Id] : codeOf is null ? (int)expected.Id : codeOf(expected.Id)));
            Assert.That(actual.Size, Is.EqualTo(expected.Size).Within(1e-8));
            Assert.That(actual.Y, Is.EqualTo(expected.Y).Within(0.6e-6));

            // The start of each line of text is a number with 6 decimals.
            var em = Math.Abs(expected.Size * expected.ScaleX);
            var off = Math.Max(0, Math.Abs(actual.X - expected.X) - 0.6e-6) / em * 1000;
            worst = Math.Max(worst, off);
        }

        Assert.That(codes.Values, Is.Unique);
        TestContext.WriteLine($"{shown.Count} glyphs, {corrections} corrections, {worst:0.0000}/1000 em off at most");
        Assert.That(worst, Is.LessThan(0.0501));
        return corrections;
    }

    private static int Check(Action<PdfPage> draw, Func<uint, int>? codeOf = null, bool hasOwnCodes = false)
    {
        List<Wanted> wanted = [];
        var file = new PdfReader(TestData.Page(page =>
        {
            draw(page);
            wanted = Read(page);
        }, Page, 500));
        var number = file.PageNumbers.Single();
        return Compare(file, file.Stream(PdfReader.Reference(file.Head(number), "/Contents")), file.Head(number), wanted, codeOf, hasOwnCodes);
    }

    private static string Line(int length)
    {
        const string words = "AVATAR Tower We LT, To fi (nice) quick 0123456789 Yes; Wolf \\ jumps. ";
        return string.Concat(Enumerable.Repeat(words, length / words.Length + 1))[..length];
    }

    [TestCase(0.01f)]
    [TestCase(1.7f)]
    [TestCase(12f)]
    [TestCase(1000f)]
    [TestCase(30000f)]
    public void ErrorsDoNotAddUp(float size)
    {
        var corrections = Check(page => page.DrawText(TestData.Regular, size, 3.3f, 100, Line(5000), PdfColor.Black));

        // Kerning, and widths that are not whole numbers of 1/1000 em, still need them.
        Assert.That(corrections, Is.GreaterThan(200));
    }

    [Test]
    public void FarFromTheOrigin()
    {
        Check(page => page.DrawText(TestData.Regular, 10, 1_000_000, 100, Line(4000), PdfColor.Black));
        Check(page => page.DrawText(TestData.Regular, 10, -13_000.77f, -9000, Line(4000), PdfColor.Black));
        Check(page =>
        {
            page.Translate(7777.7f, 33.3f);
            page.DrawText(TestData.Regular, 10, 0.1f, 100, Line(4000), PdfColor.Black);
        });
    }

    [Test]
    public void ChangedLetters()
    {
        using var shaper = new TextShaper();

        foreach (var style in new[]
                 {
                     new PdfTextStyle(PdfColor.Black) { ScaleX = 0.5f }, new PdfTextStyle(PdfColor.Black) { ScaleX = 3 }, new PdfTextStyle(PdfColor.Black) { ScaleX = -1 },
                     new PdfTextStyle(PdfColor.Black) { Skew = 0.3f }, new PdfTextStyle(PdfColor.Black) { BoldWidth = 0.4f },
                     new PdfTextStyle(PdfColor.Black) { ScaleX = 0.7f, Skew = -0.2f, BoldWidth = 0.1f },
                 })
        {
            Check(page =>
            {
                // The places of the glyphs are those of the caller, so they do not fit a changed scale.
                var text = shaper.Shape(TestData.Regular, Line(3000));
                page.DrawGlyphs(text, 0, text.Count, 9, 20, 50, style);
            });
        }
    }

    [Test]
    public void FromRightToLeft()
    {
        using var shaper = new TextShaper();

        Check(page =>
        {
            var text = shaper.Shape(TestData.Regular, Line(4000), new ShapingOptions { Direction = TextDirection.RightToLeft, IsSingleRun = true });
            page.DrawGlyphs(text, 0, text.Count, 11, 20, 50, PdfColor.Black);
        });
    }

    /// <summary>Each glyph is off by the same small amount, once below the limit and once above.</summary>
    [TestCase(0.049f)]
    [TestCase(-0.049f)]
    [TestCase(0.051f)]
    [TestCase(0.0001f)]
    public void SmallErrorsAreSeenAgain(float thousandths)
    {
        var font = TestData.Regular;
        var id = font.GetGlyph('H');
        var glyphs = new PdfGlyph[3000];

        // 1000 points, so that rounding the places hides nothing.
        for (var i = 0; i < glyphs.Length; i++)
            glyphs[i] = new PdfGlyph(id, (float)(i * (double)font.GetAdvance(id) * 1000 + i * (double)thousandths), 0, 0);

        Check(page => page.DrawGlyphs(font, 1000, 0, 100, glyphs, "", PdfColor.Black));
    }

    [Test]
    public void AnOrdinaryLineHasNoCorrections()
    {
        // The width of n is a whole number of 1/1000 em, and pairs of n have no kerning.
        Assert.That(TestData.Regular.GetAdvance(TestData.Regular.GetGlyph('H')) * 1000 % 1, Is.LessThan(1e-3f).Or.GreaterThan(1 - 1e-3f));
        Assert.That(Check(page => page.DrawText(TestData.Regular, 12, 50, 100, new string('H', 60), PdfColor.Black)), Is.Zero);
    }

    [Test]
    public void OpenTypeWithCffOutlines()
    {
        using var font = TestData.OtherFont("SourceSans3-Regular.otf");
        Check(page => page.DrawText(font, 12, 10, 100, Line(3000), PdfColor.Black));

        // Its glyphs have numbers of their own (CID).
        using var japanese = TestData.OtherFont("NotoSansJP-Regular.otf");
        Check(page => page.DrawText(japanese, 12, 10, 100, string.Concat(Enumerable.Repeat("日本語の文章。Kerning AVATAR, ", 60)), PdfColor.Black), hasOwnCodes: true);
    }

    [Test]
    public void TemplatesAndPagesOfOtherThreads([Values(1, 4)] int threads)
    {
        List<Wanted>[] pages = new List<Wanted>[12];
        List<Wanted> inside = [];

        var file = new PdfReader(TestData.Pdf(pdf =>
        {
            var template = pdf.CreateTemplate();

            for (var i = 0; i < pages.Length; i++)
            {
                var page = pdf.BeginPage(Page, 500);
                page.DrawTemplate(template, 0, 0);
                page.DrawText(i % 2 == 0 ? TestData.Regular : TestData.Bold, 5 + i, i, 100, Line(1500 + i), PdfColor.Black);
                pages[i] = Read(page);
                page.Finish();
            }

            template.Content.DrawText(TestData.Bold, 7.3f, 1, 2, Line(3000), PdfColor.Black);
            inside = Read(template.Content);
            template.Finish();
        }, new PdfWriterOptions { MaxParallelism = threads }));

        Assert.That(file.PageNumbers.Count(), Is.EqualTo(pages.Length));

        foreach (var (number, i) in file.PageNumbers.Select((x, i) => (x, i)))
            Compare(file, file.Stream(PdfReader.Reference(file.Head(number), "/Contents")), file.Head(number), pages[i]);

        var form = file.Numbers("/Subtype/Form").Single();
        Compare(file, file.Stream(form), file.Head(form), inside);
    }
}
