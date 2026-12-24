using System;
using System.Numerics;
using Clef.Pdf.Native;

namespace Clef.Pdf;

/// <summary>How <see cref="PdfPixels.Resize"/> finds the new pixels.</summary>
public enum PdfResizeFilter
{
    /// <summary>Pixels are repeated or left out.</summary>
    Nearest = 0,

    /// <summary>Pixels next to each other are mixed; when the image becomes smaller, all of them.</summary>
    Linear = 1,

    /// <summary>The same with a curve that keeps edges sharper.</summary>
    Cubic = 2,
}

/// <summary>What <see cref="PdfPixels.Shadow"/> keeps of a shadow.</summary>
public enum PdfShadowStyle
{
    /// <summary>All of it.</summary>
    Normal = 0,

    /// <summary>All of it, and it is opaque where the image is.</summary>
    Solid = 1,

    /// <summary>What is outside of the image.</summary>
    Outer = 2,

    /// <summary>What is inside of the image.</summary>
    Inner = 3,
}

/// <summary>How an image or gradient goes on beyond its edges.</summary>
public enum PdfTileMode
{
    /// <summary>With the color of the edge.</summary>
    Clamp = 0,

    /// <summary>From the start again.</summary>
    Repeat = 1,

    /// <summary>Back and forth.</summary>
    Mirror = 2,

    /// <summary>With nothing.</summary>
    None = 3,
}

/// <summary>What the four bytes of a pixel mean. The values can be combined.</summary>
[Flags]
public enum PdfPixelFormat
{
    /// <summary>Red, green, blue, opacity; the colors are not multiplied by the opacity. The format of all other methods.</summary>
    Rgba = 0,

    /// <summary>Blue comes first and red third.</summary>
    Bgra = 1,

    /// <summary>The colors are multiplied by the opacity.</summary>
    Premultiplied = 2,

    /// <summary>The fourth byte is not read and becomes 255. Writing: the same as <see cref="Premultiplied"/>.</summary>
    Opaque = 4,

    /// <summary>Writing: transparent pixels get the average color of the visible ones next to them, so that an enlarged image has no dark edges.</summary>
    FillTransparent = 8,
}

/// <summary>
/// Work on the pixels of images: rows from top to bottom without gaps, four bytes for each pixel: red, green, blue, opacity. The methods keep nothing and may be
/// used on any number of threads. Where a method has a result and the size stays the same, both may be the same memory.
/// </summary>
public static unsafe class PdfPixels
{
    private const int MaxJpegSide = 65500;

    private const long MaxDecodedPixels = 1 << 28;

    // ---- Files ----

    /// <summary>Decodes a file of any kind in <see cref="PdfImageFormat"/>.</summary>
    /// <param name="file">The whole file.</param>
    /// <param name="width">Pixels in a row.</param>
    /// <param name="height">Rows.</param>
    /// <param name="asStored">False turns the image the way the camera was held.</param>
    /// <returns>The pixels. Where a damaged file has none, they are transparent.</returns>
    /// <exception cref="PdfException">Not an image, too damaged, or more than 268 million pixels.</exception>
    public static byte[] Decode(ReadOnlySpan<byte> file, out int width, out int height, bool asStored = false)
    {
        if (!PdfImageInfo.TryRead(file, out var info))
            throw new PdfException(PdfError.InvalidData, "This is not an image file of a known kind.");

        if ((long)info.PixelWidth * info.PixelHeight > MaxDecodedPixels)
            throw new PdfException(PdfError.TooLarge, $"The image has {info.PixelWidth} x {info.PixelHeight} pixels, more than {MaxDecodedPixels}.");

        var rgba = new byte[4 * info.PixelWidth * info.PixelHeight];
        Decode(file, rgba, out width, out height, asStored);
        return rgba;
    }

    /// <summary>The same into memory of the caller.</summary>
    /// <param name="file">The whole file.</param>
    /// <param name="rgba">Room for all pixels, 4 bytes each; <see cref="PdfImageInfo.TryRead"/> gives the size.</param>
    /// <param name="width">Pixels in a row.</param>
    /// <param name="height">Rows.</param>
    /// <param name="asStored">False turns the image the way the camera was held.</param>
    /// <exception cref="PdfException">Not an image, too damaged, or more than 268 million pixels.</exception>
    public static void Decode(ReadOnlySpan<byte> file, Span<byte> rgba, out int width, out int height, bool asStored = false)
    {
        if (!PdfImageInfo.TryRead(file, out var info))
            throw new PdfException(PdfError.InvalidData, "This is not an image file of a known kind.");

        CheckRoom(rgba, info.PixelWidth, info.PixelHeight, nameof(rgba));

        fixed (byte* data = file)
        fixed (byte* pixels = rgba)
        {
            NativeError.Check(NativeMethods.clefi_decode(data, (uint)file.Length, asStored ? 1u : 0, pixels, (ulong)rgba.Length, out var w, out var h));
            (width, height) = ((int)w, (int)h);
        }
    }

    /// <summary>Makes a PNG file; without an alpha channel when no pixel is transparent.</summary>
    /// <param name="rgba">The pixels.</param>
    /// <param name="width">Pixels in a row.</param>
    /// <param name="height">Rows.</param>
    /// <param name="stride">Bytes from one row to the next; 0 for rows without gaps.</param>
    public static byte[] EncodePng(ReadOnlySpan<byte> rgba, int width, int height, int stride = 0)
    {
        stride = PdfWriter.CheckPixels(rgba.Length, width, height, stride);
        NativeError.EnsureLibrary();

        fixed (byte* pixels = rgba)
        {
            NativeError.Check(NativeMethods.clefi_make_png(pixels, (uint)width, (uint)height, (uint)stride, out var result, out var file, out var length));
            return Take(result, file, length);
        }
    }

    /// <summary>Makes a JPEG file. The opacity is lost.</summary>
    /// <param name="rgba">The pixels.</param>
    /// <param name="width">Pixels in a row, at most 65500.</param>
    /// <param name="height">Rows, at most 65500.</param>
    /// <param name="quality">From 0 to 100.</param>
    /// <param name="stride">Bytes from one row to the next; 0 for rows without gaps.</param>
    public static byte[] EncodeJpeg(ReadOnlySpan<byte> rgba, int width, int height, int quality, int stride = 0)
    {
        stride = PdfWriter.CheckPixels(rgba.Length, width, height, stride);

        if (quality is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(quality), quality, "From 0 to 100.");

        if (Math.Max(width, height) > MaxJpegSide)
            throw new ArgumentOutOfRangeException(width > MaxJpegSide ? nameof(width) : nameof(height), $"A JPEG file has at most {MaxJpegSide} pixels on a side.");

        NativeError.EnsureLibrary();

        fixed (byte* pixels = rgba)
        {
            NativeError.Check(NativeMethods.clefi_make_jpeg(pixels, (uint)width, (uint)height, (uint)stride, (uint)quality, out var result, out var file, out var length));
            return Take(result, file, length);
        }
    }

    /// <summary>A JPEG or PNG file with the same pixels, and without what else is in it: place and time of a photo, texts, color profile, resolution.</summary>
    /// <param name="file">The whole file.</param>
    /// <exception cref="PdfException">Another kind of file, or it ends before its pixels.</exception>
    public static byte[] StripMetadata(ReadOnlySpan<byte> file)
    {
        NativeError.EnsureLibrary();

        fixed (byte* data = file)
        {
            NativeError.Check(NativeMethods.clefi_make_clean(data, (uint)file.Length, out var result, out var clean, out var length));
            return Take(result, clean, length);
        }
    }

    private static byte[] Take(ResultHandle result, byte* data, uint length)
    {
        using (result)
            return new ReadOnlySpan<byte>(data, Check.Length(length)).ToArray();
    }

    // ---- Pixels ----

    /// <summary>Whether no pixel is transparent, not even in part.</summary>
    /// <param name="rgba">The pixels.</param>
    public static bool IsOpaque(ReadOnlySpan<byte> rgba)
    {
        NativeError.EnsureLibrary();

        var count = Count(rgba, nameof(rgba));
        fixed (byte* pixels = rgba)
            return count == 0 || NativeMethods.clefi_is_opaque(pixels, count) != 0;
    }

    /// <summary>The same memory when there are no gaps.</summary>
    internal static ReadOnlySpan<byte> WithoutGaps(ReadOnlySpan<byte> rgba, int width, int height, int stride)
    {
        var row = 4 * width;
        var length = Check.Length((long)row * height);

        if (stride == row)
            return rgba.Slice(0, length);

        var packed = new byte[length];

        for (var y = 0; y < height; y++)
            rgba.Slice(Check.Length((long)stride * y), row).CopyTo(packed.AsSpan(row * y));

        return packed;
    }

    /// <summary>Makes an image larger or smaller. Colors of transparent pixels do not count.</summary>
    /// <param name="rgba">The pixels.</param>
    /// <param name="width">Pixels in a row.</param>
    /// <param name="height">Rows.</param>
    /// <param name="result">Receives the new pixels. Not the same memory as <paramref name="rgba"/>.</param>
    /// <param name="newWidth">New pixels in a row.</param>
    /// <param name="newHeight">New rows.</param>
    /// <param name="filter">How they are found.</param>
    public static void Resize(ReadOnlySpan<byte> rgba, int width, int height, Span<byte> result, int newWidth, int newHeight, PdfResizeFilter filter = PdfResizeFilter.Cubic)
    {
        PdfWriter.CheckPixels(rgba.Length, width, height, 0);
        CheckRoom(result, newWidth, newHeight, nameof(result));

        if ((uint)filter > 2)
            throw new ArgumentOutOfRangeException(nameof(filter));

        if (rgba.Overlaps(result))
            throw new ArgumentException("The new pixels need memory of their own.", nameof(result));

        NativeError.EnsureLibrary();

        fixed (byte* pixels = rgba)
        fixed (byte* to = result)
            NativeError.Check(NativeMethods.clefi_resize(pixels, (uint)width, (uint)height, (uint)filter, to, (uint)newWidth, (uint)newHeight));
    }

    /// <summary>A Gaussian blur. What is outside of the image counts as transparent.</summary>
    /// <param name="rgba">The pixels.</param>
    /// <param name="width">Pixels in a row.</param>
    /// <param name="height">Rows.</param>
    /// <param name="sigmaX">How far colors spread, in pixels; 0 changes nothing in this direction.</param>
    /// <param name="sigmaY">The same from row to row.</param>
    /// <param name="result">Receives the new pixels.</param>
    public static void Blur(ReadOnlySpan<byte> rgba, int width, int height, double sigmaX, double sigmaY, Span<byte> result)
    {
        CheckSame(rgba, width, height, result);
        CheckSigma(sigmaX, sigmaY);

        fixed (byte* pixels = rgba)
        fixed (byte* to = result)
            NativeError.Check(NativeMethods.clefi_blur(pixels, (uint)width, (uint)height, sigmaX, sigmaY, to));
    }

    /// <summary>The shadow of an image: its shape in one color, blurred.</summary>
    /// <param name="rgba">The pixels. Leave room around the shape: the shadow is not larger than the image.</param>
    /// <param name="width">Pixels in a row.</param>
    /// <param name="height">Rows.</param>
    /// <param name="sigmaX">How far it spreads, in pixels.</param>
    /// <param name="sigmaY">The same from row to row.</param>
    /// <param name="color">The color. Its opacity has no effect.</param>
    /// <param name="result">Receives the new pixels.</param>
    /// <param name="style">What of the shadow is kept.</param>
    public static void Shadow(ReadOnlySpan<byte> rgba, int width, int height, double sigmaX, double sigmaY, PdfColor color, Span<byte> result, PdfShadowStyle style = PdfShadowStyle.Normal)
    {
        CheckSame(rgba, width, height, result);
        CheckSigma(sigmaX, sigmaY);

        if ((uint)style > 3)
            throw new ArgumentOutOfRangeException(nameof(style));

        fixed (byte* pixels = rgba)
        fixed (byte* to = result)
            NativeError.Check(NativeMethods.clefi_shadow(pixels, (uint)width, (uint)height, sigmaX, sigmaY, (uint)style, color.Value, to));
    }

    /// <summary>Changes the format of pixels.</summary>
    /// <param name="pixels">The pixels.</param>
    /// <param name="from">What they are.</param>
    /// <param name="width">Pixels in a row.</param>
    /// <param name="height">Rows.</param>
    /// <param name="to">What they become.</param>
    /// <param name="result">Receives the new pixels, without gaps.</param>
    /// <param name="stride">Bytes from one row of <paramref name="pixels"/> to the next; 0 for rows without gaps.</param>
    public static void Convert(ReadOnlySpan<byte> pixels, PdfPixelFormat from, int width, int height, PdfPixelFormat to, Span<byte> result, int stride = 0)
    {
        stride = PdfWriter.CheckPixels(pixels.Length, width, height, stride);
        CheckRoom(result, width, height, nameof(result));

        if ((from | to) is < 0 or > (PdfPixelFormat)15)
            throw new ArgumentOutOfRangeException(from is < 0 or > (PdfPixelFormat)15 ? nameof(from) : nameof(to));

        CheckOverlap(pixels, result, stride == 4 * width, nameof(result));

        fixed (byte* source = pixels)
        fixed (byte* target = result)
            NativeError.Check(NativeMethods.clefi_convert(source, (uint)width, (uint)height, (ulong)stride, (uint)from, (uint)to, target));
    }

    /// <summary>Puts one color in the place of pixels.</summary>
    /// <param name="pixels">The pixels, of any <see cref="PdfPixelFormat"/>.</param>
    /// <param name="pixel">The new one in the same format: its first byte is the lowest of the number.</param>
    /// <param name="mask">An image of the same size. Where it is transparent the pixels stay, and where it is so in part they are mixed. When empty, all pixels are replaced.</param>
    public static void Cover(Span<byte> pixels, uint pixel, ReadOnlySpan<byte> mask = default)
    {
        var count = Count(pixels, nameof(pixels));

        if (!mask.IsEmpty)
            CheckPair(mask, pixels, nameof(mask));

        NativeError.EnsureLibrary();

        fixed (byte* to = pixels)
        fixed (byte* shares = mask)
            NativeError.Check(NativeMethods.clefi_cover(to, count, pixel, shares));
    }

    /// <summary>What has been drawn between two pictures of the same place: pixels that are the same in both become transparent, all others opaque.</summary>
    /// <param name="before">The first picture.</param>
    /// <param name="after">The second picture; receives the new pixels.</param>
    /// <param name="background">Both are put on this color first, where they are transparent. Its opacity has no effect.</param>
    public static void KeepChanges(ReadOnlySpan<byte> before, Span<byte> after, PdfColor background)
    {
        var count = Count(after, nameof(after));
        CheckPair(before, after, nameof(before));
        NativeError.EnsureLibrary();

        fixed (byte* old = before)
        fixed (byte* pixels = after)
            NativeError.Check(NativeMethods.clefi_keep_changes(old, pixels, count, background.Value & 0xFFFFFF));
    }

    /// <summary>Makes a mask of a picture: every pixel becomes black, and as opaque as it was light on a black background.</summary>
    /// <param name="rgba">The pixels; receives the new ones.</param>
    public static void LightToAlpha(Span<byte> rgba)
    {
        var count = Count(rgba, nameof(rgba));
        NativeError.EnsureLibrary();

        fixed (byte* pixels = rgba)
            NativeError.Check(NativeMethods.clefi_light_to_alpha(pixels, count));
    }

    /// <summary>A part of the endless pattern that an image makes.</summary>
    /// <param name="rgba">The pixels.</param>
    /// <param name="width">Pixels in a row.</param>
    /// <param name="height">Rows.</param>
    /// <param name="modeX">How it goes on to the left and right.</param>
    /// <param name="modeY">How it goes on above and below.</param>
    /// <param name="left">Where the part begins, in pixels of the image.</param>
    /// <param name="top">Where the part begins, in pixels of the image.</param>
    /// <param name="step">Takes one pixel of this many in each direction; 1 for all.</param>
    /// <param name="result">Receives the new pixels. Not the same memory as <paramref name="rgba"/>.</param>
    /// <param name="newWidth">New pixels in a row.</param>
    /// <param name="newHeight">New rows.</param>
    public static void Tile(ReadOnlySpan<byte> rgba, int width, int height, PdfTileMode modeX, PdfTileMode modeY, long left, long top, int step, Span<byte> result, int newWidth, int newHeight)
    {
        PdfWriter.CheckPixels(rgba.Length, width, height, 0);
        CheckRoom(result, newWidth, newHeight, nameof(result));

        if ((uint)modeX > 3 || (uint)modeY > 3)
            throw new ArgumentOutOfRangeException((uint)modeX > 3 ? nameof(modeX) : nameof(modeY));

        // Far from the ends of 64 bits, for what the library adds.
        if (step < 1 || Math.Abs((double)left) > 1L << 60 || Math.Abs((double)top) > 1L << 60)
            throw new ArgumentOutOfRangeException(step < 1 ? nameof(step) : Math.Abs((double)left) > 1L << 60 ? nameof(left) : nameof(top));

        if (rgba.Overlaps(result))
            throw new ArgumentException("The new pixels need memory of their own.", nameof(result));

        NativeError.EnsureLibrary();

        fixed (byte* pixels = rgba)
        fixed (byte* to = result)
            NativeError.Check(NativeMethods.clefi_tile(pixels, (uint)width, (uint)height, (uint)modeX, (uint)modeY, left, top, (uint)step, to, (uint)newWidth, (uint)newHeight));
    }

    /// <summary>The pixels of a gradient, also of one that repeats, which <see cref="PdfFill"/> cannot paint.</summary>
    /// <param name="gradient">The gradient. Its <see cref="PdfGradientExtend"/> has no effect.</param>
    /// <param name="mode">How it goes on beyond its ends.</param>
    /// <param name="matrix">From the coordinates of the place where the gradient is used to pixels.</param>
    /// <param name="result">Receives the pixels.</param>
    /// <param name="width">Pixels in a row.</param>
    /// <param name="height">Rows.</param>
    public static void Gradient(PdfGradient gradient, PdfTileMode mode, in Matrix3x2 matrix, Span<byte> result, int width, int height)
    {
        Check.NotNull(gradient, nameof(gradient));
        CheckRoom(result, width, height, nameof(result));

        if ((uint)mode > 3)
            throw new ArgumentOutOfRangeException(nameof(mode));

        var m = gradient.Transform * matrix;
        var determinant = (double)m.M11 * m.M22 - (double)m.M12 * m.M21;

        if (!Check.IsFinite(m) || determinant == 0)
            throw new ArgumentException("The matrix cannot be inverted.", nameof(matrix));

        var native = new PixelGradient { Kind = (uint)gradient.Kind - 1, Tile = (uint)mode };
        native.Matrix[0] = m.M22 / determinant;
        native.Matrix[1] = -m.M12 / determinant;
        native.Matrix[2] = -m.M21 / determinant;
        native.Matrix[3] = m.M11 / determinant;
        native.Matrix[4] = ((double)m.M21 * m.M32 - (double)m.M22 * m.M31) / determinant;
        native.Matrix[5] = ((double)m.M12 * m.M31 - (double)m.M11 * m.M32) / determinant;
        gradient.CopyGeometry(native.Geometry);
        NativeError.EnsureLibrary();

        fixed (PdfGradientStop* stops = gradient.Stops)
        fixed (byte* to = result)
            NativeError.Check(NativeMethods.clefi_gradient(in native, stops, (uint)gradient.Stops.Length, to, (uint)width, (uint)height));
    }

    private static void CheckRoom(Span<byte> pixels, int width, int height, string name)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(name, "A side of an image is at least 1.");

        if (pixels.Length < 4L * width * height)
            throw new ArgumentException($"{width} x {height} pixels need {4L * width * height} bytes, and there are {pixels.Length}.", name);
    }

    private static void CheckSame(ReadOnlySpan<byte> rgba, int width, int height, Span<byte> result)
    {
        PdfWriter.CheckPixels(rgba.Length, width, height, 0);
        CheckRoom(result, width, height, nameof(result));
        CheckOverlap(rgba, result, true, nameof(result));
        NativeError.EnsureLibrary();
    }

    private static ulong Count(ReadOnlySpan<byte> pixels, string name) =>
        pixels.Length % 4 == 0 ? (ulong)pixels.Length / 4 : throw new ArgumentException("Each pixel has four bytes.", name);

    private static void CheckPair(ReadOnlySpan<byte> other, Span<byte> pixels, string name)
    {
        if (other.Length != pixels.Length)
            throw new ArgumentException("The images do not have the same size.", name);

        CheckOverlap(other, pixels, true, name);
    }

    private static void CheckOverlap(ReadOnlySpan<byte> from, Span<byte> to, bool canBeSame, string name)
    {
        if (from.Overlaps(to, out var offset) && (offset != 0 || !canBeSame))
            throw new ArgumentException("The two images overlap or are the same memory.", name);
    }

    private static void CheckSigma(double x, double y)
    {
        if (!(x >= 0 && y >= 0 && x <= float.MaxValue && y <= float.MaxValue))
            throw new ArgumentOutOfRangeException(x >= 0 && x <= float.MaxValue ? "sigmaY" : "sigmaX", "Not negative, and finite.");
    }
}
