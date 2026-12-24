// The C# code that clef_sfnt.c and clef_xps.c replace, as it was before: the reference of ManagedCheck.cs. Not part of the product.
using System.IO;

namespace Managed
{
    /// <summary>A bounds-checked view of one big-endian font table. The default value is a missing table.</summary>
    internal readonly struct SfntTable
    {
        private readonly byte[]? data;
        private readonly int start;

        public int Length { get; }
        public bool Exists => data != null;

        public SfntTable(byte[] data, int start, int length)
        {
            if (start < 0 || length < 0 || (long)start + length > data.Length)
                throw Damaged("a table lies outside the file");

            this.data = data;
            this.start = start;
            Length = length;
        }

        public bool Contains(long at, long size) => at >= 0 && size >= 0 && at + size <= Length;

        public byte U8(int at)
        {
            Check(at, 1);
            return data![start + at];
        }

        public int U16(int at)
        {
            Check(at, 2);
            return (data![start + at] << 8) | data[start + at + 1];
        }

        public int I16(int at) => (short)U16(at);

        public uint U32(int at)
        {
            Check(at, 4);
            var i = start + at;
            return ((uint)data![i] << 24) | ((uint)data[i + 1] << 16) | ((uint)data[i + 2] << 8) | data[i + 3];
        }

        public SfntTable Slice(int at, int length)
        {
            Check(at, length);
            return new SfntTable(data!, start + at, length);
        }

        private void Check(int at, int size)
        {
            if (!Contains(at, size))
                throw Damaged("a table is cut off");
        }

        public static InvalidDataException Damaged(string reason) => new("The font is damaged: " + reason + ".");
    }
}
