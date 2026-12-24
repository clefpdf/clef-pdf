// The C# code that clef_sfnt.c and clef_xps.c replace, as it was before: the reference of ManagedCheck.cs. Not part of the product.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Managed
{
    /// <summary>The family and style names in a 'name' table. Damaged records are skipped.</summary>
    internal sealed class SfntNames
    {
        private const int LegacyFamily = 1;
        private const int LegacySubfamily = 2;
        private const int TypographicFamily = 16;
        private const int TypographicSubfamily = 17;
        private const int WwsFamily = 21;

        // Far above real fonts. They bound the work for a damaged table.
        private const int MaxNameBytes = 1024;
        private const int MaxNames = 512;

        /// <summary>The name the font is registered under: English if there is one. Empty when the font has no name.</summary>
        public string Family { get; }

        /// <summary>The same name in every language of the table.</summary>
        public IReadOnlyList<string> Families { get; }

        /// <summary>The names from before families had more than four faces, such as "Lato Light".</summary>
        public IReadOnlyList<string> LegacyFamilies { get; }

        /// <summary>The style's name, such as "Bold Italic". Empty when the font has none.</summary>
        public string Subfamily { get; }

        /// <summary>
        /// Whether the style is named only by weight 400 or 700 and slant. Some fonts give the same OS/2 values to "Regular" and
        /// "Ornaments"; then the plain one is meant.
        /// </summary>
        public bool IsPlainStyle => Subfamily.Split(' ').All(x => x is "Regular" or "Bold" or "Italic" or "Oblique");

        /// <param name="ignoreWwsName">OS/2 fsSelection bit 8: the typographic name already follows the WWS model.</param>
        public SfntNames(SfntTable table, bool ignoreWwsName)
        {
            var byId = new Dictionary<int, List<(int Rank, string Name)>>();

            foreach (var (id, rank, name) in ReadNames(table))
            {
                if (!byId.TryGetValue(id, out var list))
                    byId[id] = list = new List<(int, string)>();

                list.Add((rank, name));
            }

            // The order FreeType uses.
            var preferred =
                (!ignoreWwsName ? Find(WwsFamily) : null)
                ?? Find(TypographicFamily)
                ?? Find(LegacyFamily)
                ?? new List<(int Rank, string Name)>();

            Family = GetBest(preferred);
            Subfamily = GetBest(Find(TypographicSubfamily) ?? Find(LegacySubfamily));
            Families = preferred.ConvertAll(x => x.Name);
            LegacyFamilies = (Find(LegacyFamily) ?? new List<(int Rank, string Name)>()).ConvertAll(x => x.Name);

            List<(int Rank, string Name)>? Find(int id) => byId.TryGetValue(id, out var list) ? list : null;
        }

        private static string GetBest(List<(int Rank, string Name)>? names)
        {
            var best = (Rank: int.MaxValue, Name: string.Empty);

            foreach (var name in names ?? new List<(int Rank, string Name)>())
            {
                if (name.Rank < best.Rank)
                    best = name;
            }

            return best.Name;
        }

        private static IEnumerable<(int Id, int Rank, string Name)> ReadNames(SfntTable table)
        {
            if (!table.Exists || table.Length < 6)
                yield break;

            var count = Math.Min(table.U16(2), (table.Length - 6) / 12);
            var strings = table.U16(4);
            var found = 0;

            for (var i = 0; i < count && found < MaxNames; i++)
            {
                var record = 6 + 12 * i;
                var id = table.U16(record + 6);

                if (id is not (LegacyFamily or LegacySubfamily or TypographicFamily or TypographicSubfamily or WwsFamily))
                    continue;

                var length = table.U16(record + 8);
                var start = strings + table.U16(record + 10);

                if (length == 0 || length > MaxNameBytes || !table.Contains(start, length))
                    continue;

                var platform = table.U16(record);
                var encoding = table.U16(record + 2);
                var language = table.U16(record + 4);

                var name = platform switch
                {
                    0 => DecodeUtf16(table, start, length),
                    3 when encoding is 0 or 1 or 10 => DecodeUtf16(table, start, length),
                    1 when encoding == 0 => MacRoman.Decode(table, start, length),
                    _ => string.Empty
                };

                if (name.Length == 0)
                    continue;

                found++;
                yield return (id, GetRank(platform, language), name);
            }
        }

        private static int GetRank(int platform, int language)
        {
            return platform switch
            {
                3 when language == 0x409 => 0,
                3 when (language & 0x3FF) == 9 => 1,
                1 when language == 0 => 2,
                3 => 3,
                0 => 4,
                _ => 5
            };
        }

        private static string DecodeUtf16(SfntTable table, int start, int length)
        {
            var result = new StringBuilder(length / 2);

            for (var i = 0; i + 1 < length; i += 2)
                result.Append((char)table.U16(start + i));

            return result.ToString().Trim('\0', ' ');
        }
    }
}
