using System.Buffers.Binary;

namespace Clef.Pdf.Tests;

public class FontTests
{
    /// <summary>A number of the font file itself.</summary>
    private static short Table(byte[] file, string name, int offset) => BinaryPrimitives.ReadInt16BigEndian(file.AsSpan(Place(file, name) + offset));

    /// <summary>Where a table of the file begins.</summary>
    internal static int Place(byte[] file, string name)
    {
        for (var i = 0; i < BinaryPrimitives.ReadUInt16BigEndian(file.AsSpan(4)); i++)
        {
            var entry = file.AsSpan(12 + 16 * i);

            if (entry[..4].SequenceEqual(System.Text.Encoding.ASCII.GetBytes(name)))
                return BinaryPrimitives.ReadInt32BigEndian(entry[8..]);
        }

        throw new ArgumentException(name);
    }

    [Test]
    public void NamesAndMetricsAreThoseOfTheFile([Values("Lato-Regular.ttf", "Lato-Bold.ttf")] string name)
    {
        var file = TestData.FontFile(name);
        using var font = PdfFont.Open(file);
        var em = (float)(ushort)Table(file, "head", 18);
        var m = font.Metrics;
        Assert.That(font.FamilyName, Is.EqualTo("Lato"));
        Assert.That(font.StyleName, Is.EqualTo(name.Contains("Bold") ? "Bold" : "Regular"));
        Assert.That(font.Weight, Is.EqualTo(Table(file, "OS/2", 4)));
        Assert.That(font.Width, Is.EqualTo(Table(file, "OS/2", 6)));
        Assert.That(font.Slant, Is.EqualTo(PdfFontSlant.Upright));
        Assert.That(font.UnitsPerEm, Is.EqualTo((int)em));
        Assert.That(font.GlyphCount, Is.EqualTo(Table(file, "maxp", 4)));
        Assert.That(font.HasColorGlyphs, Is.False);
        Assert.That(m.Ascent, Is.EqualTo(-Table(file, "hhea", 4) / em));
        Assert.That(m.Descent, Is.EqualTo(-Table(file, "hhea", 6) / em));
        Assert.That(m.LineGap, Is.EqualTo(Table(file, "hhea", 8) / em));
        Assert.That(m.TypographicAscent, Is.EqualTo(-Table(file, "OS/2", 68) / em));
        Assert.That(m.TypographicDescent, Is.EqualTo(-Table(file, "OS/2", 70) / em));
        Assert.That(m.WindowsAscent, Is.EqualTo(-(ushort)Table(file, "OS/2", 74) / em));
        Assert.That(m.WindowsDescent, Is.EqualTo((ushort)Table(file, "OS/2", 76) / em));
        Assert.That(m.StrikeoutPosition, Is.EqualTo(-Table(file, "OS/2", 28) / em));
        Assert.That(m.UnderlinePosition, Is.EqualTo(-Table(file, "post", 8) / em));
        Assert.That(m.UnderlineThickness, Is.EqualTo(Table(file, "post", 10) / em));
        Assert.That(m.Bounds.X, Is.EqualTo(Table(file, "head", 36) / em));
        Assert.That(m.Bounds.Bottom, Is.EqualTo(-Table(file, "head", 38) / em).Within(1e-6));
        Assert.That(m.LineHeight, Is.EqualTo(m.Descent - m.Ascent + m.LineGap).Within(1e-6));
        Assert.That(m.Ascent, Is.Negative, "y goes down");
        Assert.That(font.ToArray(), Is.EqualTo(file));
    }

    [Test]
    public void MetricsOfASize()
    {
        var file = TestData.FontFile("Lato-Bold.ttf");
        var (m, line) = (TestData.Bold.Metrics, TestData.Bold.GetMetrics(20));
        float[] expected = [m.Ascent, m.Descent, m.LineGap, m.XHeight, m.CapHeight, m.UnderlinePosition, m.UnderlineThickness, m.AverageWidth, m.Bounds.X, m.Bounds.Y, m.Bounds.Right, m.Bounds.Bottom];
        float[] actual = [line.Ascent, line.Descent, line.LineGap, line.XHeight, line.CapHeight, line.UnderlinePosition, line.UnderlineThickness, line.AverageWidth, line.Left, line.Top, line.Right, line.Bottom];
        Assert.That(actual, Is.EqualTo(expected.Select(x => 20 * x)).Within(1e-3));
        Assert.That(line.HasUnderline);

        // What the font does not say comes from its glyphs.
        file = (byte[])file.Clone();
        "XX/2"u8.CopyTo(file.AsSpan(file.AsSpan().IndexOf("OS/2"u8)));
        using var without = PdfFont.Open(file);
        Assert.That(without.Metrics.XHeight, Is.Zero);
        Assert.That(without.GetMetrics(20).XHeight, Is.EqualTo(line.XHeight).Within(.3));
        Assert.That(() => without.GetMetrics(0), Throws.InstanceOf<ArgumentException>());
        Assert.That(() => without.GetMetrics(float.PositiveInfinity), Throws.InstanceOf<ArgumentException>());
    }

    [Test]
    public void GlyphsAndAdvances()
    {
        var font = TestData.Regular;
        Span<uint> glyphs = stackalloc uint[3];
        font.GetGlyphs(['A', 0x65E5, 'B'], glyphs);
        Assert.That((glyphs[0], glyphs[1], glyphs[2]), Is.EqualTo((font.GetGlyph('A'), 0u, font.GetGlyph('B'))));
        Assert.That(font.GetGlyph('A'), Is.Not.Zero);
        Assert.That(font.GetAdvance(font.GetGlyph('A')), Is.InRange(.5f, .8f));
        Assert.That(font.GetAdvance(uint.MaxValue), Is.Zero);
        Assert.That(font.HasColorGlyph(font.GetGlyph('A')), Is.False);
        Assert.That(() => font.GetGlyphs([1, 2], new uint[1]), Throws.ArgumentException);
    }

    [Test]
    public void AnOutlineCoversTheSamePixelsAsTheGlyph()
    {
        foreach (var font in new[] { TestData.Regular, TestData.Bold })
        {
            var picture = Mutool.Draw(TestData.Page(page =>
            {
                var path = new PdfPath();
                var glyph = font.GetGlyph('R');
                page.DrawGlyphs(font, 100, 10, 120, [new PdfGlyph(glyph, 0, 0, 0)], "R", PdfColor.Black);
                font.GetOutline(glyph, path);
                page.Translate(110, 120);
                page.Transform(System.Numerics.Matrix3x2.CreateScale(100));
                page.FillPath(path, PdfColor.Black);
                font.GetOutline(font.GetGlyph(' '), path);
                Assert.That(path.IsEmpty);
            }))[0];
            var different = 0;

            for (var y = 0; y < 200; y++)
            {
                for (var x = 0; x < 100; x++)
                    different += Math.Abs(picture[x, y].R - picture[x + 100, y].R) > 64 ? 1 : 0;
            }

            Assert.That(different, Is.LessThan(30));
            Assert.That(picture.IsBlank, Is.False);
        }

        Assert.That(() => TestData.Regular.GetOutline(1_000_000, new PdfPath()), Throws.InstanceOf<ArgumentException>());
    }

    [Test]
    public void BadFiles()
    {
        Assert.That(() => PdfFont.Open([]), Throws.InstanceOf<PdfException>());
        Assert.That(() => PdfFont.Open("no font, but long enough to be looked at"u8), Throws.InstanceOf<PdfException>().With.Property("Error").EqualTo(PdfError.InvalidData));
        var file = TestData.FontFile("Lato-Regular.ttf");
        Assert.That(() => PdfFont.Open(file.AsSpan(0, 1000)), Throws.InstanceOf<PdfException>());
        Assert.That(() => PdfFont.Open(file, 1), Throws.InstanceOf<ArgumentException>());
        Assert.That(() => PdfFont.Open(file, 0, -1), Throws.InstanceOf<ArgumentException>());
        Assert.That(PdfFont.CountFaces(file), Is.EqualTo(1));
    }

    /// <summary>Damaged files give an exception or a font, never a crash.</summary>
    [Test]
    public void DamagedFilesDoNoHarm()
    {
        var file = TestData.FontFile("Lato-Regular.ttf");
        var random = new Random(5);
        var opened = 0;

        for (var i = 0; i < 150; i++)
        {
            var bad = (byte[])file.Clone();

            for (var k = 0; k < 20; k++)
                bad[random.Next(i % 2 == 0 ? 400 : bad.Length)] = (byte)random.Next(256);

            try
            {
                using var font = PdfFont.Open(bad);
                TestData.Page(page => page.DrawText(font, 12, 0, 50, "Hamburg office", PdfColor.Black));
                opened++;
            }
            catch (Exception exception) when (exception is PdfException or ArgumentException)
            {
            }
        }

        TestContext.WriteLine($"{opened} of 150 could be used");
    }

    [Test]
    public void ShapingOptionsAreUsed()
    {
        using var shaper = new TextShaper();
        var ligature = shaper.Shape(TestData.Regular, "office").Count;
        var plain = shaper.Shape(TestData.Regular, "office", new ShapingOptions { Features = new FontFeature[] { new("liga", 0), new("clig", 0), new("dlig", 0) } }).Count;
        Assert.That(plain, Is.EqualTo(6));
        Assert.That(ligature, Is.LessThan(6));
        Assert.That(() => new FontFeature("toolong"), Throws.ArgumentException);
        Assert.That(shaper.Shape(TestData.Regular, "x", new ShapingOptions { Language = "de", Script = "Latn" }).Count, Is.EqualTo(1));
        Assert.That(() => shaper.Shape(TestData.Regular, "x", new ShapingOptions { Script = "x" }), Throws.ArgumentException);
        Assert.That(() => shaper.Shape(null!, "x"), Throws.ArgumentNullException);
        Assert.That(shaper.Shape(TestData.Regular, "x").Count, Is.EqualTo(1), "still usable");
    }

    /// <summary>What a reader finds and copies.</summary>
    [Test]
    public void TextIsFoundAsItWasWritten()
    {
        var pdf = TestData.Page(page =>
        {
            page.DrawText(TestData.Regular, 12, 10, 30, "office affluent – Überfluß", PdfColor.Black);
            page.DrawText(TestData.Bold, 12, 10, 50, "e\u0301 a\u200Bb", PdfColor.Black);
        });
        var lines = Mutool.Text(pdf).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.That(lines[0], Is.EqualTo("office affluent – Überfluß"));
        Assert.That(lines[1], Is.EqualTo("e\u0301 ab").Or.EqualTo("\u00E9 ab"), "without the character that is not seen");
    }

    [Test]
    public void ManyThreadsShareAFont()
    {
        var one = TestData.Page(page => page.DrawText(TestData.Regular, 12, 10, 30, "shared by all", PdfColor.Black));
        Parallel.For(0, 200, i =>
        {
            Assert.That(TestData.Page(page => page.DrawText(TestData.Regular, 12, 10, 30, "shared by all", PdfColor.Black)).AsSpan().SequenceEqual(one));
        });
    }

    [Test]
    public void OpenTypeFontsWithCubicOutlines()
    {
        using var font = TestData.OtherFont("NotoSerif-Regular.otf");
        Assert.That(Mutool.Text(TestData.Page(page => page.DrawText(font, 12, 10, 30, "Serif text", PdfColor.Black))), Is.EqualTo("Serif text"));
    }

    [Test]
    public void SmallFacts()
    {
        var file = TestData.FontFile("Lato-Bold.ttf");
        var font = TestData.Bold;
        Assert.That((font.PostScriptName, font.CanEmbed, font.IsIncomplete, font.HasAllTables), Is.EqualTo(("Lato-Bold", true, false, true)));
        Assert.That(font.FamilyNames, Does.Contain("Lato"));
        Assert.That(font.EmbeddingRights, Is.EqualTo((PdfEmbeddingRights)Table(file, "OS/2", 8)));
        Assert.That(font.Metrics.AverageWidth, Is.EqualTo(Table(file, "OS/2", 2) / (float)font.UnitsPerEm).Within(1e-5));
        Assert.That((font.Metrics.HasUnderline, font.Metrics.HasStrikeout, font.Axes.Count), Is.EqualTo((true, true, 0)));

        // Without the table, the font does not say.
        file = (byte[])file.Clone();
        "XX/2"u8.CopyTo(file.AsSpan(file.AsSpan().IndexOf("OS/2"u8)));
        using var without = PdfFont.Open(file);
        Assert.That((without.EmbeddingRights, without.HasAllTables, without.Metrics.HasStrikeout), Is.EqualTo(((PdfEmbeddingRights?)null, false, false)));
    }

    /// <summary>Lato Regular and Bold in one file.</summary>
    private static byte[] Collection()
    {
        var (regular, bold) = (TestData.FontFile("Lato-Regular.ttf"), TestData.FontFile("Lato-Bold.ttf"));
        var second = 20 + (regular.Length + 3 & ~3);
        var file = new byte[second + bold.Length];
        "ttcf"u8.CopyTo(file);
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(4), 0x00010000);
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(8), 2);

        foreach (var (index, font, start) in new[] { (0, regular, 20), (1, bold, second) })
        {
            BinaryPrimitives.WriteInt32BigEndian(file.AsSpan(12 + 4 * index), start);
            font.CopyTo(file, start);

            for (var i = 0; i < BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(4)); i++)
            {
                var offset = file.AsSpan(start + 12 + 16 * i + 8);
                BinaryPrimitives.WriteInt32BigEndian(offset, BinaryPrimitives.ReadInt32BigEndian(offset) + start);
            }
        }

        return file;
    }

    [Test]
    public void TheFontsOfACollectionShareTheFile()
    {
        var file = Collection();
        Assert.That(PdfFont.CountFaces(file), Is.EqualTo(2));
        var before = Clef.Pdf.Native.MemoryWatch.Used;
        var fonts = PdfFont.OpenAll(file);
        Assert.That(Clef.Pdf.Native.MemoryWatch.Used - before, Is.LessThan(file.Length + 1000));
        Assert.That(fonts.Select(x => x.StyleName), Is.EqualTo(new[] { "Regular", "Bold" }));
        fonts[0].Dispose();
        using var again = fonts[1].OpenFace(0, 1 << 16);
        Assert.That((again.StyleName, again.ShapingScale), Is.EqualTo(("Regular", 1 << 16)));
        Assert.That(() => fonts[1].OpenFace(2), Throws.InstanceOf<ArgumentOutOfRangeException>());
        Assert.That(() => fonts[1].OpenFace(-1), Throws.InstanceOf<ArgumentOutOfRangeException>());
        Assert.That(() => fonts[1].OpenFace(0, -1), Throws.InstanceOf<ArgumentOutOfRangeException>());
        fonts[1].Dispose();
        Assert.That(Mutool.Text(TestData.Page(page => page.DrawText(again, 12, 10, 30, "Hamburg", PdfColor.Black))), Is.EqualTo("Hamburg"));
        Assert.That(again.ToArray().AsSpan(0, 4).ToArray(), Is.EqualTo(new byte[] { 0, 1, 0, 0 }), "a font, not a collection");
        Assert.That(() => PdfFont.OpenAll("nothing"u8), Throws.InstanceOf<PdfException>());
    }

    [Test]
    public void VariableFonts()
    {
        using var font = TestData.OtherFont("Roboto-Variable.ttf");
        var weight = font.Axes.Single(x => x.Tag == "wght");
        Assert.That((weight.Name, weight.Minimum, weight.Default, weight.Maximum), Is.EqualTo(("Weight", 100f, 400f, 900f)));
        using var bold = font.CreateInstance([new FontAxisValue("wght", 900)]);
        Assert.That((bold.GlyphCount, bold.GetGlyph('H'), bold.Axes.Count), Is.EqualTo((font.GlyphCount, font.GetGlyph('H'), 0)));
        Assert.That(bold.GetAdvance(bold.GetGlyph('H')), Is.Not.EqualTo(font.GetAdvance(font.GetGlyph('H'))));

        // Ligatures and kerning are there too, and more ink.
        using var shaper = new TextShaper();
        Assert.That(shaper.Shape(bold, "AVAVAV").GetWidth(1), Is.LessThan(6 * bold.GetAdvance(bold.GetGlyph('A'))));
        var pictures = new[] { font, bold }.Select(x => Mutool.Draw(TestData.Page(page => page.DrawText(x, 40, 10, 60, "Hamburg", PdfColor.Black)))[0]).ToArray();
        int Ink(Mutool.Picture x) => x.Rgb.Count(b => b < 128);
        Assert.That(Ink(pictures[1]), Is.GreaterThan(Ink(pictures[0]) * 1.3));

        using var same = font.CreateInstance([], 1000);
        Assert.That((same.ShapingScale, same.GetAdvance(5)), Is.EqualTo((1000, font.GetAdvance(5))));
        using var outside = font.CreateInstance([new FontAxisValue("wght", 5000), new FontAxisValue("none", 1)]);
        Assert.That(outside.GetAdvance(bold.GetGlyph('H')), Is.EqualTo(bold.GetAdvance(bold.GetGlyph('H'))));
        Assert.That(() => bold.OpenFace(0), Throws.InvalidOperationException);
        Assert.That(() => TestData.Regular.CreateInstance([]), Throws.InstanceOf<PdfException>().With.Property("Error").EqualTo(PdfError.NotSupported));
        Assert.That(() => new FontAxisValue("wght", float.NaN), Throws.ArgumentException);
        Assert.That(() => new FontAxisValue("w", 1), Throws.ArgumentException);
    }

    [Test]
    public void Subsets()
    {
        var font = TestData.Regular;
        uint[] glyphs = [font.GetGlyph('H'), font.GetGlyph('ä')];

        foreach (var keepTables in new[] { false, true })
        {
            var file = font.CreateSubset(glyphs, keepTables);
            Assert.That(file, Has.Length.LessThan(font.ToArray().Length / 4));
            using var small = PdfFont.Open(file);
            var (whole, part) = (new PdfPath(), new PdfPath());

            foreach (var glyph in glyphs)
            {
                font.GetOutline(glyph, whole);
                small.GetOutline(glyph, part);
                Assert.That(part.Points.ToArray(), Is.EqualTo(whole.Points.ToArray()).And.Not.Empty);
                Assert.That(small.GetAdvance(glyph), Is.EqualTo(font.GetAdvance(glyph)));
            }

            small.GetOutline(font.GetGlyph('B'), part);
            Assert.That(part.IsEmpty);
            Assert.That((small.FamilyName, small.GetGlyph('H'), small.HasAllTables), Is.EqualTo(("Lato", glyphs[0], true)));
            Assert.That((small.GetGlyph('B') != 0, small.GetGlyph('H') < small.GlyphCount), Is.EqualTo((keepTables, true)));
        }

        Assert.That(() => font.CreateSubset([(uint)font.GlyphCount]), Throws.InstanceOf<ArgumentException>());
    }
}
