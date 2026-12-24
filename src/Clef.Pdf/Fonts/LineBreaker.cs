using System;

namespace Clef.Pdf;

/// <summary>
/// Finds the end of a line. The rules are the simple part of Unicode's line breaking (UAX 14): spaces, hyphens, ideographs with the punctuation
/// that may not begin or end a line. Languages that need a dictionary, such as Thai, break only at spaces.
/// </summary>
internal static unsafe class LineBreaker
{
    internal enum CharClass : byte
    {
        Letter,
        Digit,
        Space,
        ZeroWidthSpace,
        Newline,
        SoftHyphen,

        /// <summary>The ASCII hyphen, which is also a minus.</summary>
        HyphenMinus,

        /// <summary>A line may end after it.</summary>
        Dash,

        /// <summary>No break on either side, such as a no-break space.</summary>
        Glue,
        Ideograph,
        Open,
        OpenWide,
        Close,

        /// <summary>Not at the start of a line, but a line may end after it.</summary>
        CloseWide,
    }

    internal struct Line
    {
        public int End;
        public int Next;
        public long Width;
        public bool HasHyphen;
        public bool IsForced;
    }

    // As a string and not an array, because its search is vectorized everywhere.
    private const string Newlines = "\n\r\u2028\u2029\u0085";

    public static Line Fit(GlyphRun run, int start, long limit, long hyphen, bool anywhere)
    {
        var count = run.Count;
        var i = start;
        long width = 0;

        for (; i < count; i++)
        {
            var next = width + run.At(i)->XAdvance;

            if (next > limit)
                break;

            width = next;
        }

        if (start == count)
            return new Line { End = count, Next = count };

        // A line break in the text comes first. The glyph that did not fit may be one too.
        var from = run.TextAt(start);
        var newline = run.Text.Slice(from, Math.Min(run.TextAt(i) + 1, run.Text.Length) - from).IndexOfAny(Newlines.AsSpan());

        if (newline >= 0)
        {
            var end = FirstAt(run, start, from + newline);
            return EndAt(run, start, end, run.GetAdvance(start, end));
        }

        if (i == count || IsSpace(ClassAt(run, i)))
            return EndAt(run, start, i, width);

        // Back to the last place where a line may end.
        var at = width;

        for (var p = i; p > start; p--)
        {
            if (CanBreak(run, p, out var softHyphen) && (!softHyphen || at + hyphen <= limit))
            {
                var line = EndAt(run, start, p, at);

                if (line.End > start)
                {
                    line.HasHyphen = softHyphen;
                    line.Width += softHyphen ? hyphen : 0;
                    return line;
                }
            }

            at -= run.At(p - 1)->XAdvance;
        }

        if (anywhere)
        {
            // Glyphs of one cluster stay together, and at least one cluster is taken.
            var p = i;

            while (p > start && run.TextAt(p) == run.TextAt(p - 1))
                p--;

            if (p == start)
            {
                do
                    p++;
                while (p < count && run.TextAt(p) == run.TextAt(p - 1));
            }

            return EndAt(run, start, p, run.GetAdvance(start, p));
        }

        // The word sticks out.
        for (var p = i + 1; ; p++)
        {
            if (p == count || ClassAt(run, p) is CharClass.Space or CharClass.ZeroWidthSpace or CharClass.Newline)
                return EndAt(run, start, p, run.GetAdvance(start, p));

            if (CanBreak(run, p, out var softHyphen))
            {
                var line = EndAt(run, start, p, run.GetAdvance(start, p) + (softHyphen ? hyphen : 0));
                line.HasHyphen = softHyphen;
                return line;
            }
        }
    }

    /// <summary>Takes away the spaces before the break, and skips those after it and one line break.</summary>
    private static Line EndAt(GlyphRun run, int start, int end, long width)
    {
        var next = end;

        while (end > start && IsSpace(ClassAt(run, end - 1)))
            width -= run.At(--end)->XAdvance;

        while (next < run.Count && IsSpace(ClassAt(run, next)))
            next++;

        var line = new Line { End = end, Next = next, Width = width };

        if (next < run.Count && ClassAt(run, next) == CharClass.Newline)
        {
            var at = run.TextAt(next);
            var length = run.Text[at] == '\r' && at + 1 < run.Text.Length && run.Text[at + 1] == '\n' ? 2 : 1;
            line.Next = FirstAt(run, next, at + length);
            line.IsForced = true;
        }

        return line;
    }

    /// <summary>The first glyph that begins at this place of the text or later.</summary>
    private static int FirstAt(GlyphRun run, int from, int place)
    {
        var to = run.Count;

        while (from < to)
        {
            var middle = from + (to - from) / 2;

            if (run.TextAt(middle) < place)
                from = middle + 1;
            else
                to = middle;
        }

        return from;
    }

    public static bool IsSpace(GlyphRun run, int index) => IsSpace(ClassAt(run, index));

    private static bool IsSpace(CharClass c) => c is CharClass.Space or CharClass.ZeroWidthSpace;

    private static CharClass ClassAt(GlyphRun run, int index) => Classify(CodepointAt(run.Text, run.TextAt(index)));

    /// <summary>Whether a line may end before glyph <paramref name="index"/>, which is not the first one.</summary>
    private static bool CanBreak(GlyphRun run, int index, out bool softHyphen)
    {
        softHyphen = false;
        var place = run.TextAt(index);

        // The second glyph of a cluster.
        if (place == run.TextAt(index - 1))
            return false;

        var before = Classify(CodepointBefore(run.Text, place));
        var after = Classify(CodepointAt(run.Text, place));

        if (after is CharClass.Space or CharClass.ZeroWidthSpace or CharClass.Newline)
            return false;

        switch (before)
        {
            case CharClass.Space or CharClass.ZeroWidthSpace or CharClass.Newline:
                return true;
            case CharClass.SoftHyphen:
                softHyphen = true;
                return true;
            case CharClass.Glue or CharClass.Open or CharClass.OpenWide:
                return false;
        }

        switch (after)
        {
            case CharClass.Glue or CharClass.SoftHyphen or CharClass.Close or CharClass.CloseWide or CharClass.HyphenMinus or CharClass.Dash:
                return false;
            case CharClass.Ideograph or CharClass.OpenWide:
                return true;
        }

        return before switch
        {
            CharClass.Dash or CharClass.Ideograph or CharClass.CloseWide => true,
            // Not in "-5", "2024-12" and "--name".
            CharClass.HyphenMinus => after != CharClass.Digit && place >= 2 && Classify(CodepointBefore(run.Text, place - 1)) is CharClass.Letter or CharClass.Digit or CharClass.Ideograph,
            _ => false,
        };
    }

    private static int CodepointAt(ReadOnlySpan<char> text, int index)
    {
        if ((uint)index >= (uint)text.Length)
            return 0;

        var c = text[index];
        return char.IsHighSurrogate(c) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]) ? char.ConvertToUtf32(c, text[index + 1]) : c;
    }

    private static int CodepointBefore(ReadOnlySpan<char> text, int index)
    {
        if (index <= 0 || index > text.Length)
            return 0;

        var c = text[index - 1];
        return char.IsLowSurrogate(c) && index > 1 && char.IsHighSurrogate(text[index - 2]) ? char.ConvertToUtf32(text[index - 2], c) : c;
    }

    internal static CharClass Classify(int c)
    {
        if (c < 0x80)
        {
            return c switch
            {
                >= 'a' and <= 'z' or >= 'A' and <= 'Z' => CharClass.Letter,
                ' ' or '\t' => CharClass.Space,
                >= '0' and <= '9' => CharClass.Digit,
                '\n' or '\r' => CharClass.Newline,
                '-' => CharClass.HyphenMinus,
                '(' or '[' or '{' => CharClass.Open,
                ')' or ']' or '}' or '!' or ',' or '.' or ':' or ';' or '?' or '%' or '/' => CharClass.Close,
                _ => CharClass.Letter,
            };
        }

        if (c < 0x2E80)
        {
            return c switch
            {
                0x85 or 0x2028 or 0x2029 => CharClass.Newline,
                0xA0 or 0x2007 or 0x2011 or 0x202F or 0x2060 => CharClass.Glue,
                0xAD => CharClass.SoftHyphen,
                0xAB or 0x2018 or 0x201C => CharClass.Open,
                0xBB or 0x2019 or 0x201D or 0x2025 or 0x2026 or 0x2030 => CharClass.Close,
                0x1680 or >= 0x2000 and <= 0x200A or 0x205F => CharClass.Space,
                0x200B => CharClass.ZeroWidthSpace,
                >= 0x2010 and <= 0x2014 => CharClass.Dash,
                _ => CharClass.Letter,
            };
        }

        if (c < 0x3040)
        {
            return c switch
            {
                0x3000 => CharClass.Space,
                0x3008 or 0x300A or 0x300C or 0x300E or 0x3010 or 0x3014 or 0x3016 or 0x3018 or 0x301A or 0x301D => CharClass.OpenWide,
                0x3001 or 0x3002 or 0x3005 or 0x3009 or 0x300B or 0x300D or 0x300F or 0x3011 or 0x3015 or 0x3017 or 0x3019 or 0x301B or 0x301C or 0x301E or 0x301F or 0x303B => CharClass.CloseWide,
                _ => CharClass.Ideograph,
            };
        }

        if (c < 0x3400)
        {
            return c switch
            {
                // Small kana, sound marks and repeat marks.
                0x3041 or 0x3043 or 0x3045 or 0x3047 or 0x3049 or 0x3063 or 0x3083 or 0x3085 or 0x3087 or 0x308E or 0x3095 or 0x3096 or >= 0x3099 and <= 0x309E => CharClass.CloseWide,
                0x30A0 or 0x30A1 or 0x30A3 or 0x30A5 or 0x30A7 or 0x30A9 or 0x30C3 or 0x30E3 or 0x30E5 or 0x30E7 or 0x30EE or 0x30F5 or 0x30F6 or >= 0x30FB and <= 0x30FE or >= 0x31F0 and <= 0x31FF => CharClass.CloseWide,
                _ => CharClass.Ideograph,
            };
        }

        return c switch
        {
            <= 0xA4CF or >= 0xAC00 and <= 0xD7A3 or >= 0xF900 and <= 0xFAFF => CharClass.Ideograph,
            0xFEFF => CharClass.Glue,
            0xFF08 or 0xFF3B or 0xFF5B or 0xFF5F or 0xFF62 => CharClass.OpenWide,
            0xFF01 or 0xFF05 or 0xFF09 or 0xFF0C or 0xFF0E or 0xFF1A or 0xFF1B or 0xFF1F or 0xFF3D or 0xFF5D or 0xFF60 or 0xFF61 or 0xFF63 or 0xFF64 or 0xFF65 or 0xFF9E or 0xFF9F or >= 0xFF67 and <= 0xFF70 => CharClass.CloseWide,
            >= 0xFF02 and <= 0xFF9D => CharClass.Ideograph,
            >= 0x1F000 and <= 0x1FAFF or >= 0x20000 and <= 0x3FFFF => CharClass.Ideograph,
            _ => CharClass.Letter,
        };
    }
}
