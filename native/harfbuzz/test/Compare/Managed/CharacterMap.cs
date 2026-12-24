// The C# code that clef_sfnt.c and clef_xps.c replace, as it was before: the reference of ManagedCheck.cs. Not part of the product.
using System;

namespace Managed
{
    /// <summary>
    /// The 'cmap' table: which glyph a codepoint has. Chooses the subtable HarfBuzz chooses, so the check for missing glyphs
    /// agrees with shaping. Everything a lookup reads is validated here, so lookups never throw.
    /// </summary>
    internal sealed class CharacterMap
    {
        private enum Kind { Unicode, Symbol, MacRoman }

        // Platform and encoding, best first.
        private static readonly (int Platform, int Encoding, Kind Kind)[] Preferences =
        {
            (3, 0, Kind.Symbol),
            (3, 10, Kind.Unicode), (0, 6, Kind.Unicode), (0, 4, Kind.Unicode),
            (3, 1, Kind.Unicode), (0, 3, Kind.Unicode), (0, 2, Kind.Unicode), (0, 1, Kind.Unicode), (0, 0, Kind.Unicode),
            (1, 0, Kind.MacRoman)
        };

        private readonly SfntTable subtable;
        private readonly Kind kind;
        private readonly int format;
        private readonly int count;      // Segments, groups or entries, depending on the format.
        private readonly int glyphCount;

        public CharacterMap(SfntTable table, int glyphCount)
        {
            this.glyphCount = glyphCount;
            format = -1;

            if (!table.Exists)
                return;

            var records = table.U16(2);

            foreach (var preference in Preferences)
            {
                for (var i = 0; i < records; i++)
                {
                    var record = 4 + 8 * i;

                    if (table.U16(record) != preference.Platform || table.U16(record + 2) != preference.Encoding)
                        continue;

                    var offset = table.U32(record + 4);

                    if (!table.Contains(offset, 2))
                        throw SfntTable.Damaged("a character map lies outside its table");

                    subtable = table.Slice((int)offset, table.Length - (int)offset);
                    kind = preference.Kind;
                    format = subtable.U16(0);
                    count = ReadCount();
                    return;
                }
            }
        }

        private int ReadCount()
        {
            long entries;
            long size;

            switch (format)
            {
                case 0:
                    entries = 256;
                    size = 6 + entries;
                    break;

                case 4:
                    entries = subtable.U16(6) / 2;
                    size = 16 + 8 * entries;
                    break;

                case 6:
                    entries = subtable.U16(8);
                    size = 10 + 2 * entries;
                    break;

                case 10:
                    entries = subtable.U32(16);
                    size = 20 + 2 * entries;
                    break;

                case 12:
                case 13:
                    entries = subtable.U32(12);
                    size = 16 + 12 * entries;
                    break;

                default:
                    // Formats 2 and 8 are for old CJK encodings; HarfBuzz does not read them either.
                    return 0;
            }

            if (!subtable.Contains(0, size))
                throw SfntTable.Damaged("a character map is cut off");

            return (int)entries;
        }

        public ushort GetGlyph(int codepoint)
        {
            if (codepoint < 0 || format < 0)
                return 0;

            if (kind == Kind.MacRoman)
            {
                codepoint = MacRoman.Encode(codepoint);

                if (codepoint < 0)
                    return 0;
            }

            var glyph = Lookup(codepoint);

            // Symbol fonts keep their characters in the private use area.
            if (glyph == 0 && kind == Kind.Symbol && codepoint <= 0xFF)
                glyph = Lookup(0xF000 + codepoint);

            return glyph > 0 && glyph < glyphCount ? (ushort)glyph : (ushort)0;
        }

        private long Lookup(int codepoint)
        {
            switch (format)
            {
                case 0:
                    return codepoint < 256 ? subtable.U8(6 + codepoint) : 0;

                case 4:
                    return codepoint <= 0xFFFF ? LookupSegment(codepoint) : 0;

                case 6:
                {
                    var index = (long)codepoint - subtable.U16(6);
                    return index >= 0 && index < count ? subtable.U16(10 + 2 * (int)index) : 0;
                }

                case 10:
                {
                    var index = codepoint - (long)subtable.U32(12);
                    return index >= 0 && index < count ? subtable.U16(20 + 2 * (int)index) : 0;
                }

                case 12:
                case 13:
                    return LookupGroup(codepoint);

                default:
                    return 0;
            }
        }

        private long LookupSegment(int codepoint)
        {
            var low = 0;
            var high = count - 1;

            while (low <= high)
            {
                var middle = (low + high) / 2;
                var end = subtable.U16(14 + 2 * middle);
                var startAt = 16 + 2 * (count + middle);
                var start = subtable.U16(startAt);

                if (codepoint > end)
                {
                    low = middle + 1;
                    continue;
                }

                if (codepoint < start)
                {
                    high = middle - 1;
                    continue;
                }

                var delta = subtable.U16(startAt + 2 * count);
                var rangeAt = startAt + 4 * count;
                var range = subtable.U16(rangeAt);

                if (range == 0)
                    return (codepoint + delta) & 0xFFFF;

                // The offset counts from its own position. Some fonts point outside the table for unused characters.
                var at = rangeAt + (range & ~1) + 2 * (codepoint - start);
                var glyph = subtable.Contains(at, 2) ? subtable.U16(at) : 0;

                return glyph == 0 ? 0 : (glyph + delta) & 0xFFFF;
            }

            return 0;
        }

        private long LookupGroup(int codepoint)
        {
            var low = 0;
            var high = count - 1;

            while (low <= high)
            {
                var middle = (int)(((long)low + high) / 2);
                var group = 16 + 12 * middle;
                var start = subtable.U32(group);

                if (codepoint > subtable.U32(group + 4))
                    low = middle + 1;
                else if (codepoint < start)
                    high = middle - 1;
                else
                    return subtable.U32(group + 8) + (format == 12 ? codepoint - start : 0);
            }

            return 0;
        }
    }
}
