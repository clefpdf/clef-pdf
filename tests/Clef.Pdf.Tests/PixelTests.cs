using System.Numerics;
using NUnit.Framework.Constraints;

namespace Clef.Pdf.Tests;

/// <summary>What the methods compute is tested in tests/Imaging; here, that they are called with the right arguments and refuse wrong ones.</summary>
public class PixelTests
{
    private static byte[] Pixels(params uint[] pixels) => pixels.SelectMany(BitConverter.GetBytes).ToArray();

    private static uint[] Colors(ReadOnlySpan<byte> pixels) => System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(pixels).ToArray();

    [Test]
    public void Files()
    {
        var pixels = Pixels(0xFF0000FF, 0xFF00FF00, 0x80FF0000, 0x00000000);
        var png = PdfPixels.EncodePng(pixels, 2, 2);
        Assert.That(PdfPixels.Decode(png, out var width, out var height), Is.EqualTo(pixels));
        Assert.That((width, height), Is.EqualTo((2, 2)));
        byte[] gaps = [.. pixels[..8], 1, 2, 3, 4, .. pixels[8..]];
        Assert.That(PdfPixels.EncodePng(gaps, 2, 2, 12), Is.EqualTo(png));

        var jpeg = PdfPixels.EncodeJpeg(Enumerable.Repeat((byte)200, 16 * 16 * 4).ToArray(), 16, 16, 90);
        Assert.That(PdfImageInfo.TryRead(jpeg, out var info));
        Assert.That((info.Format, info.PixelWidth, info.PixelHeight, info.Channels), Is.EqualTo((PdfImageFormat.Jpeg, 16, 16, 3)));
        Assert.That(PdfPixels.Decode(jpeg, out _, out _).Where((_, i) => i % 4 != 3), Is.All.InRange(198, 202));
        Assert.That(() => PdfPixels.Decode("nothing"u8, out _, out _), Throws.InstanceOf<PdfException>().With.Property("Error").EqualTo(PdfError.InvalidData));
        Assert.That(() => PdfPixels.Decode(png, new byte[15], out _, out _), Throws.ArgumentException);
        Assert.That(() => PdfPixels.EncodeJpeg(pixels, 2, 2, 101), Throws.InstanceOf<ArgumentException>());
        Assert.That(() => PdfPixels.EncodeJpeg(new byte[4 * 70000], 70000, 1, 90), Throws.InstanceOf<ArgumentException>());
        Assert.That(() => PdfPixels.EncodePng(pixels, 2, 3), Throws.ArgumentException);
    }

    [Test]
    public void MetadataIsRemoved()
    {
        var png = PdfPixels.EncodePng(Pixels(0xFF0000FF), 1, 1);
        byte[] text = [0, 0, 0, 13, .. "tEXtPlace"u8, 0, .. "Berlin!"u8, 0, 0, 0, 0];
        byte[] file = [.. png[..33], .. text, .. png[33..]];
        var clean = PdfPixels.StripMetadata(file);
        Assert.That(clean.AsSpan().IndexOf("Berlin"u8), Is.EqualTo(-1));
        Assert.That(PdfPixels.Decode(clean, out _, out _), Is.EqualTo(Pixels(0xFF0000FF)));
        Assert.That(() => PdfPixels.StripMetadata("GIF89a"u8), Throws.InstanceOf<PdfException>());
        Assert.That(() => PdfPixels.StripMetadata([]), Throws.InstanceOf<PdfException>());
    }

    [Test]
    public void SizeAndTiles()
    {
        var pixels = Pixels(0xFF000000, 0xFFFFFFFF);
        var result = new byte[16];
        PdfPixels.Resize(pixels, 2, 1, result, 4, 1, PdfResizeFilter.Nearest);
        Assert.That(Colors(result), Is.EqualTo(new uint[] { 0xFF000000, 0xFF000000, 0xFFFFFFFF, 0xFFFFFFFF }));
        PdfPixels.Resize(pixels, 2, 1, result.AsSpan(0, 4), 1, 1);
        Assert.That(result[0], Is.InRange(126, 129));
        Assert.That(() => PdfPixels.Resize(pixels, 2, 1, pixels, 2, 1), Throws.ArgumentException);
        Assert.That(() => PdfPixels.Resize(pixels, 2, 1, result, 5, 1), Throws.ArgumentException);
        Assert.That(() => PdfPixels.Resize(pixels, 2, 1, result, 4, 1, (PdfResizeFilter)3), Throws.InstanceOf<ArgumentException>());

        PdfPixels.Tile(pixels, 2, 1, PdfTileMode.Repeat, PdfTileMode.Clamp, -1, 0, 1, result, 4, 1);
        Assert.That(Colors(result), Is.EqualTo(new uint[] { 0xFFFFFFFF, 0xFF000000, 0xFFFFFFFF, 0xFF000000 }));
        PdfPixels.Tile(pixels, 2, 1, PdfTileMode.Mirror, PdfTileMode.Clamp, 0, 0, 1, result, 4, 1);
        Assert.That(Colors(result), Is.EqualTo(new uint[] { 0xFF000000, 0xFFFFFFFF, 0xFFFFFFFF, 0xFF000000 }));
        PdfPixels.Tile(pixels, 2, 1, PdfTileMode.None, PdfTileMode.Clamp, -1, 0, 1, result, 4, 1);
        Assert.That(Colors(result), Is.EqualTo(new uint[] { 0, 0xFF000000, 0xFFFFFFFF, 0 }));
        Assert.That(() => PdfPixels.Tile(pixels, 2, 1, PdfTileMode.None, PdfTileMode.Clamp, long.MinValue, 0, 1, result, 4, 1), Throws.InstanceOf<ArgumentException>());
        Assert.That(() => PdfPixels.Tile(pixels, 2, 1, PdfTileMode.None, PdfTileMode.Clamp, 0, 0, 0, result, 4, 1), Throws.InstanceOf<ArgumentException>());
    }

    [Test]
    public void BlurAndShadow()
    {
        var pixels = new byte[21 * 21 * 4];
        BitConverter.TryWriteBytes(pixels.AsSpan(4 * (10 * 21 + 10)), 0xFF0000FF);
        var result = new byte[pixels.Length];
        PdfPixels.Blur(pixels, 21, 21, 2, 0, result);
        var colors = Colors(result);
        Assert.That(colors[10 * 21 + 10] >> 24, Is.InRange(40u, 60u));
        Assert.That(colors[10 * 21 + 12] >> 24, Is.GreaterThan(20));
        Assert.That(colors[8 * 21 + 10] >> 24, Is.Zero, "only to the sides");

        PdfPixels.Shadow(pixels, 21, 21, 1, 1, PdfColor.FromRgb(0, 200, 0), result);
        Assert.That(Colors(result).Select(x => x & 0xFFFFFF), Is.All.EqualTo(200 << 8));
        PdfPixels.Shadow(pixels, 21, 21, 1, 1, PdfColor.Black, result, PdfShadowStyle.Outer);
        Assert.That(Colors(result)[10 * 21 + 10] >> 24, Is.Zero);

        // The result may be the same memory, but not a part of it.
        PdfPixels.Blur(pixels, 21, 21, 2, 0, pixels);
        Assert.That(Colors(pixels), Is.EqualTo(colors));
        Assert.That(() => PdfPixels.Blur(pixels.AsSpan(0, 400), 10, 10, 1, 1, pixels.AsSpan(4)), Throws.ArgumentException);
        Assert.That(() => PdfPixels.Blur(pixels, 21, 21, double.NaN, 1, result), Throws.InstanceOf<ArgumentException>());
        Assert.That(() => PdfPixels.Blur(pixels, 21, 21, 1, -1, result), Throws.InstanceOf<ArgumentException>());
        Assert.That(() => PdfPixels.Shadow(pixels, 21, 21, 1, 1, default, result, (PdfShadowStyle)4), Throws.InstanceOf<ArgumentException>());
    }

    [Test]
    public void Formats()
    {
        var pixels = Pixels(0x800000FF, 0x01020304);
        var result = new byte[8];
        PdfPixels.Convert(pixels, PdfPixelFormat.Rgba, 2, 1, PdfPixelFormat.Bgra | PdfPixelFormat.Premultiplied, result);
        Assert.That(Colors(result)[0], Is.EqualTo(0x80800000));
        PdfPixels.Convert(result, PdfPixelFormat.Bgra | PdfPixelFormat.Premultiplied, 2, 1, PdfPixelFormat.Rgba, result);
        Assert.That(Colors(result)[0], Is.EqualTo(0x800000FF));
        PdfPixels.Convert(pixels, PdfPixelFormat.Opaque, 2, 1, PdfPixelFormat.Rgba, result);
        Assert.That(Colors(result), Is.EqualTo(new uint[] { 0xFF0000FF, 0xFF020304 }));
        Assert.That((PdfPixels.IsOpaque(result), PdfPixels.IsOpaque(pixels), PdfPixels.IsOpaque([])), Is.EqualTo((true, false, true)));
        Assert.That(() => PdfPixels.Convert(pixels, (PdfPixelFormat)16, 2, 1, PdfPixelFormat.Rgba, result), Throws.InstanceOf<ArgumentException>());
    }

    [Test]
    public void ChangesAndMasks()
    {
        var before = Pixels(0xFF0000FF, 0x00000000, 0xFFFFFFFF, 0x800000FF);
        var after = Pixels(0xFF0000FF, 0xFFFFFFFF, 0xFF000000, 0x00000000);
        PdfPixels.KeepChanges(before, after, PdfColor.White);
        Assert.That(Colors(after).Select(x => x >> 24), Is.EqualTo(new uint[] { 0, 0, 255, 255 }), "a transparent pixel is white here");
        Assert.That(Colors(after)[2], Is.EqualTo(0xFF000000));
        Assert.That(() => PdfPixels.KeepChanges(before[4..], after, default), Throws.ArgumentException);

        var light = Pixels(0xFFFFFFFF, 0xFF000000, 0x00FFFFFF);
        PdfPixels.LightToAlpha(light);
        Assert.That(Colors(light), Is.EqualTo(new uint[] { 0xFF000000, 0, 0 }));

        var pixels = Pixels(1, 2, 3);
        PdfPixels.Cover(pixels, 0xFF102030, Pixels(0xFF000000, 0x00FFFFFF, 0xFF000000));
        Assert.That(Colors(pixels), Is.EqualTo(new uint[] { 0xFF102030, 2, 0xFF102030 }));
        PdfPixels.Cover(pixels, 0x01020304);
        Assert.That(Colors(pixels), Is.All.EqualTo(0x01020304));
        Assert.That(() => PdfPixels.Cover(pixels, 0, new byte[8]), Refused("mask"));
        Assert.That(() => PdfPixels.Cover(pixels.AsSpan(4), 0, pixels.AsSpan(0, 8)), Refused("mask"), "a part of the same memory");
        Assert.That(() => PdfPixels.KeepChanges(pixels.AsSpan(4), pixels.AsSpan(0, 8), default), Refused("before"), "a part of the same memory");

        // Not whole pixels.
        Assert.That(() => PdfPixels.Cover(pixels.AsSpan(0, 7), 0), Refused("pixels"));
        Assert.That(() => PdfPixels.KeepChanges(new byte[6], new byte[6], default), Refused("after"));
        Assert.That(() => PdfPixels.LightToAlpha(pixels.AsSpan(0, 5)), Refused("rgba"));
        Assert.That(Colors(pixels), Is.All.EqualTo(0x01020304));
        PdfPixels.Cover([], 0);
        PdfPixels.LightToAlpha([]);
        PdfPixels.KeepChanges([], [], default);

        static IResolveConstraint Refused(string name) => Throws.ArgumentException.With.Property("ParamName").EqualTo(name);
    }

    /// <summary>As the engine paints it, and again when it repeats.</summary>
    [Test]
    public void Gradients()
    {
        PdfGradientStop[] stops = [new(0, PdfColor.FromRgb(255, 0, 0)), new(.5f, PdfColor.FromRgba(0, 255, 0, 128)), new(1, PdfColor.FromRgb(0, 0, 255))];
        var matrix = Matrix3x2.CreateScale(2) * Matrix3x2.CreateRotation(.3f) * Matrix3x2.CreateTranslation(5, 3);
        PdfGradient[] gradients =
        [
            PdfGradient.Linear(new(2, 3), new(20, 10), stops),
            PdfGradient.Linear(new(2, 3), new(20, 10), stops, transform: Matrix3x2.CreateScale(.5f, 2)),
            PdfGradient.Radial(new(10, 10), 2, new(15, 12), 9, stops),
            PdfGradient.Sweep(new(12, 11), 30, 290, stops),
        ];

        foreach (var gradient in gradients)
        {
            using var renderer = new PageRenderer();
            var page = renderer.BeginPage(60, 60);
            page.Transform(matrix);
            page.FillPath(new PdfPath().AddRectangle(-100, -100, 300, 300), gradient);
            var (drawn, computed) = (new byte[60 * 60 * 4], new byte[60 * 60 * 4]);
            renderer.Render(page, drawn, 60, 60, 1);
            PdfPixels.Gradient(gradient, PdfTileMode.Clamp, matrix, computed, 60, 60);
            Assert.That(Enumerable.Range(0, drawn.Length).Count(i => Math.Abs(drawn[i] - computed[i]) > 12), Is.LessThan(drawn.Length / 50), $"{gradient.Kind}");
        }

        var line = new byte[40 * 4];
        PdfPixels.Gradient(PdfGradient.Linear(default, new(10, 0), PdfColor.Black, PdfColor.White), PdfTileMode.Repeat, Matrix3x2.Identity, line, 40, 1);
        Assert.That(line[40..80], Is.EqualTo(line[..40]));
        Assert.That(line[36], Is.GreaterThan(200));
        Assert.That(() => PdfPixels.Gradient(gradients[0], PdfTileMode.Repeat, default, line, 40, 1), Throws.ArgumentException);
        Assert.That(() => PdfPixels.Gradient(gradients[0], (PdfTileMode)4, Matrix3x2.Identity, line, 40, 1), Throws.InstanceOf<ArgumentException>());
    }

    [Test]
    public void AGradientSaysWhatItIs()
    {
        PdfGradientStop[] stops = [new(.2f, PdfColor.Black), new(1, PdfColor.White)];
        var linear = PdfGradient.Linear(new(1, 2), new(3, 4), stops, PdfGradientExtend.End, Matrix3x2.CreateScale(3));
        Assert.That((linear.Kind, linear.Start, linear.End, linear.StartRadius, linear.EndRadius, linear.EndAngle), Is.EqualTo((PdfGradientKind.Linear, new Vector2(1, 2), new Vector2(3, 4), 0f, 0f, 0f)));
        Assert.That((linear.Extend, linear.Transform), Is.EqualTo((PdfGradientExtend.End, Matrix3x2.CreateScale(3))));
        Assert.That(linear.Stops.ToArray().Select(x => (x.Offset, x.Color)), Is.EqualTo(new[] { (0f, PdfColor.Black), (.2f, PdfColor.Black), (1f, PdfColor.White) }));
        var radial = PdfGradient.Radial(new(1, 2), 3, new(4, 5), 6, stops);
        Assert.That((radial.Kind, radial.Start, radial.StartRadius, radial.End, radial.EndRadius, radial.StartAngle), Is.EqualTo((PdfGradientKind.Radial, new Vector2(1, 2), 3f, new Vector2(4, 5), 6f, 0f)));
        var sweep = PdfGradient.Sweep(new(1, 2), 3, 4, stops);
        Assert.That((sweep.Kind, sweep.Start, sweep.End, sweep.StartAngle, sweep.EndAngle, sweep.EndRadius), Is.EqualTo((PdfGradientKind.Sweep, new Vector2(1, 2), new Vector2(1, 2), 3f, 4f, 0f)));
    }
}
