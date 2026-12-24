// The C# code that clef_sfnt.c and clef_xps.c replace, as it was before: the reference of ManagedCheck.cs. Not part of the product.
using System;
using System.IO;
using System.IO.Compression;

namespace Managed
{
    /// <summary>A WOFF file (version 1.0) is a TrueType or OpenType font whose tables are compressed one by one.</summary>
    internal static class WoffFile
    {
        private const int HeaderLength = 44;
        private const int EntryLength = 20;

        // Deflate cannot do better, so a table that claims more is damaged.
        private const int MaxCompressionRatio = 1032;

        /// <summary>Only for the comparison: damage behind the last byte of a table does not count.</summary>
        [System.ThreadStatic] public static bool ByteByByte;

        public static bool HasSignature(byte[] file)
        {
            return file.Length >= HeaderLength && file[0] == 'w' && file[1] == 'O' && file[2] == 'F' && file[3] == 'F';
        }

        /// <summary>The font file inside. Throws InvalidDataException when the file is damaged.</summary>
        public static byte[] Unpack(byte[] file)
        {
            var source = new SfntTable(file, 0, file.Length);
            var count = source.U16(12);
            var directoryLength = 12 + 16 * count;
            long length = directoryLength;

            for (var i = 0; i < count; i++)
            {
                var entry = HeaderLength + EntryLength * i;
                long packed = source.U32(entry + 8);
                long unpacked = source.U32(entry + 12);

                if (!source.Contains(source.U32(entry + 4), packed) || packed > unpacked || unpacked > (packed + 1) * MaxCompressionRatio)
                    throw SfntTable.Damaged("a table lies outside the file");

                length += Align(unpacked);
            }

            if (length > int.MaxValue - 1024)
                throw SfntTable.Damaged("it is too large");

            var result = new byte[length];
            Array.Copy(file, 4, result, 0, 4);
            WriteU16(result, 4, count);
            WriteSearchFields(result, count);

            var position = directoryLength;

            for (var i = 0; i < count; i++)
            {
                var entry = HeaderLength + EntryLength * i;
                var record = 12 + 16 * i;
                var offset = (int)source.U32(entry + 4);
                var packed = (int)source.U32(entry + 8);
                var unpacked = (int)source.U32(entry + 12);

                Array.Copy(file, entry, result, record, 4);           // tag
                Array.Copy(file, entry + 16, result, record + 4, 4);  // checksum of the unpacked table
                WriteU32(result, record + 8, position);
                WriteU32(result, record + 12, unpacked);

                if (packed == unpacked)
                    Array.Copy(file, offset, result, position, unpacked);
                else
                    Inflate(file, offset, packed, result, position, unpacked);

                position += (int)Align(unpacked);
            }

            return result;
        }

        private static void Inflate(byte[] file, int offset, int packed, byte[] result, int position, int unpacked)
        {
            // Without the two bytes of the zlib header, which DeflateStream does not know.
            using var source = new MemoryStream(file, offset + 2, Math.Max(0, packed - 2));
            using var inflate = new DeflateStream(source, CompressionMode.Decompress);

            for (var done = 0; done < unpacked;)
            {
                int read;
                try { read = inflate.Read(result, position + done, ByteByByte ? 1 : unpacked - done); }
                catch (InvalidDataException) when (ByteByByte && done == unpacked - 1) { return; }  // it has written the byte

                if (read == 0)
                    throw SfntTable.Damaged("a table is cut off");

                done += read;
            }
        }

        private static long Align(long length) => (length + 3) & ~3L;

        /// <summary>searchRange, entrySelector and rangeShift of the table directory.</summary>
        private static void WriteSearchFields(byte[] result, int count)
        {
            var power = 0;

            while (2 << power <= count)
                power++;

            WriteU16(result, 6, 16 << power);
            WriteU16(result, 8, power);
            WriteU16(result, 10, 16 * count - (16 << power));
        }

        private static void WriteU16(byte[] target, int at, int value)
        {
            target[at] = (byte)(value >> 8);
            target[at + 1] = (byte)value;
        }

        private static void WriteU32(byte[] target, int at, int value)
        {
            WriteU16(target, at, value >> 16);
            WriteU16(target, at + 2, value);
        }
    }
}
