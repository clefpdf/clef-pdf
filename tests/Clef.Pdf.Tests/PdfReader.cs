using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace Clef.Pdf.Tests;

/// <summary>Reads files of this library, and no others: every object begins at the start of a line, and no object is inside of a stream.</summary>
internal sealed class PdfReader
{
    private readonly byte[] file;
    private readonly string text;
    private readonly Dictionary<int, int> objects = [];

    public PdfReader(byte[] file)
    {
        this.file = file;
        text = Encoding.Latin1.GetString(file);
        var table = text.LastIndexOf("\nxref\n", StringComparison.Ordinal);

        foreach (var (line, number) in text[table..].Split('\n').Skip(3).Select((x, i) => (x, i)).TakeWhile(x => Regex.IsMatch(x.x, @"^\d{10} \d{5} [nf]")))
            objects[number] = int.Parse(line[..10]);
    }

    /// <summary>What is written before the stream.</summary>
    public string Head(int number)
    {
        var start = objects[number];
        Assert.That(text[start..].StartsWith($"{number} 0 obj\n", StringComparison.Ordinal));
        var end = text.IndexOf("endobj", start, StringComparison.Ordinal);
        var stream = text.IndexOf("\nstream", start, end - start, StringComparison.Ordinal);
        return text[start..(stream < 0 ? end : stream)];
    }

    public byte[] Stream(int number)
    {
        var head = Head(number);
        var start = text.IndexOf("stream", objects[number] + head.Length, StringComparison.Ordinal);
        start = text.IndexOf('\n', start) + 1;
        var data = file.AsSpan(start, int.Parse(Regex.Match(head, @"/Length (\d+)").Groups[1].Value)).ToArray();

        if (!head.Contains("/FlateDecode"))
            return data;

        var plain = new MemoryStream();
        using var inflater = new ZLibStream(new MemoryStream(data), CompressionMode.Decompress);
        inflater.CopyTo(plain);
        return plain.ToArray();
    }

    public static int Reference(string head, string key) => int.Parse(Regex.Match(head, key + @"\s*\[?(\d+) 0 R").Groups[1].Value);

    public IEnumerable<int> PageNumbers => Regex.Matches(Head(Reference(Head(1), "/Pages")), @"(\d+) 0 R").Select(x => int.Parse(x.Groups[1].Value)).Skip(0);

    public int[] Numbers(string pattern) => objects.Keys.Where(x => x != 0 && Regex.IsMatch(Head(x), pattern)).ToArray();

    /// <summary>The widths of the glyphs of a font in 1/1000 em, by the codes in content streams.</summary>
    public Dictionary<int, double> Widths(int font)
    {
        var head = Head(Reference(Head(font), "/DescendantFonts"));
        var array = head[(head.IndexOf("/W[", StringComparison.Ordinal) + 3)..head.LastIndexOf(']')];
        var widths = new Dictionary<int, double>();

        foreach (Match run in Regex.Matches(array, @"(\d+)\[([^\]]*)\]?"))
        {
            var code = int.Parse(run.Groups[1].Value);

            foreach (var width in run.Groups[2].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                widths.Add(code++, double.Parse(width, CultureInfo.InvariantCulture));
        }

        return widths;
    }

    /// <summary>A glyph in a content stream, where a viewer puts it.</summary>
    public readonly record struct Shown(int Code, double X, double Y, double Size, double ScaleX);

    /// <summary>All text of a content stream, and how many corrections there are between its glyphs.</summary>
    public (List<Shown> Glyphs, int Corrections) Text(byte[] content, string resources)
    {
        var glyphs = new List<Shown>();
        var corrections = 0;
        var operands = new List<object>();
        var fonts = Regex.Matches(resources, @"/F(\d+) (\d+) 0 R").DistinctBy(x => x.Groups[1].Value).ToDictionary(x => x.Groups[1].Value, x => Widths(int.Parse(x.Groups[2].Value)));
        Dictionary<int, double> widths = [];
        double size = 0, scale = 1, x = 0, y = 0;
        var saved = new Stack<(Dictionary<int, double>, double)>();

        for (var at = 0; at < content.Length;)
        {
            var c = (char)content[at];

            if (c is ' ' or '\n' or '[' or ']')
            {
                at++;
            }
            else if (c == '(')
            {
                var bytes = new List<byte>();

                for (at++; content[at] != ')'; at++)
                {
                    if (content[at] == '\\')
                        bytes.Add(content[++at] == 'r' ? (byte)'\r' : content[at]);
                    else
                        bytes.Add(content[at]);
                }

                at++;
                operands.Add(bytes);
            }
            else
            {
                var start = at++;

                while (at < content.Length && (char)content[at] is not (' ' or '\n' or '[' or ']' or '(' or '/'))
                    at++;

                var word = Encoding.Latin1.GetString(content, start, at - start);

                if (double.TryParse(word, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                {
                    operands.Add(number);
                    continue;
                }

                if (word[0] == '/')
                {
                    operands.Add(word);
                    continue;
                }

                Execute(word);
                operands.Clear();
            }
        }

        return (glyphs, corrections);

        void Execute(string op)
        {
            switch (op)
            {
                case "q":
                    saved.Push((widths, size));
                    break;
                case "Q":
                    (widths, size) = saved.Pop();
                    break;
                case "Tf":
                    (widths, size) = (fonts[((string)operands[0])[2..]], (double)operands[1]);
                    break;
                case "Tm":
                    (scale, x, y) = ((double)operands[0], (double)operands[4], (double)operands[5]);
                    break;
                case "TJ":
                    foreach (var part in operands)
                    {
                        if (part is double correction)
                        {
                            x -= correction / 1000 * size * scale;
                            corrections++;
                            continue;
                        }

                        var bytes = (List<byte>)part;

                        for (var i = 0; i < bytes.Count; i += 2)
                        {
                            var code = bytes[i] << 8 | bytes[i + 1];
                            glyphs.Add(new Shown(code, x, y, size, scale));
                            x += widths[code] / 1000 * size * scale;
                        }
                    }

                    break;
            }
        }
    }
}
