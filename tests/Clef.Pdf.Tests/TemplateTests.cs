namespace Clef.Pdf.Tests;

public class TemplateTests
{
    [Test]
    public void PageOfPages()
    {
        var pages = Mutool.Pages(TestData.Pdf(pdf =>
        {
            var total = pdf.CreateTemplate();

            for (var i = 1; i <= 3; i++)
            {
                var page = pdf.BeginPage(300, 200);
                page.DrawText(TestData.Regular, 12, 10, 50, $"{i} of ", PdfColor.Black);
                page.DrawTemplate(total, 40, 50);
                page.Finish();
            }

            Assert.That(pdf.Finish, Throws.InvalidOperationException, "it is not filled");
            total.Content.DrawText(TestData.Regular, 12, 0, 0, "3", PdfColor.Black);
            total.Finish();
            Assert.That(total.Finish, Throws.InvalidOperationException);
        }));
        Assert.That(pages.Select(x => x.Replace(" ", "").Replace("\n", "")), Is.EqualTo(new[] { "1of3", "2of3", "3of3" }));
    }

    [Test]
    public void ATemplateLooksLikeABlock()
    {
        void Content(PdfCanvas c)
        {
            c.FillRectangle(0, 0, 20, 20, PdfColor.FromRgb(255, 0, 0));
            c.DrawText(TestData.Bold, 20, 5, 40, "Logo", PdfColor.Black);
        }

        var pictures = Mutool.Draw(TestData.Pdf(pdf =>
        {
            using var block = pdf.CreateBlock();
            var template = pdf.CreateTemplate();
            Content(block);
            template.Finish(block);
            var matrix = System.Numerics.Matrix3x2.CreateRotation(.3f) * System.Numerics.Matrix3x2.CreateTranslation(50, 50);
            var one = pdf.BeginPage(300, 200);
            one.DrawTemplate(template, matrix);
            one.DrawTemplate(template, 150, 100);
            one.Finish();
            var two = pdf.BeginPage(300, 200);
            two.DrawBlock(block, matrix);
            two.DrawBlock(block, 150, 100);
            two.Finish();
        }));
        Assert.That(pictures[0].Compare(pictures[1]).Many, Is.LessThan(10));
        Assert.That(pictures[0].IsBlank, Is.False);
    }

    [Test]
    public void OnlyEarlierTemplatesInsideAndNoLinks()
    {
        using var pdf = new PdfWriter(Stream.Null);
        var first = pdf.CreateTemplate();
        var second = pdf.CreateTemplate();
        second.Content.DrawTemplate(first, 0, 0);
        Assert.That(() => first.Content.DrawTemplate(second, 0, 0), Throws.ArgumentException);
        Assert.That(() => first.Content.DrawTemplate(first, 0, 0), Throws.ArgumentException);
        Assert.That(() => first.Content.LinkToUri(default, "x"), Throws.InvalidOperationException);
        using var block = pdf.CreateBlock();
        block.LinkToUri(new PdfRect(0, 0, 1, 1), "x");
        Assert.That(() => first.Content.DrawBlock(block, 0, 0), Throws.InvalidOperationException);
    }

    [Test]
    public void InPicturesToo()
    {
        using var renderer = new PageRenderer();
        var template = renderer.CreateTemplate();
        template.Content.FillRectangle(0, 0, 5, 5, PdfColor.Black);
        template.Finish();

        for (var i = 0; i < 2; i++)
        {
            var page = renderer.BeginPage(10, 10);
            page.DrawTemplate(template, 5, 5);
            var pixels = new byte[400];
            renderer.Render(page, pixels, 10, 10, 1);
            Assert.That((pixels[3], pixels[399]), Is.EqualTo(((byte)0, (byte)255)));
        }
    }

    /// <summary>Numbers in the middle of the line, whose width is known only at the end: a template for each page.</summary>
    [Test]
    public void ATemplateForEachPage([Values(1, 4)] int threads)
    {
        const int Count = 40;
        var pdf = TestData.Pdf(pdf =>
        {
            var footers = new List<PdfTemplate>();
            using var shaper = new TextShaper();

            for (var i = 0; i < Count; i++)
            {
                var page = pdf.BeginPage(300, 200);
                footers.Add(pdf.CreateTemplate());
                page.DrawTemplate(footers[i], 150, 190);
                page.Finish();
            }

            for (var i = 0; i < Count; i++)
            {
                var text = shaper.Shape(TestData.Regular, $"Page {i + 1} of {Count}");
                footers[i].Content.DrawGlyphs(text, 0, text.Count, 10, -text.GetWidth(10) / 2, 0, PdfColor.Black);
                footers[i].Finish();
            }
        }, new PdfWriterOptions { MaxParallelism = threads });
        Assert.That(Mutool.Pages(pdf), Is.EqualTo(Enumerable.Range(1, Count).Select(i => $"Page {i} of {Count}")));
        var picture = Mutool.Draw(pdf)[Count - 1];
        var dark = Enumerable.Range(0, 300).Where(x => Enumerable.Range(180, 15).Any(y => picture[x, y].R < 128)).ToArray();
        Assert.That(dark[0] + dark[^1], Is.EqualTo(299).Within(3), "in the middle");
    }

    /// <summary>A page has a transparency group only when something on it blends, also when that is known only after the page was written.</summary>
    [Test]
    public void OnlyBlendingNeedsAGroup([Values] bool isLate, [Values] bool blends, [Values] bool isInside, [Values(1, 4)] int threads)
    {
        var pdf = TestData.Pdf(pdf =>
        {
            var inner = pdf.CreateTemplate();
            var other = pdf.CreateTemplate();
            var outer = pdf.CreateTemplate();
            var shown = isInside ? outer : inner;

            if (!isLate)
                Fill();

            for (var i = 0; i < 2; i++)
            {
                var page = pdf.BeginPage(300, 200);
                page.FillRectangle(0, 0, 100, 100, PdfColor.FromRgb(255, 255, 0));
                page.DrawTemplate(i == 0 ? shown : other, 50, 50);
                page.Finish();
            }

            if (isLate)
                Fill();

            // The one that blends comes last, so that the others have to learn it.
            void Fill()
            {
                outer.Content.DrawTemplate(inner, 0, 0);
                outer.Finish();
                other.Finish();
                inner.Content.DrawPath(new PdfPath().AddRectangle(0, 0, 100, 100), new PdfFill(PdfColor.FromRgb(0, 255, 255), blends ? PdfBlendMode.Multiply : PdfBlendMode.Normal), default);
                inner.Finish();
            }
        }, new PdfWriterOptions { MaxParallelism = threads });

        var groups = Groups(pdf);
        Assert.That(groups[0], Is.EqualTo(blends));

        // The second page is the only one that may say more than it must: when it was written, nobody knew.
        Assert.That(groups[1], Is.EqualTo(blends && isLate));
        var picture = Mutool.Draw(pdf)[0];
        Assert.That((picture[70, 70], picture[120, 120]), Is.EqualTo((blends ? ((byte)0, (byte)255, (byte)0) : ((byte)0, (byte)255, (byte)255), ((byte)0, (byte)255, (byte)255))));
    }

    /// <summary>For each page, whether it has a group.</summary>
    private static bool[] Groups(byte[] pdf)
    {
        var text = System.Text.Encoding.Latin1.GetString(pdf);
        return [.. System.Text.RegularExpressions.Regex.Matches(text, "<</Type/Page/.*").Select(page =>
        {
            var match = System.Text.RegularExpressions.Regex.Match(page.Value, @"/Group( (\d+) 0 R|<</S/Transparency/CS/DeviceRGB>>)");
            return match.Success && (match.Groups[2].Value is "" ||
                System.Text.RegularExpressions.Regex.Match(text, $@"\n{match.Groups[2].Value} 0 obj\n(.*)\n").Groups[1].Value switch
                {
                    "null" => false,
                    "<</S/Transparency/CS/DeviceRGB>>" => true,
                    var other => throw new FormatException(other),
                });
        })];
    }

    /// <summary>So that a document can have thousands of them.</summary>
    [Test]
    public void ATemplateTakesNoRecordingBeforeItIsUsed()
    {
        using var pdf = new PdfWriter(Stream.Null);
        var templates = Enumerable.Range(0, 1000).Select(_ => pdf.CreateTemplate()).ToArray();
        var canvases = (System.Collections.ICollection)typeof(Document).GetField("canvases", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(templates[0].Document)!;
        Assert.That(canvases, Is.Empty);
        Assert.That(templates[5].Content, Is.SameAs(templates[5].Content));
        Assert.That(canvases, Has.Count.EqualTo(1));
        pdf.Dispose();
        Assert.That(() => templates[5].Content.Save(), Throws.InstanceOf<ObjectDisposedException>());
        Assert.That(() => templates[6].Content, Throws.InstanceOf<ObjectDisposedException>());
    }

    /// <summary>Only a template that a page in the file shows must be filled.</summary>
    [Test]
    public void TemplatesThatNothingShows()
    {
        TestData.Pdf(pdf =>
        {
            var template = pdf.CreateTemplate();
            var inner = pdf.CreateTemplate();
            var outer = pdf.CreateTemplate();
            outer.Content.DrawTemplate(inner, 0, 0);
            var page = pdf.BeginPage(300, 200);
            var mark = page.Mark();
            page.DrawTemplate(template, 0, 0);
            page.RollBack(mark);
            page.Finish();
            var discarded = pdf.BeginPage(300, 200);
            discarded.DrawTemplate(template, 0, 0);
            discarded.Discard();

            // One that is filled shows the other.
            var last = pdf.BeginPage(300, 200);
            last.DrawTemplate(outer, 0, 0);
            last.Finish();
            Assert.That(pdf.Finish, Throws.InvalidOperationException);
            outer.Finish();
            Assert.That(pdf.Finish, Throws.InvalidOperationException);
            inner.Finish();
        });
    }

    [Test]
    public void EightInsideEachOther([Values(1, 4)] int threads)
    {
        PdfTemplate[] Make(PdfWriter pdf, int count)
        {
            var templates = Enumerable.Range(0, count).Select(_ => pdf.CreateTemplate()).ToArray();
            var page = pdf.BeginPage(300, 200);
            page.DrawTemplate(templates[^1], 5, 5);
            page.Finish();

            for (var i = count - 1; i >= 0; i--)
            {
                templates[i].Content.FillRectangle(0, 0, 5, 5, PdfColor.Black);

                if (i > 0)
                    templates[i].Content.DrawTemplate(templates[i - 1], 10, 10);

                templates[i].Finish();
            }

            return templates;
        }

        var options = new PdfWriterOptions { MaxParallelism = threads };
        var picture = Mutool.Draw(TestData.Pdf(pdf => Make(pdf, 8), options))[0];
        Assert.That(Enumerable.Range(0, 9).Select(i => picture[7 + 10 * i, 7 + 10 * i].R), Is.EqualTo(new byte[] { 0, 0, 0, 0, 0, 0, 0, 0, 255 }));

        using var refused = new PdfWriter(Stream.Null, options);
        Assert.That(() => Make(refused, 9), Throws.InvalidOperationException.With.Message.StartWith("More than 8 templates"));
    }

    /// <summary>A page of another file has links of its own, which only the engine knows.</summary>
    [Test]
    public void APdfPageWithLinksIsRefused()
    {
        var inner = TestData.Page(page => page.LinkToUri(new PdfRect(0, 0, 10, 10), "https://example.com/"));
        using var pdf = new PdfWriter(Stream.Null);
        var template = pdf.CreateTemplate();
        template.Content.DrawImage(pdf.AddPdfPage(inner), 0, 0, 10, 10);
        Assert.That(template.Finish, Throws.InstanceOf<PdfException>().With.Message.StartWith("A template was refused"));
    }

    /// <summary>While the writer is in use, the template cannot be finished. The next try must not draw the block a second time.</summary>
    [Test]
    public void FinishWithABlockCanBeTriedAgain()
    {
        PdfTemplate? template = null;
        PdfBlock? block = null;
        var output = new CallingStream();
        using var pdf = new PdfWriter(output);
        template = pdf.CreateTemplate();
        block = pdf.CreateBlock();
        block.DrawText(TestData.Regular, 12, 0, 0, "once", PdfColor.Black);
        var refused = 0;
        output.OnWrite = () =>
        {
            if (refused++ == 0)
                Assert.That(() => template.Finish(block), Throws.InvalidOperationException);
        };
        var page = pdf.BeginPage(300, 200);
        page.DrawTemplate(template, 10, 50);
        page.Finish();
        Assert.That(template.Content.IsEmpty);
        template.Finish(block);
        pdf.Finish();
        Assert.That(Mutool.Text(output.ToArray()), Is.EqualTo("once"));
    }

    private sealed class CallingStream : MemoryStream
    {
        public Action? OnWrite;

        public override void Write(byte[] buffer, int offset, int count)
        {
            OnWrite?.Invoke();
            base.Write(buffer, offset, count);
        }
    }

    /// <summary>With fonts and images, which have other numbers in the engine of each page, and with one that is filled late.</summary>
    [Test]
    public void TheRendererAddsWhatThePageShows()
    {
        using var renderer = new PageRenderer();
        var image = renderer.AddImage([255, 0, 0, 255], 1, 1);
        var templates = Enumerable.Range(0, 5).Select(_ => renderer.CreateTemplate()).ToArray();
        templates[1].Content.DrawImage(image, 0, 0, 10, 10);
        templates[1].Finish();
        templates[3].Content.DrawTemplate(templates[1], 10, 0);
        templates[3].Content.DrawText(TestData.Bold, 12, 0, 10, "I", PdfColor.Black);
        templates[3].Finish();
        byte[]? first = null;

        for (var i = 0; i < 3; i++)
        {
            var page = renderer.BeginPage(40, 20);

            // Other fonts first, so that the numbers differ.
            if (i == 1)
                page.DrawText(TestData.Regular, 12, -100, 0, "x", PdfColor.Black);

            page.DrawTemplate(templates[3], 5, 5);
            page.DrawTemplate(templates[3], 5, 5);
            var pixels = new byte[40 * 20 * 4];

            if (i == 2)
            {
                page.DrawTemplate(templates[4], 0, 0);
                Assert.That(() => renderer.Render(page, pixels, 40, 20, 1), Throws.InvalidOperationException, "it is not filled");
                templates[4].Finish();
            }

            renderer.Render(page, pixels, 40, 20, 1);
            first ??= pixels;
            Assert.That(pixels, Is.EqualTo(first));
        }

        Assert.That(BitConverter.ToUInt32(first!, (10 * 40 + 20) * 4), Is.EqualTo(0xFF0000FF));
        Assert.That(first!.Where((_, i) => i % 4 == 3 && i / 4 % 40 < 12), Has.Some.Not.Zero, "the letter");
    }

    /// <summary>Four times as many on a page take about four times as long, not sixteen times.</summary>
    [Test]
    public void ManyDifferentTemplatesOnOnePage()
    {
        double Measure(int count)
        {
            using var pdf = new PdfWriter(Stream.Null);
            var page = pdf.BeginPage(500, 500);

            for (var i = 0; i < count; i++)
            {
                var template = pdf.CreateTemplate();
                page.DrawTemplate(template, i, 0);
                template.Finish();
            }

            var watch = System.Diagnostics.Stopwatch.StartNew();
            page.Finish();
            return watch.Elapsed.TotalMilliseconds;
        }

        Measure(1000);

        // The best of some tries, because other programs run too.
        var ratios = Enumerable.Range(0, 5).Select(_ => (Few: Measure(10_000), Many: Measure(40_000))).ToArray();
        var ratio = ratios.Min(x => x.Many) / ratios.Min(x => x.Few);
        TestContext.WriteLine($"{ratios.Min(x => x.Few):0.0} and {ratios.Min(x => x.Many):0.0} ms");
        Assert.That(ratio, Is.LessThan(9));
    }
}
