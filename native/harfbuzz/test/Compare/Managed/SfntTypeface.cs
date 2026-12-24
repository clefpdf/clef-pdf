// The C# code that clef_sfnt.c and clef_xps.c replace, as it was before: the reference of ManagedCheck.cs. Not part of the product.
using System;
using System.Collections.Generic;
using System.Threading;

namespace Managed
{
    /// <summary>A face of a font file, compared by reference.</summary>
    internal sealed class SfntTypeface : ITypeface
    {
        // SKTypeface.FromData is called for 256 indexes in the baseline.
        private const int MaxFaces = 256;

        private readonly Lazy<byte[]> faceData;

        public SfntFace Face { get; }
        public string FamilyName => Face.Names.Family;
        public FontStyleKey Style => Face.Style;

        /// <summary>Extracted from a collection on first use, since most faces of a large one are never drawn.</summary>
        public byte[] FaceData => faceData.Value;

        private SfntTypeface(SfntFace face, Func<byte[]> getFaceData)
        {
            Face = face;
            faceData = new Lazy<byte[]>(getFaceData, LazyThreadSafetyMode.ExecutionAndPublication);
        }

        public ushort GetGlyph(int codepoint) => Face.GetGlyph(codepoint);
        public RawFontMetrics GetMetrics(float size) => Face.GetMetrics(size);

        /// <summary>
        /// Every face in the file. Empty when it does not start like a font; InvalidDataException when it does but is damaged.
        /// </summary>
        public static IReadOnlyList<SfntTypeface> Load(byte[] file)
        {
            if (SfntFace.HasSignature(file))
                return new[] { new SfntTypeface(new SfntFace(file, 0), () => file) };

            if (!IsCollection(file))
                return Array.Empty<SfntTypeface>();

            var header = new SfntTable(file, 0, file.Length);
            var count = Math.Min(SfntCollection.GetFaceCount(file), MaxFaces);
            var result = new List<SfntTypeface>();

            for (var i = 0; i < count; i++)
                result.Add(LoadFromCollection(file, header, i));

            return result;
        }

        /// <summary>One face, without keeping the rest of a collection in memory.</summary>
        public static SfntTypeface LoadSingle(byte[] file, int index)
        {
            if (IsCollection(file))
            {
                CheckTableSizes(file, GetDirectory(new SfntTable(file, 0, file.Length), index));

                file = SfntCollection.ExtractFace(file, index)
                       ?? throw SfntTable.Damaged("a face of the collection cannot be read");
            }

            return new SfntTypeface(new SfntFace(file, 0), () => file);
        }

        private static SfntTypeface LoadFromCollection(byte[] file, SfntTable header, int index)
        {
            var directory = GetDirectory(header, index);
            var face = new SfntFace(file, directory);
            CheckTableSizes(file, directory);

            return new SfntTypeface(face, () => SfntCollection.ExtractFace(file, index)!);
        }

        private static int GetDirectory(SfntTable header, int index)
        {
            var directory = header.U32(12 + 4 * index);

            if (!header.Contains(directory, 12))
                throw SfntTable.Damaged("a face lies outside the collection");

            return (int)directory;
        }

        /// <summary>
        /// Everything ExtractFace checks, so that extracting later cannot fail. Also refuses faces much larger than their
        /// file: a small damaged file could otherwise ask for 2 GB. Some fonts do list one table under two names.
        /// </summary>
        private static void CheckTableSizes(byte[] file, int directory)
        {
            var all = new SfntTable(file, directory, file.Length - directory);
            var count = all.U16(4);
            long total = 0;

            for (var i = 0; i < count; i++)
            {
                var record = 12 + 16 * i;
                long offset = all.U32(record + 8);
                long length = all.U32(record + 12);

                if (offset + length > file.Length)
                    throw SfntTable.Damaged("a table lies outside the file");

                total += length;
            }

            if (total > 2L * file.Length || total > int.MaxValue - 1024 * 1024 * 2)
                throw SfntTable.Damaged("its tables overlap");
        }

        private static bool IsCollection(byte[] file)
        {
            return file.Length >= 12 && file[0] == 't' && file[1] == 't' && file[2] == 'c' && file[3] == 'f';
        }
    }
}
