using System.IO.Compression;

namespace Clef.Pdf.Tests;

public class RendererTests
{
    [Test]
    public void APictureHasTheColorsOfThePage()
    {
        using var renderer = new PageRenderer();
        var image = renderer.AddImage(TestData.Png(2, 1, (x, _) => x == 0 ? 0xFF0000FFu : 0xFFFF0000u));
        var page = renderer.BeginPage(40, 20);
        page.FillRectangle(0, 0, 10, 20, PdfColor.FromRgb(0, 255, 0));
        page.DrawImage(image, 20, 0, 20, 20);
        var pixels = new byte[80 * 40 * 4];
        renderer.Render(page, pixels, 80, 40, 2);
        Assert.That(At(5, 5), Is.EqualTo(0xFF00FF00));
        Assert.That(At(30, 5), Is.Zero, "the page itself is transparent");
        Assert.That(At(45, 5), Is.EqualTo(0xFF0000FF));
        Assert.That(At(75, 5), Is.EqualTo(0xFFFF0000));

        // Again, smaller, on white, with gaps between the rows that stay as they are.
        var small = new byte[20 * 10 * 4 + 10 * 8];
        small.AsSpan().Fill(7);
        renderer.Render(page, small, 20, 10, .5f, PdfColor.White, 88);
        Assert.That(BitConverter.ToUInt32(small, 88 * 5 + 4 * 7), Is.EqualTo(0xFFFFFFFF));
        Assert.That(small.AsSpan(80, 8).ToArray(), Is.All.EqualTo(7));
        Assert.That(() => page.FillRectangle(0, 0, 1, 1, PdfColor.Black), Throws.InvalidOperationException);

        uint At(int x, int y) => BitConverter.ToUInt32(pixels, (y * 80 + x) * 4);
    }

    /// <summary>The own renderer and mutool agree about a page with everything on it.</summary>
    [Test]
    public void ItLooksLikeTheFile()
    {
        void Draw(PdfPage page, PdfImage image)
        {
            page.DrawText(TestData.Regular, 40, 10, 60, "Hamburg", PdfColor.Black);
            page.DrawImage(image, 10, 80, 60, 60);
            page.FillPath(new PdfPath().AddEllipse(100, 80, 80, 80), PdfGradient.Linear(new(100, 80), new(180, 80), PdfColor.FromRgb(255, 0, 0), PdfColor.FromRgb(0, 0, 255)));
            page.BeginLayer(.5f);
            page.FillRectangle(200, 80, 50, 80, PdfColor.Black);
            page.EndLayer();
        }

        var png = TestData.Png(4, 4, (x, y) => 0xFF000000 | (uint)(x * 60 | y * 80 << 8));
        var file = Mutool.Draw(TestData.Pdf(pdf =>
        {
            var page = pdf.BeginPage(300, 200);
            Draw(page, pdf.AddImage(png));
            page.Finish();
        }))[0];
        using var renderer = new PageRenderer();
        var page = renderer.BeginPage(300, 200);
        Draw(page, renderer.AddImage(png));
        var pixels = new byte[300 * 200 * 4];
        renderer.Render(page, pixels, 300, 200, 1, PdfColor.White);
        var different = Enumerable.Range(0, 300 * 200).Count(i => Math.Abs(pixels[4 * i] - file.Rgb[3 * i]) > 80 || Math.Abs(pixels[4 * i + 2] - file.Rgb[3 * i + 2]) > 80);
        Assert.That(different, Is.LessThan(300));
    }

    [Test]
    public void Png()
    {
        using var renderer = new PageRenderer();
        var page = renderer.BeginPage(100, 50);
        page.FillRectangle(0, 0, 100, 50, PdfColor.FromRgb(1, 2, 3));
        var output = new MemoryStream();
        renderer.RenderPng(page, output, .1f);
        var png = output.ToArray();
        Assert.That(PdfImageInfo.TryRead(png, out var info));
        Assert.That((info.Format, info.PixelWidth, info.PixelHeight), Is.EqualTo((PdfImageFormat.Png, 10, 5)));
    }

    /// <summary>The size counts when the page is drawn as a picture for the first time.</summary>
    [Test]
    public void APageGetsItsSizeAtTheEnd()
    {
        using var renderer = new PageRenderer();
        var page = renderer.BeginPage(1, 1);
        page.FillRectangle(5, 15, 5, 5, PdfColor.Black);
        (page.Width, page.Height) = (10, 20);
        var output = new MemoryStream();
        renderer.RenderPng(page, output, 1, PdfColor.White);
        Assert.That(PdfImageInfo.TryRead(output.ToArray(), out var info));
        Assert.That((info.PixelWidth, info.PixelHeight), Is.EqualTo((10, 20)));
        var pixels = new byte[10 * 20 * 4];
        renderer.Render(page, pixels, 10, 20, 1, PdfColor.White);
        Assert.That((pixels[(17 * 10 + 7) * 4], pixels[(12 * 10 + 7) * 4]), Is.EqualTo(((byte)0, (byte)255)));
        Assert.That(() => page.Height = 30, Throws.InvalidOperationException);
    }

    [Test]
    public void OnePageAtATime()
    {
        var renderer = new PageRenderer();
        var first = renderer.BeginPage(10, 10);
        Assert.That(() => renderer.BeginPage(10, 10), Throws.InvalidOperationException);
        Assert.That(first.Finish, Throws.InvalidOperationException);
        renderer.RenderPng(first, new MemoryStream(), 1);
        var second = renderer.BeginPage(10, 10);
        Assert.That(() => renderer.RenderPng(first, new MemoryStream(), 1), Throws.InvalidOperationException);
        second.Discard();
        Assert.That(() => renderer.RenderPng(second, new MemoryStream(), 1), Throws.InstanceOf<ObjectDisposedException>());
        var third = renderer.BeginPage(10, 10);
        Assert.That(() => renderer.Render(third, new byte[10], 10, 10, 1), Throws.ArgumentException);
        Assert.That(() => renderer.Render(third, new byte[400], 10, 10, 0), Throws.InstanceOf<ArgumentException>());
        renderer.Render(third, new byte[400], 10, 10, 1);
        renderer.Dispose();
        renderer.Dispose();
        Assert.That(() => renderer.BeginPage(10, 10), Throws.InstanceOf<ObjectDisposedException>());
        Assert.That(() => renderer.RenderPng(third, new MemoryStream(), 1), Throws.InstanceOf<ObjectDisposedException>());
    }

    [Test]
    public void ManyPagesWithTheSameParts()
    {
        using var renderer = new PageRenderer();
        using var block = renderer.CreateBlock();
        block.DrawText(TestData.Regular, 12, 0, 20, "logo", PdfColor.Black);
        byte[]? first = null;

        for (var i = 0; i < 20; i++)
        {
            var page = renderer.BeginPage(50, 30);
            page.DrawBlock(block, 5, 5);
            var pixels = new byte[50 * 30 * 4];
            renderer.Render(page, pixels, 50, 30, 1);
            first ??= pixels;
            Assert.That(pixels, Is.EqualTo(first));
        }

        Assert.That(first, Has.Some.Not.Zero);
    }

    /// <summary>The picture goes into the memory of the caller and nowhere else.</summary>
    [Test]
    public void NothingOutsideOfThePictureIsTouched()
    {
        using var renderer = new PageRenderer();
        var page = renderer.BeginPage(10, 10);
        page.FillRectangle(0, 0, 10, 10, PdfColor.White);
        var memory = new byte[1000];
        memory.AsSpan().Fill(7);
        renderer.Render(page, memory.AsSpan(100, 9 * 60 + 40), 10, 10, 1, stride: 60);

        for (var i = 0; i < memory.Length; i++)
        {
            var isPixel = i >= 100 && (i - 100) / 60 < 10 && (i - 100) % 60 < 40;
            Assert.That(memory[i], Is.EqualTo(isPixel ? 255 : 7), $"{i}");
        }
    }

    [Test]
    public void ThePngFileHasTheSamePixels()
    {
        using var renderer = new PageRenderer();

        void Draw(PdfPage x)
        {
            x.DrawText(TestData.Regular, 30, 2, 30, "Ag", PdfColor.FromRgb(200, 0, 0));
            x.FillRectangle(10, 30, 20, 10, PdfColor.FromRgba(0, 0, 255, 100));
        }

        foreach (var background in new[] { default, PdfColor.White })
        {
            var page = renderer.BeginPage(50, 40);
            Draw(page);
            var direct = new byte[100 * 80 * 4];
            renderer.Render(page, direct, 100, 80, 2, background);
            var output = new MemoryStream();
            renderer.RenderPng(page, output, 2, background);

            // Read by the decoder, and drawn on a page pixel by pixel.
            Assert.That(PdfImageInfo.TryRead(output.ToArray(), out var info));
            Assert.That((info.PixelWidth, info.PixelHeight, info.HasAlpha), Is.EqualTo((100, 80, background == default)));
            var again = renderer.BeginPage(100, 80);
            again.DrawImage(renderer.AddImage(output.ToArray()), 0, 0, 100, 80);
            var copy = new byte[direct.Length];
            renderer.Render(again, copy, 100, 80, 1);

            // Drawing it again rounds the colors to steps of 1 / alpha.
            Assert.That(Enumerable.Range(0, direct.Length).Where(i => i % 4 == 3).Count(i => Math.Abs(direct[i] - copy[i]) > 1), Is.Zero, "alpha");
            Assert.That(Enumerable.Range(0, direct.Length).Count(i => Math.Abs(direct[i] - copy[i]) * direct[i | 3] > 2 * 255), Is.Zero, "colors");
        }
    }

    /// <summary>The renderer can go on after each of them.</summary>
    [Test]
    public void WhatCannotBeDrawn()
    {
        using var renderer = new PageRenderer();
        var page = renderer.BeginPage(20_000, 20_000);
        Assert.That(() => renderer.RenderPng(page, Stream.Null, 10), Throws.InstanceOf<PdfException>().With.Property("Error").EqualTo(PdfError.TooLarge));
        renderer.RenderPng(page, Stream.Null, .001f);

        var deep = renderer.BeginPage(10, 10);

        for (var i = 0; i < 7; i++)
            deep.BeginLayer(.9f);

        deep.FillRectangle(0, 0, 5, 5, PdfColor.Black);

        for (var i = 0; i < 7; i++)
            deep.EndLayer();

        Assert.That(() => renderer.RenderPng(deep, Stream.Null, 1), Throws.InstanceOf<PdfException>().With.Message.StartWith("The page was refused"));

        // Its header is good.
        var damaged = TestData.ImageFile("lossless-61x47.webp")[..40];
        var image = renderer.AddImage(damaged);
        var third = renderer.BeginPage(10, 10);
        third.DrawImage(image, 0, 0, 10, 10);
        Assert.That(() => renderer.RenderPng(third, Stream.Null, 1), Throws.InstanceOf<PdfException>().With.Property("Error").EqualTo(PdfError.InvalidData));
        Assert.That(() => renderer.AddImage(new byte[4 * 16385], 16385, 1), Throws.InstanceOf<PdfException>().With.Property("Error").EqualTo(PdfError.TooLarge));
        renderer.RenderPng(renderer.BeginPage(10, 10), Stream.Null, 1);
    }

    /// <summary>The engine cannot draw them as they are, so they are decoded first.</summary>
    [Test]
    public void ProgressiveJpegFiles()
    {
        using var renderer = new PageRenderer();
        var pictures = new[] { "size-130x9.jpg", "size-130x9-progressive.jpg" }.Select(name =>
        {
            var page = renderer.BeginPage(130, 9);
            page.DrawImage(renderer.AddImage(TestData.ImageFile(name)), 0, 0, 130, 9);
            var pixels = new byte[130 * 9 * 4];
            renderer.Render(page, pixels, 130, 9, 1);
            return pixels;
        }).ToArray();
        Assert.That(pictures[0].Zip(pictures[1], (a, b) => Math.Abs(a - b)).Average(), Is.LessThan(12));
        Assert.That(pictures[0].Distinct().Count(), Is.GreaterThan(20));
    }

    /// <summary>The caller chooses the size, whatever the page has.</summary>
    [Test]
    public void PngInAnExactSize()
    {
        using var renderer = new PageRenderer();
        var page = renderer.BeginPage(59.54f, 84.2f);
        page.FillRectangle(0, 0, page.Width, page.Height, PdfColor.Black);

        foreach (var (width, height, scale) in new[] { (59, 84, 1f), (238, 336, 4f), (70, 84, 1f) })
        {
            var output = new MemoryStream();
            renderer.RenderPng(page, output, width, height, scale, PdfColor.White);
            var pixels = PdfPixels.Decode(output.ToArray(), out var w, out var h);
            Assert.That((w, h), Is.EqualTo((width, height)));
            Assert.That((pixels[4 * (width * (height / 2) + 58)], pixels[4 * (width * (height / 2) + width - 1)]), Is.EqualTo(((byte)0, width == 70 ? (byte)255 : (byte)0)));
        }

        Assert.That(() => renderer.RenderPng(page, Stream.Null, 0, 10, 1), Throws.InstanceOf<ArgumentException>());
        Assert.That(() => renderer.RenderPng(page, Stream.Null, 1 << 17, 1 << 17, 1), Throws.InstanceOf<PdfException>().With.Property("Error").EqualTo(PdfError.TooLarge));
    }

    /// <summary>The engine that failed is gone, and the next one draws the same page.</summary>
    [Test]
    public void AfterAPictureThatWasTooLarge()
    {
        using var renderer = new PageRenderer();
        var image = renderer.AddImage(TestData.Png(1, 1, (_, _) => 0xFF0000FF));
        var template = renderer.CreateTemplate();
        template.Content.DrawImage(image, 0, 0, 5, 10);
        template.Finish();
        var page = renderer.BeginPage(10, 10);
        page.DrawTemplate(template, 0, 0);
        page.DrawText(TestData.Regular, 10, 5, 10, "I", PdfColor.Black);
        var before = new byte[400];
        renderer.Render(page, before, 10, 10, 1);

        try
        {
            // 2 GB of pixels, with memory for the file on top. Works where there is enough of it.
            renderer.RenderPng(page, Stream.Null, 23000, 23000, 1);
        }
        catch (PdfException exception)
        {
            Assert.That(exception.Error, Is.AnyOf(PdfError.TooLarge, PdfError.OutOfMemory));
        }

        var after = new byte[400];
        renderer.Render(page, after, 10, 10, 1);
        Assert.That(after, Is.EqualTo(before));
        Assert.That(before[4 * 52], Is.EqualTo(255));
    }

    [Test]
    public void ImagesCanBeRemoved()
    {
        using var renderer = new PageRenderer();
        var kept = renderer.AddImage(TestData.Png(1, 1, (_, _) => 0xFF00FF00));

        // A new photo on each page: 400 MB if all of them stayed.
        for (var i = 0; i < 100; i++)
        {
            var image = renderer.AddImage(new byte[4 << 20], 1024, 1024);
            var page = renderer.BeginPage(10, 10);
            page.DrawImage(image, 0, 0, 10, 10);
            page.DrawImage(kept, 0, 0, 10, 10);
            renderer.Render(page, new byte[400], 10, 10, 1);
            renderer.RemoveImage(image);
            renderer.RemoveImage(image);
            Assert.That(() => page.DrawImage(image, 0, 0, 1, 1), Throws.InstanceOf<InvalidOperationException>());
        }

        Assert.That(Clef.Pdf.Native.MemoryWatch.Used >> 20, Is.LessThan(100));
        var last = renderer.AddImage(new byte[4], 1, 1);
        var block = renderer.CreateBlock();
        block.DrawImage(last, 0, 0, 1, 1);
        renderer.RemoveImage(last);
        var next = renderer.BeginPage(10, 10);
        Assert.That(() => next.DrawImage(last, 0, 0, 1, 1), Throws.InstanceOf<ObjectDisposedException>());
        next.DrawBlock(block, 0, 0);
        Assert.That(() => renderer.Render(next, new byte[400], 10, 10, 1), Throws.InvalidOperationException);
        next = renderer.BeginPage(10, 10);
        next.DrawImage(kept, 0, 0, 10, 10);
        var pixels = new byte[400];
        renderer.Render(next, pixels, 10, 10, 1);
        Assert.That(pixels[1], Is.EqualTo(255));

        using var other = new PageRenderer();
        Assert.That(() => other.RemoveImage(kept), Throws.ArgumentException);
        Assert.That(() => other.RemoveImage(null!), Throws.ArgumentNullException);
    }

    /// <summary>Only the letters that a page shows go into a picture, also when the font is a large one.</summary>
    [Test]
    public void LettersOfSeveralPagesAndTemplates()
    {
        using var renderer = new PageRenderer();
        using var own = new PageRenderer();

        foreach (var text in new[] { "abc", "xyz", "abcxyz" })
        {
            var pictures = new[] { renderer, own }.Select((x, i) =>
            {
                var template = x.CreateTemplate();
                template.Content.DrawText(TestData.Regular, 12, 0, 12, text, PdfColor.Black);
                template.Finish();
                var page = x.BeginPage(60, 40);
                page.DrawTemplate(template, 0, 0);
                page.DrawText(TestData.Bold, 12, 0, 30, text.ToUpperInvariant(), PdfColor.Black);
                var pixels = new byte[60 * 40 * 4];
                x.Render(page, pixels, 60, 40, 1);
                return pixels;
            }).ToArray();
            Assert.That(pictures[0], Is.EqualTo(pictures[1]));
            Assert.That(pictures[0].Count(x => x != 0), Is.GreaterThan(200));
        }
    }
}
