using System;
using System.Buffers;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Clef.Pdf.Native;

namespace Clef.Pdf;

/// <summary>
/// Writes one PDF file. Pages go to the output as soon as they are finished, so a long document needs little memory.
/// </summary>
/// <remarks>
/// Calls come from one thread at a time. Pages and blocks may be drawn on other threads at the same time; <see cref="PdfPage.Finish"/> and
/// <see cref="PdfTemplate.Finish()"/> count as calls on the writer. Different writers have nothing to do with each other.
/// <para>
/// After a failure of the output stream or of the library, or a page that the library refuses, the file is damaged. Every later call then throws
/// <see cref="InvalidOperationException"/> with the first failure as its inner exception.
/// </para>
/// <para>
/// With <see cref="PdfWriterOptions.MaxParallelism"/> above 1, finished pages are turned into PDF on the thread pool, and the first later call that finds them done
/// writes them. So a failure may come from a later call than the one of its page, at the latest from <see cref="Finish"/>; it is that of the first page that failed. The
/// output is only used inside of calls on the writer.
/// </para>
/// </remarks>
public sealed class PdfWriter : IDisposable, IPageOwner
#if NET8_0_OR_GREATER
    , IAsyncDisposable
#endif
{
    private const int Idle = 0;
    private const int InUse = 1;
    private const int Finished = 2;
    private const int Failed = 3;
    private const int Disposed = 4;

    private readonly Document document;
    private readonly Engine engine;
    private readonly OutputTarget output;
    private readonly bool leaveOpen;
    private readonly bool autoFlush;

    /// <summary>Title, author and so on. The engine gets them at the end.</summary>
    private PdfWriterOptions information;

    private int state;
    private volatile bool disposeRequested;
    private int openPages;

    /// <summary>Starts a file.</summary>
    /// <param name="output">Receives the file from its current position on. It need not allow seeking.</param>
    /// <param name="options">Title, PDF/A and so on.</param>
    /// <param name="leaveOpen">False: <see cref="Dispose"/> also disposes the stream.</param>
    public PdfWriter(Stream output, PdfWriterOptions? options = null, bool leaveOpen = true) : this(new OutputTarget(output), options, leaveOpen)
    {
    }

    /// <summary>Starts a file.</summary>
    /// <param name="output">Receives the file.</param>
    /// <param name="options">Title, PDF/A and so on.</param>
    public PdfWriter(IBufferWriter<byte> output, PdfWriterOptions? options = null) : this(new OutputTarget(output), options, leaveOpen: true)
    {
    }

    private PdfWriter(OutputTarget output, PdfWriterOptions? options, bool leaveOpen)
    {
        options ??= new PdfWriterOptions();
        options.Validate();
        this.output = output;
        this.leaveOpen = leaveOpen;
        autoFlush = options.AutoFlush;
        information = options.Copy();
        engine = new Engine(options.PdfA ? WriterFlags.PdfA : WriterFlags.None);
        var (threads, waitingPages) = (options.Threads, options.WaitingPages);
        document = new Document(options.PdfA, threads > 1 ? waitingPages : 0);
        document.SetEngine(engine);

        if (threads > 1)
            engine.Pages = new PageQueue(engine, document, threads, waitingPages);
    }

    /// <summary>The number of finished pages.</summary>
    public int PageCount { get; private set; }

    /// <summary>
    /// Replaces the title, author, subject, keywords, language, creator, producer and the two dates, which stand at the end of the file. So they may become known while
    /// the pages are made.
    /// </summary>
    /// <param name="options">Read now, and all nine count: what is null is not in the file, also if the writer was created with it. The other settings have no effect here.</param>
    /// <exception cref="InvalidOperationException">The document is finished.</exception>
    public void SetInformation(PdfWriterOptions options)
    {
        Check.NotNull(options, nameof(options));
        options.Validate();
        Enter();
        information = options.Copy();
        Exit();
    }

    private int bookmarkLevel = -1;

    /// <summary>Adds an entry to the outline, which viewers show beside the pages. Entries stand in the order of the calls, before or after their pages are made.</summary>
    /// <param name="title">What the viewer shows.</param>
    /// <param name="destination">The name given to <see cref="PdfCanvas.AddDestination"/> on any page, earlier or later. Without such a place, the entry leads nowhere.</param>
    /// <param name="level">0 for a chapter, 1 for a part of the chapter before, and so on; at most one more than that of the entry before.</param>
    public void AddBookmark(string title, string destination, int level = 0)
    {
        if (string.IsNullOrEmpty(title))
            throw new ArgumentException("A bookmark needs a title.", nameof(title));

        if (string.IsNullOrEmpty(destination))
            throw new ArgumentException("A bookmark needs the name of a destination.", nameof(destination));

        Enter();

        try
        {
            if (level < 0 || level > bookmarkLevel + 1)
                throw new ArgumentOutOfRangeException(nameof(level), level, $"Here a level is from 0 to {bookmarkLevel + 1}.");

            engine.AddBookmark(title, destination, level);
            bookmarkLevel = level;
        }
        finally
        {
            Exit();
        }
    }

    // ---- Resources ----

    /// <summary>
    /// Adds an image file: JPEG and PNG as they are, and GIF, WebP, BMP, ICO and unusual files decoded. Add an image once and draw it as often as needed.
    /// </summary>
    /// <remarks>An image goes into the file at once, after the pages that are finished. With several threads this waits for them, so add images early if you can.</remarks>
    /// <param name="file">The whole file. It is not needed after the call.</param>
    /// <param name="options">A limit for the size, and quality.</param>
    /// <exception cref="PdfException">Not an image, or damaged at its start. The document can go on. Of a file that is cut off, the part that is there is shown.</exception>
    public PdfImage AddImage(ReadOnlySpan<byte> file, in PdfImageOptions options = default)
    {
        options.Validate();
        Enter();

        try
        {
            var image = engine.AddImage(file, options, refer: autoFlush);

            // The writer has not copied the file: it goes from here to the output, behind all that comes before it.
            if ((image.Flags & ImageResult.Referred) != 0)
            {
                WriteOutput();
                Write(file);
            }

            AutoFlush();
            return new PdfImage(document, image.Image, image.Width, image.Height, (int)image.Orientation, isPicture: true);
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Adds an image from pixels.</summary>
    /// <param name="rgba">Rows from top to bottom; four bytes for each pixel: red, green, blue, opacity. Colors are not multiplied by the opacity.</param>
    /// <param name="width">Pixels in a row.</param>
    /// <param name="height">Rows.</param>
    /// <param name="stride">Bytes from one row to the next; 0 for rows without gaps.</param>
    /// <param name="options">A limit for the size, and quality.</param>
    public PdfImage AddImage(ReadOnlySpan<byte> rgba, int width, int height, int stride = 0, in PdfImageOptions options = default)
    {
        stride = CheckPixels(rgba.Length, width, height, stride);
        options.Validate();
        Enter();

        try
        {
            var image = engine.AddImage(rgba, width, height, stride, options);
            AutoFlush();
            return new PdfImage(document, image.Image, image.Width, image.Height, 1, isPicture: true);
        }
        finally
        {
            Exit();
        }
    }

    internal static int CheckPixels(long available, int width, int height, int stride)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(width <= 0 ? nameof(width) : nameof(height), "A side of an image is at least 1.");

        var row = 4L * width;

        if (stride != 0 && stride < row || row > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(stride), stride, "A row needs four bytes for each pixel.");

        if (stride == 0)
            stride = (int)row;

        if (available < (long)stride * (height - 1) + row)
            throw new ArgumentException($"{width} x {height} pixels need {(long)stride * (height - 1) + row} bytes, and there are {available}.");

        return stride;
    }

    /// <summary>Adds a page of another PDF file, which is then drawn like an image, as shapes and text. Its links come along.</summary>
    /// <param name="pdf">The whole file. It is not needed after the call.</param>
    /// <param name="page">Which page, from 0.</param>
    /// <exception cref="PdfException">The file is damaged or encrypted, or this document is PDF/A. The document can go on.</exception>
    public PdfImage AddPdfPage(ReadOnlySpan<byte> pdf, int page = 0)
    {
        if (page < 0)
            throw new ArgumentOutOfRangeException(nameof(page));

        Enter();

        try
        {
            var number = engine.AddPdfPage(pdf, page, out var width, out var height);
            AutoFlush();
            return new PdfImage(document, number, width, height, 1, isPicture: false);
        }
        finally
        {
            Exit();
        }
    }

    // ---- Pages ----

    /// <summary>Starts a page. It gets its place in the file when it is finished.</summary>
    /// <param name="width">In points; A4 is 595 wide.</param>
    /// <param name="height">In points; A4 is 842 high.</param>
    public PdfPage BeginPage(float width, float height)
    {
        CheckSize(width, height, document.IsPdfA);
        Enter();

        try
        {
            var page = new PdfPage(document, this, width, height);
            Interlocked.Increment(ref openPages);
            return page;
        }
        finally
        {
            Exit();
        }
    }

    internal static void CheckSize(float width, float height, bool isPdfA)
    {
        if (!(width > 0 && height > 0) || !Check.IsFinite(width, height))
            throw new ArgumentOutOfRangeException(width > 0 && Check.IsFinite(width) ? nameof(height) : nameof(width), "The sides of a page are greater than 0.");

        if (isPdfA && !(width >= 3 && height >= 3 && width <= 14400 && height <= 14400))
            throw new ArgumentOutOfRangeException(width is >= 3 and <= 14400 ? nameof(height) : nameof(width), "PDF/A allows sides from 3 to 14,400 points.");
    }

    /// <summary>Creates a piece of content that can be drawn on pages of this document.</summary>
    public PdfBlock CreateBlock()
    {
        Enter();

        try
        {
            return new PdfBlock(document);
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Creates content that is shown on pages before or after it is filled.</summary>
    public PdfTemplate CreateTemplate()
    {
        Enter();

        try
        {
            // The engine counts them in the same way.
            engine.ReserveTemplate();
            return new PdfTemplate(document, this, document.AddTemplate());
        }
        finally
        {
            Exit();
        }
    }

    void IPageOwner.Fill(PdfTemplate template, ref Recording? content)
    {
        Enter();

        try
        {
            document.CheckNesting(template.Number, content!);
            Add(new PageJob { Template = template.Number }, ref content);
            document.FillTemplate(template.Number);
            AutoFlush();
        }
        finally
        {
            Exit();
        }
    }

    void IPageOwner.Add(PdfPage page, ref Recording? content)
    {
        Enter();

        try
        {
            Add(new PageJob { Width = page.Width, Height = page.Height, Page = PageCount + 1 }, ref content);
            PageCount++;
            AutoFlush();
        }
        finally
        {
            Exit();
        }
    }

    void IPageOwner.Closed(PdfPage page) => Interlocked.Decrement(ref openPages);

    /// <summary>The one way of pages and templates into the file.</summary>
    private void Add(PageJob job, ref Recording? content)
    {
        var pages = engine.Pages;
        pages?.Prepare();

        try
        {
            content!.Resolve(document);
        }
        catch (Exception exception)
        {
            // The page is lost, and the file would be without it.
            engine.Failure ??= exception;
            throw;
        }

        job.Content = content;

        if (pages is null)
        {
            engine.Add(job);
            return;
        }

        pages.Add(job);
        content = null;
    }

    // ---- Output ----

    /// <summary>Writes what is ready, and flushes the stream. Does not wait for pages that other threads are still working on.</summary>
    public void Flush()
    {
        Enter();

        try
        {
            engine.Pages?.AddReady();
            WriteOutput();
            FlushOutput();
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Like <see cref="Flush"/>, but the stream is written to asynchronously. Until the task has ended, no other call on the writer is allowed.</summary>
    /// <param name="cancellation">When it is canceled while the stream writes or flushes, the file is damaged.</param>
    public async Task FlushAsync(CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        Enter();

        try
        {
            engine.Pages?.AddReady();
            await WriteOutputAsync(cancellation).ConfigureAwait(false);
            await FlushOutputAsync(cancellation).ConfigureAwait(false);
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Writes the fonts and the end of the file, and flushes the stream. Pages, blocks and images can no longer be used.</summary>
    /// <exception cref="InvalidOperationException">There is no page, a page is still open, or a template that is shown is not filled. The document can go on.</exception>
    public void Finish()
    {
        Enter();
        var next = Idle;

        try
        {
            CheckComplete();
            engine.Pages?.Drain();
            FinishDocument();
            WriteOutput();
            FlushOutput();
            next = Finished;
        }
        finally
        {
            Exit(next);
        }
    }

    /// <summary>
    /// Like <see cref="Finish"/>, but the stream is written to asynchronously. The calling thread computes the end of the file, and helps with the pages that are not done.
    /// </summary>
    /// <param name="cancellation">When it is canceled while the stream writes or flushes, the file is damaged. Before that, the document can go on.</param>
    /// <exception cref="InvalidOperationException">There is no page, a page is still open, or a template that is shown is not filled. The document can go on.</exception>
    public async Task FinishAsync(CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        Enter();
        var next = Idle;

        try
        {
            CheckComplete();
            engine.Pages?.Drain(cancellation);
            await WriteOutputAsync(cancellation).ConfigureAwait(false);
            FinishDocument();
            await WriteOutputAsync(cancellation).ConfigureAwait(false);
            await FlushOutputAsync(cancellation).ConfigureAwait(false);
            next = Finished;
        }
        finally
        {
            Exit(next);
        }
    }

    private void CheckComplete()
    {
        var open = Volatile.Read(ref openPages);

        if (open > 0)
            throw new InvalidOperationException(open == 1 ? "A page is still open. Finish or discard it first." : $"{open} pages are still open. Finish or discard them first.");

        if (document.MissingTemplates is var missing and > 0)
            throw new InvalidOperationException(missing == 1 ? "A template that is shown is not filled." : $"{missing} templates that are shown are not filled.");

        if (PageCount == 0)
            throw new InvalidOperationException("A PDF file has at least one page.");
    }

    private void FinishDocument()
    {
        try
        {
            SetInfo(InfoKey.Title, information.Title);
            SetInfo(InfoKey.Author, information.Author);
            SetInfo(InfoKey.Subject, information.Subject);
            SetInfo(InfoKey.Keywords, information.Keywords);
            SetInfo(InfoKey.Language, string.IsNullOrEmpty(information.Language) ? null : information.Language);
            SetInfo(InfoKey.Creator, information.Creator);
            SetInfo(InfoKey.Producer, information.Producer);
            SetInfo(InfoKey.CreationDate, FormatDate(information.Created));
            SetInfo(InfoKey.ModificationDate, FormatDate(information.Modified));
            engine.Finish();
        }
        catch (Exception exception)
        {
            engine.Failure ??= exception;
            throw;
        }
    }

    private void AutoFlush()
    {
        engine.Pages?.AddReady();

        if (autoFlush)
            WriteOutput();
    }

    private void WriteOutput()
    {
        // The stream runs code of others, which might dispose the writer.
        using var view = engine.TakeOutput();

        if (!view.Span.IsEmpty)
            Write(view.Span);
    }

    private void Write(ReadOnlySpan<byte> bytes)
    {
        try
        {
            output.Write(bytes);
        }
        catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException)
        {
            engine.Failure ??= exception;
            throw new InvalidOperationException(
                "The output stream refused to be written to. If it allows only asynchronous writing, as those of web servers do, set PdfWriterOptions.AutoFlush to false, and call FinishAsync.",
                exception);
        }
        catch (Exception exception)
        {
            // The engine has given these bytes away.
            engine.Failure ??= exception;
            throw;
        }
    }

    private async Task WriteOutputAsync(CancellationToken cancellation)
    {
        using var view = engine.TakeOutputMemory();

        if (view is null)
            return;

        try
        {
            await output.WriteAsync(view, cancellation).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            engine.Failure ??= exception;
            throw;
        }
    }

    private void FlushOutput()
    {
        try
        {
            output.Flush();
        }
        catch (Exception exception)
        {
            engine.Failure ??= exception;
            throw;
        }
    }

    private async Task FlushOutputAsync(CancellationToken cancellation)
    {
        try
        {
            await output.FlushAsync(cancellation).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            engine.Failure ??= exception;
            throw;
        }
    }

    // ---- One call at a time ----

    private void Enter()
    {
        var seen = Interlocked.CompareExchange(ref state, InUse, Idle);

        if (seen != Idle)
        {
            throw seen switch
            {
                Finished => new InvalidOperationException("The document is finished."),
                Failed => new InvalidOperationException("The document failed earlier: " + engine.Failure?.Message, engine.Failure),
                Disposed => new ObjectDisposedException(nameof(PdfWriter)),
                _ => new InvalidOperationException("Another call on this PdfWriter is still running: from another thread, an asynchronous one that was not awaited, or from inside of the output stream."),
            };
        }
    }

    private void Exit(int next = Idle)
    {
        if (engine.Failure != null)
        {
            engine.Pages?.Stop();
            next = Failed;
        }

        Interlocked.Exchange(ref state, next);

        if (disposeRequested)
            TryDispose();
        else if (next == Finished)
            document.Close();
    }

    /// <summary>
    /// Frees everything. Without <see cref="Finish"/> before, nothing more is written, and what the output has is not a complete file. While another call is
    /// running, it happens at the end of that call.
    /// </summary>
    public void Dispose()
    {
        disposeRequested = true;

        // Either this thread sees that the other call has ended, or that call sees the request.
        Interlocked.MemoryBarrier();
        TryDispose();
    }

#if NET8_0_OR_GREATER
    /// <summary>Like <see cref="Dispose"/>, but a stream that belongs to the writer is disposed asynchronously. It does not finish the file.</summary>
    public ValueTask DisposeAsync()
    {
        disposeRequested = true;
        Interlocked.MemoryBarrier();
        return TryClose() && !leaveOpen ? output.DisposeAsync() : default;
    }
#endif

    private void TryDispose()
    {
        if (TryClose() && !leaveOpen)
            output.Dispose();
    }

    /// <summary>True for the one call that has done it.</summary>
    private bool TryClose()
    {
        while (true)
        {
            var seen = Volatile.Read(ref state);

            if (seen is InUse or Disposed)
                return false;

            if (Interlocked.CompareExchange(ref state, Disposed, seen) == seen)
                break;
        }

        document.Close();
        return true;
    }

    private void SetInfo(InfoKey key, string? value)
    {
        if (value != null)
            engine.SetInfo(key, value);
    }

    /// <summary>D:YYYYMMDDHHmmSS+HH'mm'</summary>
    private static string? FormatDate(DateTimeOffset? date)
    {
        if (date is not { } value)
            return null;

        var offset = value.Offset;
        var sign = offset < TimeSpan.Zero ? '-' : '+';
        return string.Format(CultureInfo.InvariantCulture, "D:{0:yyyyMMddHHmmss}{1}{2:00}'{3:00}'", value.DateTime, sign, Math.Abs(offset.Hours), Math.Abs(offset.Minutes));
    }
}
