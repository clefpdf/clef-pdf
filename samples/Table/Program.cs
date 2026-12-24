// A table over many pages with its header on each of them, and "page x of y" in the middle of the footer.
using System.Diagnostics;
using System.Globalization;
using Clef.Pdf;

const float RowHeight = 20;
const float Size = 10;

var path = args.Length > 0 ? args[0] : "table.pdf";
var rows = args.Length > 1 ? int.Parse(args[1], CultureInfo.InvariantCulture) : 1000;
using var regular = PdfFont.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fonts", "Lato-Regular.ttf")));
using var bold = PdfFont.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fonts", "Lato-Bold.ttf")));
using var shaper = new TextShaper();
var watch = Stopwatch.StartNew();

using (var file = File.Create(path, bufferSize: 0))
using (var pdf = new PdfWriter(file, new PdfWriterOptions { Title = "Table", MaxParallelism = Environment.ProcessorCount }))
{
    // The number of pages is not known yet, and so neither is the width of the text that has to be in the middle. So each page gets a template of its own, drawn at the
    // middle of the line and filled at the end. For text that starts or ends at a fixed place, one template with the total would do for all pages.
    var footers = new List<PdfTemplate>();
    var flow = new PdfFlow(pdf, new PdfFlowOptions
    {
        OnPageEnd = (page, _) =>
        {
            var footer = pdf.CreateTemplate();
            page.DrawTemplate(footer, page.Width / 2, page.Height - 25);
            footers.Add(footer);
        },
    });

    using var header = pdf.CreateBlock();
    header.FillRectangle(0, 0, flow.Width, RowHeight, PdfColor.FromRgb(225, 230, 235));
    Cells(header, bold, flow.Width, "Number", "Name", "Amount");
    flow.Place(header, RowHeight);
    flow.RepeatHeader(header, RowHeight);

    // One block for all rows. Place copies it to the page.
    using var row = pdf.CreateBlock();
    Span<char> number = stackalloc char[16];
    Span<char> name = stackalloc char[32];
    Span<char> amount = stackalloc char[32];

    for (var i = 1; i <= rows; i++)
    {
        i.TryFormat(number, out var numberLength);
        name.TryWrite($"Item {i * 7919 % 1000}", out var nameLength);
        (i * 12.35m).TryFormat(amount, out var amountLength, "N2", CultureInfo.InvariantCulture);

        row.Clear();
        row.FillRectangle(0, RowHeight - .5f, flow.Width, .5f, PdfColor.FromRgb(200, 200, 200));
        Cells(row, regular, flow.Width, number[..numberLength], name[..nameLength], amount[..amountLength]);
        flow.Place(row, RowHeight);
    }

    flow.Finish();

    for (var i = 0; i < footers.Count; i++)
    {
        var text = shaper.Shape(regular, $"Page {i + 1} of {footers.Count}");
        footers[i].Content.DrawGlyphs(text, 0, text.Count, Size, -text.GetWidth(Size) / 2, 0, PdfColor.Black);
        footers[i].Finish();
    }

    pdf.Finish();
    Console.WriteLine($"{rows} rows on {pdf.PageCount} pages in {watch.Elapsed.TotalMilliseconds:F0} ms, {file.Length} bytes");
}

void Cells(PdfCanvas canvas, PdfFont font, float width, ReadOnlySpan<char> number, ReadOnlySpan<char> name, ReadOnlySpan<char> amount)
{
    canvas.DrawText(font, Size, 6, 14, number, PdfColor.Black);
    canvas.DrawText(font, Size, 80, 14, name, PdfColor.Black);
    var text = shaper.Shape(font, amount);
    canvas.DrawGlyphs(text, 0, text.Count, Size, width - 6 - text.GetWidth(Size), 14, PdfColor.Black);
}
