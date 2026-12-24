using System;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Clef.Pdf.Native;

namespace Clef.Pdf;

/// <summary>A finished page, or the content of a template, on its way into the file.</summary>
internal struct PageJob
{
    /// <summary>The records; after a worker has been at it, the part of the file that it has made of them.</summary>
    public Recording Content;

    public float Width, Height;

    /// <summary>The number of the template, or 0 for a page.</summary>
    public uint Template;

    /// <summary>The number of the page, from 1, or 0 if it has none.</summary>
    public int Page;
}

/// <summary>One native writer. Calls from one thread at a time, which its owner sees to.</summary>
internal sealed unsafe class Engine : IDisposable
{
    /// <summary>CLEFW_MAX_DRAWN_*: of an image in a document that is only drawn.</summary>
    public const int MaxDrawnPixels = 33554432, MaxDrawnSide = 16384;

    /// <summary>Of a picture. From here on it needs 2 GiB, and the engine would fail.</summary>
    public const ulong MaxPicturePixels = 1 << 29;

    private readonly WriterHandle writer;

    public Engine(WriterFlags flags)
    {
        NativeError.EnsureLibrary();
        NativeError.Check(NativeMethods.clefw_create(new WriterOptions { Size = (uint)sizeof(WriterOptions), Flags = flags }, out writer));
        writer.AddMemory(MemoryWatch.Engine);
    }

    /// <summary>For workers.</summary>
    public WriterHandle Handle => writer;

    /// <summary>Pages that other threads work on. They belong into the file before anything that is added now.</summary>
    public PageQueue? Pages { get; set; }

    /// <summary>What damaged the file: a fault of the engine, a page that it refused, or the output, which only the owner sees.</summary>
    public Exception? Failure { get; set; }

    private void Check(int status)
    {
        if (status != 0)
            Throw((Status)status);
    }

    [DoesNotReturn]
    private void Throw(Status status)
    {
        var exception = NativeError.Create(status);

        if (status is Status.Trap or Status.Poisoned or Status.Memory or Status.Limit)
            Failure ??= exception;

        throw exception;
    }

    /// <summary>Also while output is being written: the memory goes when that has ended.</summary>
    public void Dispose()
    {
        Pages?.Dispose();
        writer.Dispose();
    }

    public void SetInfo(InfoKey key, string value)
    {
        var utf8 = Encoding.UTF8.GetBytes(value);

        fixed (byte* text = utf8)
            Check(NativeMethods.clefw_info(writer, key, text, (uint)utf8.Length));
    }

    public void AddBookmark(string title, string destination, int level)
    {
        var (titleBytes, nameBytes) = (Encoding.UTF8.GetBytes(title), Encoding.UTF8.GetBytes(destination));

        fixed (byte* text = titleBytes, name = nameBytes)
            Check(NativeMethods.clefw_bookmark(writer, text, (uint)titleBytes.Length, name, (uint)nameBytes.Length, (uint)level));
    }

    // ---- Fonts: the file does not depend on when they are added, only on their order ----

    /// <param name="face">The font. The writer keeps it open.</param>
    /// <param name="hasColors">It has glyphs with colors of their own.</param>
    /// <param name="glyphs">The only glyphs that it gets. When empty, those that the pages have used at the end.</param>
    public uint AddFont(FaceHandle face, bool hasColors, ReadOnlySpan<uint> glyphs = default)
    {
        fixed (uint* ids = glyphs)
        {
            Check(NativeMethods.clefw_font_face(writer, face, hasColors ? FontFlags.Color : 0, ids, (uint)glyphs.Length, out var font));
            return font;
        }
    }

    // ---- Images: the writer puts them into the file at once, so earlier pages must be there first ----

    /// <summary>Adds an image file, as it is if possible.</summary>
    /// <param name="file">The whole file.</param>
    /// <param name="options">Size and quality.</param>
    /// <param name="refer">Allows the answer <see cref="ImageResult.Referred"/>: the file was not copied, and belongs behind the output, which must be taken next.</param>
    public ImageResult AddImage(ReadOnlySpan<byte> file, in PdfImageOptions options, bool refer = false)
    {
        Pages?.Drain();
        var result = new ImageResult { Size = (uint)sizeof(ImageResult) };

        fixed (byte* data = file)
            Check(NativeMethods.clefw_image_add(writer, data, (uint)file.Length, options.ToNative(refer ? ImageFlags.Refer : 0), ref result));

        return result;
    }

    /// <summary>Adds pixels.</summary>
    public ImageResult AddImage(ReadOnlySpan<byte> rgba, int width, int height, int stride, in PdfImageOptions options)
    {
        Pages?.Drain();
        var result = new ImageResult { Size = (uint)sizeof(ImageResult) };

        fixed (byte* pixels = rgba)
            Check(NativeMethods.clefw_image_pixels(writer, pixels, (uint)width, (uint)height, (uint)stride, options.ToNative(), ref result));

        return result;
    }

    public uint AddPdfPage(ReadOnlySpan<byte> pdf, int page, out float width, out float height)
    {
        Pages?.Drain();

        fixed (byte* data = pdf)
        {
            var status = NativeMethods.clefw_form_pdf(writer, data, (uint)pdf.Length, (uint)page, out var image, out width, out height);

            if (status == (int)Status.Argument)
                throw new ArgumentOutOfRangeException(nameof(page), page, "The PDF file has no such page.");

            Check(status);
            return image;
        }
    }

    // ---- Pages, templates and output ----

    /// <summary>Returns the number for TEMPLATE records. Leaves no trace in the file.</summary>
    public uint ReserveTemplate()
    {
        Check(NativeMethods.clefw_template_reserve(writer, out var template));
        return template;
    }

    /// <summary>Makes PDF of a page or template on this thread, and adds it.</summary>
    public void Add(in PageJob job)
    {
        var content = job.Content;
        CheckAdded(job, job.Template == 0
            ? NativeMethods.clefw_page(writer, job.Width, job.Height, content.Start, (uint)content.Length)
            : NativeMethods.clefw_template_fill(writer, job.Template, content.Start, (uint)content.Length));
    }

    /// <summary>Adds what a worker has made. The file is the same as with <see cref="Add"/>.</summary>
    public void AddPart(in PageJob job) => CheckAdded(job, NativeMethods.clefw_part_add(writer, job.Content.Start, (uint)job.Content.Length));

    /// <summary>Without the page the file is not what was asked for, even if the writer could go on. So it has failed, for every number of threads.</summary>
    private void CheckAdded(in PageJob job, int status)
    {
        GC.KeepAlive(job.Content);

        if (status == 0)
            return;

        var exception = Refusal(job, (Status)status);
        Failure ??= exception;
        throw exception;
    }

    /// <summary>Everything that a caller can do wrong has been checked before, except limits of the engine.</summary>
    private static Exception Refusal(in PageJob job, Status status) => status == Status.Argument
        ? new PdfException(PdfError.NotSupported, (job.Template != 0 ? "A template" : job.Page != 0 ? $"Page {job.Page}" : "The page") + " was refused: " + NativeError.LastText())
        : NativeError.Create(status);

    public void Finish() => Check(NativeMethods.clefw_finish(writer));

    /// <summary>What is new in the file. Valid until the next call on this object.</summary>
    public NativeView TakeOutput()
    {
        Check(NativeMethods.clefw_output(writer, out var data, out var length));
        return new NativeView(writer, data, length);
    }

    /// <summary>The same for an asynchronous stream. Null when there is nothing.</summary>
    public NativeMemoryView? TakeOutputMemory()
    {
        Check(NativeMethods.clefw_output(writer, out var data, out var length));
        return length == 0 ? null : new NativeMemoryView(writer, data, length);
    }

    // ---- Pictures ----

    public void Render(Span<byte> rgba, int stride, uint width, uint height, float scale, PdfColor background)
    {
        fixed (byte* pixels = rgba)
            Check(NativeMethods.clefw_render_into(writer, 0, width, height, scale, background.Value, pixels, (ulong)rgba.Length, (uint)stride));
    }

    public void RenderPng(uint width, uint height, float scale, PdfColor background, OutputTarget output)
    {
        Check(NativeMethods.clefw_render_png(writer, 0, width, height, scale, background.Value, out var png, out var length));

        // The stream runs code of others, which might dispose the renderer.
        using var view = new NativeView(writer, png, length);
        output.Write(view.Span);
    }
}
