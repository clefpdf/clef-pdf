using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using Clef.Pdf.Native;

namespace Clef.Pdf;

/// <summary>
/// The records of a page, block or template, as in native/include/clef_writer.h, in memory that many pages use one after the other. Not
/// protected against misuse: only a <see cref="PdfCanvas"/> uses it, after it has made sure that nobody else does.
/// </summary>
/// <remarks>
/// Two things are written late. A MATRIX record only comes when something is drawn with another matrix than the last one written. A SAVE
/// record only comes before a clip, because the matrix needs none. So Save, Transform and Restore alone leave no trace.
/// </remarks>
internal sealed unsafe class Recording : IDisposable
{
    public const int HeadLength = 8;
    public const int MaxNesting = 64;

    private const int FirstCapacity = 1 << 14;

    private readonly MemoryHandle memory;

    // A copy, so that drawing does not go through the handle.
    private byte* start;
    private int capacity;

    /// <summary>Bytes used.</summary>
    public int Length { get; private set; }

    public byte* Start => start;

    // ---- State. The engine knows only `written`. ----

    private Matrix3x2 current;
    private Matrix3x2 written;
    private bool stale;

    // Save, layer and mask, as a tree in an array: closed ones stay while a mark needs them.
    private Level[] levels = new Level[8];
    private int levelCount;
    private int levelFloor;
    private int level;

    private int nesting;
    private int maxNesting;

    /// <summary>There is a clip outside of all levels, which would outlive a block on the page.</summary>
    private bool hasOuterClip;

    private PdfGradient[] gradients = [];
    private int gradientCount;

    private MarkEntry[] marks = [];
    private int markCount;
    private int markSerial;

    /// <summary>A template must not have links or destinations.</summary>
    public bool HasLinks { get; private set; }

    /// <summary>For text that is drawn without a shaper of the caller.</summary>
    public RunShaper Shaper => shaper ??= new RunShaper();

    private RunShaper? shaper;

    /// <summary>For <see cref="GlyphRun.Arrange"/>.</summary>
    public TextPiece[] Pieces = [];

    // ---- Glyphs that the caller fills in. Managed memory: its span may live longer than this recording. ----

    private PdfGlyph[] glyphs = [];
    private char[] text = [];

    /// <summary>The record that waits for these glyphs.</summary>
    public OpenGlyphs Open;

    public Span<PdfGlyph> Glyphs(int count)
    {
        if (glyphs.Length < count)
            glyphs = new PdfGlyph[Math.Max(count, Math.Max(256, 2 * glyphs.Length))];

        return glyphs.AsSpan(0, count);
    }

    public Span<char> Text(int length)
    {
        if (text.Length < length)
            text = new char[Math.Max(length, Math.Max(256, 2 * text.Length))];

        return text.AsSpan(0, length);
    }

    public struct OpenGlyphs
    {
        /// <summary>Where the first record begins.</summary>
        public int RecordAt;

        /// <summary>Where the glyphs go.</summary>
        public int GlyphsAt;

        /// <summary>Where they go a second time, for text with another color inside than along its edges; or 0.</summary>
        public int SecondAt;

        public int Count;
        public int TextLength;
        public PdfFont Font;

        /// <summary>There is no record yet, because the glyphs decide which there will be. The text waits in <see cref="Recording.Text"/>.</summary>
        public bool IsLate;

        public float Size, X, Y;
        public PdfTextStyle Style;
    }

    private struct Level
    {
        public Matrix3x2 Current;
        public Matrix3x2 Written;
        public int Parent;
        public int Depth;
        public bool IsLayer;

        /// <summary>Where the SAVE or LAYER record is, or -1.</summary>
        public int WrittenAt;

        /// <summary>Where the LAYER_MASK record is, or -1.</summary>
        public int MaskAt;
    }

    private struct MarkEntry
    {
        public int Serial;
        public int Length;
        public Matrix3x2 Current;
        public Matrix3x2 Written;
        public bool Stale;
        public int Level;
        public int LevelCount;
        public int LevelFloor;
        public int Nesting;
        public int MaxNesting;
        public int GradientCount;
        public bool HasLinks;
        public bool HasOuterClip;
        public uint HighestTemplate;
    }

    public Recording(int capacity = FirstCapacity)
    {
        memory = new MemoryHandle(capacity);
        start = memory.Pointer;
        this.capacity = memory.Capacity;
        Reset();
    }

    /// <summary>For the next page. Keeps the memory.</summary>
    public void Reset()
    {
        Length = 0;
        current = written = Matrix3x2.Identity;
        stale = false;
        levelCount = levelFloor = 0;
        level = -1;
        nesting = maxNesting = 0;
        HasLinks = hasOuterClip = false;
        HighestTemplate = 0;
        markCount = 0;
        Open = default;
        IsConsumed = false;

        // The objects should not live as long as the pool.
        Array.Clear(gradients, 0, gradientCount);
        gradientCount = 0;
    }

    public void Dispose()
    {
        memory.Dispose();
        shaper?.Dispose();
        start = null;
        capacity = 0;
    }

    // ---- Records ----

    /// <summary>Adds a record that depends on the matrix. The caller fills the body, which has any content.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte* Add(Op op, int bodyLength)
    {
        if (stale)
            WriteMatrix();

        return AddRaw(op, bodyLength);
    }

    /// <summary>Adds a record that does not depend on the matrix.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private byte* AddRaw(Op op, int bodyLength)
    {
        var at = Length;

        if (bodyLength > capacity - HeadLength - at)
            Grow(bodyLength);

        var record = start + at;
        ((uint*)record)[0] = (uint)op;
        ((uint*)record)[1] = (uint)bodyLength;
        Length = at + HeadLength + bodyLength;
        return record + HeadLength;
    }

    /// <summary>Takes back the last record.</summary>
    public void Cut(int length) => Length = length;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Grow(int bodyLength)
    {
        var needed = Check.Length((long)Length + HeadLength + bodyLength);

        try
        {
            memory.Resize((int)Math.Max(needed, Math.Min(int.MaxValue, 2L * capacity)));
        }
        catch (OutOfMemoryException exception)
        {
            throw new PdfException(PdfError.OutOfMemory, "The system refused memory for the page.", exception);
        }

        start = memory.Pointer;
        capacity = memory.Capacity;
    }

    /// <summary>Writes the matrix now if it has changed.</summary>
    public void Settle()
    {
        if (stale)
            WriteMatrix();
    }

    private void WriteMatrix()
    {
        if (current != written)
        {
            *(Matrix3x2*)AddRaw(Op.Matrix, 24) = current;
            written = current;
        }

        stale = false;
    }

    // ---- Matrix, clip, layers ----

    public ref readonly Matrix3x2 Current => ref current;

    public void SetCurrent(in Matrix3x2 matrix)
    {
        current = matrix;
        stale = true;
    }

    /// <summary>Open levels.</summary>
    public int Depth => level < 0 ? 0 : levels[level].Depth;

    public void Save()
    {
        Push(isLayer: false);
    }

    private ref Level Push(bool isLayer)
    {
        if (levelCount == levels.Length)
            Array.Resize(ref levels, levels.Length * 2);

        ref var next = ref levels[levelCount];
        next = new Level { Current = current, Written = written, Parent = level, Depth = Depth + 1, IsLayer = isLayer, WrittenAt = -1, MaskAt = -1 };
        level = levelCount++;
        return ref next;
    }

    public void Restore()
    {
        if (level < 0 || levels[level].IsLayer)
            throw new InvalidOperationException(level < 0 ? "Restore without Save." : "Restore without Save inside of the layer. EndLayer closes a layer.");

        PopSave();
    }

    private void PopSave()
    {
        ref var closed = ref levels[level];

        if (closed.WrittenAt >= 0)
        {
            AddRaw(Op.Restore, 0);
            nesting--;
            written = closed.Written;
        }

        Pop(closed);
    }

    private void Pop(in Level closed)
    {
        current = closed.Current;
        stale = true;

        if (level == levelCount - 1 && level >= levelFloor)
            levelCount--;

        level = closed.Parent;
    }

    public void RestoreTo(int depth)
    {
        for (var i = level; i >= 0 && levels[i].Depth > depth; i = levels[i].Parent)
        {
            if (levels[i].IsLayer)
                throw new InvalidOperationException("RestoreTo would close a layer. EndLayer closes it.");
        }

        while (Depth > depth)
            PopSave();
    }

    public byte* AddClip(int bodyLength)
    {
        if (level >= 0 && levels[level].WrittenAt < 0)
        {
            Nest(1);
            levels[level].WrittenAt = Length;
            levels[level].Written = written;

            try
            {
                AddRaw(Op.Save, 0);
            }
            catch
            {
                levels[level].WrittenAt = -1;
                nesting--;
                throw;
            }
        }

        var body = Add(Op.Clip, bodyLength);
        hasOuterClip |= level < 0;
        return body;
    }

    private void Nest(int more)
    {
        if (nesting + more > MaxNesting)
            throw new InvalidOperationException($"More than {MaxNesting} clips and layers are inside each other.");

        nesting += more;
        maxNesting = Math.Max(maxNesting, nesting);
    }

    /// <summary>The layer record. Its bounds depend on the matrix.</summary>
    public byte* BeginLayer()
    {
        var before = Length;
        var body = Add(Op.Layer, 28);

        try
        {
            Nest(1);
        }
        catch
        {
            // The matrix may stay.
            Length -= HeadLength + 28;
            throw;
        }

        ref var layer = ref Push(isLayer: true);
        layer.WrittenAt = before;
        return body;
    }

    public void BeginMask(PdfMaskKind kind)
    {
        CloseSaves("BeginMask without BeginLayer.");
        ref var layer = ref levels[level];

        if (layer.MaskAt >= 0)
            throw new InvalidOperationException("A layer has one mask.");

        var at = Length;
        *(uint*)AddRaw(Op.LayerMask, 4) = (uint)kind;
        layer.MaskAt = at;
        current = layer.Current;
        written = layer.Written;
        stale = true;
    }

    public void EndLayer()
    {
        CloseSaves("EndLayer without BeginLayer.");
        AddRaw(Op.LayerEnd, 0);
        nesting--;
        written = levels[level].Written;
        Pop(levels[level]);
    }

    /// <summary>Up to the innermost layer.</summary>
    private void CloseSaves(string noLayer)
    {
        var i = level;

        while (i >= 0 && !levels[i].IsLayer)
            i = levels[i].Parent;

        if (i < 0)
            throw new InvalidOperationException(noLayer);

        while (!levels[level].IsLayer)
            PopSave();
    }

    /// <summary>At the end of a page or template. What was saved ends with it.</summary>
    public void Close()
    {
        CheckNoLayer();
        RestoreTo(0);
    }

    private void CheckNoLayer()
    {
        for (var i = level; i >= 0; i = levels[i].Parent)
        {
            if (levels[i].IsLayer)
                throw new InvalidOperationException("A layer is still open. EndLayer closes it.");
        }
    }

    // ---- Gradients ----

    /// <summary>The number of a gradient on this page, from 1. Writes it at the first use.</summary>
    public uint Number(PdfGradient? gradient)
    {
        if (gradient is null)
            return 0;

        for (var i = gradientCount - 1; i >= 0; i--)
        {
            if (ReferenceEquals(gradients[i], gradient))
                return (uint)i + 1;
        }

        if (gradientCount == gradients.Length)
            Array.Resize(ref gradients, Math.Max(4, gradients.Length * 2));

        gradient.Write(AddRaw(Op.Gradient, gradient.RecordLength));
        gradients[gradientCount++] = gradient;
        return (uint)gradientCount;
    }

    // ---- Links ----

    public void AddedLink() => HasLinks = true;

    // ---- Templates ----

    /// <summary>The last template that it shows, or 0.</summary>
    public uint HighestTemplate { get; private set; }

    public void AddedTemplate(uint number) => HighestTemplate = Math.Max(HighestTemplate, number);

    // ---- Marks ----

    public (int Index, int Serial) Mark()
    {
        if (markCount == marks.Length)
            Array.Resize(ref marks, Math.Max(4, marks.Length * 2));

        marks[markCount] = new MarkEntry
        {
            Serial = ++markSerial,
            Length = Length,
            Current = current,
            Written = written,
            Stale = stale,
            Level = level,
            LevelCount = levelCount,
            LevelFloor = levelFloor,
            Nesting = nesting,
            MaxNesting = maxNesting,
            GradientCount = gradientCount,
            HasLinks = HasLinks,
            HasOuterClip = hasOuterClip,
            HighestTemplate = HighestTemplate,
        };
        levelFloor = levelCount;
        return (markCount++, markSerial);
    }

    public bool HasMark(int index, int serial) => (uint)index < (uint)markCount && marks[index].Serial == serial;

    public void RollBack(int index)
    {
        ref var mark = ref marks[index];
        Length = mark.Length;
        current = mark.Current;
        written = mark.Written;
        stale = mark.Stale;
        level = mark.Level;
        levelCount = levelFloor = mark.LevelCount;
        nesting = mark.Nesting;
        maxNesting = mark.MaxNesting;
        HasLinks = mark.HasLinks;
        hasOuterClip = mark.HasOuterClip;
        HighestTemplate = mark.HighestTemplate;
        Array.Clear(gradients, mark.GradientCount, gradientCount - mark.GradientCount);
        gradientCount = mark.GradientCount;

        // This mark stays good, later ones do not.
        markCount = index + 1;

        for (var i = level; i >= 0; i = levels[i].Parent)
        {
            if (levels[i].WrittenAt >= Length)
                levels[i].WrittenAt = -1;

            if (levels[i].MaskAt >= Length)
                levels[i].MaskAt = -1;
        }
    }

    /// <summary>Takes the last mark away, which nobody else has seen.</summary>
    public void Forget(int index)
    {
        levelFloor = marks[index].LevelFloor;
        markCount = index;
    }

    // ---- Glyphs with colors of their own ----

    /// <summary>Takes the records that clefw_face_paint has made.</summary>
    /// <param name="records">Balanced and without matrices.</param>
    /// <param name="length">Their length in bytes.</param>
    /// <param name="image">The number of the picture, if there is one.</param>
    public void AddPainting(byte* records, int length, uint image)
    {
        for (int at = 0, bodyLength; at < length; at += HeadLength + bodyLength)
        {
            var op = *(Op*)(records + at);
            var from = records + at + HeadLength;
            bodyLength = ((int*)(records + at))[1];

            switch (op)
            {
                case Op.Gradient:
                    Number(PdfGradient.Read(from));
                    continue;
                case Op.Save or Op.Layer:
                    Nest(1);
                    break;
                case Op.Restore or Op.LayerEnd:
                    nesting--;
                    break;
                case Op.Clip:
                    hasOuterClip |= nesting == 0;
                    break;
            }

            var body = AddRaw(op, bodyLength);
            Buffer.MemoryCopy(from, body, bodyLength, bodyLength);

            if (op == Op.ImageBlend)
                *(uint*)body = image;
        }
    }

    // ---- Blocks ----

    /// <summary>Adds the records of another recording, which nobody changes meanwhile, as if they had been drawn here with this matrix.</summary>
    public void Append(Recording block, in Matrix3x2 matrix)
    {
        block.CheckNoLayer();

        if (block.Length == 0)
            return;

        var more = block.maxNesting + (block.hasOuterClip ? 1 : 0);

        if (nesting + more > MaxNesting)
            throw new InvalidOperationException($"With this block, more than {MaxNesting} clips and layers are inside each other.");

        // What the block has saved ends with it.
        var open = 0;
        var last = block.written;

        for (var i = block.level; i >= 0; i = block.levels[i].Parent)
        {
            if (block.levels[i].WrittenAt >= 0)
            {
                open++;
                last = block.levels[i].Written;
            }
        }

        var (savedLength, savedCurrent, savedWritten, savedStale, savedGradients) = (Length, current, written, stale, gradientCount);

        try
        {
            if (block.hasOuterClip)
            {
                AddRaw(Op.Save, 0);
                open++;
            }

            SetCurrent(matrix);
            WriteMatrix();
            var from = Length;
            Reserve(Check.Length((long)block.Length + open * HeadLength));

            if (block.gradientCount == 0)
            {
                Buffer.MemoryCopy(block.start, start + from, capacity - from, block.Length);
                Length = from + block.Length;
            }
            else
            {
                CopyWithGradients(block);
            }

            MoveMatrices(from, matrix);

            for (; open > 0; open--)
                AddRaw(Op.Restore, 0);
        }
        catch
        {
            (Length, current, written, stale) = (savedLength, savedCurrent, savedWritten, savedStale);
            Array.Clear(gradients, savedGradients, gradientCount - savedGradients);
            gradientCount = savedGradients;
            throw;
        }

        maxNesting = Math.Max(maxNesting, nesting + more);
        HasLinks |= block.HasLinks;
        AddedTemplate(block.HighestTemplate);
        written = block.hasOuterClip ? savedWritten : last * matrix;
        SetCurrent(savedCurrent);
    }

    /// <summary>The matrix that was current at a mark.</summary>
    public ref readonly Matrix3x2 CurrentAt(int index) => ref marks[index].Current;

    /// <summary>The same as <see cref="Append"/>, but at the place of a mark, below all records since. What is current now stays, and all marks do.</summary>
    public void Insert(int index, Recording block, in Matrix3x2 matrix)
    {
        ref var mark = ref marks[index];
        var (at, end) = (mark.Length, Length);
        var before = (current, written, stale, nesting, maxNesting, HasLinks, HighestTemplate);

        // A gradient counts from its record on. So the block sees only those before the mark, and those since then get their numbers after it. Until then they
        // stand behind the places that the block can need.
        var known = block.gradientCount == 0 ? gradientCount : mark.GradientCount;
        var (aside, later) = (gradientCount + block.gradientCount, gradientCount - known);

        if (aside + later > gradients.Length)
            Array.Resize(ref gradients, aside + later);

        Array.Copy(gradients, known, gradients, aside, later);
        gradientCount = known;
        int length, more;

        try
        {
            // As it was at the mark, except that the records go to the end for now.
            (current, written, stale, nesting, maxNesting) = (mark.Current, mark.Written, mark.Stale, mark.Nesting, mark.MaxNesting);
            Append(block, matrix);
            SetCurrent(mark.Written);
            WriteMatrix();
            (length, more) = (Length - end, gradientCount - known);
            Reserve(length);
        }
        catch
        {
            Length = end;
            (current, written, stale, nesting, maxNesting, HasLinks, HighestTemplate) = before;
            gradientCount = known;
            TakeBackGradients(aside, later);
            throw;
        }

        if (later > 0)
        {
            TakeBackGradients(aside, later);
            RaiseGradients(at, end, known, more);
        }

        // Everything goes up by the length of the block, and then the block down to the mark.
        Buffer.MemoryCopy(start + at, start + at + length, capacity - at - length, end - at + length);
        Buffer.MemoryCopy(start + end + length, start + at, capacity - at, length);

        for (var i = index + 1; i < markCount; i++)
        {
            ref var x = ref marks[i];
            x.Length += length;
            x.GradientCount += more;
            x.MaxNesting = Math.Max(x.MaxNesting, maxNesting);
            x.HasLinks |= block.HasLinks;
            x.HighestTemplate = Math.Max(x.HighestTemplate, block.HighestTemplate);
        }

        // Those that were closed at the mark are before it.
        for (var i = mark.LevelCount; i < levelCount; i++)
            Raise(ref levels[i]);

        for (var i = mark.Level; i >= 0; i = levels[i].Parent)
            Raise(ref levels[i]);

        (current, written, stale, nesting, maxNesting) = (before.current, before.written, before.stale, before.nesting, Math.Max(before.maxNesting, maxNesting));

        void Raise(ref Level x)
        {
            x.WrittenAt += x.WrittenAt >= at ? length : 0;
            x.MaskAt += x.MaskAt >= at ? length : 0;
        }
    }

    /// <summary>Those that stand aside come after the last one, and nothing is left behind.</summary>
    private void TakeBackGradients(int aside, int count)
    {
        Array.Copy(gradients, aside, gradients, gradientCount, count);
        gradientCount += count;
        Array.Clear(gradients, gradientCount, gradients.Length - gradientCount);
    }

    /// <summary>Raises the numbers of gradients above <paramref name="last"/> in some records.</summary>
    private void RaiseGradients(int from, int end, int last, int more)
    {
        for (var at = from; at < end; at += HeadLength + ((int*)(start + at))[1])
        {
            ref var number = ref GradientOf(start + at);

            if (*(Op*)(start + at) is Op.Path or Op.Text && number > last)
                number += (uint)more;
        }
    }

    /// <summary>Of a PATH or TEXT record: the second field of clefw_paint, with which both bodies begin.</summary>
    private static ref uint GradientOf(byte* record) => ref ((uint*)(record + HeadLength))[1];

    private void Reserve(int more)
    {
        if (more > capacity - Length)
            Grow(more);
    }

    private void MoveMatrices(int from, in Matrix3x2 matrix)
    {
        for (var at = from; at < Length; at += HeadLength + ((int*)(start + at))[1])
        {
            if (*(Op*)(start + at) != Op.Matrix)
                continue;

            var moved = Unsafe.ReadUnaligned<Matrix3x2>(start + at + HeadLength) * matrix;

            if (!Check.IsFinite(moved))
                Check.NotFinite();

            Unsafe.WriteUnaligned(start + at + HeadLength, moved);
        }
    }

    /// <summary>Numbers of gradients are those of the page, so they change. A gradient that the page has already is not written again.</summary>
    private void CopyWithGradients(Recording block)
    {
        const int MaxOnStack = 32;
        var numbers = block.gradientCount <= MaxOnStack ? stackalloc uint[MaxOnStack] : new uint[block.gradientCount];
        var next = 0;

        for (int at = 0, length; at < block.Length; at += length)
        {
            var record = block.start + at;
            var op = *(Op*)record;
            length = HeadLength + ((int*)record)[1];

            if (op == Op.Gradient)
            {
                numbers[next] = Number(block.gradients[next]);
                next++;
                continue;
            }

            var body = AddRaw(op, length - HeadLength);
            Buffer.MemoryCopy(record + HeadLength, body, length - HeadLength, length - HeadLength);

            if (op is Op.Path or Op.Text && GradientOf(body - HeadLength) is var number and not 0)
                GradientOf(body - HeadLength) = numbers[(int)number - 1];
        }
    }

    // ---- The end ----

    /// <summary>The numbers in it are the engine's, so it can only be thrown away.</summary>
    public bool IsConsumed { get; private set; }

    /// <summary>What a worker has made of the records takes their place, until <see cref="Reset"/>.</summary>
    public void Replace(ReadOnlySpan<byte> part)
    {
        Reserve(part.Length - Length);
        part.CopyTo(new Span<byte>(start, capacity));
        Length = part.Length;
    }

    /// <summary>Takes the records of another recording, to give them to an engine and for nothing else.</summary>
    public void CopyRecords(Recording other)
    {
        Reset();
        Replace(new ReadOnlySpan<byte>(other.start, other.Length));
        GC.KeepAlive(other);
    }

    /// <summary>The glyphs of each font, by the number of the document.</summary>
    public void ListGlyphs(Dictionary<uint, HashSet<uint>> used)
    {
        for (var at = 0; at < Length;)
        {
            var record = (uint*)(start + at);
            at += HeadLength + (int)record[1];

            // The font, the count of glyphs and the first one, whose id is its first field.
            var (font, count, glyph) = (Op)record[0] switch
            {
                Op.Glyphs => (record[2], record[9], 11),
                Op.Text => (record[9], record[16], 18),
                _ => (0u, 0u, 0),
            };

            if (count == 0)
                continue;

            if (!used.TryGetValue(font, out var ids))
                used.Add(font, ids = []);

            for (uint i = 0; i < count; i++)
                ids.Add(record[glyph + 4 * i]);
        }
    }

    /// <summary>The numbers of the templates that it shows, some of them more than once.</summary>
    public void ListTemplates(List<uint> numbers)
    {
        for (var at = 0; at < Length; at += HeadLength + ((int*)(start + at))[1])
        {
            if (*(Op*)(start + at) == Op.Template)
                numbers.Add(*(uint*)(start + at + HeadLength));
        }
    }

    /// <summary>
    /// Replaces the document's numbers of fonts and late images by those that the engine has given them, now in the order of the finished
    /// pages. So the file does not depend on which thread drew first, or on what was rolled back.
    /// </summary>
    public void Resolve(Document document)
    {
        IsConsumed = true;
        var (lastNumber, lastFont) = (0u, 0u);

        for (var at = 0; at < Length;)
        {
            var record = (uint*)(start + at);
            at += HeadLength + (int)record[1];

            switch ((Op)record[0])
            {
                case Op.Glyphs:
                    ResolveFont(ref record[2]);
                    break;
                case Op.Text:
                    ResolveFont(ref record[9]);
                    break;
                case Op.Image or Op.ImageBlend:
                    record[2] = document.ResolveImage(record[2]);
                    break;
                case Op.Template:
                    document.ShowTemplate(record[2]);
                    break;
            }
        }

        void ResolveFont(ref uint font)
        {
            if (font != lastNumber)
                (lastNumber, lastFont) = (font, document.ResolveFont(font));

            font = lastFont;
        }
    }
}
