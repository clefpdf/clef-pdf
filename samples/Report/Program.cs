// A report with a title, text, a chart, and a table over several pages; and the chart alone as a picture.
using System.Globalization;
using System.Numerics;
using Clef.Pdf;

var output = args.Length > 0 ? args[0] : "report.pdf";
using var regular = PdfFont.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fonts", "Lato-Regular.ttf")));
using var bold = PdfFont.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fonts", "Lato-Bold.ttf")));
using var shaper = new TextShaper();
var dark = PdfColor.Parse("#1B2A41");
var accent = PdfColor.Parse("#2A9D8F");
var pale = PdfColor.Parse("#EEF2F5");

await using (var file = new FileStream(output, FileMode.Create, FileAccess.Write, FileShare.None, 0, useAsync: true))
{
    // Without AutoFlush nothing is written until FlushAsync, so no thread waits for the disk.
    await using var pdf = new PdfWriter(file, new PdfWriterOptions { Title = "Report", AutoFlush = false });
    var flow = new PdfFlow(pdf, new PdfFlowOptions
    {
        Margin = 56,
        OnPageStart = (page, _) => page.FillRectangle(0, 0, page.Width, 12, accent),
        OnPageEnd = (page, number) =>
        {
            var text = $"Page {number}";
            var width = shaper.Shape(regular, text).GetWidth(9);
            page.DrawText(regular, 9, (page.Width - width) / 2, page.Height - 28, text, dark);
        },
    });

    flow.Page.AddDestination("top", 0, 0);
    flow.DrawParagraph(shaper, bold, 28, "Quarterly report", dark);
    flow.Y += 8;
    flow.DrawParagraph(shaper, regular, 11, string.Join(" ", Enumerable.Repeat(
        "Every line of this text is a slice of one shaped paragraph. A line may end at a space, after a hyphen, or at a soft hy\u00ADphen, which is only seen there.", 6)), dark, 16);
    flow.Y += 12;

    flow.Need(150);
    Chart(flow.Page, flow.X, flow.Y, flow.Width, 130, dark, accent);
    flow.Y += 150;

    using var header = pdf.CreateBlock();
    header.FillRectangle(0, 0, flow.Width, 20, dark);
    Row(header, bold, flow.Width, "Item", "Count", "Amount", PdfColor.White);
    flow.Place(header, 20);
    flow.RepeatHeader(header, 20);
    using var row = pdf.CreateBlock();

    for (var i = 1; i <= 120; i++)
    {
        row.Clear();

        if (i % 2 == 0)
            row.FillRectangle(0, 0, flow.Width, 20, pale);

        Row(row, regular, flow.Width, $"Item number {i}", $"{i * 7 % 50}", (i * 12.35).ToString("F2", CultureInfo.InvariantCulture), dark);
        flow.Place(row, 20);

        if (flow.PageNumber % 10 == 0)
            await pdf.FlushAsync();
    }

    flow.Y += 10;
    flow.Need(20);
    flow.Page.DrawText(regular, 11, flow.X, flow.Y + 12, "Back to the start", accent);
    flow.Page.LinkToDestination(new PdfRect(flow.X, flow.Y, 100, 16), "top");
    flow.Finish();
    await pdf.FinishAsync();
    Console.WriteLine($"{pdf.PageCount} pages, {file.Length} bytes");
}

// The same drawing as a picture, without a file in between.
using var renderer = new PageRenderer();
var picture = renderer.BeginPage(400, 150);
Chart(picture, 10, 10, 380, 130, dark, accent);
using (var png = File.Create(Path.ChangeExtension(output, ".png")))
    renderer.RenderPng(picture, png, 2, PdfColor.White);

void Row(PdfCanvas canvas, PdfFont font, float width, string name, string count, string amount, PdfColor color)
{
    canvas.DrawText(font, 10, 8, 14, name, color);
    Right(count, width - 120);
    Right(amount, width - 8);

    void Right(string text, float right)
    {
        var shaped = shaper.Shape(font, text);
        canvas.DrawGlyphs(shaped, 0, shaped.Count, 10, right - shaped.GetWidth(10), 14, color);
    }
}

static void Chart(PdfCanvas canvas, float x, float y, float width, float height, PdfColor line, PdfColor fill)
{
    ReadOnlySpan<float> values = [.2f, .5f, .35f, .8f, .6f, .95f, .7f];
    var path = new PdfPath();
    var step = width / values.Length;

    for (var i = 0; i < values.Length; i++)
        path.AddRoundedRectangle(x + i * step + 6, y + height * (1 - values[i]), step - 12, height * values[i], 4);

    canvas.FillPath(path, PdfGradient.Linear(new Vector2(0, y), new Vector2(0, y + height), fill, line));
    canvas.DrawLine(x, y + height, x + width, y + height, new PdfStroke(line, 1));
}
