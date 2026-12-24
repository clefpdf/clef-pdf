// The C# code that clef_sfnt.c and clef_xps.c replace, as it was before: the reference of ManagedCheck.cs. Not part of the product.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace Managed
{
    /// <summary>A face found in a font folder. Only its names and style have been read.</summary>
    internal sealed class SystemFontEntry
    {
        public string Path { get; }
        public int FaceIndex { get; }
        public SfntNames Names { get; }
        public FontStyleKey Style { get; }

        public SystemFontEntry(string path, int faceIndex, SfntNames names, FontStyleKey style)
        {
            Path = path;
            FaceIndex = faceIndex;
            Names = names;
            Style = style;
        }
    }

    /// <summary>
    /// The installed fonts, read once from the standard folders. Files that cannot be read are left out.
    /// </summary>
    internal sealed class SystemFonts
    {
        private const int MaxFaces = 256;
        private const int MaxTableLength = 1024 * 1024;   // Glyph names in 'post' can be long and are not needed.

        private const uint Collection = 0x74746366; // ttcf

        internal static bool IsFileProblem(Exception exception)
        {
            return exception is IOException or UnauthorizedAccessException or InvalidDataException
                or System.Security.SecurityException or NotSupportedException or ArgumentException;
        }

        public static List<SystemFontEntry> ReadFile(Stream stream)
        {
            var result = new List<SystemFontEntry>();

            try
            {
                const string path = "";
                var start = Read(stream, 0, 12);
                var signature = start.U32(0);

                if (SfntFace.IsFaceSignature(signature))
                {
                    result.Add(ReadFace(stream, path, 0, 0));
                }
                else if (signature == Collection)
                {
                    var count = (int)Math.Min(start.U32(8), MaxFaces);
                    var offsets = Read(stream, 12, 4 * count);

                    for (var i = 0; i < count; i++)
                        result.Add(ReadFace(stream, path, i, offsets.U32(4 * i)));
                }
            }
            catch (Exception exception) when (IsFileProblem(exception))
            {
                // Keep the faces before the damaged one.
            }

            return result;
        }

        private static SystemFontEntry ReadFace(Stream stream, string path, int index, long directory)
        {
            var find = ReadDirectory(stream, directory);

            var os2 = find(0x4F532F32, MaxTableLength);
            var head = find(0x68656164, MaxTableLength);
            var post = find(0x706F7374, MaxTableLength);
            var names = SfntFace.ReadNames(find(0x6E616D65, MaxTableLength), os2);

            return new SystemFontEntry(path, index, names, SfntFace.ReadStyle(os2, head, post, names));
        }

        /// <summary>Reads only the character map. Null when the file is damaged.</summary>
        public static bool? HasGlyph(Stream stream, SystemFontEntry entry, int codepoint)
        {
            try
            {
                long directory = 0;

                if (Read(stream, 0, 4).U32(0) == Collection)
                    directory = Read(stream, 12 + 4 * entry.FaceIndex, 4).U32(0);

                var find = ReadDirectory(stream, directory);
                var glyphCount = find(0x6D617870, MaxTableLength).U16(4);
                return new CharacterMap(find(0x636D6170, int.MaxValue), glyphCount).GetGlyph(codepoint) != 0;
            }
            catch (Exception exception) when (IsFileProblem(exception))
            {
                return null;
            }
        }

        /// <summary>The result finds a table by its tag and reads up to a number of bytes of it.</summary>
        private static Func<uint, int, SfntTable> ReadDirectory(Stream stream, long directory)
        {
            var count = Read(stream, directory, 12).U16(4);
            var records = Read(stream, directory + 12, 16 * count);

            return (tag, maxLength) =>
            {
                for (var i = 0; i < count; i++)
                {
                    if (records.U32(16 * i) != tag)
                        continue;

                    var length = Math.Min(records.U32(16 * i + 12), maxLength);
                    return Read(stream, records.U32(16 * i + 8), (int)length);
                }

                return default;
            };
        }

        private static SfntTable Read(Stream stream, long offset, int length)
        {
            if (offset + length > stream.Length)
                throw SfntTable.Damaged("a table lies outside the file");

            var data = new byte[length];
            stream.Position = offset;

            for (var done = 0; done < length;)
            {
                var read = stream.Read(data, done, length - done);

                if (read == 0)
                    throw new EndOfStreamException();

                done += read;
            }

            return new SfntTable(data, 0, length);
        }
    }
}
