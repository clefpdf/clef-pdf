using System;

namespace Clef.Pdf;

/// <summary>
/// What is said once about a document. Read when the <see cref="PdfWriter"/> is created; later changes have no effect. Title, author and so on can be replaced by
/// <see cref="PdfWriter.SetInformation"/>.
/// </summary>
public sealed class PdfWriterOptions
{
    /// <summary>
    /// The file is PDF/A-2b, for archives. Then the sides of a page are from 3 to 14,400 points, and every character needs a glyph in its font.
    /// Pages of other PDF files cannot be added.
    /// </summary>
    public bool PdfA { get; set; }

    /// <summary>The title. Viewers show it in place of the name of the file.</summary>
    public string? Title { get; set; }

    /// <summary>Who wrote the document.</summary>
    public string? Author { get; set; }

    /// <summary>What it is about.</summary>
    public string? Subject { get; set; }

    /// <summary>Words to find it by.</summary>
    public string? Keywords { get; set; }

    /// <summary>The language of the text as in BCP 47, such as "en-GB", for programs that read the document aloud.</summary>
    public string? Language { get; set; }

    /// <summary>The program that the document was made with.</summary>
    public string? Creator { get; set; }

    /// <summary>The program that wrote the PDF file.</summary>
    public string? Producer { get; set; }

    /// <summary>When it was made. Null writes no date, and the same pages then give the same file, byte for byte.</summary>
    public DateTimeOffset? Created { get; set; }

    /// <summary>When it was changed.</summary>
    public DateTimeOffset? Modified { get; set; }

    /// <summary>
    /// What is ready is written to the output after each page and image. False: it stays in memory until <see cref="PdfWriter.FlushAsync"/>,
    /// <see cref="PdfWriter.Flush"/> or the end, for streams that only allow asynchronous writing, such as those of web servers.
    /// </summary>
    public bool AutoFlush { get; set; } = true;

    /// <summary>
    /// How many threads turn finished pages into PDF, the calling one included. The file is the same for every number, byte for byte. Above 1, threads of the thread pool help
    /// when at least two pages wait; a document that finds none makes its pages on the calling thread. Each thread takes some megabytes of memory while the document
    /// is open. More threads than the computer has processors are not used.
    /// </summary>
    /// <remarks>
    /// Good for a few large documents. When many documents are made at the same time, 1 gives the most of them, because then each processor has a document already.
    /// </remarks>
    public int MaxParallelism { get; set; } = 1;

    /// <summary>
    /// How many finished pages may be on their way into the file, which limits the memory. When it is reached, <see cref="PdfPage.Finish"/> works on them itself or waits
    /// for one of them. 0 chooses a number that suits <see cref="MaxParallelism"/>. Without effect when that is 1.
    /// </summary>
    public int MaxWaitingPages { get; set; }

    internal int Threads => Math.Min(MaxParallelism, Environment.ProcessorCount);

    internal int WaitingPages => MaxWaitingPages == 0 ? 4 * Threads : MaxWaitingPages;

    internal PdfWriterOptions Copy() => (PdfWriterOptions)MemberwiseClone();

    internal void Validate()
    {
        if (MaxParallelism < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxParallelism), MaxParallelism, "At least 1.");

        if (MaxWaitingPages < 0)
            throw new ArgumentOutOfRangeException(nameof(MaxWaitingPages), MaxWaitingPages, "Not negative.");

        foreach (var c in Language ?? "en")
        {
            if (c is not (>= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-'))
                throw new ArgumentException("A language is a name such as \"en-GB\".", nameof(Language));
        }
    }
}
