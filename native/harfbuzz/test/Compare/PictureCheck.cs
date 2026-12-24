// Compares outlines and colored glyphs with those of SkiaSharp 2.88.7, as pixels. The records of clefw_face_paint are drawn with SkiaSharp too, so
// this also checks that they follow the rules of the page stream.
using System.Runtime.InteropServices;
using SkiaSharp;

static unsafe class PictureCheck
{
    private const int Side = 128;
    private const float Em = 80;

    public static int Run(string output, string[] files)
    {
        int bad = 0;
        foreach (var path in files)
        {
            using var data = SKData.Create(path);
            for (var index = 0; index < 256; index++)
            {
                using var typeface = data == null ? null : SKTypeface.FromData(data, index);
                nint face, buffer;
                int status;
                var bytes = File.ReadAllBytes(path);
                fixed (byte* p = bytes) status = Clef.clefw_face_open(p, (uint)bytes.Length, (uint)index, 0, &face);
                if (status != 0) break;
                Clef.Check(Clef.clefw_buffer_create(&buffer));
                if (typeface != null) bad += CompareFace($"{Path.GetFileName(path)}#{index}", typeface, face, buffer, output);
                Clef.Check(Clef.clefw_buffer_destroy(buffer));
                Clef.clefw_face_close(face);
            }
        }
        return bad == 0 ? 0 : 1;
    }

    private static int CompareFace(string name, SKTypeface typeface, nint face, nint buffer, string output)
    {
        var info = new Clef.Info { Size = (uint)sizeof(Clef.Info) };
        Clef.Check(Clef.clefw_face_get_info(face, &info));
        var glyphs = Enumerable.Range(0, (int)info.GlyphCount).Select(x => (uint)x).ToArray();
        var hasColor = new byte[glyphs.Length];
        fixed (uint* g = glyphs) fixed (byte* h = hasColor) Clef.Check(Clef.clefw_face_has_color(face, g, info.GlyphCount, h));

        using var font = new SKFont(typeface, Em) { Hinting = SKFontHinting.None, Subpixel = true, LinearMetrics = true, Edging = SKFontEdging.Antialias, EmbeddedBitmaps = true };
        // Every glyph of small fonts, a sample of the others.
        var step = Math.Max(1, glyphs.Length / 1500);
        long outlines = 0, colored = 0, worst = 0;
        double worstOutline = 0, worstColor = 0, sumColor = 0;
        var failed = new List<string>();
        var sheet = new List<(SKBitmap, SKBitmap)>();

        for (uint glyph = 0; glyph < glyphs.Length; glyph += hasColor.Any(x => x != 0) && glyphs.Length < 5000 ? 1u : (uint)step)
        {
            using var ours = new SKBitmap(Side, Side, SKColorType.Rgba8888, SKAlphaType.Premul);
            using var theirs = new SKBitmap(Side, Side, SKColorType.Rgba8888, SKAlphaType.Premul);
            using var canvas = new SKCanvas(ours);
            using var reference = new SKCanvas(theirs);
            using var paint = new SKPaint { IsAntialias = true, Color = SKColors.Black };
            canvas.Translate(24, 90);
            canvas.Scale(Em);
            reference.Translate(24, 90);

            // Black, because Skia on macOS has no other color for the parts of a glyph that take that of the text.
            if (hasColor[glyph] == 0)
            {
                Clef.Outline outline;
                Clef.Check(Clef.clefw_face_outline(face, buffer, glyph, &outline));
                using var path = ToPath(outline.Verbs, outline.VerbCount, outline.Numbers, outline.NumberCount);
                using var expected = font.GetGlyphPath((ushort)glyph);
                canvas.DrawPath(path, paint);
                if (expected != null) reference.DrawPath(expected, paint);
                outlines++;
                var difference = Measure(ours, theirs);
                worstOutline = Math.Max(worstOutline, difference);
                if (difference > 0.004) failed.Add($"outline {glyph}: {difference:0.0000}");
                continue;
            }

            Clef.Painting painting;
            Clef.Check(Clef.clefw_face_paint(face, buffer, glyph, 0xFF000000, 3, &painting));
            Draw(canvas, painting);
            var id = (ushort)glyph;
            using var one = SKTextBlob.Create((nint)(&id), 2, SKTextEncoding.GlyphId, font);
            if (one != null) reference.DrawText(one, 0, 0, paint);
            colored++;
            var d = Measure(ours, theirs);
            sumColor += d;
            // Pictures are scaled with another filter, and "plus" is not exact.
            if (d > 0.03) failed.Add($"color {glyph}: {d:0.0000}");
            if (d > worstColor) (worstColor, worst) = (d, glyph);
            if (output != "-" && sheet.Count < 200) sheet.Add((ours.Copy(), theirs.Copy()));
        }

        Console.WriteLine($"{name}: {outlines} outlines, worst difference {worstOutline:0.0000}, {failed.Count} glyphs too different; {colored} colored, average {(colored > 0 ? sumColor / colored : 0):0.0000}, " +
            $"worst {worstColor:0.0000} at glyph {worst}");
        foreach (var f in failed.Take(5)) Console.WriteLine("  " + f);
        if (sheet.Count > 0) Save(sheet, Path.Combine(output, name.Replace('#', '-') + ".png"));
        return failed.Count;
    }

    /// <summary>The average difference of a channel, from 0 to 1.</summary>
    private static double Measure(SKBitmap a, SKBitmap b)
    {
        ReadOnlySpan<byte> x = a.GetPixelSpan(), y = b.GetPixelSpan();
        long sum = 0;
        for (var i = 0; i < x.Length; i++) sum += Math.Abs(x[i] - y[i]);
        return sum / 255.0 / x.Length;
    }

    /// <summary>Ours above, Skia's below.</summary>
    private static void Save(List<(SKBitmap Ours, SKBitmap Theirs)> pictures, string path)
    {
        const int columns = 12;
        var rows = (pictures.Count + columns - 1) / columns;
        using var surface = SKSurface.Create(new SKImageInfo(columns * Side, rows * 2 * Side));
        surface.Canvas.Clear(SKColors.White);
        for (var i = 0; i < pictures.Count; i++)
        {
            surface.Canvas.DrawBitmap(pictures[i].Ours, i % columns * Side, i / columns * 2 * Side);
            surface.Canvas.DrawBitmap(pictures[i].Theirs, i % columns * Side, (i / columns * 2 + 1) * Side);
        }
        using var image = surface.Snapshot();
        using var png = image.Encode(SKEncodedImageFormat.Png, 90);
        File.WriteAllBytes(path, png.ToArray());
    }

    // ---- Page stream

    private static void Require(bool condition, string rule)
    {
        if (!condition) throw new Exception("page stream: " + rule);
    }

    private static SKPath ToPath(byte* verbs, uint verbCount, float* n, uint numberCount)
    {
        var path = new SKPath();
        var end = n + numberCount;
        var open = false;
        for (uint i = 0; i < verbCount; i++)
        {
            Require(open || verbs[i] == 0, "a contour starts with MOVE");
            open = verbs[i] != 3;
            switch (verbs[i])
            {
                case 0: path.MoveTo(n[0], n[1]); n += 2; break;
                case 1: path.LineTo(n[0], n[1]); n += 2; break;
                case 2: path.CubicTo(n[0], n[1], n[2], n[3], n[4], n[5]); n += 6; break;
                case 3: path.Close(); break;
                default: throw new Exception("verb");
            }
        }
        Require(n == end, "the count of numbers");
        return path;
    }

    private static readonly SKBlendMode[] Blends =
    [
        SKBlendMode.SrcOver, SKBlendMode.Multiply, SKBlendMode.Screen, SKBlendMode.Overlay, SKBlendMode.Darken, SKBlendMode.Lighten, SKBlendMode.ColorDodge, SKBlendMode.ColorBurn,
        SKBlendMode.HardLight, SKBlendMode.SoftLight, SKBlendMode.Difference, SKBlendMode.Exclusion, SKBlendMode.Hue, SKBlendMode.Saturation, SKBlendMode.Color, SKBlendMode.Luminosity
    ];

    private static SKColor ToColor(uint c) => new((byte)c, (byte)(c >> 8), (byte)(c >> 16), (byte)(c >> 24));

    private static void Draw(SKCanvas canvas, Clef.Painting painting)
    {
        var gradients = new List<SKShader>();
        var at = painting.Records;
        var end = at + painting.Length;
        var open = new Stack<string>();
        using var paint = new SKPaint { IsAntialias = true };
        while (at < end)
        {
            var op = ((uint*)at)[0];
            var length = ((uint*)at)[1];
            var u = (uint*)(at + 8);
            var f = (float*)u;
            at += 8 + length;
            Require(length % 4 == 0 && at <= end, "lengths");
            switch (op)
            {
                case 2:
                    paint.Shader = null;
                    paint.BlendMode = SKBlendMode.SrcOver;
                    paint.Color = ToColor(u[4]);
                    canvas.DrawRect(f[0], f[1], f[2], f[3], paint);
                    break;
                case 8: canvas.Save(); open.Push("save"); break;
                case 9: Require(open.Pop() == "save", "RESTORE"); canvas.Restore(); break;
                case 10:
                {
                    var numbers = (float*)((byte*)(u + 3) + ((u[1] + 3) & ~3u));
                    using var path = ToPath((byte*)(u + 3), u[1], numbers, u[2]);
                    Require((byte*)(numbers + u[2]) == at, "CLIP length");
                    canvas.ClipPath(path, SKClipOperation.Intersect, true);
                    break;
                }
                case 11:
                {
                    var verbs = (byte*)(u + 12 + u[9]);
                    var numbers = (float*)(verbs + ((u[10] + 3) & ~3u));
                    using var path = ToPath(verbs, u[10], numbers, u[11]);
                    Require((byte*)(numbers + u[11]) == at, "PATH length");
                    Require(u[3] == 1 && f[5] >= 1 && u[2] < 16, "PATH fields");
                    paint.Color = ToColor(u[0]);
                    // The numbers go on after the 3 that the page has.
                    Require(u[1] == 0 || u[1] > 3 && u[1] - 3 <= gradients.Count, "gradient number");
                    paint.Shader = u[1] == 0 ? null : gradients[(int)u[1] - 4];
                    paint.BlendMode = Blends[u[2]];
                    canvas.DrawPath(path, paint);
                    break;
                }
                case 12: gradients.Add(ToShader(u, f)); break;
                case 14:
                {
                    using var image = SKImage.FromEncodedData(new ReadOnlySpan<byte>(painting.Image, (int)painting.ImageLength));
                    using var smooth = new SKPaint { FilterQuality = SKFilterQuality.Medium, IsAntialias = true, Color = new SKColor(0, 0, 0, (byte)u[5]) };
                    canvas.DrawImage(image, SKRect.Create(f[1], f[2], f[3], f[4]), smooth);
                    break;
                }
                case 15:
                {
                    Require(u[6] == 2 && u[5] < 16 && u[4] < 256, "LAYER fields");
                    using var layer = new SKPaint { Color = new SKColor(0, 0, 0, (byte)u[4]), BlendMode = Blends[u[5]] };
                    canvas.SaveLayer(layer);
                    open.Push("layer");
                    break;
                }
                case 16:
                {
                    Require(open.Pop() == "layer", "LAYER_MASK");
                    using var mask = new SKPaint { BlendMode = SKBlendMode.DstIn };
                    if (u[0] == 1) mask.ColorFilter = SKColorFilter.CreateLumaColor();
                    canvas.SaveLayer(mask);
                    open.Push("mask");
                    break;
                }
                case 17:
                    if (open.Pop() == "mask") canvas.Restore();
                    canvas.Restore();
                    break;
                default: throw new Exception($"record {op}");
            }
        }
        Require(open.Count == 0, "balance");
        foreach (var g in gradients) g.Dispose();
    }

    private static SKShader ToShader(uint* u, float* f)
    {
        var count = (int)u[14];
        var stops = f + 15;
        var colors = new SKColor[count];
        var offsets = new float[count];
        for (var i = 0; i < count; i++)
        {
            offsets[i] = stops[2 * i];
            colors[i] = ToColor(((uint*)stops)[2 * i + 1]);
            Require(i == 0 ? offsets[i] == 0 : offsets[i] >= offsets[i - 1], "offsets");
        }
        Require(count >= 2 && offsets[count - 1] == 1 && u[1] == 3, "last offset");
        var g = f + 8;
        var m = new SKMatrix(f[2], f[4], f[6], f[3], f[5], f[7], 0, 0, 1);
        return u[0] switch
        {
            1 => SKShader.CreateLinearGradient(new SKPoint(g[0], g[1]), new SKPoint(g[2], g[3]), colors, offsets, SKShaderTileMode.Clamp, m),
            2 => SKShader.CreateTwoPointConicalGradient(new SKPoint(g[0], g[1]), g[2], new SKPoint(g[3], g[4]), g[5], colors, offsets, SKShaderTileMode.Clamp, m),
            3 => SKShader.CreateSweepGradient(new SKPoint(g[0], g[1]), colors, offsets, SKShaderTileMode.Clamp, g[2], g[3], m),
            _ => throw new Exception("gradient kind")
        };
    }
}
