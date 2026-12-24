using System;
using System.Numerics;
using Clef.Pdf.Native;

namespace Clef.Pdf;

/// <summary>An image, or a page of another PDF file, that one document has stored. It can be drawn there any number of times.</summary>
public sealed class PdfImage
{
    internal PdfImage(Document document, uint number, float width, float height, int orientation, bool isPicture)
    {
        Document = document;
        Number = number;
        Width = width;
        Height = height;
        Orientation = orientation;

        if (isPicture)
            (PixelWidth, PixelHeight) = ((int)width, (int)height);
    }

    internal Document Document { get; }

    internal uint Number { get; }

    /// <summary>Its natural width: pixels, or points for a page of a PDF file.</summary>
    public float Width { get; }

    /// <summary>Its natural height: pixels, or points for a page of a PDF file.</summary>
    public float Height { get; }

    /// <summary>Stored pixels in a row; 0 for a page of a PDF file.</summary>
    public int PixelWidth { get; }

    /// <summary>Stored rows; 0 for a page of a PDF file.</summary>
    public int PixelHeight { get; }

    /// <summary>
    /// How a camera was held, 1 to 8 as in EXIF; 1 is upright. <see cref="PdfCanvas.DrawImageUpright"/> applies it, and <see cref="PdfCanvas.DrawImage"/> draws the
    /// stored pixels.
    /// </summary>
    public int Orientation { get; }

    /// <summary>The width when it is upright.</summary>
    public float DisplayWidth => Orientation >= 5 ? Height : Width;

    /// <summary>The height when it is upright.</summary>
    public float DisplayHeight => Orientation >= 5 ? Width : Height;

    /// <summary>By <see cref="PageRenderer.RemoveImage"/>.</summary>
    internal bool IsRemoved { get; set; }

    /// <summary>From the unit square with the stored pixels to a box with the upright image.</summary>
    internal Matrix3x2 GetPlacement(float x, float y, float w, float h) => Orientation switch
    {
        2 => new Matrix3x2(-w, 0, 0, h, x + w, y),
        3 => new Matrix3x2(-w, 0, 0, -h, x + w, y + h),
        4 => new Matrix3x2(w, 0, 0, -h, x, y + h),
        5 => new Matrix3x2(0, h, w, 0, x, y),
        6 => new Matrix3x2(0, h, -w, 0, x + w, y),
        7 => new Matrix3x2(0, -h, -w, 0, x + w, y + h),
        8 => new Matrix3x2(0, -h, w, 0, x, y + h),
        _ => new Matrix3x2(w, 0, 0, h, x, y),
    };
}

/// <summary>How a <see cref="PageRenderer"/> shows an image that it has to enlarge. In a PDF file, the viewer decides.</summary>
public enum PdfImageScaling
{
    /// <summary>The colors of pixels next to each other are mixed.</summary>
    Smooth = 0,

    /// <summary>Each pixel becomes a rectangle.</summary>
    Repeat = 1,
}

/// <summary>
/// How an image is stored. A PDF file can contain most JPEG and PNG files as they are, and then nothing in them changes. Other files are decoded: GIF, WebP, PNG with
/// 16 bits, JPEG for printing (CMYK), and those with more pixels than <see cref="MaxPixels"/>.
/// </summary>
public readonly struct PdfImageOptions
{
    /// <summary>An image with more pixels is made smaller, in proportion. 0: no limit.</summary>
    public int MaxPixels { get; init; }

    /// <summary>
    /// From 1 to 100: images that are decoded, and pixels of the caller, are stored as JPEG of this quality if nothing in them is transparent. 0: without loss, except
    /// that a decoded JPEG file is stored as JPEG again, with quality 90. No effect in a <see cref="PageRenderer"/>.
    /// </summary>
    public int JpegQuality { get; init; }

    /// <summary>Applies <see cref="JpegQuality"/> to all files, also to those that a PDF file can contain as they are.</summary>
    public bool Reencode { get; init; }

    /// <summary>For enlarged images in a <see cref="PageRenderer"/>.</summary>
    public PdfImageScaling Scaling { get; init; }

    internal unsafe ImageOptions ToNative(ImageFlags more = 0) => new()
    {
        Size = (uint)sizeof(ImageOptions),
        Flags = (Scaling == PdfImageScaling.Repeat ? ImageFlags.Repeat : 0) | (Reencode ? ImageFlags.Reencode : 0) | more,
        MaxPixels = (uint)MaxPixels,
        JpegQuality = (uint)JpegQuality,
    };

    internal void Validate()
    {
        if (MaxPixels < 0 || JpegQuality is < 0 or > 100)
            throw new ArgumentOutOfRangeException(MaxPixels < 0 ? nameof(MaxPixels) : nameof(JpegQuality));

        if ((uint)Scaling > 1)
            throw new ArgumentOutOfRangeException(nameof(Scaling));
    }

    /// <summary>The size that the engine gives an image, in PDF files.</summary>
    internal (int Width, int Height) Fit(int width, int height)
    {
        if (MaxPixels == 0 || (long)width * height <= MaxPixels)
            return (width, height);

        var scale = Math.Sqrt(MaxPixels / ((double)width * height));
        var (w, h) = (Math.Max(1, (int)(width * scale)), Math.Max(1, (int)(height * scale)));

        // One side was already as short as it can be.
        return (Math.Min(w, Math.Max(1, MaxPixels / h)), Math.Min(h, Math.Max(1, MaxPixels / w)));
    }
}

/// <summary>A kind of image file.</summary>
public enum PdfImageFormat
{
    /// <summary>JPEG.</summary>
    Jpeg = 0,

    /// <summary>PNG.</summary>
    Png = 1,

    /// <summary>GIF; the first picture is used.</summary>
    Gif = 2,

    /// <summary>Windows bitmap.</summary>
    Bmp = 3,

    /// <summary>Windows icon or cursor; the largest picture is used.</summary>
    Ico = 4,

    /// <summary>WebP; the first picture is used.</summary>
    WebP = 5,

    /// <summary>The black and white format of early phones.</summary>
    Wbmp = 6,
}

/// <summary>What the first bytes of an image file say, without decoding it.</summary>
public readonly struct PdfImageInfo
{
    /// <summary>The kind of file.</summary>
    public PdfImageFormat Format { get; }

    /// <summary>Stored pixels in a row.</summary>
    public int PixelWidth { get; }

    /// <summary>Stored rows.</summary>
    public int PixelHeight { get; }

    /// <summary>How a camera was held, 1 to 8 as in EXIF. From 5 on, width and height change places when it is applied.</summary>
    public int Orientation { get; }

    /// <summary>There is an alpha channel or a transparent color. All pixels may still be opaque.</summary>
    public bool HasAlpha { get; }

    /// <summary>Colors in a pixel, without alpha: 1 for gray, 3, or 4 for CMYK.</summary>
    public int Channels { get; }

    /// <summary>
    /// A PDF file can contain the file as it is, so its pixels are not decoded. Not said of CMYK files: without their color profile, each viewer shows them in its own way.
    /// </summary>
    public bool CanEmbed { get; }

    private PdfImageInfo(in ImageFileInfo info)
    {
        Format = (PdfImageFormat)info.Format;
        PixelWidth = (int)info.StoredWidth;
        PixelHeight = (int)info.StoredHeight;
        Orientation = (int)info.Orientation;
        HasAlpha = (info.Flags & ImageFileInfo.HasAlpha) != 0;
        Channels = (int)info.Channels;
        CanEmbed = (info.Flags & ImageFileInfo.Embeddable) != 0 && Channels != 4;
    }

    /// <summary>Reads the start of a file.</summary>
    /// <param name="file">The whole file, or enough of it: 64 KiB are enough for nearly all files.</param>
    /// <param name="info">What it says.</param>
    /// <returns>False when it is not an image of a known kind.</returns>
    public static unsafe bool TryRead(ReadOnlySpan<byte> file, out PdfImageInfo info)
    {
        NativeError.EnsureLibrary();
        info = default;

        fixed (byte* data = file)
        {
            var status = NativeMethods.clefi_read_info(data, (uint)file.Length, out var native);

            if (status == (int)Status.Format)
                return false;

            NativeError.Check(status);
            info = new PdfImageInfo(native);
            return true;
        }
    }
}
