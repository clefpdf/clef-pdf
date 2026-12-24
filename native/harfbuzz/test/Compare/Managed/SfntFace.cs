// The C# code that clef_sfnt.c and clef_xps.c replace, as it was before: the reference of ManagedCheck.cs. Not part of the product.
using System;
using System.IO;

namespace Managed
{
    /// <summary>
    /// The parts of a TrueType or OpenType face that layout needs. Immutable. The constructor throws InvalidDataException when
    /// a needed table is missing or cut off; nothing throws afterwards.
    /// </summary>
    internal sealed class SfntFace
    {
        private const int DirectoryHeader = 12;
        private const int TableRecord = 16;

        private readonly CharacterMap characters;
        private readonly SfntTable advances;
        private readonly int longAdvances;

        private readonly int ascent;
        private readonly int descent;
        private readonly int xHeight;
        private readonly int? underlineThickness;
        private readonly int underlinePosition;

        public int UnitsPerEm { get; }
        public int GlyphCount { get; }
        public SfntNames Names { get; }
        public FontStyleKey Style { get; }

        public static bool HasSignature(byte[] file, int at = 0)
        {
            if (at < 0 || at > file.Length - 4)
                return false;

            var signature = ((uint)file[at] << 24) | ((uint)file[at + 1] << 16) | ((uint)file[at + 2] << 8) | file[at + 3];
            return IsFaceSignature(signature);
        }

        public static bool IsFaceSignature(uint signature)
        {
            return signature is 0x00010000 or 0x4F54544F or 0x74727565 or 0x74797031; // 1.0, OTTO, true, typ1
        }

        /// <param name="file">A font file or collection. It is kept and must not change.</param>
        /// <param name="directory">Where this face's table directory starts: 0 except in collections.</param>
        public SfntFace(byte[] file, int directory)
        {
            if (!HasSignature(file, directory))
                throw SfntTable.Damaged("a face has no table directory");

            var head = Require("head", 54);
            UnitsPerEm = head.U16(18);

            // The limits of the OpenType specification.
            if (UnitsPerEm is < 16 or > 16384)
                throw SfntTable.Damaged("the units per em are out of range");

            GlyphCount = Require("maxp", 6).U16(4);

            if (GlyphCount == 0)
                throw SfntTable.Damaged("it has no glyphs");

            var hhea = Require("hhea", 36);
            advances = Require("hmtx", 4);
            longAdvances = Math.Min(Math.Min(hhea.U16(34), advances.Length / 4), GlyphCount);

            if (longAdvances == 0)
                throw SfntTable.Damaged("it has no advance widths");

            var os2 = Find("OS/2");
            var post = Find("post");
            Names = ReadNames(Find("name"), os2);
            Style = ReadStyle(os2, head, post, Names);
            characters = new CharacterMap(Find("cmap"), GlyphCount);

            (ascent, descent) = ReadVerticalMetrics(hhea, os2);
            xHeight = ReadXHeight(os2);

            if (xHeight == 0)
                xHeight = MeasureXHeight(head, Find("loca"), Find("glyf"));

            // Fonts without an underline have zeros here. An underline of that thickness would be invisible.
            if (post.Contains(8, 4) && post.I16(10) > 0)
            {
                underlinePosition = post.I16(8);
                underlineThickness = post.I16(10);
            }

            SfntTable Require(string tag, int minimumLength)
            {
                var table = Find(tag);

                if (table.Length < minimumLength)
                    throw SfntTable.Damaged($"the table '{tag}' is missing or cut off");

                return table;
            }

            SfntTable Find(string tag) => FindTable(file, directory, tag);
        }

        /// <summary>The number of glyphs of a font file with one face; 0 when it does not say.</summary>
        public static int ReadGlyphCount(byte[] file)
        {
            var maxp = FindTable(file, 0, "maxp");
            return maxp.Contains(4, 2) ? maxp.U16(4) : 0;
        }

        /// <summary>
        /// True when a table lies outside the file or the glyph outlines cannot be found. Layout works without them, but not
        /// every system opens such a font.
        /// </summary>
        public static bool HasLostTables(byte[] file)
        {
            var all = new SfntTable(file, 0, file.Length);
            var count = all.U16(4);

            for (var i = 0; i < count; i++)
            {
                var record = DirectoryHeader + TableRecord * i;

                if ((long)all.U32(record + 8) + all.U32(record + 12) > file.Length)
                    return true;
            }

            var glyf = FindTable(file, 0, "glyf");
            var loca = FindTable(file, 0, "loca");

            // One is of no use without the other. Fonts with neither have outlines of another kind, or pictures.
            if (!glyf.Exists || !loca.Exists)
                return glyf.Exists != loca.Exists;

            var isLong = FindTable(file, 0, "head").U16(50) != 0;
            var glyphs = Math.Min(ReadGlyphCount(file), loca.Length / (isLong ? 4 : 2) - 1);
            long last = 0;

            for (var i = 0; i <= glyphs; i++)
            {
                var offset = isLong ? loca.U32(4 * i) : 2L * loca.U16(2 * i);

                if (offset < last || offset > glyf.Length)
                    return true;

                last = offset;
            }

            return false;
        }

        /// <summary>A table that lies outside the file counts as missing.</summary>
        private static SfntTable FindTable(byte[] file, int directory, string tag)
        {
            var all = new SfntTable(file, directory, file.Length - directory);
            var count = all.U16(4);

            if (!all.Contains(DirectoryHeader, TableRecord * (long)count))
                throw SfntTable.Damaged("the table directory is cut off");

            var wanted = ((uint)tag[0] << 24) | ((uint)tag[1] << 16) | ((uint)tag[2] << 8) | tag[3];

            for (var i = 0; i < count; i++)
            {
                var record = DirectoryHeader + TableRecord * i;

                if (all.U32(record) != wanted)
                    continue;

                var offset = all.U32(record + 8);
                var length = all.U32(record + 12);

                return (long)offset + length <= file.Length ? new SfntTable(file, (int)offset, (int)length) : default;
            }

            return default;
        }

        /// <summary>0 when the font has no glyph for the codepoint.</summary>
        public ushort GetGlyph(int codepoint) => characters.GetGlyph(codepoint);

        /// <summary>In font units; 0 for a glyph that does not exist.</summary>
        public int GetAdvance(int glyph)
        {
            if (glyph < 0 || glyph >= GlyphCount)
                return 0;

            return advances.U16(4 * Math.Min(glyph, longAdvances - 1));
        }

        /// <summary>
        /// The same rule on every system. The strikeout is left out, because the baseline on macOS does not have it either.
        /// See docs/ARCHITECTURE.md, "Metrics".
        /// </summary>
        public RawFontMetrics GetMetrics(float size)
        {
            var scale = size / UnitsPerEm;

            return new RawFontMetrics(
                Ascent: -ToFixed(ascent) * size,
                Descent: ToFixed(descent) * size,
                XHeight: xHeight * scale,
                UnderlineThickness: underlineThickness * scale,
                UnderlinePosition: underlineThickness == null ? null : -underlinePosition * scale,
                StrikeoutThickness: null,
                StrikeoutPosition: null);

            // In 1/65536 em, as Skia on macOS: 0.98699951 for Lato's 0.987. The difference is far below what can be seen, but
            // it decides on which pixel a line of text lands, and whether content that fits exactly stays on its page.
            float ToFixed(int length) => (float)(Math.Round(length * 65536.0 / UnitsPerEm) / 65536);
        }

        internal static SfntNames ReadNames(SfntTable name, SfntTable os2)
        {
            return new SfntNames(name, ignoreWwsName: os2.Contains(62, 2) && (os2.U16(62) & 0x100) != 0);
        }

        /// <summary>
        /// Weight, width and slant from OS/2. Fonts often contradict themselves, so the other places that can say "bold" or
        /// "italic" count too; without that, bold or slanted text would get the synthetic style on top of the real one.
        /// </summary>
        internal static FontStyleKey ReadStyle(SfntTable os2, SfntTable head, SfntTable post, SfntNames names)
        {
            var macStyle = head.Contains(44, 2) ? head.U16(44) : 0;
            var italicAngle = post.Contains(4, 2) ? post.I16(4) : 0;
            var words = names.Subfamily.Split(' ');

            var hasOs2 = os2.Contains(0, 64);
            var weight = hasOs2 ? os2.U16(4) : 0;
            var width = hasOs2 ? os2.U16(6) : 0;
            var selection = hasOs2 ? os2.U16(62) : 0;

            var isBold = (selection & 0x20) != 0 || (macStyle & 1) != 0 || HasWord("Bold");
            var isItalic = (selection & 0x01) != 0 || (macStyle & 2) != 0 || italicAngle < 0 || HasWord("Italic") || HasWord("Oblique") || HasWord("Inclined");

            // Some old fonts use 1 to 9.
            if (weight is >= 1 and <= 9)
                weight *= 100;

            if (weight is 0 or > 1000)
                weight = 400;

            // 400 is what careless fonts have in every face. Another weight was chosen, and medium faces may set the bold flag.
            if (weight == 400 && isBold)
                weight = 700;

            if (width is 0 or > 9)
                width = 5;

            var slant =
                (selection & 0x200) != 0 ? FontSlant.Oblique :
                isItalic ? FontSlant.Italic :
                FontSlant.Upright;

            return new FontStyleKey(weight, width, slant);

            bool HasWord(string word) => Array.Exists(words, x => string.Equals(x, word, StringComparison.OrdinalIgnoreCase));
        }

        private static (int Ascent, int Descent) ReadVerticalMetrics(SfntTable hhea, SfntTable os2)
        {
            // Some fonts have a positive descender by mistake; macOS corrects that too.
            var result = (Ascent: hhea.I16(4), Descent: Math.Abs(hhea.I16(6)));

            if (result == (0, 0) && os2.Contains(68, 4))
                result = (os2.I16(68), Math.Abs(os2.I16(70)));

            if (result == (0, 0) && os2.Contains(74, 4))
                result = (os2.U16(74), os2.U16(76));

            return result;
        }

        private static int ReadXHeight(SfntTable os2)
        {
            return os2.Contains(86, 2) && os2.U16(0) >= 2 ? os2.I16(86) : 0;
        }

        /// <summary>
        /// For fonts that do not state it: the average height of 'x' and 'o', as macOS does. Half an em, the CSS fallback, when
        /// that is unknown: fonts without these letters, and CFF fonts.
        /// </summary>
        private int MeasureXHeight(SfntTable head, SfntTable loca, SfntTable glyf)
        {
            return GetTop('x') is { } x && GetTop('o') is { } o ? (x + o) / 2 : UnitsPerEm / 2;

            int? GetTop(char letter)
            {
                var glyph = GetGlyph(letter);

                if (glyph == 0)
                    return null;

                var isLong = head.U16(50) != 0;

                if (!loca.Contains(isLong ? 4 * glyph : 2 * glyph, 4))
                    return null;

                var outline = isLong ? loca.U32(4 * glyph) : 2L * loca.U16(2 * glyph);
                return glyf.Contains(outline, 10) && glyf.I16((int)outline + 8) is > 0 and var top ? top : null;
            }
        }
    }
}
