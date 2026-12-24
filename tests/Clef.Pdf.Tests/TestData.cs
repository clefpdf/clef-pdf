using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace Clef.Pdf.Tests;

internal static class TestData
{
    public static readonly PdfFont Regular = Font("Lato-Regular.ttf");
    public static readonly PdfFont Bold = Font("Lato-Bold.ttf");

    public static byte[] FontFile(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fonts", name));

    public static byte[] ImageFile(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Images", name));

    public static PdfFont Font(string name) => PdfFont.Open(FontFile(name));

    /// <summary>A font that is not in the repository. The test is skipped where nobody has fetched it.</summary>
    public static PdfFont OtherFont(string name)
    {
        for (var directory = AppContext.BaseDirectory; directory != null; directory = Path.GetDirectoryName(directory))
        {
            foreach (var place in new[] { "compat-fonts", "bench-fonts", "harfbuzz-7.3.0/test/subset/data/fonts" })
            {
                var path = Path.Combine(directory, ".tools", place, name);

                if (File.Exists(path))
                    return PdfFont.Open(File.ReadAllBytes(path));
            }
        }

        Assert.Ignore($"{name} is not there.");
        return null!;
    }

    /// <summary>A PNG file of RGBA pixels.</summary>
    public static byte[] Png(int width, int height, Func<int, int, uint> pixel)
    {
        var raw = new MemoryStream();

        using (var z = new ZLibStream(raw, CompressionLevel.Fastest, true))
        {
            for (var y = 0; y < height; y++)
            {
                z.WriteByte(0);

                for (var x = 0; x < width; x++)
                {
                    var p = pixel(x, y);
                    z.Write([(byte)p, (byte)(p >> 8), (byte)(p >> 16), (byte)(p >> 24)]);
                }
            }
        }

        var file = new MemoryStream();
        file.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10]);
        Chunk("IHDR", [0, 0, (byte)(width >> 8), (byte)width, 0, 0, (byte)(height >> 8), (byte)height, 8, 6, 0, 0, 0]);
        Chunk("IDAT", raw.ToArray());
        Chunk("IEND", []);
        return file.ToArray();

        void Chunk(string name, byte[] data)
        {
            byte[] body = [.. Encoding.ASCII.GetBytes(name), .. data];
            Number((uint)data.Length);
            file.Write(body);
            Number(Crc(body));
        }

        void Number(uint x) => file.Write([(byte)(x >> 24), (byte)(x >> 16), (byte)(x >> 8), (byte)x]);
    }

    private static uint Crc(byte[] data)
    {
        var crc = 0xFFFFFFFF;

        foreach (var b in data)
        {
            crc ^= b;

            for (var k = 0; k < 8; k++)
                crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
        }

        return ~crc;
    }

    public static byte[] Pdf(Action<PdfWriter> draw, PdfWriterOptions? options = null)
    {
        var output = new MemoryStream();

        using (var pdf = new PdfWriter(output, options))
        {
            draw(pdf);
            pdf.Finish();
        }

        return output.ToArray();
    }

    public static byte[] Page(Action<PdfPage> draw, float width = 300, float height = 200) => Pdf(pdf =>
    {
        var page = pdf.BeginPage(width, height);
        draw(page);
        page.Finish();
    });
}

/// <summary>What an independent reader, mutool of MuPDF, sees in a file.</summary>
internal static class Mutool
{
    private static readonly string? Tool = new[] { Environment.GetEnvironmentVariable("MUTOOL"), "/opt/homebrew/bin/mutool", "/usr/local/bin/mutool", "/usr/bin/mutool" }.FirstOrDefault(File.Exists);

    private static int kept;

    public sealed record Picture(int Width, int Height, byte[] Rgb)
    {
        public (byte R, byte G, byte B) this[int x, int y] => (Rgb[(y * Width + x) * 3], Rgb[(y * Width + x) * 3 + 1], Rgb[(y * Width + x) * 3 + 2]);

        /// <summary>The greatest difference of a value, and how many values differ by more than 8.</summary>
        public (int Greatest, int Many) Compare(Picture other)
        {
            Assert.That((Width, Height), Is.EqualTo((other.Width, other.Height)));
            var (greatest, many) = (0, 0);

            for (var i = 0; i < Rgb.Length; i++)
            {
                var d = Math.Abs(Rgb[i] - other.Rgb[i]);
                greatest = Math.Max(greatest, d);
                many += d > 8 ? 1 : 0;
            }

            return (greatest, many);
        }

        public bool IsBlank => Rgb.All(x => x == 255);
    }

    /// <summary>Ignores the test when mutool is older.</summary>
    public static void Require(Version version)
    {
        if (Tool is null)
            Assert.Ignore("mutool is not installed.");

        using var process = Process.Start(new ProcessStartInfo(Tool!, "-v") { RedirectStandardError = true, RedirectStandardOutput = true })!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        var found = System.Text.RegularExpressions.Regex.Match(output + errors.Result, @"\d+\.\d+\.\d+").Value;

        if (Version.Parse(found) < version)
            Assert.Ignore($"mutool {found} is too old for this.");
    }

    /// <summary>All pages. A file that mutool has to repair, or warns about, fails the test.</summary>
    public static Picture[] Draw(byte[] pdf, int dpi = 72)
    {
        Run(pdf, ["draw", "-q", "-F", "ppm", "-r", $"{dpi}", "-o", "OUT"], "%d.ppm", out var files);
        return files.Select(Read).ToArray();
    }

    /// <summary>The text of a page, with line breaks as mutool sees the lines.</summary>
    public static string Text(byte[] pdf, int page = 0) => Pages(pdf)[page];

    public static string[] Pages(byte[] pdf)
    {
        Run(pdf, ["draw", "-q", "-F", "txt", "-o", "OUT"], "%d.txt", out var files);
        return files.Select(x => Encoding.UTF8.GetString(x).TrimEnd('\n', '\f')).ToArray();
    }

    /// <summary>The entries of the side panel, one in a line: title, a tab, and where it leads.</summary>
    public static string Outline(byte[] pdf) => Run(pdf, ["show", "IN", "outline"], "", out _);

    /// <summary>The file without compression, for a look at its operators.</summary>
    public static string Plain(byte[] pdf)
    {
        Run(pdf, ["clean", "-d", "IN", "OUT"], "1.pdf", out var files);
        return Encoding.Latin1.GetString(files[0]);
    }

    private static string Run(byte[] pdf, string[] arguments, string pattern, out byte[][] files)
    {
        if (Tool is null)
            Assert.Ignore("mutool is not installed.");

        var directory = Directory.CreateTempSubdirectory("clef-test-").FullName;

        try
        {
            var input = Path.Combine(directory, "in.pdf");
            File.WriteAllBytes(input, pdf);

            // To look at the files.
            if (Environment.GetEnvironmentVariable("CLEF_KEEP_FILES") is { } keep)
                File.WriteAllBytes(Path.Combine(keep, $"{TestContext.CurrentContext.Test.MethodName}-{Interlocked.Increment(ref kept)}.pdf"), pdf);
            var start = new ProcessStartInfo(Tool!) { RedirectStandardError = true, RedirectStandardOutput = true };

            foreach (var x in arguments)
                start.ArgumentList.Add(x == "OUT" ? Path.Combine(directory, pattern) : x == "IN" ? input : x);

            if (!arguments.Contains("IN"))
                start.ArgumentList.Add(input);

            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.That(process.ExitCode, Is.Zero, error);
            Assert.That(error, Is.Empty, "mutool has something to say about the file");
            files = Directory.GetFiles(directory).Where(x => Path.GetFileName(x) != "in.pdf").OrderBy(x => int.Parse(Regex.Match(Path.GetFileName(x), @"^\d+").Value)).Select(File.ReadAllBytes).ToArray();
            return output.Result;
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static Picture Read(byte[] ppm)
    {
        var at = 0;
        var fields = new string[4];

        for (var i = 0; i < 4; i++)
        {
            var from = at;

            while (ppm[at] > ' ')
                at++;

            fields[i] = Encoding.ASCII.GetString(ppm, from, at++ - from);
        }

        Assert.That(fields[0], Is.EqualTo("P6"));
        return new Picture(int.Parse(fields[1]), int.Parse(fields[2]), ppm[at..]);
    }
}
