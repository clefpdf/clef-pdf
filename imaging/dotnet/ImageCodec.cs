using System;
using System.Runtime.InteropServices;

namespace Clef.Pdf.Graphics
{
    /// <summary>All image files through the engine. Stateless, so it can be used from any thread.</summary>
    internal sealed class ImageCodec : IImageCodec
    {
        public ImageInfo? ReadInfo(byte[] file)
        {
            var status = ImageMethods.ReadInfo(file, (uint)file.Length, out var info);

            if (!Check(status))
                return null;

            var canEmbed = (info.Flags & ImageMethods.Embeddable) != 0;

            return new ImageInfo((ImageFormat)info.Format, (int)info.StoredWidth, (int)info.StoredHeight, (int)info.Orientation,
                (int)info.Channels, canEmbed, canEmbed && (info.Flags & (ImageMethods.Multiscan | ImageMethods.Cut)) == 0,
                (info.Flags & ImageMethods.HasAlpha) != 0);
        }

        public PixelImage? Decode(byte[] file, bool asStored)
        {
            if (!Check(ImageMethods.ReadInfo(file, (uint)file.Length, out var info)))
                return null;

            var pixels = (long)info.StoredWidth * info.StoredHeight;

            if (pixels > ImageInfo.MaxDecodedPixels)
                return null;

            var rgba = new byte[pixels * 4];

            return Check(ImageMethods.Decode(file, (uint)file.Length, asStored ? ImageMethods.AsStored : 0, rgba, (ulong)rgba.LongLength, out var width, out var height))
                ? new PixelImage(rgba, (int)width, (int)height)
                : null;
        }

        /// <summary>Without an alpha channel when every pixel is opaque.</summary>
        public byte[] EncodePng(PixelImage image)
        {
            var status = ImageMethods.EncodePng(image.Rgba, (uint)image.Width, (uint)image.Height, (uint)image.Width * 4, out var data, out var length);
            return Take(status, data, length);
        }

        public byte[]? EncodeJpeg(PixelImage image, int quality)
        {
            var status = ImageMethods.EncodeJpeg(image.Rgba, (uint)image.Width, (uint)image.Height, (uint)image.Width * 4,
                (uint)Math.Min(100, Math.Max(0, quality)), out var data, out var length);

            return status == ImageMethods.Limit ? null : Take(status, data, length);
        }

        public byte[]? Clean(byte[] file)
        {
            var status = ImageMethods.Clean(file, (uint)file.Length, out var data, out var length);
            return status == ImageMethods.Format ? null : Take(status, data, length);
        }

        private static byte[] Take(int status, IntPtr data, uint length)
        {
            if (status == ImageMethods.Memory)
                throw new OutOfMemoryException(ImageMethods.GetError());

            if (status != ImageMethods.Ok)
                throw new InvalidOperationException(ImageMethods.GetError());

            try
            {
                var file = new byte[length];
                Marshal.Copy(data, file, 0, file.Length);
                return file;
            }
            finally
            {
                ImageMethods.Free(data);
            }
        }

        /// <summary>False for files that cannot be used. Everything else is not the fault of the file.</summary>
        private static bool Check(int status)
        {
            return status switch
            {
                ImageMethods.Ok => true,
                ImageMethods.Format or ImageMethods.Limit => false,
                ImageMethods.Memory => throw new OutOfMemoryException(ImageMethods.GetError()),
                _ => throw new InvalidOperationException(ImageMethods.GetError())
            };
        }
    }
}
