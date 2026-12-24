using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace Clef.Pdf.Tests;

public class ColorGlyphTests
{
    /// <summary>
    /// Lato with a COLR table: "A" is a red "I" and a blue "." with the outlines of the font, and "B" a "B" in the color of the text.
    /// </summary>
    internal static readonly PdfFont Font = MakeFont();

    private static PdfFont MakeFont()
    {
        var file = TestData.FontFile("Lato-Regular.ttf");
        using var plain = PdfFont.Open(file);
        ushort Glyph(char c) => (ushort)plain.GetGlyph(c);
        (ushort Glyph, (ushort Glyph, ushort Color)[] Layers)[] glyphs =
        [
            (Glyph('A'), [(Glyph('I'), 0), (Glyph('.'), 1)]),
            (Glyph('B'), [(Glyph('B'), 0xFFFF)]),
        ];
        Array.Sort(glyphs, (a, b) => a.Glyph - b.Glyph);
        var layers = glyphs.SelectMany(x => x.Layers).ToArray();
        var colr = new Writer().U16(0).U16(glyphs.Length).U32(14).U32(14 + 6 * glyphs.Length).U16(layers.Length);
        var first = 0;

        foreach (var x in glyphs)
        {
            colr.U16(x.Glyph).U16(first).U16(x.Layers.Length);
            first += x.Layers.Length;
        }

        foreach (var x in layers)
            colr.U16(x.Glyph).U16(x.Color);

        // Blue, green, red, alpha.
        var cpal = new Writer().U16(0).U16(2).U16(1).U16(2).U32(14).U16(0).U32(0x0000FFFF).U32(0xFF0000FF);
        return PdfFont.Open(WithTables(file, ("COLR", colr.ToArray()), ("CPAL", cpal.ToArray())));
    }

    /// <summary>Lato with an sbix table: each letter is a picture of 8 x 8 pixels in one color.</summary>
    internal static PdfFont WithPictures(params (char Letter, uint Color)[] pictures)
    {
        var file = TestData.FontFile("Lato-Regular.ttf");
        using var plain = PdfFont.Open(file);
        var byGlyph = pictures.ToDictionary(x => (int)plain.GetGlyph(x.Letter), x => TestData.Png(8, 8, (_, _) => x.Color));
        var head = new Writer().U16(8).U16(72);
        var data = new Writer();
        var start = 4 + 4 * (plain.GlyphCount + 1);

        for (var glyph = 0; glyph <= plain.GlyphCount; glyph++)
        {
            head.U32(start + data.Length);

            if (byGlyph.TryGetValue(glyph, out var png))
                data.U16(0).U16(0).Bytes("png "u8).Bytes(png);
        }

        return PdfFont.Open(WithTables(file, ("sbix", new Writer().U16(1).U16(1).U32(1).U32(12).Bytes(head.ToArray()).Bytes(data.ToArray()).ToArray())));
    }

    private sealed class Writer
    {
        private readonly List<byte> bytes = [];

        public Writer U16(int value)
        {
            bytes.AddRange([(byte)(value >> 8), (byte)value]);
            return this;
        }

        public Writer U32(long value) => U16((int)(value >> 16) & 0xFFFF).U16((int)value & 0xFFFF);

        public Writer Bytes(ReadOnlySpan<byte> more)
        {
            bytes.AddRange(more.ToArray());
            return this;
        }

        public int Length => bytes.Count;

        public byte[] ToArray() => [.. bytes];
    }

    private static byte[] WithTables(byte[] file, params (string Name, byte[] Data)[] more)
    {
        var tables = new List<(string Name, byte[] Data)>(more);

        for (var i = 0; i < BinaryPrimitives.ReadUInt16BigEndian(file.AsSpan(4)); i++)
        {
            var entry = file.AsSpan(12 + 16 * i, 16);
            var at = BinaryPrimitives.ReadInt32BigEndian(entry[8..]);
            tables.Add((Encoding.ASCII.GetString(entry[..4]), file[at..(at + BinaryPrimitives.ReadInt32BigEndian(entry[12..]))]));
        }

        tables.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        var head = new Writer().U32(0x00010000).U16(tables.Count).U16(256).U16(4).U16(tables.Count * 16 - 256);
        var body = new MemoryStream();

        foreach (var (name, data) in tables)
        {
            var tag = Encoding.ASCII.GetBytes(name);
            head.U32(BinaryPrimitives.ReadUInt32BigEndian(tag)).U32(0).U32(12 + 16 * tables.Count + body.Length).U32(data.Length);
            body.Write(data);
            body.Write(new byte[-data.Length & 3]);
        }

        return [.. head.ToArray(), .. body.ToArray()];
    }

    private static (int Red, int Blue, int Black) Count(Mutool.Picture picture)
    {
        var (red, blue, black) = (0, 0, 0);

        for (var i = 0; i < picture.Rgb.Length; i += 3)
        {
            var (r, g, b) = (picture.Rgb[i], picture.Rgb[i + 1], picture.Rgb[i + 2]);
            red += r > 200 && g < 60 && b < 60 ? 1 : 0;
            blue += b > 200 && r < 60 && g < 60 ? 1 : 0;
            black += r < 60 && g < 60 && b < 60 ? 1 : 0;
        }

        return (red, blue, black);
    }

    [Test]
    public void TheFontIsKnownToHaveColors()
    {
        Assert.That(Font.HasColorGlyphs);
        Assert.That(Font.HasColorGlyph(Font.GetGlyph('A')));
        Assert.That(Font.HasColorGlyph(Font.GetGlyph('C')), Is.False);
    }

    /// <summary>In every way to draw text, and the text can still be found.</summary>
    [Test]
    public void ColorGlyphsAreDrawnInTheirColors([Values("text", "shaped", "placed", "added", "block")] string way)
    {
        var pdf = TestData.Pdf(pdf =>
        {
            var page = pdf.BeginPage(300, 200);
            using var shaper = new TextShaper();
            using var block = pdf.CreateBlock();
            const string Text = "CACB";
            PdfGlyph At(int i) => new(Font.GetGlyph(Text[i]), i * .7f * 60, 0, i);

            switch (way)
            {
                case "text":
                    page.DrawText(Font, 60, 20, 100, Text, PdfColor.Black);
                    break;
                case "shaped":
                    var shaped = shaper.Shape(Font, Text);
                    page.DrawGlyphs(shaped, 0, shaped.Count, 60, 20, 100, PdfColor.Black);
                    break;
                case "placed":
                    page.DrawGlyphs(Font, 60, 20, 100, [At(0), At(1), At(2), At(3)], Text, PdfColor.Black);
                    break;
                case "added":
                    var glyphs = page.AddGlyphs(Font, 60, 20, 100, 4, Text, PdfColor.Black);

                    for (var i = 0; i < 4; i++)
                        glyphs[i] = At(i);

                    break;
                default:
                    block.DrawText(Font, 30, 0, 0, Text, PdfColor.Black);
                    page.DrawBlock(block, Matrix3x2.CreateScale(2) * Matrix3x2.CreateTranslation(20, 100));
                    break;
            }

            page.Finish();
        });
        var (red, blue, black) = Count(Mutool.Draw(pdf)[0]);
        // As much as the parts have when they are drawn alone.
        var parts = Count(Mutool.Draw(TestData.Page(page =>
        {
            page.DrawText(TestData.Regular, 60, 20, 100, "I", PdfColor.FromRgb(255, 0, 0));
            page.DrawText(TestData.Regular, 60, 60, 100, ".", PdfColor.FromRgb(0, 0, 255));
            page.DrawText(TestData.Regular, 60, 100, 100, "CCB", PdfColor.Black);
        }))[0]);
        Assert.That(parts.Blue, Is.GreaterThan(15));
        Assert.That(red, Is.EqualTo(parts.Red).Within(80));
        Assert.That(blue, Is.EqualTo(parts.Blue).Within(20));
        Assert.That(black, Is.EqualTo(parts.Black).Within(120));
        Assert.That(Mutool.Text(pdf).Replace(" ", "").Replace("\n", ""), Is.EqualTo("CACB"));
    }

    [Test]
    public void TheTextColorAndItsOpacityAreUsed()
    {
        var red = PdfColor.FromRgb(255, 0, 0);
        Assert.That(Count(Mutool.Draw(TestData.Page(page => page.DrawText(Font, 60, 20, 100, "B", red)))[0]).Red, Is.GreaterThan(300));
        Assert.That(Count(Mutool.Draw(TestData.Page(page => page.DrawText(Font, 60, 20, 100, "A", PdfColor.Black.WithOpacity(.3f))))[0]).Red, Is.Zero);
    }

    [Test]
    public void AfterTheFirstTimeNothingIsAllocated()
    {
        using var pdf = new PdfWriter(Stream.Null);
        var page = pdf.BeginPage(300, 200);

        void Draw()
        {
            for (var i = 0; i < 200; i++)
                page.DrawText(Font, 12, 0, 20, "ABC", PdfColor.Black);
        }

        Draw();
        Draw();
        var before = GC.GetAllocatedBytesForCurrentThread();
        Draw();
        Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero);
    }

    [Test]
    public void AWrongGlyphLeavesTheRecordingAsItWas()
    {
        using var pdf = new PdfWriter(Stream.Null);
        var page = pdf.BeginPage(300, 200);
        page.DrawText(Font, 12, 0, 20, "A", PdfColor.Black);
        var before = page.Records;
        var a = Font.GetGlyph('A');
        Assert.That(() => page.DrawGlyphs(Font, 12, 0, 0, [new(a, 0, 0, 0), new(1_000_000, 0, 0, 1)], "AB", PdfColor.Black), Throws.ArgumentException);
        Assert.That(() => page.DrawGlyphs(Font, 12, 0, 0, [new(a, 0, 0, 0), new(a, float.NaN, 0, 1)], "AB", PdfColor.Black), Throws.ArgumentException);
        page.Transform(Matrix3x2.CreateScale(1e36f));
        Assert.That(() => page.DrawGlyphs(Font, 1000, 0, 0, [new(a, 0, 0, 0)], "A", PdfColor.Black), Throws.InstanceOf<ArgumentException>());
        Assert.That(page.Records, Is.EqualTo(before));
        var mark = page.Mark();
        page.AddGlyphs(Font, 12, 0, 0, 2, "AB", PdfColor.Black)[1] = new(a, 0, 0, 7);
        Assert.That(() => page.Save(), Throws.ArgumentException);
        page.RollBack(mark);
        Assert.That(page.Records, Is.EqualTo(before));
    }

    [Test]
    public void InPicturesAndOnManyThreads()
    {
        using var renderer = new PageRenderer();
        var page = renderer.BeginPage(60, 60);
        page.DrawText(Font, 60, 5, 50, "A", PdfColor.Black);
        var pixels = new byte[60 * 60 * 4];
        renderer.Render(page, pixels, 60, 60, 1);
        Assert.That(Enumerable.Range(0, 3600).Count(i => pixels[4 * i] > 200 && pixels[4 * i + 2] < 50), Is.GreaterThan(100));

        TestData.Pdf(pdf =>
        {
            var pages = Enumerable.Range(0, 8).Select(_ => pdf.BeginPage(300, 200)).ToArray();
            Parallel.ForEach(pages, x =>
            {
                for (var i = 0; i < 300; i++)
                    x.DrawText(Font, 12, 0, 20, "ABAB", PdfColor.FromRgb(0, 0, (byte)i));
            });

            foreach (var x in pages)
                x.Finish();
        });
    }

    [Test]
    public void PicturesAsGlyphs()
    {
        using var font = WithPictures(('A', 0xFF0000FF), ('B', 0xFFFF0000));
        var pdf = TestData.Page(page => page.DrawText(font, 60, 20, 100, "ABA", PdfColor.Black));
        var (red, blue, black) = Count(Mutool.Draw(pdf)[0]);
        Assert.That(red, Is.GreaterThan(1000));
        Assert.That(blue, Is.GreaterThan(1000));
        Assert.That(black, Is.Zero);
        Assert.That(Mutool.Text(pdf).Replace(" ", ""), Is.EqualTo("ABA"));
    }

    /// <summary>A font with pictures of glyphs, which only macOS has.</summary>
    [Test]
    public void PicturesOfGlyphs()
    {
        const string File = "/System/Library/Fonts/Apple Color Emoji.ttc";

        if (!System.IO.File.Exists(File))
            Assert.Ignore("Not on this system.");

        using var font = PdfFont.Open(System.IO.File.ReadAllBytes(File));
        const string Text = "\U0001F600\U0001F1E9\U0001F1EA\U0001F600";
        var pdf = TestData.Page(page => page.DrawText(font, 60, 20, 100, Text, PdfColor.Black));
        var picture = Mutool.Draw(pdf)[0];
        Assert.That(Enumerable.Range(0, picture.Rgb.Length / 3).Count(i => picture.Rgb[3 * i] > 200 && picture.Rgb[3 * i + 2] < 100), Is.GreaterThan(1000), "yellow");
        Assert.That(Mutool.Text(pdf).Replace(" ", ""), Is.EqualTo(Text));
    }

    /// <summary>Draws the parts on a page, as someone else would on something else.</summary>
    private sealed class OnCanvas(PdfWriter pdf, PdfCanvas canvas) : ColorGlyphVisitor
    {
        public int Calls { get; private set; }

        public override void Save() => canvas.Save();
        public override void Restore() => canvas.Restore();
        public override void ClipPath(PdfPath path, PdfFillRule rule) => canvas.ClipPath(path, rule);

        public override void FillPath(PdfPath path, in PdfFill fill, PdfFillRule rule)
        {
            Calls++;
            canvas.FillPath(path, fill, rule);
        }

        public override void DrawPicture(ReadOnlySpan<byte> file, in PdfRect box, float opacity)
        {
            Calls++;
            canvas.DrawImage(pdf.AddImage(file), box.X, box.Y, box.Width, box.Height, opacity);
        }

        public override void BeginLayer(float opacity, PdfBlendMode blend, PdfRect? bounds, bool isolated) => canvas.BeginLayer(opacity, blend, bounds, isolated);
        public override void BeginMask(PdfMaskKind kind) => canvas.BeginMask(kind);
        public override void EndLayer() => canvas.EndLayer();
    }

    [Test]
    public void PartsForOtherOutput([Values] bool pictures)
    {
        using var other = WithPictures(('A', 0xFF0000FF), ('B', 0x80FF0000));
        var font = pictures ? other : Font;
        var color = PdfColor.FromRgba(0, 0, 0, 128);
        var drawn = Mutool.Draw(TestData.Pdf(pdf =>
        {
            var page = pdf.BeginPage(200, 100);
            page.DrawText(font, 60, 10, 80, "A", color);
            page.DrawText(font, 60, 110, 80, "B", color);
            page.Finish();
            page = pdf.BeginPage(200, 100);
            var visitor = new OnCanvas(pdf, page);

            foreach (var (letter, x) in new[] { ('A', 10), ('B', 110) })
            {
                var before = visitor.Calls;
                page.CurrentTransform = new Matrix3x2(60, 0, 0, 60, x, 80);
                font.VisitColorGlyph(font.GetGlyph(letter), color, visitor);
                Assert.That(visitor.Calls, Is.GreaterThan(before));
            }

            var calls = visitor.Calls;
            font.VisitColorGlyph(font.GetGlyph('x'), color, visitor);
            TestData.Regular.VisitColorGlyph(5, color, visitor);
            Assert.That(visitor.Calls, Is.EqualTo(calls));
            page.Finish();
        }));
        Assert.That(drawn[1].Rgb, Is.EqualTo(drawn[0].Rgb));
        Assert.That(drawn[0].IsBlank, Is.False);
        Assert.That(() => font.VisitColorGlyph(1, color, null!), Throws.ArgumentNullException);
    }
}
