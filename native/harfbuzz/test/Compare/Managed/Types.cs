// The C# code that clef_sfnt.c and clef_xps.c replace, as it was before: the reference of ManagedCheck.cs. Not part of the product.
using System;

namespace Managed
{
    internal enum FontSlant { Upright = 0, Italic = 1, Oblique = 2 }

    /// <summary>Weight 1 to 1000, width 1 to 9 (5 is normal), as in the OS/2 table.</summary>
    internal readonly record struct FontStyleKey(int Weight, int Width, FontSlant Slant)
    {
        public bool IsBold => Weight >= 600;
        public bool IsItalic => Slant != FontSlant.Upright;
    }

    /// <summary>
    /// Values at a requested size, with Skia's signs: distances from the baseline, down is positive, so Ascent and
    /// StrikeoutPosition are normally negative. Null means the font does not say; FontManager then uses its x-height rule.
    /// </summary>
    internal readonly record struct RawFontMetrics(
        float Ascent,
        float Descent,
        float XHeight,
        float? UnderlineThickness,
        float? UnderlinePosition,
        float? StrikeoutThickness,
        float? StrikeoutPosition);

    /// <summary>One face. Immutable and compared by reference: a backend returns the same object for the same face.</summary>
    internal interface ITypeface
    {
        string FamilyName { get; }
        FontStyleKey Style { get; }

        /// <summary>
        /// A complete font file with exactly this face, the same array on every call. Shaping, measuring and embedding all use
        /// these bytes. For a face of a .ttc it is the result of SfntCollection.ExtractFace.
        /// </summary>
        byte[] FaceData { get; }

        /// <summary>0 when the font has no glyph for the codepoint.</summary>
        ushort GetGlyph(int codepoint);

        RawFontMetrics GetMetrics(float size);
    }

    internal static class SfntCollection
    {
        /// <summary>Number of faces in a .ttc; 1 for any other data, which is not checked.</summary>
        public static int GetFaceCount(byte[] file)
        {
            return IsCollection(file) ? (int)Math.Min(ReadUInt32(file, 8), int.MaxValue) : 1;
        }

        /// <summary>
        /// A face of a .ttc as a font file of its own, with the tables copied unchanged. Other files are returned as they are
        /// for index 0. Null when the index does not exist or the file is damaged.
        /// </summary>
        public static byte[]? ExtractFace(byte[] file, int index)
        {
            if (index < 0 || index >= GetFaceCount(file))
                return null;

            if (!IsCollection(file))
                return file;

            if (12 + 4L * index + 4 > file.Length)
                return null;

            long directory = ReadUInt32(file, 12 + 4 * index);

            if (directory + 12 > file.Length)
                return null;

            var tableCount = (file[directory + 4] << 8) | file[directory + 5];
            var directorySize = 12 + 16 * tableCount;

            if (directory + directorySize > file.Length)
                return null;

            long total = directorySize;

            for (var i = 0; i < tableCount; i++)
            {
                var record = (int)directory + 12 + 16 * i;
                long offset = ReadUInt32(file, record + 8);
                long length = ReadUInt32(file, record + 12);

                if (offset + length > file.Length)
                    return null;

                total += (length + 3) & ~3L;
            }

            if (total > int.MaxValue)
                return null;

            var result = new byte[total];
            Array.Copy(file, directory, result, 0, directorySize);
            var position = directorySize;

            for (var i = 0; i < tableCount; i++)
            {
                var record = 12 + 16 * i;
                var offset = (int)ReadUInt32(result, record + 8);
                var length = (int)ReadUInt32(result, record + 12);

                result[record + 8] = (byte)(position >> 24);
                result[record + 9] = (byte)(position >> 16);
                result[record + 10] = (byte)(position >> 8);
                result[record + 11] = (byte)position;

                Array.Copy(file, offset, result, position, length);
                position += (length + 3) & ~3;
            }

            return result;
        }

        private static bool IsCollection(byte[] file)
        {
            return file.Length >= 12 && file[0] == 't' && file[1] == 't' && file[2] == 'c' && file[3] == 'f';
        }

        private static uint ReadUInt32(byte[] data, int at)
        {
            return ((uint)data[at] << 24) | ((uint)data[at + 1] << 16) | ((uint)data[at + 2] << 8) | data[at + 3];
        }
    }
}
