using System;
using System.Runtime.InteropServices;
using System.Text;

namespace Clef.Pdf.Graphics
{
    /// <summary>The clefi_* functions of native/include/clef_imaging.h.</summary>
    internal static class ImageMethods
    {
#if CLEF_IMAGING_ALONE
        private const string Library = "clef_imaging";
#else
        private const string Library = "clef_writer";
#endif

        public const int Ok = 0;
        public const int Memory = 5;
        public const int Format = 7;
        public const int Limit = 11;

        public const int HasAlpha = 1;
        public const int Embeddable = 2;
        public const int Multiscan = 4;
        public const int Cut = 8;

        /// <summary>For Decode: do not apply the orientation.</summary>
        public const uint AsStored = 1;

        // Filters of Resize
        public const uint Nearest = 0;
        public const uint Linear = 1;
        public const uint Cubic = 2;

        // Styles of Shadow
        public const uint ShadowNormal = 0;
        public const uint ShadowSolid = 1;
        public const uint ShadowOuter = 2;
        public const uint ShadowInner = 3;

        // Kinds of pixels for Convert
        public const uint Bgra = 1;
        public const uint Premultiplied = 2;
        public const uint Opaque = 4;
        public const uint Fill = 8;

        // What comes after the edges, for Tile and Gradient
        public const uint Clamp = 0;
        public const uint Repeat = 1;
        public const uint Mirror = 2;
        public const uint Decal = 3;

        // Kinds of GradientInfo
        public const uint LinearGradient = 0;
        public const uint RadialGradient = 1;
        public const uint SweepGradient = 2;

        [StructLayout(LayoutKind.Sequential)]
        public struct GradientInfo
        {
            public uint Kind;
            public uint Tile;

            /// <summary>From pixels to the coordinates of the gradient.</summary>
            public double A, B, C, D, E, F;

            /// <summary>Start and end; for a sweep the center, and the angles in EndX and EndY.</summary>
            public double StartX, StartY, StartRadius, EndX, EndY, EndRadius;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Stop
        {
            public float Offset;
            public uint Color;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Info
        {
            public uint Format;
            public uint StoredWidth;
            public uint StoredHeight;
            public uint Orientation;
            public uint Channels;
            public uint Flags;
        }

        [DllImport(Library, EntryPoint = "clefi_read_info", ExactSpelling = true)]
        public static extern int ReadInfo(byte[] data, uint length, out Info info);

        [DllImport(Library, EntryPoint = "clefi_decode", ExactSpelling = true)]
        public static extern int Decode(byte[] data, uint length, uint flags, byte[] rgba, ulong capacity, out uint width, out uint height);

        [DllImport(Library, EntryPoint = "clefi_clean", ExactSpelling = true)]
        public static extern int Clean(byte[] data, uint length, out IntPtr file, out uint fileLength);

        [DllImport(Library, EntryPoint = "clefi_encode_jpeg", ExactSpelling = true)]
        public static extern int EncodeJpeg(byte[] rgba, uint width, uint height, uint stride, uint quality, out IntPtr jpeg, out uint length);

        [DllImport(Library, EntryPoint = "clefi_encode_png", ExactSpelling = true)]
        public static extern int EncodePng(byte[] rgba, uint width, uint height, uint stride, out IntPtr png, out uint length);

        [DllImport(Library, EntryPoint = "clefi_is_opaque", ExactSpelling = true)]
        public static extern uint IsOpaque(byte[] rgba, ulong pixels);

        [DllImport(Library, EntryPoint = "clefi_resize", ExactSpelling = true)]
        public static extern int Resize(byte[] rgba, uint width, uint height, uint filter, byte[] result, uint newWidth, uint newHeight);

        [DllImport(Library, EntryPoint = "clefi_blur", ExactSpelling = true)]
        public static extern int Blur(byte[] rgba, uint width, uint height, double sigmaX, double sigmaY, byte[] result);

        [DllImport(Library, EntryPoint = "clefi_shadow", ExactSpelling = true)]
        public static extern int Shadow(byte[] rgba, uint width, uint height, double sigmaX, double sigmaY, uint style, uint color, byte[] result);

        [DllImport(Library, EntryPoint = "clefi_convert", ExactSpelling = true)]
        public static extern int Convert(byte[] pixels, uint width, uint height, ulong stride, uint kind, uint wanted, byte[] result);

        [DllImport(Library, EntryPoint = "clefi_cover", ExactSpelling = true)]
        public static extern int Cover(byte[] pixels, ulong count, uint pixel, byte[]? mask);

        [DllImport(Library, EntryPoint = "clefi_keep_changes", ExactSpelling = true)]
        public static extern int KeepChanges(byte[] before, byte[] after, ulong count, uint background);

        [DllImport(Library, EntryPoint = "clefi_light_to_alpha", ExactSpelling = true)]
        public static extern int LightToAlpha(byte[] pixels, ulong count);

        [DllImport(Library, EntryPoint = "clefi_tile", ExactSpelling = true)]
        public static extern int Tile(byte[] rgba, uint width, uint height, uint tileX, uint tileY, long left, long top, uint step, byte[] result, uint newWidth, uint newHeight);

        [DllImport(Library, EntryPoint = "clefi_gradient", ExactSpelling = true)]
        public static extern int Gradient(in GradientInfo gradient, Stop[] stops, uint count, byte[] result, uint width, uint height);

        /// <summary>Frees the engines that wait for the next call.</summary>
        [DllImport(Library, EntryPoint = "clefi_trim", ExactSpelling = true)]
        public static extern void Trim();

        [DllImport(Library, EntryPoint = "clefi_free", ExactSpelling = true)]
        public static extern void Free(IntPtr data);

        [DllImport(Library, EntryPoint = "clefi_error", ExactSpelling = true)]
        private static extern uint Error(byte[] utf8, uint capacity);

        /// <summary>Text for the last failure on this thread.</summary>
        public static string GetError()
        {
            var text = new byte[1024];
            var length = Error(text, (uint)text.Length);
            return Encoding.UTF8.GetString(text, 0, (int)Math.Min(length, (uint)text.Length));
        }
    }
}
