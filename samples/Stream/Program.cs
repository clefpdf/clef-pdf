// A document that is sent while it is made, through an IBufferWriter<byte>. Here that is a pipe; in ASP.NET Core it would be Response.BodyWriter.
using System.IO.Pipelines;
using Clef.Pdf;

using var font = PdfFont.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fonts", "Lato-Regular.ttf")));

// The writer has to wait when the reader is 256 KB behind.
var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 256 * 1024, resumeWriterThreshold: 128 * 1024));
var reading = Receive(pipe.Reader, args.Length > 0 ? args[0] : "stream.pdf");
Exception? failure = null;

try
{
    await Send(pipe.Writer, font);
}
catch (Exception exception)
{
    failure = exception;
    throw;
}
finally
{
    // The reader must learn that the file is not complete.
    await pipe.Writer.CompleteAsync(failure);
}

var (length, most) = await reading;
Console.WriteLine($"{length} bytes, at most {most} of them in the pipe");

static async Task Send(PipeWriter output, PdfFont font)
{
    // Without AutoFlush, bytes come only out of Flush and Finish.
    using var pdf = new PdfWriter(output, new PdfWriterOptions { AutoFlush = false });

    for (var number = 1; number <= 500; number++)
    {
        var page = pdf.BeginPage(595, 842);

        for (var line = 0; line < 50; line++)
            page.DrawText(font, 11, 50, 60 + 15 * line, $"Page {number}, line {line + 1}. It is on its way before the last page is made.", PdfColor.Black);

        page.Finish();

        // Copies what is ready into the pipe, and waits while the pipe is full. So the document never is in memory as a whole.
        pdf.Flush();

        if ((await output.FlushAsync()).IsCompleted)
            return;
    }

    pdf.Finish();
    await output.FlushAsync();
}

static async Task<(long Length, long Most)> Receive(PipeReader input, string path)
{
    await using var file = File.Create(path);
    var most = 0L;

    while (true)
    {
        var result = await input.ReadAsync();
        most = Math.Max(most, result.Buffer.Length);

        foreach (var part in result.Buffer)
            await file.WriteAsync(part);

        input.AdvanceTo(result.Buffer.End);

        if (result.IsCompleted)
            break;
    }

    await input.CompleteAsync();
    return (file.Length, most);
}
