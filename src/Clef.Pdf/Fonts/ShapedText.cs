using System;
using System.Runtime.CompilerServices;
using Clef.Pdf.Native;

namespace Clef.Pdf;

/// <summary>A part of a shaped text that fits into a line, found by <see cref="ShapedText.FitLine"/>. The numbers count glyphs in reading order.</summary>
public readonly struct LineBreak
{
    /// <summary>The first glyph of the line.</summary>
    public int Start { get; }

    /// <summary>The end of the line. Spaces before the break do not belong to it.</summary>
    public int End { get; }

    /// <summary>Where the next line starts, after the spaces. The number of glyphs when this is the last line.</summary>
    public int Next { get; }

    /// <summary>The width in points, with the hyphen.</summary>
    public float Width { get; }

    /// <summary>The line ends at a soft hyphen, so a hyphen is drawn there. <see cref="PdfCanvas.DrawGlyphs(in ShapedText, in LineBreak, float, float, float, PdfColor)"/> does that.</summary>
    public bool HasHyphen { get; }

    /// <summary>The line ends because of a line break in the text.</summary>
    public bool IsForced { get; }

    internal LineBreak(int start, int end, int next, float width, bool hasHyphen, bool isForced)
    {
        Start = start;
        End = end;
        Next = next;
        Width = width;
        HasHyphen = hasHyphen;
        IsForced = isForced;
    }
}

/// <summary>
/// The result of <see cref="TextShaper.Shape"/>: a view of the shaper's memory. It is valid until the next call with that shaper; later use
/// throws <see cref="InvalidOperationException"/>.
/// </summary>
/// <remarks>
/// Parts of the text, such as lines, are given by numbers of glyphs in reading order. For text from left to right that is the order of
/// <see cref="Glyphs"/>. For text from right to left, glyph 0 is the last of <see cref="Glyphs"/>. When a text has words of both directions, each line puts its own
/// words in order.
/// </remarks>
public readonly unsafe ref struct ShapedText
{
    private readonly TextShaper shaper;
    private readonly int version;
    private readonly TextResult result;

    internal ShapedText(TextShaper shaper, int version, PdfFont font, ReadOnlySpan<char> text, TextResult result)
    {
        this.shaper = shaper;
        this.version = version;
        this.result = result;
        Font = font;
        Text = text;
    }

    /// <summary>The font.</summary>
    public PdfFont Font { get; }

    /// <summary>The text that was shaped.</summary>
    public ReadOnlySpan<char> Text { get; }

    /// <summary>The number of glyphs.</summary>
    public int Count => result.Count;

    /// <summary>The text as a whole runs from right to left, so its lines begin on the right.</summary>
    public bool IsRightToLeft => (result.Flags & TextFlags.RightToLeft) != 0;

    /// <summary>
    /// The glyphs from left to right, for every direction, as if all of the text were on one line. A copy that is made at the first use; the other members work without it. After
    /// the next call with the shaper, the content of the span is undefined.
    /// </summary>
    public ReadOnlySpan<ShapedGlyph> Glyphs
    {
        get
        {
            Enter();

            try
            {
                return shaper.Copy(Run);
            }
            finally
            {
                shaper.Exit();
            }
        }
    }

    /// <summary>The width of the whole text.</summary>
    /// <param name="size">The font size in points.</param>
    /// <returns>Points.</returns>
    public float GetWidth(float size) => GetWidth(size, 0, Count);

    /// <summary>The width of a part.</summary>
    /// <param name="size">The font size in points.</param>
    /// <param name="start">The first glyph, in reading order.</param>
    /// <param name="end">The end of the part, in reading order.</param>
    /// <returns>Points.</returns>
    public float GetWidth(float size, int start, int end)
    {
        Check.FontSize(size);
        CheckRange(start, end);
        Enter();
        var width = Run.GetAdvance(start, end);
        shaper.Exit();
        return (float)((double)width * size / Font.ShapingScale);
    }

    /// <summary>
    /// Finds the longest part that fits into a line. A line ends after a space, a hyphen or a soft hyphen, between ideographs, and at a line
    /// break in the text. There is always progress: a part has at least one glyph or one space.
    /// </summary>
    /// <param name="start">The first glyph, in reading order: 0, and then <see cref="LineBreak.Next"/> of the line before.</param>
    /// <param name="size">The font size in points.</param>
    /// <param name="width">The room in points.</param>
    /// <param name="anywhere">A word that is longer than the line is cut. Otherwise it sticks out.</param>
    public LineBreak FitLine(int start, float size, float width, bool anywhere = true)
    {
        CheckRange(start, Count);
        Check.FontSize(size);

        if (float.IsNaN(width))
            Check.NotFinite();

        Enter();

        try
        {
            // The width of a text, computed by GetWidth, always has room for that text.
            var limit = Math.Floor((double)width * Font.ShapingScale / size * (1 + 1e-6) + 0.01);
            var line = LineBreaker.Fit(Run, start, (long)Math.Min(long.MaxValue / 2, Math.Max(limit, -1)), Font.HyphenAdvance, anywhere);
            return new LineBreak(start, line.End, line.Next, (float)((double)line.Width * size / Font.ShapingScale), line.HasHyphen, line.IsForced);
        }
        finally
        {
            shaper.Exit();
        }
    }

    // ---- For the canvas and the breaking of lines ----

    /// <summary>Only between <see cref="Enter"/> and <see cref="Exit"/>.</summary>
    internal GlyphRun Run => new(result, Text);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Enter()
    {
        if (shaper is null)
            throw new InvalidOperationException("This ShapedText is empty; TextShaper.Shape makes one.");

        shaper.Enter(version);
    }

    internal void Exit() => shaper.Exit();

    /// <summary>Whether the shaper has not been used since.</summary>
    internal bool IsCurrent => shaper.IsCurrent(version);

    internal void CheckRange(int start, int end)
    {
        if ((uint)end > (uint)Count || (uint)start > (uint)end)
            throw new ArgumentOutOfRangeException((uint)end > (uint)Count ? nameof(end) : nameof(start), $"The text has {Count} glyphs.");
    }
}

/// <summary>A run, or what a line has of it.</summary>
internal struct TextPiece
{
    /// <summary>Glyphs in reading order.</summary>
    public int Start, End;

    /// <summary>As in UAX 9: odd from right to left.</summary>
    public int Level;

    /// <summary>In units of the shaping scale.</summary>
    public double Width;

    /// <summary>The width of what is to the left of it.</summary>
    public double Left;

    /// <summary>The number of glyphs to the left of it.</summary>
    public int Before;

    public readonly bool IsRightToLeft => (Level & 1) != 0;
}

/// <summary>Glyphs in reading order.</summary>
internal readonly unsafe ref struct GlyphRun
{
    private readonly ShapedGlyph* first;
    private readonly nint step;
    private readonly bool isRightToLeft;

    public readonly int Count;
    public readonly ReadOnlySpan<char> Text;

    /// <summary>As in <see cref="TextFlags"/>.</summary>
    public readonly bool IsReversed, HasBlanks;

    /// <summary>Empty when the text runs in one direction, which <see cref="IsReversed"/> tells.</summary>
    public readonly ReadOnlySpan<TextRun> Runs;

    public GlyphRun(TextResult shaped, ReadOnlySpan<char> text)
    {
        IsReversed = (shaped.Flags & TextFlags.Reversed) != 0;
        HasBlanks = (shaped.Flags & TextFlags.Blanks) != 0;
        isRightToLeft = (shaped.Flags & TextFlags.RightToLeft) != 0;
        first = IsReversed && shaped.Count > 0 ? shaped.Glyphs + shaped.Count - 1 : shaped.Glyphs;
        step = IsReversed ? -1 : 1;
        Count = shaped.Count;
        Runs = new ReadOnlySpan<TextRun>(shaped.Runs, shaped.RunCount);
        Text = text;
    }

    /// <summary>The index is not checked.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ShapedGlyph* At(int index) => first + index * step;

    /// <summary>The place in the text of a glyph, or its end.</summary>
    public int TextAt(int index) => index < Count ? At(index)->Cluster : Text.Length;

    public long GetAdvance(int start, int end)
    {
        long sum = 0;

        for (var i = start; i < end; i++)
            sum += At(i)->XAdvance;

        return sum;
    }

    /// <summary>Puts a part of the text on a line (rules L1 and L2 of UAX 9).</summary>
    /// <param name="start">The first glyph.</param>
    /// <param name="end">The end of the part; not the same.</param>
    /// <param name="more">The width of something behind the last glyph.</param>
    /// <param name="space">Added to the width of each space.</param>
    /// <param name="memory">For the result. Grows when needed.</param>
    /// <returns>The pieces in reading order.</returns>
    public ReadOnlySpan<TextPiece> Arrange(int start, int end, long more, double space, ref TextPiece[] memory)
    {
        var count = 0;

        if (Runs.IsEmpty)
        {
            Add(ref memory, ref count, start, end, IsReversed ? 1 : 0, space);
            memory[0].Width += more;
            return memory.AsSpan(0, 1);
        }

        var baseLevel = isRightToLeft ? 1 : 0;
        var text = end;

        while (text > start && LineBreaker.IsSpace(this, text - 1))
            text--;

        for (var i = FirstRun(start); start < end; i++)
        {
            var last = Math.Min(Runs[i].End, end);

            if (start < text)
                Add(ref memory, ref count, start, Math.Min(last, text), Runs[i].Level, space);

            if (last > text)
                Add(ref memory, ref count, Math.Max(start, text), last, baseLevel, space);

            start = last;
        }

        var pieces = memory.AsSpan(0, count);
        pieces[count - 1].Width += more;
        SetPlaces(pieces);
        return pieces;
    }

    private void Add(ref TextPiece[] memory, ref int count, int from, int to, int level, double space)
    {
        if (count == memory.Length)
            Array.Resize(ref memory, Math.Max(8, 2 * memory.Length));

        memory[count++] = new TextPiece { Start = from, End = to, Level = level, Width = GetAdvance(from, to) + (space == 0 ? 0 : space * CountSpaces(from, to)) };
    }

    public int CountSpaces(int start, int end)
    {
        var count = 0;

        for (var i = start; i < end; i++)
        {
            if ((i == start || TextAt(i) != TextAt(i - 1)) && IsWordSpace(Text[TextAt(i)]))
                count++;
        }

        return count;
    }

    /// <summary>One that becomes wider in justified text. A tab is drawn as a space.</summary>
    public static bool IsWordSpace(char c) => c is ' ' or '\t' or '\u00A0';

    private int FirstRun(int glyph)
    {
        var (low, high) = (0, Runs.Length - 1);

        while (low < high)
        {
            var middle = (low + high) / 2;

            if (Runs[middle].End <= glyph)
                low = middle + 1;
            else
                high = middle;
        }

        return low;
    }

    /// <summary>L2</summary>
    private static void SetPlaces(Span<TextPiece> pieces)
    {
        const int MaxOnStack = 64;
        var order = pieces.Length <= MaxOnStack ? stackalloc int[MaxOnStack] : new int[pieces.Length];
        order = order.Slice(0, pieces.Length);
        var highest = 0;

        for (var i = 0; i < pieces.Length; i++)
        {
            order[i] = i;
            highest = Math.Max(highest, pieces[i].Level);
        }

        for (var level = highest; level > 0; level--)
        {
            for (var i = 0; i < pieces.Length; i++)
            {
                var from = i;

                while (i < pieces.Length && pieces[order[i]].Level >= level)
                    i++;

                if (i - from > 1)
                    order.Slice(from, i - from).Reverse();
            }
        }

        var (left, before) = (0.0, 0);

        foreach (var i in order)
        {
            pieces[i].Left = left;
            pieces[i].Before = before;
            left += pieces[i].Width;
            before += pieces[i].End - pieces[i].Start;
        }
    }
}
