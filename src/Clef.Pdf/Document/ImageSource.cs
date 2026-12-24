using System;
using Clef.Pdf.Native;

namespace Clef.Pdf;

/// <summary>A copy of an image, for engines that do not exist yet: each picture of a page has its own.</summary>
internal sealed unsafe class ImageSource : IDisposable
{
    public enum Kind
    {
        File,
        Pixels,
    }

    private readonly Kind kind;
    private readonly MemoryHandle data;
    private readonly int length;
    private readonly int width, height;
    private readonly PdfImageOptions options;

    /// <summary>The engine's number, or 0.</summary>
    public uint Id;

    private ImageSource(Kind kind, ReadOnlySpan<byte> data, int width, int height, in PdfImageOptions options)
    {
        this.kind = kind;
        this.data = new MemoryHandle(Math.Max(1, data.Length));
        data.CopyTo(new Span<byte>(this.data.Pointer, data.Length));
        length = data.Length;
        this.width = width;
        this.height = height;
        this.options = options;
    }

    public static ImageSource OfFile(ReadOnlySpan<byte> file, in PdfImageOptions options) => new(Kind.File, file, 0, 0, options);

    public static ImageSource OfPixels(ReadOnlySpan<byte> rgba, int width, int height, int stride, in PdfImageOptions options) =>
        new(Kind.Pixels, PdfPixels.WithoutGaps(rgba, width, height, stride), width, height, new PdfImageOptions { Scaling = options.Scaling });

    public uint AddTo(Engine engine)
    {
        var bytes = new ReadOnlySpan<byte>(data.Pointer, length);
        return (kind == Kind.Pixels ? engine.AddImage(bytes, width, height, 4 * width, options) : engine.AddImage(bytes, options)).Image;
    }

    public void Dispose() => data.Dispose();
}
