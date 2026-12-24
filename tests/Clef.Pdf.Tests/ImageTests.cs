namespace Clef.Pdf.Tests;

public class ImageTests
{
    private static uint Pixel(int x, int y) => 0xFF000000 | (uint)(x * 60 | y * 80 << 8);

    private static Mutool.Picture Show(Func<PdfWriter, PdfImage> add, Action<PdfImage>? check = null) => Mutool.Draw(TestData.Pdf(pdf =>
    {
        var image = add(pdf);
        check?.Invoke(image);
        var page = pdf.BeginPage(40, 40);
        page.DrawImage(image, 0, 0, 40, 40);
        page.Finish();
    }))[0];

    private static void CheckPixels(Mutool.Picture picture)
    {
        for (var y = 0; y < 4; y++)
        {
            for (var x = 0; x < 4; x++)
                Assert.That(picture[x * 10 + 5, y * 10 + 5], Is.EqualTo(((byte)(x * 60), (byte)(y * 80), (byte)0)), $"{x}, {y}");
        }
    }

    [Test]
    public void PngAndPixels()
    {
        var png = TestData.Png(4, 4, Pixel);
        CheckPixels(Show(pdf => pdf.AddImage(png), image => Assert.That((image.PixelWidth, image.PixelHeight, image.Orientation, image.Width), Is.EqualTo((4, 4, 1, 4f)))));

        // Rows with gaps, and without one after the last row.
        var pixels = new byte[3 * 20 + 16];

        for (var y = 0; y < 4; y++)
        {
            for (var x = 0; x < 4; x++)
                BitConverter.TryWriteBytes(pixels.AsSpan(y * 20 + x * 4), Pixel(x, y));
        }

        CheckPixels(Show(pdf => pdf.AddImage(pixels, 4, 4, 20)));
    }

    [Test]
    public void Jpeg()
    {
        var file = TestData.ImageFile("mixed.jpg");
        Assert.That(PdfImageInfo.TryRead(file, out var info));
        Assert.That((info.Format, info.CanEmbed), Is.EqualTo((PdfImageFormat.Jpeg, true)));
        var pdf = TestData.Pdf(pdf =>
        {
            var image = pdf.AddImage(file);
            Assert.That((image.PixelWidth, image.PixelHeight), Is.EqualTo((info.PixelWidth, info.PixelHeight)));
            var page = pdf.BeginPage(100, 100);
            page.DrawImage(image, 0, 0, 100, 100);
            page.Finish();
        });

        // The scan is in the file as it is.
        Assert.That(pdf.AsSpan().IndexOf(file.AsSpan(file.Length - 100)), Is.GreaterThan(0));
        Assert.That(Mutool.Draw(pdf)[0].IsBlank, Is.False);
    }

    [Test]
    public void WhatIsNoImageIsRefusedAndTheDocumentGoesOn()
    {
        using var pdf = new PdfWriter(Stream.Null);
        Assert.That(() => pdf.AddImage("no image at all"u8), Throws.InstanceOf<PdfException>().With.Property("Error").EqualTo(PdfError.InvalidData));
        Assert.That(() => pdf.AddImage([]), Throws.InstanceOf<PdfException>());
        Assert.That(() => pdf.AddImage(TestData.Png(40, 40, Pixel).AsSpan(0, 40)), Throws.InstanceOf<PdfException>());
        Assert.That(() => pdf.AddImage(TestData.ImageFile("lossless-61x47.webp").AsSpan(0, 40)), Throws.InstanceOf<PdfException>().With.Property("Error").EqualTo(PdfError.InvalidData));
        Assert.That(() => pdf.AddPdfPage("no pdf"u8), Throws.InstanceOf<PdfException>());
        Assert.That(PdfImageInfo.TryRead("no image"u8, out _), Is.False);
        Assert.That(() => pdf.AddImage(new byte[15], 2, 2), Throws.ArgumentException);
        Assert.That(() => pdf.AddImage(new byte[16], 0, 2), Throws.InstanceOf<ArgumentException>());
        Assert.That(() => pdf.AddImage(new byte[16], 2, 2, 7), Throws.InstanceOf<ArgumentException>());
        Assert.That(() => pdf.AddImage(new byte[16], int.MaxValue, int.MaxValue), Throws.InstanceOf<ArgumentException>());
        pdf.BeginPage(10, 10).Finish();
        pdf.Finish();
    }

    private static readonly byte[] Gif =
    [
        .. "GIF89a"u8, 1, 0, 1, 0, 0x80, 0, 0, 255, 0, 0, 0, 0, 0, 0x2C, 0, 0, 0, 0, 1, 0, 1, 0, 0, 2, 2, 0x44, 1, 0, 0x3B,
    ];

    /// <summary>One blue pixel in 24 bits.</summary>
    private static readonly byte[] Bmp =
    [
        .. "BM"u8, 58, 0, 0, 0, 0, 0, 0, 0, 54, 0, 0, 0, 40, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 24, 0, .. new byte[24], 255, 0, 0, 0,
    ];

    [Test]
    public void FormatsThatPdfDoesNotKnow()
    {
        Assert.That(PdfImageInfo.TryRead(Gif, out var info));
        Assert.That((info.Format, info.CanEmbed, info.PixelWidth), Is.EqualTo((PdfImageFormat.Gif, false, 1)));
        Assert.That(Show(pdf => pdf.AddImage(Gif))[20, 20], Is.EqualTo(((byte)255, (byte)0, (byte)0)));
        Assert.That(Show(pdf => pdf.AddImage(Bmp))[20, 20], Is.EqualTo(((byte)0, (byte)0, (byte)255)));

        using var renderer = new PageRenderer();
        var page = renderer.BeginPage(4, 4);
        page.DrawImage(renderer.AddImage(Gif), 0, 0, 4, 4);
        var pixels = new byte[64];
        renderer.Render(page, pixels, 4, 4, 1);
        Assert.That(BitConverter.ToUInt32(pixels, 20), Is.EqualTo(0xFF0000FF));
    }

    [Test]
    public void WebP()
    {
        foreach (var path in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Images"), "*.webp"))
        {
            var file = File.ReadAllBytes(path);
            Assert.That(PdfImageInfo.TryRead(file, out var info), path);
            Assert.That(info.Format, Is.EqualTo(PdfImageFormat.WebP));
            Show(pdf => pdf.AddImage(file), image => Assert.That((image.PixelWidth, image.PixelHeight), Is.EqualTo((info.PixelWidth, info.PixelHeight)), path));
        }
    }

    [Test]
    public void DecodedFilesCanBeMadeSmaller()
    {
        var file = TestData.ImageFile("lossless-61x47.webp");
        byte[] Make(PdfImageOptions options, (int, int) size) => TestData.Pdf(pdf =>
        {
            var image = pdf.AddImage(file, options);
            Assert.That((image.PixelWidth, image.PixelHeight), Is.EqualTo(size));
            var page = pdf.BeginPage(61, 47);
            page.DrawImage(image, 0, 0, 61, 47);
            page.Finish();

            // The renderer says the same without a page.
            using var renderer = new PageRenderer();
            image = renderer.AddImage(file, options);
            Assert.That((image.PixelWidth, image.PixelHeight), Is.EqualTo(size));
        });

        var whole = Make(default, (61, 47));
        Assert.That(Make(new() { MaxPixels = 61 * 47 }, (61, 47)), Is.EqualTo(whole));
        var small = Make(new() { MaxPixels = 500 }, (25, 19));
        Assert.That(small, Has.Length.LessThan(whole.Length));
        var jpeg = Make(new() { JpegQuality = 90 }, (61, 47));
        Assert.That(jpeg.AsSpan().IndexOf("DCTDecode"u8), Is.GreaterThan(0));
        Assert.That(whole.AsSpan().IndexOf("DCTDecode"u8), Is.EqualTo(-1));
        var pictures = new[] { whole, small, jpeg }.Select(x => Mutool.Draw(x)[0]).ToArray();
        Assert.That(pictures.Skip(1).Select(x => x.Rgb.Zip(pictures[0].Rgb, (a, b) => Math.Abs(a - b)).Average()), Is.All.LessThan(25));

        // JPEG and PNG that a PDF file can contain stay as they are, when they are not too large.
        Assert.That(TestData.Pdf(pdf =>
        {
            var image = pdf.AddImage(TestData.ImageFile("mixed.jpg"), new PdfImageOptions { MaxPixels = 1_000_000, JpegQuality = 1 });
            Assert.That(image.PixelWidth, Is.GreaterThan(1));
            pdf.BeginPage(1, 1).Finish();
        }).AsSpan().IndexOf(TestData.ImageFile("mixed.jpg").AsSpan(200)), Is.GreaterThan(0));
    }

    private static int LengthOf(Func<PdfWriter, PdfImage> add) => TestData.Pdf(pdf =>
    {
        add(pdf);
        pdf.BeginPage(1, 1).Finish();
    }).Length;

    /// <summary>A photo with noise, which only JPEG makes small.</summary>
    private static byte[] Photo(int width, int height)
    {
        var random = new Random(3);
        return TestData.Png(width, height, (x, y) => 0xFF000000 | (uint)(x * 255 / width) | (uint)(y * 255 / height) << 8 | (uint)random.Next(20) << 16);
    }

    [Test]
    public void EveryImageCanBeMadeSmaller()
    {
        var jpeg = TestData.ImageFile("mixed.jpg");
        var png = Photo(200, 100);
        Assert.That(PdfImageInfo.TryRead(jpeg, out var info));

        foreach (var file in new[] { jpeg, png })
        {
            var whole = Show(pdf => pdf.AddImage(file));
            var small = Show(pdf => pdf.AddImage(file, new PdfImageOptions { MaxPixels = 900 }), image => Assert.That(image.PixelWidth * image.PixelHeight, Is.InRange(700, 900)));
            Assert.That(small.Rgb.Zip(whole.Rgb, (a, b) => Math.Abs(a - b)).Average(), Is.LessThan(12));
        }

        // A JPEG file that is decoded stays a JPEG file.
        var half = new PdfImageOptions { MaxPixels = info.PixelWidth * info.PixelHeight / 2 };
        Assert.That(TestData.Pdf(pdf =>
        {
            pdf.AddImage(jpeg, half);
            pdf.BeginPage(1, 1).Finish();
        }).AsSpan().IndexOf("DCTDecode"u8), Is.GreaterThan(0));

        // As it is, too large for the limit only, and all of them again.
        var plain = LengthOf(pdf => pdf.AddImage(png));
        Assert.That(LengthOf(pdf => pdf.AddImage(png, new PdfImageOptions { JpegQuality = 60 })), Is.EqualTo(plain));
        Assert.That(LengthOf(pdf => pdf.AddImage(png, new PdfImageOptions { JpegQuality = 60, Reencode = true })), Is.LessThan(plain / 3));
        Assert.That(LengthOf(pdf => pdf.AddImage(jpeg, new PdfImageOptions { JpegQuality = 5, Reencode = true })), Is.LessThan(LengthOf(pdf => pdf.AddImage(jpeg))));
        Assert.That(LengthOf(pdf => pdf.AddImage(png, new PdfImageOptions { Reencode = true })), Is.EqualTo(plain), "without a quality there is nothing to do");
    }

    [Test]
    public void PixelsTakeOptionsToo()
    {
        var pixels = PdfPixels.Decode(Photo(200, 100), out var width, out var height);
        Assert.That((width, height), Is.EqualTo((200, 100)));
        var plain = LengthOf(pdf => pdf.AddImage(pixels, 200, 100));
        Assert.That(LengthOf(pdf => pdf.AddImage(pixels, 200, 100, 0, new PdfImageOptions { JpegQuality = 60 })), Is.LessThan(plain / 3));

        // The same with gaps between the rows.
        var gaps = new byte[900 * 100];

        for (var y = 0; y < 100; y++)
            pixels.AsSpan(800 * y, 800).CopyTo(gaps.AsSpan(900 * y));

        var small = new PdfImageOptions { MaxPixels = 5000 };
        var pictures = new[]
        {
            Show(pdf => pdf.AddImage(pixels, 200, 100, 0, small), image => Assert.That((image.PixelWidth, image.PixelHeight), Is.EqualTo((100, 50)))),
            Show(pdf => pdf.AddImage(gaps, 200, 100, 900, small)),
        };
        Assert.That(pictures[1].Rgb, Is.EqualTo(pictures[0].Rgb));

        // Transparent pixels never become JPEG.
        pixels[3] = 0;
        Assert.That(LengthOf(pdf => pdf.AddImage(pixels, 200, 100, 0, new PdfImageOptions { JpegQuality = 60 })), Is.GreaterThan(plain / 2));
    }

    [Test]
    public void EnlargedPixels()
    {
        var png = TestData.Png(2, 1, (x, _) => x == 0 ? 0xFF000000 : 0xFFFFFFFF);
        using var renderer = new PageRenderer();
        var counts = new[] { PdfImageScaling.Smooth, PdfImageScaling.Repeat }.Select(scaling =>
        {
            var options = new PdfImageOptions { Scaling = scaling };
            var pixels = PdfPixels.Decode(png, out _, out _);
            return new[] { renderer.AddImage(png, options), renderer.AddImage(pixels, 2, 1, 0, options) }.Select(image =>
            {
                var page = renderer.BeginPage(40, 20);
                page.DrawImage(image, 0, 0, 40, 20);
                var picture = new byte[40 * 20 * 4];
                renderer.Render(page, picture, 40, 20, 1);
                return Enumerable.Range(0, 40).Select(x => picture[(10 * 40 + x) * 4]).Distinct().Count();
            }).ToArray();
        }).ToArray();
        Assert.That(counts[0], Is.All.GreaterThan(5));
        Assert.That(counts[1], Is.All.EqualTo(2));
    }

    /// <summary>With an image that has another color in each quarter.</summary>
    [Test]
    public void UprightInAllOrientations()
    {
        // Upright: red, green; blue, black. Then where the quarters are when a camera that is held in another way stores them.
        uint[] upright = [0xFF0000FF, 0xFF00FF00, 0xFFFF0000, 0xFF000000];
        int[][] stored = [[0, 1, 2, 3], [1, 0, 3, 2], [3, 2, 1, 0], [2, 3, 0, 1], [0, 2, 1, 3], [1, 3, 0, 2], [3, 1, 2, 0], [2, 0, 3, 1]];

        for (var orientation = 1; orientation <= 8; orientation++)
        {
            var at = stored[orientation - 1];
            var file = Turned(80, 40, (x, y) => upright[at[y / 20 * 2 + x / 40]], orientation);
            var (width, height) = orientation < 5 ? (80, 40) : (40, 80);
            var picture = Mutool.Draw(TestData.Pdf(pdf =>
            {
                var image = pdf.AddImage(file);
                Assert.That((image.Orientation, image.DisplayWidth, image.DisplayHeight), Is.EqualTo((orientation, (float)width, (float)height)));
                var page = pdf.BeginPage(100, 100);
                page.DrawImageUpright(image, 10, 20, 60, 40);
                page.DrawImageUpright(image, 80, 80, 10, 10, .5f);
                Assert.That(page.CurrentTransform.IsIdentity);
                page.Finish();
            }))[0];
            var seen = new[] { (25, 30), (55, 30), (25, 50), (55, 50) }.Select(p => Round(picture[p.Item1, p.Item2]));
            Assert.That(seen, Is.EqualTo(upright), $"{orientation}");
            Assert.That((Round(picture[8, 40]), Round(picture[72, 40])), Is.EqualTo((0xFFFFFFFF, 0xFFFFFFFF)));
            Assert.That(picture[82, 82].R, Is.GreaterThan(240));
            Assert.That(picture[82, 82].G, Is.InRange(120, 135));

            // The same from the pixels.
            var pixels = PdfPixels.Decode(file, out var w, out var h);
            Assert.That((w, h), Is.EqualTo((width, height)));
            seen = new[] { (0, 0), (w - 1, 0), (0, h - 1), (w - 1, h - 1) }.Select(p => (p.Item2 * w + p.Item1) * 4).Select(i => Round((pixels[i], pixels[i + 1], pixels[i + 2])));
            Assert.That(seen, Is.EqualTo(upright), $"{orientation}");
            PdfPixels.Decode(file, pixels, out w, out h, asStored: true);
            Assert.That((w, h), Is.EqualTo((80, 40)));
        }

        static uint Round((byte R, byte G, byte B) c) => 0xFF000000 | (c.R > 128 ? 0xFFu : 0) | (c.G > 128 ? 0xFF00u : 0) | (c.B > 128 ? 0xFF0000u : 0);
    }

    /// <summary>A JPEG file that says how the camera was held.</summary>
    private static byte[] Turned(int width, int height, Func<int, int, uint> pixel, int orientation)
    {
        var pixels = Enumerable.Range(0, width * height).SelectMany(i => BitConverter.GetBytes(pixel(i % width, i / width))).ToArray();
        byte[] exif = [.. "Exif"u8, 0, 0, .. "II"u8, 42, 0, 8, 0, 0, 0, 1, 0, 0x12, 1, 3, 0, 1, 0, 0, 0, (byte)orientation, 0, 0, 0, 0, 0, 0, 0];
        var file = PdfPixels.EncodeJpeg(pixels, width, height, 100);
        return [.. file[..2], 0xFF, 0xE1, 0, (byte)(exif.Length + 2), .. exif, .. file[2..]];
    }

    /// <summary>Without a profile, each viewer would choose the colors itself.</summary>
    [Test]
    public void CmykFilesAreConverted()
    {
        var file = TestData.ImageFile("cmyk.jpg");
        Assert.That(PdfImageInfo.TryRead(file, out var info));
        Assert.That((info.Channels, info.CanEmbed), Is.EqualTo((4, false)));
        var pdf = TestData.Pdf(pdf =>
        {
            var page = pdf.BeginPage(100, 100);
            page.DrawImage(pdf.AddImage(file), 0, 0, 100, 100);
            page.Finish();
        });
        Assert.That((pdf.AsSpan().IndexOf("DeviceCMYK"u8), pdf.AsSpan().IndexOf("DCTDecode"u8) > 0), Is.EqualTo((-1, true)));
        var small = new byte[100 * 100 * 4];
        PdfPixels.Resize(PdfPixels.Decode(file, out var width, out var height), width, height, small, 100, 100);
        var picture = Mutool.Draw(pdf)[0];
        Assert.That(Enumerable.Range(0, 30000).Average(i => Math.Abs(picture.Rgb[i] - small[i / 3 * 4 + i % 3])), Is.LessThan(8));
    }

    /// <summary>The caller applies it, also when the file had to be decoded, and everywhere in the same way.</summary>
    [Test]
    public void TheOrientationIsSaidAndNotApplied()
    {
        var plain = TestData.ImageFile("lossy-17x33.webp");
        byte[] exif = [.. "II"u8, 42, 0, 8, 0, 0, 0, 1, 0, 0x12, 1, 3, 0, 1, 0, 0, 0, 6, 0, 0, 0, 0, 0, 0, 0];
        byte[] body = [.. "WEBPVP8X"u8, 10, 0, 0, 0, 8, 0, 0, 0, 16, 0, 0, 32, 0, 0, .. plain[12..], .. "EXIF"u8, (byte)exif.Length, 0, 0, 0, .. exif];
        byte[] turned = [.. "RIFF"u8, .. BitConverter.GetBytes(body.Length), .. body];
        Assert.That(PdfImageInfo.TryRead(turned, out var info));
        Assert.That((info.PixelWidth, info.PixelHeight, info.Orientation), Is.EqualTo((17, 33, 6)));

        var pictures = new[] { plain, turned }.Select(file => Show(pdf => pdf.AddImage(file), image =>
            Assert.That((image.PixelWidth, image.PixelHeight, image.Orientation), Is.EqualTo((17, 33, file == plain ? 1 : 6))))).ToArray();
        Assert.That(pictures[1].Rgb, Is.EqualTo(pictures[0].Rgb));
        using var renderer = new PageRenderer();
        var drawn = renderer.AddImage(turned);
        Assert.That((drawn.PixelWidth, drawn.PixelHeight, drawn.Orientation), Is.EqualTo((17, 33, 6)));
    }

    [Test]
    public void WrongImageOptions()
    {
        using var pdf = new PdfWriter(Stream.Null);
        Assert.That(() => pdf.AddImage(Gif, new PdfImageOptions { MaxPixels = -1 }), Throws.InstanceOf<ArgumentException>());
        Assert.That(() => pdf.AddImage(Gif, new PdfImageOptions { JpegQuality = 101 }), Throws.InstanceOf<ArgumentException>());
        Assert.That(() => pdf.AddImage(Gif, new PdfImageOptions { Scaling = (PdfImageScaling)2 }), Throws.InstanceOf<ArgumentException>());
        Assert.That(() => pdf.AddImage(new byte[4], 1, 1, 0, new PdfImageOptions { JpegQuality = -1 }), Throws.InstanceOf<ArgumentException>());
    }

    /// <summary>Such as from a broken download: what is there is shown, and the PDF file itself is correct.</summary>
    [Test]
    public void AFileThatIsCutOffShowsWhatItHas()
    {
        var png = TestData.Png(4, 400, (_, _) => 0xFF0000FF);
        var picture = Show(pdf => pdf.AddImage(png.AsSpan(0, png.Length - 20)));
        Assert.That(picture[20, 1], Is.EqualTo(((byte)255, (byte)0, (byte)0)));
    }

    [Test]
    public void APageOfAnotherPdf()
    {
        var inner = TestData.Pdf(pdf =>
        {
            pdf.BeginPage(50, 50).Finish();
            var page = pdf.BeginPage(100, 80);
            page.FillRectangle(0, 0, 50, 40, PdfColor.FromRgb(255, 0, 0));
            page.DrawText(TestData.Regular, 12, 10, 60, "inner", PdfColor.Black);
            page.Finish();
        });
        var outer = TestData.Pdf(pdf =>
        {
            var form = pdf.AddPdfPage(inner, 1);
            Assert.That((form.Width, form.Height), Is.EqualTo((100f, 80f)));
            Assert.That(() => pdf.AddPdfPage(inner, 2), Throws.InstanceOf<ArgumentException>());
            var page = pdf.BeginPage(300, 200);
            page.DrawImage(form, 100, 100, 100, 80);
            page.Finish();
        });
        var picture = Mutool.Draw(outer)[0];
        Assert.That(picture[125, 120], Is.EqualTo(((byte)255, (byte)0, (byte)0)));
        Assert.That(picture[90, 120], Is.EqualTo(((byte)255, (byte)255, (byte)255)));
        Assert.That(Mutool.Text(outer), Is.EqualTo("inner"));
    }
}
