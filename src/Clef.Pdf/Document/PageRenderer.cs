using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Clef.Pdf.Native;

namespace Clef.Pdf;

/// <summary>
/// Draws pages as pictures, without a PDF file. A page is drawn on like that of a <see cref="PdfWriter"/>. Links are ignored. Used by one thread at a time.
/// </summary>
public sealed class PageRenderer : IDisposable, IPageOwner
{
    private readonly Document document;

    // By number. The engine of a page gets those that the page shows. A template that is not filled has no recording.
    private readonly List<Recording?> templates = [];

    // The page that is being drawn on, and the one that can be rendered again. The recording stays as it is, so that a new engine can take it when a picture was too large
    // for the last one.
    private PdfPage? open;
    private PdfPage? taken;
    private Recording? content;
    private int state;

    /// <summary>Creates a renderer.</summary>
    public PageRenderer()
    {
        NativeError.EnsureLibrary();
        document = new Document(isPdfA: false);
    }

    // ---- As in PdfWriter ----

    /// <summary>Adds an image file, for all pages of this renderer. It keeps a copy until <see cref="RemoveImage"/> or <see cref="Dispose"/>.</summary>
    /// <param name="file">The whole file. It is not needed after the call.</param>
    /// <param name="options">A limit for the size, and how it is enlarged.</param>
    /// <exception cref="PdfException">Not an image. Damage further on in the file is found when a page that shows it is drawn.</exception>
    public PdfImage AddImage(ReadOnlySpan<byte> file, in PdfImageOptions options = default)
    {
        options.Validate();

        if (!PdfImageInfo.TryRead(file, out var info))
            throw new PdfException(PdfError.InvalidData, "This is not an image file of a known kind.");

        var (width, height) = options.Fit(info.PixelWidth, info.PixelHeight);
        return Add(ImageSource.OfFile(file, options), width, height, info.Orientation);
    }

    /// <summary>Adds an image from pixels, for all pages of this renderer. It keeps a copy until <see cref="RemoveImage"/> or <see cref="Dispose"/>.</summary>
    /// <param name="rgba">Rows from top to bottom; four bytes for each pixel: red, green, blue, opacity. Colors are not multiplied by the opacity.</param>
    /// <param name="width">Pixels in a row.</param>
    /// <param name="height">Rows.</param>
    /// <param name="stride">Bytes from one row to the next; 0 for rows without gaps.</param>
    /// <param name="options">A limit for the size, and how it is enlarged.</param>
    public PdfImage AddImage(ReadOnlySpan<byte> rgba, int width, int height, int stride = 0, in PdfImageOptions options = default)
    {
        stride = PdfWriter.CheckPixels(rgba.Length, width, height, stride);
        options.Validate();
        var (newWidth, newHeight) = options.Fit(width, height);

        if (Math.Max(newWidth, newHeight) > Engine.MaxDrawnSide || (long)newWidth * newHeight > Engine.MaxDrawnPixels)
            throw new PdfException(PdfError.TooLarge, $"An image that is drawn has at most {Engine.MaxDrawnPixels} pixels, and {Engine.MaxDrawnSide} on a side. Image files are made smaller by themselves.");

        if ((newWidth, newHeight) == (width, height))
            return Add(ImageSource.OfPixels(rgba, width, height, stride, options), width, height, 1);

        var small = new byte[4 * newWidth * newHeight];
        PdfPixels.Resize(PdfPixels.WithoutGaps(rgba, width, height, stride), width, height, small, newWidth, newHeight);
        return Add(ImageSource.OfPixels(small, newWidth, newHeight, 4 * newWidth, options), newWidth, newHeight, 1);
    }

    /// <summary>
    /// Frees the memory of an image that is not needed any more. It cannot be drawn again, and pages, blocks and templates that show it can no longer be rendered.
    /// </summary>
    /// <param name="image">From this renderer.</param>
    public void RemoveImage(PdfImage image)
    {
        Check.NotNull(image, nameof(image));

        if (!ReferenceEquals(image.Document, document))
            throw new ArgumentException("The image belongs to another document.", nameof(image));

        Enter();

        try
        {
            if (image.IsRemoved)
                return;

            image.IsRemoved = true;
            document.RemoveLate(image.Number);
        }
        finally
        {
            Exit();
        }
    }

    private PdfImage Add(ImageSource source, int width, int height, int orientation)
    {
        Enter();

        try
        {
            return new PdfImage(document, document.AddLate(source), width, height, orientation, isPicture: true);
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Creates a piece of content that can be drawn on pages of this renderer.</summary>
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

    /// <summary>Creates content that is shown on pages of this renderer. It must be filled before a page that shows it is rendered.</summary>
    public PdfTemplate CreateTemplate()
    {
        Enter();

        try
        {
            templates.Add(null);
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
            templates[(int)template.Number - 1] = content;
            content = null;
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>The templates that a page shows, and those inside of them, each once.</summary>
    private List<uint> TemplatesOf(Recording content)
    {
        var numbers = new List<uint>();
        var found = new HashSet<uint>();
        content.ListTemplates(numbers);

        for (var i = 0; i < numbers.Count; i++)
        {
            if (!found.Add(numbers[i]))
                continue;

            if (templates[(int)numbers[i] - 1] is not { } inside)
                throw new InvalidOperationException("The page shows a template that is not filled.");

            inside.ListTemplates(numbers);
        }

        numbers.Clear();
        numbers.AddRange(found);
        numbers.Sort();
        return numbers;
    }

    /// <summary>Starts a page. One at a time: the page before must be rendered or discarded, and can no longer be rendered again.</summary>
    /// <param name="width">In points.</param>
    /// <param name="height">In points.</param>
    public PdfPage BeginPage(float width, float height)
    {
        PdfWriter.CheckSize(width, height, isPdfA: false);
        Enter();

        try
        {
            if (open != null)
                throw new InvalidOperationException("The page before is not rendered or discarded yet.");

            Release();
            return open = new PdfPage(document, this, width, height);
        }
        finally
        {
            Exit();
        }
    }

    // ---- Pictures ----

    /// <summary>Draws a page into memory of the caller. The page is then finished, but can be drawn again, in another size too, until the next one begins.</summary>
    /// <param name="page">From <see cref="BeginPage"/> of this renderer.</param>
    /// <param name="rgba">Receives rows from top to bottom; four bytes for each pixel: red, green, blue, opacity. Colors are not multiplied by the opacity.</param>
    /// <param name="width">Pixels in a row.</param>
    /// <param name="height">Rows.</param>
    /// <param name="scale">Pixels for one point. The top left corner of the page is that of the picture.</param>
    /// <param name="background">What is below the page.</param>
    /// <param name="stride">Bytes from one row to the next; 0 for rows without gaps. The gaps are not written to.</param>
    /// <exception cref="InvalidOperationException">The page shows a template that is not filled. It can still be drawn later.</exception>
    /// <exception cref="PdfException">An image on the page is damaged, or the page is too complex to be drawn, for example with more than 6 layers inside each other.</exception>
    public void Render(PdfPage page, Span<byte> rgba, int width, int height, float scale, PdfColor background = default, int stride = 0)
    {
        CheckScale(scale);
        stride = PdfWriter.CheckPixels(rgba.Length, width, height, stride);
        var engine = Take(page);

        try
        {
            engine.Render(rgba, stride, (uint)width, (uint)height, scale, background);
        }
        finally
        {
            Leave(engine);
        }
    }

    /// <summary>Draws a page as a PNG file. The page is then finished, but can be drawn again, in another size too, until the next one begins.</summary>
    /// <param name="page">From <see cref="BeginPage"/> of this renderer.</param>
    /// <param name="output">Receives the file.</param>
    /// <param name="scale">Pixels for one point. Sides that are not a whole number of pixels are rounded up.</param>
    /// <param name="background">What is below the page.</param>
    /// <exception cref="InvalidOperationException">The page shows a template that is not filled. It can still be drawn later.</exception>
    /// <exception cref="PdfException">
    /// An image on the page is damaged, the picture is too large, or the page is too complex to be drawn, for example with more than 6 layers inside each other.
    /// </exception>
    public void RenderPng(PdfPage page, Stream output, float scale, PdfColor background = default)
    {
        CheckScale(scale);
        Check.NotNull(page, nameof(page));
        RenderPng(page, output, Pixels(page.Width, scale), Pixels(page.Height, scale), scale, background);

        // 100 points at 0.1 pixels are 10 pixels, although 0.1f is a little more than 0.1.
        static int Pixels(float points, float scale) => (int)Math.Max(1, Math.Min(int.MaxValue, Math.Ceiling((double)points * scale - 1e-3)));
    }

    /// <summary>The same, with a size of the picture that the caller chooses.</summary>
    /// <param name="page">From <see cref="BeginPage"/> of this renderer.</param>
    /// <param name="output">Receives the file.</param>
    /// <param name="width">Pixels in a row.</param>
    /// <param name="height">Rows.</param>
    /// <param name="scale">Pixels for one point. The top left corner of the page is that of the picture.</param>
    /// <param name="background">What is below the page.</param>
    /// <exception cref="InvalidOperationException">The page shows a template that is not filled. It can still be drawn later.</exception>
    /// <exception cref="PdfException">An image on the page is damaged, the picture is too large, or the page is too complex to be drawn.</exception>
    public void RenderPng(PdfPage page, Stream output, int width, int height, float scale, PdfColor background = default)
    {
        CheckScale(scale);
        Check.NotNull(page, nameof(page));

        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(width <= 0 ? nameof(width) : nameof(height), "A side of a picture is at least 1.");

        var target = new OutputTarget(output);

        if ((ulong)width * (ulong)height >= Engine.MaxPicturePixels)
            throw new PdfException(PdfError.TooLarge, $"A picture of {width} x {height} pixels needs more than 2 GiB of memory.");

        var engine = Take(page);

        try
        {
            engine.RenderPng((uint)width, (uint)height, scale, background, target);
        }
        finally
        {
            Leave(engine);
        }
    }

    private static void CheckScale(float scale)
    {
        if (!(scale > 0) || !Check.IsFinite(scale))
            throw new ArgumentOutOfRangeException(nameof(scale), scale, "A scale is greater than 0.");
    }

    /// <summary>An engine that has the page. The caller calls <see cref="Leave"/> when this succeeds.</summary>
    private Engine Take(PdfPage page)
    {
        Check.NotNull(page, nameof(page));

        if (!ReferenceEquals(page.Document, document))
            throw new ArgumentException("The page belongs to another document.", nameof(page));

        if (Volatile.Read(ref state) == 2)
            throw new ObjectDisposedException(nameof(PageRenderer));

        if (!ReferenceEquals(page, Volatile.Read(ref taken)))
            page.HandOver();

        Enter();

        try
        {
            if (!ReferenceEquals(page, taken))
                throw new InvalidOperationException("Another page has begun since.");

            return document.Engine ?? CreateEngine(page);
        }
        catch
        {
            Exit();
            throw;
        }
    }

    /// <summary>An engine that has failed is not used again.</summary>
    private void Leave(Engine engine)
    {
        if (engine.Failure != null)
            document.SetEngine(null);

        Exit();
    }

    /// <summary>Works on copies of the recordings, because each engine has its own numbers for fonts and images.</summary>
    private Engine CreateEngine(PdfPage page)
    {
        var numbers = TemplatesOf(content!);
        var recordings = new List<Recording>();

        foreach (var number in numbers)
            recordings.Add(templates[(int)number - 1]!);

        recordings.Add(content!);
        var engine = new Engine(WriterFlags.Raster);
        document.SetEngine(engine);

        try
        {
            document.AddUsedGlyphs(recordings);
            using var copy = new Recording();
            var reserved = 0u;

            for (var i = 0; i < recordings.Count; i++)
            {
                var number = i < numbers.Count ? numbers[i] : 0;

                for (; reserved < number; reserved++)
                    engine.ReserveTemplate();

                copy.CopyRecords(recordings[i]);
                copy.Resolve(document);
                engine.Add(new PageJob { Content = copy, Width = page.Width, Height = page.Height, Template = number });
            }

            engine.Finish();
            return engine;
        }
        catch
        {
            document.SetEngine(null);
            throw;
        }
    }

    void IPageOwner.Add(PdfPage page, ref Recording? recording)
    {
        Enter();

        try
        {
            // Throws when one is not filled.
            TemplatesOf(recording!);
            Release();
            (content, recording) = (recording, null);
            taken = page;
        }
        finally
        {
            Exit();
        }
    }

    private void Release()
    {
        taken = null;
        document.SetEngine(null);

        if (content is { } old)
        {
            content = null;
            document.Return(old);
        }
    }

    void IPageOwner.Closed(PdfPage page) => Interlocked.CompareExchange(ref open, null, page);

    // ---- One call at a time ----

    private void Enter()
    {
        if (Interlocked.CompareExchange(ref state, 1, 0) != 0)
            throw Volatile.Read(ref state) == 2 ? new ObjectDisposedException(nameof(PageRenderer)) : new InvalidOperationException("Two threads use the same PageRenderer at the same time.");
    }

    private void Exit() => Volatile.Write(ref state, 0);

    /// <summary>Frees everything.</summary>
    public void Dispose()
    {
        for (;;)
        {
            var current = Volatile.Read(ref state);
            if (current == 2)
                return;
            if (current != 0)
                throw new InvalidOperationException("Two threads use the same PageRenderer at the same time.");
            if (Interlocked.CompareExchange(ref state, 2, 0) == 0)
                break;
        }

        Release();
        document.Close();

        foreach (var kept in templates)
            kept?.Dispose();
    }
}
