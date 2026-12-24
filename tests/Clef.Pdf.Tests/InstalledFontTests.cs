namespace Clef.Pdf.Tests;

public class InstalledFontTests
{
    private string folder = null!;

    /// <summary>Fonts in folders inside of each other, next to files that are none.</summary>
    [SetUp]
    public void Create()
    {
        folder = Directory.CreateTempSubdirectory("clef-fonts-").FullName;
        Directory.CreateDirectory(Path.Combine(folder, "a", "b"));
        File.WriteAllBytes(Path.Combine(folder, "a", "b", "Lato-Bold.TTF"), TestData.FontFile("Lato-Bold.ttf"));
        File.WriteAllBytes(Path.Combine(folder, "Lato-Regular.ttf"), TestData.FontFile("Lato-Regular.ttf"));
        File.WriteAllText(Path.Combine(folder, "none.ttf"), "This is not a font.");
        File.WriteAllBytes(Path.Combine(folder, "cut.otf"), TestData.FontFile("Lato-Regular.ttf")[..300]);
        File.WriteAllBytes(Path.Combine(folder, "empty.ttc"), []);
        File.WriteAllBytes(Path.Combine(folder, "hidden.txt"), TestData.FontFile("Lato-Regular.ttf"));
    }

    [TearDown]
    public void Delete() => Directory.Delete(folder, true);

    [Test]
    public void AFolder()
    {
        var fonts = InstalledFonts.Load([folder, folder, Path.Combine(folder, "missing"), ""]);
        Assert.That(fonts.Families, Is.EqualTo(new[] { "Lato" }));
        Assert.That(fonts.Faces.Select(x => (x.FamilyName, x.StyleName, x.PostScriptName, x.Weight, x.Width, x.Slant, x.FaceIndex)), Is.EqualTo(new[]
        {
            ("Lato", "Regular", "Lato-Regular", 400, 5, PdfFontSlant.Upright, 0),
            ("Lato", "Bold", "Lato-Bold", 700, 5, PdfFontSlant.Upright, 0),
        }));
        var bold = fonts.Find("LATO", 600)!;
        Assert.That((bold.StyleName, bold.Path), Is.EqualTo(("Bold", Path.Combine(folder, "a", "b", "Lato-Bold.TTF"))));
        Assert.That(fonts.Find("Lato")!.StyleName, Is.EqualTo("Regular"));
        Assert.That(fonts.FindAll("Lato", 900).Select(x => x.Weight), Is.EqualTo(new[] { 700, 400 }));
        Assert.That((fonts.Find("Lat"), fonts.FindAll("Lat").Count), Is.EqualTo(((InstalledFontFace?)null, 0)));
        Assert.That((bold.HasGlyph('a'), bold.HasGlyph(0x4E00), bold.HasGlyph(-1)), Is.EqualTo((true, false, false)));
        Assert.That(fonts.FindFor('ß', 700)!.StyleName, Is.EqualTo("Bold"));
        Assert.That(fonts.FindFor(0x4E00), Is.Null);

        using (var font = bold.Open(1 << 16))
        {
            Assert.That((font.StyleName, font.ShapingScale), Is.EqualTo(("Bold", 1 << 16)));
            Assert.That(font.ToArray(), Is.EqualTo(TestData.FontFile("Lato-Bold.ttf")));
        }

        File.WriteAllBytes(bold.Path, TestData.FontFile("Lato-Bold.ttf")[..300]);
        Assert.That(() => bold.Open(), Throws.InstanceOf<PdfException>().With.Property("Error").EqualTo(PdfError.InvalidData));
        File.Delete(bold.Path);
        Assert.That(bold.HasGlyph('a'), Is.False);
        Assert.That(() => bold.Open(), Throws.InstanceOf<IOException>());
        Assert.That(() => fonts.Find(null!), Throws.ArgumentNullException);
        Assert.That(() => fonts.Find("Lato", 0), Throws.InstanceOf<ArgumentException>());
        Assert.That(() => fonts.Find("Lato", 400, 10), Throws.InstanceOf<ArgumentException>());
    }

    [Test]
    public void AFile()
    {
        var fonts = InstalledFonts.Load([Path.Combine(folder, "hidden.txt")]);
        Assert.That(fonts.Families, Is.EqualTo(new[] { "Lato" }), "asked for by name");
    }

    /// <summary>Whatever this computer has.</summary>
    [Test]
    public void TheSystem()
    {
        Assert.That(InstalledFonts.GetFolders(), Is.Not.Empty.And.All.Matches<string>(Path.IsPathRooted));
        var fonts = InstalledFonts.Load();
        TestContext.WriteLine($"{fonts.Families.Count} families, {fonts.Faces.Count} fonts");
        Assert.That(fonts.Families, Is.Ordered.Using((System.Collections.IComparer)StringComparer.OrdinalIgnoreCase));

        foreach (var family in fonts.Families)
            Assert.That(fonts.Find(family), Is.Not.Null, family);

        if (OperatingSystem.IsMacOS())
        {
            Assert.That(fonts.Families, Does.Contain("Helvetica").And.None.StartWith("."));
            var chinese = fonts.FindFor(0x4E2D)!;
            using var font = chinese.Open();
            Assert.That(font.GetGlyph(0x4E2D), Is.Not.Zero, chinese.ToString());
        }
    }
}
