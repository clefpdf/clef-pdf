using Clef.Pdf.Native;

namespace Clef.Pdf.Tests;

/// <summary>What goes wrong in one call is said by that call, and the document goes on.</summary>
public class FailureTests
{
    private static int PageCount(byte[] pdf) => new PdfReader(pdf).PageNumbers.Count();

    [Test]
    public void TheLibraryWorksHere()
    {
        PdfLibrary.Load();
        Assert.That(PdfLibrary.Load, Throws.Nothing, "again");
    }

    /// <summary>The engine reads more of a font than the calls for shaping do, and it gets the font only when a page is finished.</summary>
    [Test]
    public void ADamagedFontIsRefusedByTheFirstText([Values(1, 4)] int threads)
    {
        var file = TestData.FontFile("Lato-Regular.ttf");
        var (refusedByOpen, refusedByText, fine) = (0, 0, 0);

        for (var i = 1; i <= 80; i++)
        {
            PdfFont font;

            try
            {
                font = PdfFont.Open(file.AsSpan(0, (int)((long)file.Length * i / 80)));
            }
            catch (PdfException exception)
            {
                Assert.That(exception.Error, Is.EqualTo(PdfError.InvalidData));
                refusedByOpen++;
                continue;
            }

            var pdf = TestData.Pdf(pdf =>
            {
                var page = pdf.BeginPage(300, 100);
                page.DrawText(TestData.Regular, 12, 10, 20, "before", PdfColor.Black);

                if (font.CanEmbed)
                {
                    page.DrawText(font, 12, 10, 40, "text", PdfColor.Black);
                    fine++;
                }
                else
                {
                    for (var k = 0; k < 2; k++)
                        Assert.That(() => page.DrawText(font, 12, 10, 40, "text", PdfColor.Black), Throws.InstanceOf<PdfException>().With.Property("Error").AnyOf(PdfError.InvalidData, PdfError.NotSupported));

                    refusedByText++;
                }

                page.Finish();
                pdf.BeginPage(300, 100).Finish();
            }, new PdfWriterOptions { MaxParallelism = threads });
            Assert.That(PageCount(pdf), Is.EqualTo(2));
            font.Dispose();
        }

        TestContext.Out.WriteLine($"{refusedByOpen} refused by Open, {refusedByText} by DrawText, {fine} fine");
        Assert.That(refusedByText, Is.GreaterThan(10));
        Assert.That(fine, Is.GreaterThan(0));
    }

    /// <summary>Refused before it is read, so the test needs no memory for it.</summary>
    [Test]
    public void ATextThatIsTooLong()
    {
        using var shaper = new TextShaper();
        var letter = 'a';
        var e = Assert.Throws<PdfException>(() => shaper.Shape(TestData.Regular, System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref letter, 0x10000000)));
        Assert.That(e!.Error, Is.EqualTo(PdfError.TooLarge));
    }

    /// <summary>What HarfBuzz makes of this font is refused by the engine, which has accepted the font before. Then the file gets all of it.</summary>
    [Test]
    public void ADamagedFontDoesNotEndTheDocument()
    {
        var file = TestData.FontFile("Lato-Regular.ttf");
        file[FontTests.Place(file, "head") + 51] = 0xFF; // the format of loca, 0 or 1
        using var font = PdfFont.Open(file);
        Assert.That(font.CanEmbed);
        Assert.That(PageCount(TestData.Page(page => page.DrawText(font, 12, 10, 40, "text", PdfColor.Black))), Is.EqualTo(1));

        using var renderer = new PageRenderer();
        var picture = renderer.BeginPage(50, 50);
        picture.DrawText(font, 12, 10, 40, "text", PdfColor.Black);
        Assert.That(() => renderer.Render(picture, new byte[50 * 50 * 4], 50, 50, 1), Throws.Nothing);
    }

    [Test]
    public void ATemplateUsedForTheFirstTimeWhileTheDocumentIsDisposed()
    {
        for (var i = 0; i < 1500; i++)
        {
            var output = new MemoryStream();
            var pdf = new PdfWriter(output, leaveOpen: false);
            var template = pdf.CreateTemplate();
            using var ready = new Barrier(2);
            var other = Task.Run(() =>
            {
                ready.SignalAndWait();

                try
                {
                    template.Content.FillRectangle(0, 0, 1, 1, PdfColor.Black);
                }
                catch (ObjectDisposedException)
                {
                }
            });
            ready.SignalAndWait();
            pdf.Dispose();
            other.GetAwaiter().GetResult();
            Assert.That(output.CanWrite, Is.False);
        }
    }

    [Test]
    public void ABlockGetsNewFontsWhileTheDocumentIsFinished()
    {
        var fonts = Enumerable.Range(0, 60).Select(_ => TestData.Font("Lato-Regular.ttf")).ToArray();
        Assert.That(fonts.All(x => x.CanEmbed));

        for (var i = 0; i < 40; i++)
        {
            using var pdf = new PdfWriter(Stream.Null);
            using var block = pdf.CreateBlock();
            var page = pdf.BeginPage(300, 100);

            for (var k = 0; k < 30; k++)
                page.DrawText(fonts[k], 12, 10, 20, "text", PdfColor.Black);

            page.Finish();
            using var ready = new Barrier(2);
            var other = Task.Run(() =>
            {
                ready.SignalAndWait();

                try
                {
                    for (var k = 30; k < 60; k++)
                        block.DrawText(fonts[k], 12, 10, 20, "text", PdfColor.Black);
                }
                catch (ObjectDisposedException)
                {
                }
            });
            ready.SignalAndWait();
            pdf.Finish();
            other.GetAwaiter().GetResult();
        }

        foreach (var font in fonts)
            font.Dispose();
    }

    [Test]
    public void ABlockBringsNoTemplateIntoItself([Values(1, 4)] int threads)
    {
        var pdf = TestData.Pdf(pdf =>
        {
            var (first, second) = (pdf.CreateTemplate(), pdf.CreateTemplate());
            using var block = pdf.CreateBlock();
            var mark = block.Mark();
            block.DrawTemplate(second, 0, 0);
            Assert.That(() => second.Content.DrawBlock(block, 0, 0), Throws.ArgumentException);
            Assert.That(() => first.Content.DrawBlock(block, 0, 0), Throws.ArgumentException);
            using var outer = pdf.CreateBlock();
            outer.DrawBlock(block, 5, 5);
            Assert.That(() => first.Finish(outer), Throws.ArgumentException);
            block.RollBack(mark);
            block.DrawTemplate(first, 0, 0);
            second.Finish(block);
            first.Finish();
            var page = pdf.BeginPage(100, 100);
            page.DrawTemplate(second, 0, 0);
            page.Finish();
        }, new PdfWriterOptions { MaxParallelism = threads });
        Assert.That(PageCount(pdf), Is.EqualTo(1));
    }

    [Test]
    public void EightTemplatesInsideEachOther([Values(1, 4)] int threads, [Values] bool innerFirst)
    {
        var pdf = TestData.Pdf(pdf =>
        {
            var templates = Enumerable.Range(0, 9).Select(_ => pdf.CreateTemplate()).ToArray();
            var empty = templates.Select(x => x.Content.Mark()).ToArray();

            for (var i = 1; i < 9; i++)
                templates[i].Content.DrawTemplate(templates[i - 1], 0, 0);

            // From the outside, the limit is passed by the last but one: it shows one more.
            var refused = innerFirst ? 8 : 1;

            foreach (var i in innerFirst ? Enumerable.Range(0, 9) : Enumerable.Range(0, 9).Reverse())
            {
                if (i == refused)
                {
                    Assert.That(templates[i].Finish, Throws.InvalidOperationException);
                    Assert.That(templates[i].Finish, Throws.InvalidOperationException, "and again");
                    templates[i].Content.RollBack(empty[i]);
                }

                templates[i].Finish();
            }

            var page = pdf.BeginPage(100, 100);
            page.DrawTemplate(templates[7], 0, 0);
            page.DrawTemplate(templates[8], 0, 0);
            page.Finish();
        }, new PdfWriterOptions { MaxParallelism = threads });
        Assert.That(PageCount(pdf), Is.EqualTo(1));
    }

    [Test]
    public void AHugeSizeIsRefusedByTheText()
    {
        var pdf = TestData.Page(page =>
        {
            Assert.That(() => page.DrawText(TestData.Regular, 1e38f, 0, 0, "Hello world", PdfColor.Black), Throws.ArgumentException);
            Assert.That(() =>
            {
                using var shaper = new TextShaper();
                var text = shaper.Shape(TestData.Regular, "Hello world");
                page.DrawGlyphs(text, 0, text.Count, 3e38f, 0, 0, PdfColor.Black);
            }, Throws.ArgumentException);
            page.DrawText(TestData.Regular, 1e19f, 0, 0, "Hello world", PdfColor.Black);
            page.DrawText(TestData.Regular, 1e37f, 0, 0, "Hello world", PdfColor.Black);
        });
        Assert.That(PageCount(pdf), Is.EqualTo(1));
    }

    /// <summary>The garbage collector does not see their native memory by itself.</summary>
    [Test]
    public void ForgottenDocumentsAreCollected()
    {
        long most = 0;

        for (var i = 0; i < 4000; i++)
        {
            Forget();
            most = Math.Max(most, MemoryWatch.Used);
        }

        TestContext.Out.WriteLine($"{most >> 20} MB at most");
        Assert.That(most, Is.LessThan(2L << 30), "8000 MB without");

        static void Forget()
        {
            var pdf = new PdfWriter(Stream.Null);
            var page = pdf.BeginPage(300, 100);
            page.DrawText(TestData.Regular, 12, 10, 20, "text", PdfColor.Black);
            page.Finish();
        }
    }
}
