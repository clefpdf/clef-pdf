// The C# code that clef_sfnt.c and clef_xps.c replace, as it was before: the reference of ManagedCheck.cs. Not part of the product.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Managed
{
    internal readonly struct SfntRange
    {
        public int Offset { get; }
        public int Length { get; }

        public SfntRange(int offset, int length)
        {
            Offset = offset;
            Length = length;
        }
    }

    internal static class SfntFile
    {
        /// <summary>Null when the table directory is damaged.</summary>
        public static Dictionary<string, SfntRange>? Read(byte[] file)
        {
            if (file.Length < 12)
                return null;

            var count = file[4] << 8 | file[5];

            if (file.Length < 12 + 16 * count)
                return null;

            var tables = new Dictionary<string, SfntRange>();

            for (var i = 0; i < count; i++)
            {
                var record = 12 + 16 * i;
                var tag = new string(new[] { (char)file[record], (char)file[record + 1], (char)file[record + 2], (char)file[record + 3] });
                var offset = ReadU32(file, record + 8);
                var length = ReadU32(file, record + 12);

                if (offset + length > file.Length)
                    return null;

                tables[tag] = new SfntRange((int)offset, (int)length);
            }

            return tables;
        }

        public static long ReadU32(byte[] data, int at) =>
            (long)data[at] << 24 | (long)data[at + 1] << 16 | (long)data[at + 2] << 8 | data[at + 3];
    }

    /// <summary>
    /// Makes a font smaller without changing glyph ids: glyphs that are not used become empty, and tables that only layout, hinting
    /// of devices or variations need are left out.
    /// </summary>
    internal static class FontSubset
    {
        private static readonly string[] KeptTables =
        {
            "CFF ", "OS/2", "cmap", "cvt ", "fpgm", "gasp", "glyf", "head", "hhea", "hmtx", "loca", "maxp", "name", "post", "prep"
        };

        /// <summary>Always a new array. A font that cannot be read is copied as it is.</summary>
        public static byte[] Create(byte[] file, HashSet<int> glyphs)
        {
            try
            {
                return Write(file, glyphs) ?? (byte[])file.Clone();
            }
            catch (Exception exception) when (exception is IndexOutOfRangeException or ArgumentException or InvalidDataException
                or OverflowException or KeyNotFoundException)
            {
                return (byte[])file.Clone();
            }
        }

        private static byte[]? Write(byte[] file, HashSet<int> glyphs)
        {
            var ranges = SfntFile.Read(file);

            if (ranges == null)
                return null;

            var tables = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);

            foreach (var tag in KeptTables)
            {
                if (ranges.TryGetValue(tag, out var range))
                    tables[tag] = Slice(file, range.Offset, range.Length);
            }

            if (tables.TryGetValue("CFF ", out var cff))
            {
                if (!ClearCharStrings(cff, glyphs))
                    return null;
            }
            else
                ClearOutlines(tables, glyphs);

            // Version 3 has no glyph names.
            if (tables["post"].Length >= 32)
            {
                tables["post"] = Slice(tables["post"], 0, 32);
                WriteU32(tables["post"], 0, 0x00030000);
            }

            return Join(Slice(file, 0, 4), tables);
        }

        private static byte[] Slice(byte[] data, int offset, int length)
        {
            var slice = new byte[length];
            Array.Copy(data, offset, slice, 0, length);
            return slice;
        }

        // ---- glyf ----

        private static void ClearOutlines(SortedDictionary<string, byte[]> tables, HashSet<int> used)
        {
            byte[] loca = tables["loca"], glyf = tables["glyf"];
            var isLong = ReadU16(tables["head"], 50) != 0;
            var count = ReadU16(tables["maxp"], 4);

            long GetOffset(int glyph) => isLong ? SfntFile.ReadU32(loca, glyph * 4) : ReadU16(loca, glyph * 2) * 2L;

            var kept = new HashSet<int>();
            var open = new Stack<int>(used.Where(x => x < count));

            while (open.Count > 0)
            {
                var glyph = open.Pop();

                if (!kept.Add(glyph))
                    continue;

                long start = GetOffset(glyph), end = GetOffset(glyph + 1);

                if (end > start && (ReadU16(glyf, (int)start) & 0x8000) != 0)
                {
                    foreach (var component in ReadComponents(glyf, (int)start + 10))
                        open.Push(component);
                }
            }

            var outlines = new MemoryStream();
            var offsets = new byte[(count + 1) * (isLong ? 4 : 2)];

            for (var glyph = 0; glyph <= count; glyph++)
            {
                if (isLong)
                    WriteU32(offsets, glyph * 4, outlines.Length);
                else
                    WriteU16(offsets, glyph * 2, (int)(outlines.Length / 2));

                if (glyph == count || !kept.Contains(glyph))
                    continue;

                long start = GetOffset(glyph), end = GetOffset(glyph + 1);

                if (end <= start)
                    continue;

                outlines.Write(glyf, (int)start, (int)(end - start));

                while (outlines.Length % 4 != 0)
                    outlines.WriteByte(0);
            }

            tables["loca"] = offsets;
            tables["glyf"] = outlines.ToArray();
        }

        private static IEnumerable<int> ReadComponents(byte[] glyf, int at)
        {
            const int wordArguments = 0x0001, scale = 0x0008, more = 0x0020, twoScales = 0x0040, matrix = 0x0080;
            int flags;

            do
            {
                flags = ReadU16(glyf, at);
                yield return ReadU16(glyf, at + 2);
                at += (flags & wordArguments) != 0 ? 8 : 6;
                at += (flags & scale) != 0 ? 2 : (flags & twoScales) != 0 ? 4 : (flags & matrix) != 0 ? 8 : 0;
            }
            while ((flags & more) != 0);
        }

        // ---- CFF ----

        /// <summary>
        /// Shortens the glyph programs in place. All offsets in the table stay valid, and the zeros behind the programs compress
        /// to nothing. False when a used glyph may need others that this method does not look for.
        /// </summary>
        private static bool ClearCharStrings(byte[] cff, HashSet<int> used)
        {
            const byte endChar = 14;

            // Header, names, top dictionary.
            var top = ReadIndex(cff, ReadIndex(cff, cff[2]).End);
            var start = FindCharStrings(cff, top.GetStart(0), top.GetStart(1));

            if (start <= 0)
                return false;

            var programs = ReadIndex(cff, start);
            var output = new MemoryStream();
            var offsets = new int[programs.Count + 1];

            for (var glyph = 0; glyph < programs.Count; glyph++)
            {
                int from = programs.GetStart(glyph), length = programs.GetStart(glyph + 1) - from;
                offsets[glyph] = (int)output.Length + 1;

                if (length < 0)
                    throw new InvalidDataException();

                if (!used.Contains(glyph))
                {
                    if (length > 0)
                        output.WriteByte(endChar);

                    continue;
                }

                if (IsAccentedCharacter(cff, from, length))
                    return false;

                output.Write(cff, from, length);
            }

            offsets[programs.Count] = (int)output.Length + 1;

            // The index reads the offsets from the table, so these come before the new ones.
            int dataStart = programs.GetStart(0), dataEnd = programs.End;

            for (var i = 0; i < offsets.Length; i++)
            {
                for (var b = 0; b < programs.OffsetSize; b++)
                    cff[start + 3 + i * programs.OffsetSize + b] = (byte)(offsets[i] >> 8 * (programs.OffsetSize - 1 - b));
            }

            var data = output.ToArray();
            Array.Clear(cff, dataStart, dataEnd - dataStart);
            Array.Copy(data, 0, cff, dataStart, data.Length);
            return true;
        }

        private readonly struct Index
        {
            private readonly byte[] cff;
            private readonly int at;

            public int Count { get; }
            public int OffsetSize { get; }

            public Index(byte[] cff, int at)
            {
                this.cff = cff;
                this.at = at;
                Count = ReadU16(cff, at);
                OffsetSize = Count == 0 ? 0 : cff[at + 2];

                if (OffsetSize > 4)
                    throw new InvalidDataException();
            }

            /// <summary>Entry i goes from GetStart(i) to GetStart(i + 1).</summary>
            public int GetStart(int i)
            {
                var offset = 0;

                for (var b = 0; b < OffsetSize; b++)
                    offset = checked(offset << 8 | cff[at + 3 + i * OffsetSize + b]);

                return checked(at + 2 + (Count + 1) * OffsetSize + offset);
            }

            public int End => Count == 0 ? at + 2 : GetStart(Count);
        }

        private static Index ReadIndex(byte[] cff, int at) => new Index(cff, at);

        /// <summary>The operand of operator 17 in the top dictionary, or 0.</summary>
        private static int FindCharStrings(byte[] cff, int at, int end)
        {
            var operand = 0;

            while (at < end)
            {
                var b = cff[at];

                if (b == 17)
                    return operand;

                if (b == 28)
                {
                    operand = (short)ReadU16(cff, at + 1);
                    at += 3;
                }
                else if (b == 29)
                {
                    operand = (int)SfntFile.ReadU32(cff, at + 1);
                    at += 5;
                }
                else if (b == 30)
                {
                    // A real number ends with the half byte F.
                    do
                        at++;
                    while ((cff[at] & 15) != 15 && cff[at] >> 4 != 15);

                    at++;
                }
                else if (b >= 247)
                {
                    operand = b < 251 ? (b - 247) * 256 + cff[at + 1] + 108 : -(b - 251) * 256 - cff[at + 1] - 108;
                    at += 2;
                }
                else
                {
                    if (b >= 32)
                        operand = b - 139;

                    at += b == 12 ? 2 : 1;
                }
            }

            return 0;
        }

        /// <summary>True for an old form that draws two other glyphs: a program that is only numbers, at least 4, and endchar.</summary>
        private static bool IsAccentedCharacter(byte[] cff, int at, int length)
        {
            var end = at + length;
            var numbers = 0;

            while (at < end)
            {
                var b = cff[at];

                if (b < 32 && b != 28)
                    return b == 14 && numbers >= 4;

                at += b == 28 ? 3 : b < 247 ? 1 : b < 255 ? 2 : 5;
                numbers++;
            }

            return false;
        }

        // ---- File ----

        private static byte[] Join(byte[] signature, SortedDictionary<string, byte[]> tables)
        {
            var headerLength = 12 + 16 * tables.Count;
            var file = new byte[headerLength + tables.Values.Sum(x => (x.Length + 3) / 4 * 4)];
            var log = (int)Math.Floor(Math.Log(tables.Count, 2));

            signature.CopyTo(file, 0);
            WriteU16(file, 4, tables.Count);
            WriteU16(file, 6, 16 << log);
            WriteU16(file, 8, log);
            WriteU16(file, 10, 16 * tables.Count - (16 << log));

            var record = 12;
            var at = headerLength;
            var head = 0;

            foreach (var table in tables)
            {
                table.Value.CopyTo(file, at);

                if (table.Key == "head")
                {
                    head = at;
                    WriteU32(file, at + 8, 0);
                }

                for (var i = 0; i < 4; i++)
                    file[record + i] = (byte)table.Key[i];

                WriteU32(file, record + 4, GetChecksum(file, at, table.Value.Length));
                WriteU32(file, record + 8, at);
                WriteU32(file, record + 12, table.Value.Length);
                record += 16;
                at += (table.Value.Length + 3) / 4 * 4;
            }

            WriteU32(file, head + 8, 0xB1B0AFBA - GetChecksum(file, 0, file.Length));
            return file;
        }

        private static long GetChecksum(byte[] file, int at, int length)
        {
            var sum = 0u;

            for (var i = at; i < at + length; i += 4)
                sum = unchecked(sum + (uint)SfntFile.ReadU32(file, i));

            return sum;
        }

        private static int ReadU16(byte[] data, int at) => data[at] << 8 | data[at + 1];

        private static void WriteU16(byte[] data, int at, int value)
        {
            data[at] = (byte)(value >> 8);
            data[at + 1] = (byte)value;
        }

        private static void WriteU32(byte[] data, int at, long value)
        {
            WriteU16(data, at, (int)(value >> 16 & 0xFFFF));
            WriteU16(data, at + 2, (int)(value & 0xFFFF));
        }
    }
}
