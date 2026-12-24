// The smallest document: one page with one line.
using Clef.Pdf;

using var font = PdfFont.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fonts", "Lato-Regular.ttf")));
using var file = File.Create(args.Length > 0 ? args[0] : "hello.pdf");
using var pdf = new PdfWriter(file);

var page = pdf.BeginPage(595, 842);
page.DrawText(font, 24, 50, 80, "Hello", PdfColor.Black);
page.Finish();
pdf.Finish();
