using System;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Threading;
using Clef.Pdf.Native;

namespace Clef.Pdf;

public abstract unsafe partial class PdfCanvas
{
    private const int GlyphLength = 16;
    private const int GlyphsHead = 36;
    private const int TextHead = 64;

    // The document looks a font up in a list; most pages take turns between two.
    private PdfFont? font1, font2;
    private uint number1, number2;

    /// <summary>
    /// Draws a text on one line; tabs and line breaks are shown as spaces. <see cref="TextShaper"/> also gives its width, and breaks it into lines.
    /// </summary>
    /// <param name="font">The font.</param>
    /// <param name="size">The font size in points.</param>
    /// <param name="x">The left end of the text, also when it runs from right to left.</param>
    /// <param name="y">The baseline.</param>
    /// <param name="text">The text.</param>
    /// <param name="color">The color.</param>
    public void DrawText(PdfFont font, float size, float x, float y, ReadOnlySpan<char> text, PdfColor color)
    {
        CheckText(font, size, x, y);

        if (text.IsEmpty)
            return;

        var r = Enter();

        try
        {
            var run = new GlyphRun(r.Shaper.Shape(font, text, default), text);
            AddRun(r, font, run, 0, run.Count, size, x, y, color, hasHyphen: false);
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Draws a line of a shaped text, with the hyphen when the line ends at a soft hyphen.</summary>
    /// <param name="text">The text.</param>
    /// <param name="line">From <see cref="ShapedText.FitLine"/> of this text.</param>
    /// <param name="size">The font size in points.</param>
    /// <param name="x">The left end, also when the text runs from right to left.</param>
    /// <param name="y">The baseline.</param>
    /// <param name="color">The color.</param>
    public void DrawGlyphs(in ShapedText text, in LineBreak line, float size, float x, float y, PdfColor color) =>
        AddShaped(text, line.Start, line.End, size, x, y, color, line.HasHyphen);

    /// <summary>The same with a gradient, an outline or another change of the letters.</summary>
    /// <param name="text">The text.</param>
    /// <param name="line">From <see cref="ShapedText.FitLine"/> of this text.</param>
    /// <param name="size">The font size in points.</param>
    /// <param name="x">The left end, also when the text runs from right to left.</param>
    /// <param name="y">The baseline.</param>
    /// <param name="style">How the letters are painted.</param>
    public void DrawGlyphs(in ShapedText text, in LineBreak line, float size, float x, float y, in PdfTextStyle style) =>
        AddShaped(text, line.Start, line.End, size, x, y, style, line.HasHyphen, 0);

    /// <summary>Draws a line of a shaped text with wider spaces, so that it fills a width. A line without spaces stays as it is.</summary>
    /// <param name="text">The text.</param>
    /// <param name="line">From <see cref="ShapedText.FitLine"/> of this text.</param>
    /// <param name="size">The font size in points.</param>
    /// <param name="x">The left end, also when the text runs from right to left.</param>
    /// <param name="y">The baseline.</param>
    /// <param name="width">The width in points. Less than that of the line makes the spaces narrower.</param>
    /// <param name="style">How the letters are painted.</param>
    public void DrawJustified(in ShapedText text, in LineBreak line, float size, float x, float y, float width, in PdfTextStyle style)
    {
        if (!Check.IsFinite(width))
            Check.NotFinite();

        AddShaped(text, line.Start, line.End, size, x, y, style, line.HasHyphen, (double)width - line.Width);
    }

    /// <summary>Draws a part of a shaped text.</summary>
    /// <param name="text">The text.</param>
    /// <param name="start">The first glyph, in reading order.</param>
    /// <param name="end">The end of the part, in reading order.</param>
    /// <param name="size">The font size in points.</param>
    /// <param name="x">The left end, also when the text runs from right to left.</param>
    /// <param name="y">The baseline.</param>
    /// <param name="color">The color.</param>
    public void DrawGlyphs(in ShapedText text, int start, int end, float size, float x, float y, PdfColor color) =>
        AddShaped(text, start, end, size, x, y, color, hasHyphen: false);

    /// <summary>Draws a part of a shaped text with a gradient, an outline or another change of the letters.</summary>
    /// <param name="text">The text.</param>
    /// <param name="start">The first glyph, in reading order.</param>
    /// <param name="end">The end of the part, in reading order.</param>
    /// <param name="size">The font size in points.</param>
    /// <param name="x">The left end, also when the text runs from right to left.</param>
    /// <param name="y">The baseline.</param>
    /// <param name="style">How the letters are painted.</param>
    public void DrawGlyphs(in ShapedText text, int start, int end, float size, float x, float y, in PdfTextStyle style) =>
        AddShaped(text, start, end, size, x, y, style, hasHyphen: false, 0);

    /// <param name="text">The text.</param>
    /// <param name="start">The first glyph.</param>
    /// <param name="end">The end of the part.</param>
    /// <param name="size">The font size.</param>
    /// <param name="x">The left end.</param>
    /// <param name="y">The baseline.</param>
    /// <param name="style">How the letters are painted.</param>
    /// <param name="hasHyphen">Whether a hyphen follows.</param>
    /// <param name="room">Points that are divided among the spaces.</param>
    private void AddShaped(in ShapedText text, int start, int end, float size, float x, float y, in PdfTextStyle style, bool hasHyphen, double room)
    {
        text.CheckRange(start, end);
        CheckText(text.Font, size, x, y);
        style.Validate();
        var r = Enter();

        try
        {
            text.Enter();

            try
            {
                AddConverted(r, text.Font, text.Run, start, end, size, x, y, style, hasHyphen, room);
            }
            finally
            {
                text.Exit();
            }
        }
        finally
        {
            Exit();
        }
    }

    private void AddShaped(in ShapedText text, int start, int end, float size, float x, float y, PdfColor color, bool hasHyphen)
    {
        text.CheckRange(start, end);
        CheckText(text.Font, size, x, y);
        var r = Enter();

        try
        {
            text.Enter();

            try
            {
                AddRun(r, text.Font, text.Run, start, end, size, x, y, color, hasHyphen);
            }
            finally
            {
                text.Exit();
            }
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Draws glyphs at places that the caller has chosen.</summary>
    /// <param name="font">The font.</param>
    /// <param name="size">The font size in points.</param>
    /// <param name="x">Added to the x of every glyph.</param>
    /// <param name="y">Added to the y of every glyph: the baseline.</param>
    /// <param name="glyphs">In reading order, so that the clusters never fall.</param>
    /// <param name="text">The text that they show, for searching and copying. May be empty.</param>
    /// <param name="style">How the letters are painted; a color will do.</param>
    public void DrawGlyphs(PdfFont font, float size, float x, float y, ReadOnlySpan<PdfGlyph> glyphs, ReadOnlySpan<char> text, in PdfTextStyle style)
    {
        CheckText(font, size, x, y);
        style.Validate();

        if (glyphs.IsEmpty)
            return;

        var r = Enter();

        try
        {
            AddPlaced(r, font, size, x, y, glyphs, text, style);
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>
    /// The same as <see cref="DrawGlyphs(PdfFont, float, float, float, ReadOnlySpan{PdfGlyph}, ReadOnlySpan{char}, in PdfTextStyle)"/>, for a caller that has no
    /// glyphs in memory yet: it writes them into the returned span.
    /// </summary>
    /// <param name="font">The font.</param>
    /// <param name="size">The font size in points.</param>
    /// <param name="x">Added to the x of every glyph.</param>
    /// <param name="y">Added to the y of every glyph: the baseline.</param>
    /// <param name="count">The number of glyphs.</param>
    /// <param name="text">The text that they show, for searching and copying. May be empty.</param>
    /// <param name="style">How the letters are painted; a color will do.</param>
    /// <returns>
    /// Room for the glyphs, all 0 at first. The next call on this canvas takes them, and throws <see cref="ArgumentException"/> when they are not usable. What is
    /// written into the span after that is lost or changes the next such span, but never anything else.
    /// </returns>
    public Span<PdfGlyph> AddGlyphs(PdfFont font, float size, float x, float y, int count, scoped ReadOnlySpan<char> text, scoped in PdfTextStyle style)
    {
        CheckText(font, size, x, y);
        style.Validate();

        if (count < 0)
            throw new ArgumentOutOfRangeException(nameof(count));

        if (count == 0)
            return default;

        var r = Enter();
        var next = Idle;

        try
        {
            var glyphs = r.Glyphs(count);
            glyphs.Clear();

            if (font.HasColorGlyphs)
            {
                text.CopyTo(r.Text(text.Length));
                r.Open = new Recording.OpenGlyphs { IsLate = true, RecordAt = r.Length, Count = count, TextLength = text.Length, Font = font, Size = size, X = x, Y = y, Style = style };
            }
            else
            {
                r.Open = AddHeads(r, font, size, x, y, count, text, style);
            }

            if (r.Open.Count > 0)
                next = GlyphsOpen;

            return glyphs;
        }
        finally
        {
            Volatile.Write(ref state, next);
        }
    }

    /// <summary>Takes the glyphs of <see cref="AddGlyphs"/> into the recording.</summary>
    private void CloseGlyphs(Recording r, bool keep)
    {
        var open = r.Open;
        r.Open = default;

        if (!keep)
            r.Cut(open.RecordAt);
        else if (open.IsLate)
            AddPlaced(r, open.Font, open.Size, open.X, open.Y, r.Glyphs(open.Count), r.Text(open.TextLength), open.Style);
        else
            WriteGlyphs(r, open, r.Glyphs(open.Count));
    }

    // ---- Placed glyphs ----

    private void AddPlaced(Recording r, PdfFont font, float size, float x, float y, ReadOnlySpan<PdfGlyph> glyphs, ReadOnlySpan<char> text, in PdfTextStyle style)
    {
        if (font.HasColorGlyphs && font.HasColorGlyph(glyphs))
        {
            AddColored(r, font, size, x, y, glyphs, text, style);
            return;
        }

        var open = AddHeads(r, font, size, x, y, glyphs.Length, text, style);

        if (open.Count > 0)
            WriteGlyphs(r, open, glyphs);
    }

    /// <summary>
    /// Text with glyphs that have colors of their own, such as emoji. Those are drawn as shapes or pictures, over text that is not seen, so that it can be
    /// searched and copied.
    /// </summary>
    private void AddColored(Recording r, PdfFont font, float size, float x, float y, ReadOnlySpan<PdfGlyph> glyphs, ReadOnlySpan<char> text, in PdfTextStyle style)
    {
        CheckGlyphs(font, glyphs, text.Length);
        var color = style.Fill.Gradient is null ? style.Fill.Color : PdfColor.Black.WithOpacity(style.Fill.Color.A / 255f);
        var hidden = new PdfTextStyle(PdfColor.Transparent);
        var (mark, _) = r.Mark();

        try
        {
            for (int start = 0, end; start < glyphs.Length; start = end)
            {
                var colored = font.IsColorGlyph(glyphs[start].Id);
                end = start + 1;

                while (end < glyphs.Length && font.IsColorGlyph(glyphs[end].Id) == colored)
                    end++;

                // When glyphs of the same characters are on both sides, both have the text.
                var from = start == 0 ? 0 : glyphs[start].Cluster;
                var to = end < glyphs.Length ? Math.Min(text.Length, Math.Max(glyphs[end].Cluster, glyphs[end - 1].Cluster + 1)) : text.Length;
                var part = glyphs.Slice(start, end - start);
                var open = AddHeads(r, font, size, x, y, part.Length, text.Slice(from, to - from), colored ? hidden : style);

                if (open.Count > 0)
                    WriteGlyphs(r, open, part, from);

                if (!colored)
                    continue;

                foreach (var glyph in part)
                {
                    var place = new Matrix3x2(size * (style.ScaleX == 0 ? 1 : style.ScaleX), 0, size * style.Skew, size, x + glyph.X, y + glyph.Y) * r.Current;

                    if (!Check.IsFinite(place))
                        Check.NotFinite();

                    Document.AddColorGlyph(r, font, glyph.Id, color, place);
                }
            }
        }
        catch
        {
            r.RollBack(mark);
            throw;
        }
        finally
        {
            r.Forget(mark);
        }
    }

    /// <summary>As <see cref="WriteGlyphs"/>, before anything is written.</summary>
    private void CheckGlyphs(PdfFont font, ReadOnlySpan<PdfGlyph> glyphs, int textLength)
    {
        var last = 0;

        foreach (var glyph in glyphs)
        {
            if (glyph.Id >= (uint)font.GlyphCount || glyph.Cluster < last || glyph.Cluster > Math.Max(0, textLength - 1) || !Check.IsFinite(glyph.X, glyph.Y))
                throw new ArgumentException("A glyph has an id that the font does not have, a cluster that is outside of the text or falls, or a place that is not a number.");

            if (glyph.Id == 0 && Document.IsPdfA)
                ThrowMissing(font, default);

            last = glyph.Cluster;
        }
    }

    /// <summary>Adds records without their glyphs: two if the edges of the letters have another color. None if nothing is painted.</summary>
    private Recording.OpenGlyphs AddHeads(Recording r, PdfFont font, float size, float x, float y, int count, ReadOnlySpan<char> text, in PdfTextStyle style)
    {
        var number = NumberOf(font);
        var tail = Check.Length((long)GlyphLength * count + 2L * text.Length + 2 + TextHead) - 2 - TextHead + 2 * (text.Length & 1);
        var fillGradient = r.Number(style.Fill.Gradient);
        var lineGradient = r.Number(style.Outline.Fill.Gradient);

        // The records may be cut off again, but not their matrix, which the state counts as written.
        r.Settle();
        var open = new Recording.OpenGlyphs { RecordAt = r.Length, Count = count, TextLength = text.Length, Font = font };

        if (style.IsPlain)
        {
            var body = r.Add(Op.Glyphs, GlyphsHead + tail);
            WriteHead(body, number, size, x, y, style.Fill.Color, style.Skew, style.BoldWidth, count, text.Length);
            WriteText(body + GlyphsHead + GlyphLength * count, text);
            open.GlyphsAt = (int)(body - r.Start) + GlyphsHead;
            return open;
        }

        try
        {
            var together = style.Outline.IsSet && style.Fill.IsSet && style.Fill.SamePaint(style.Outline.Fill);

            if (style.Fill.IsSet)
                open.GlyphsAt = Add(style.Fill, fillGradient, text, style, fill: true, line: together);

            if (style.Outline.IsSet && !together)
            {
                var at = Add(style.Outline.Fill, lineGradient, text, style, fill: false, line: true);

                if (open.GlyphsAt == 0)
                    open.GlyphsAt = at;
                else
                    open.SecondAt = at;
            }
        }
        catch
        {
            r.Cut(open.RecordAt);
            throw;
        }

        return open.GlyphsAt == 0 ? default : open;

        int Add(in PdfFill paint, uint gradient, ReadOnlySpan<char> text, in PdfTextStyle style, bool fill, bool line)
        {
            var body = r.Add(Op.Text, TextHead + tail);
            var integers = (uint*)body;
            var numbers = (float*)body;
            WritePaint(integers, paint, gradient);
            integers[3] = (fill ? 1u : 0) | (line ? 2u : 0);
            numbers[4] = line ? style.Outline.Width : 0;
            numbers[5] = line ? style.Outline.EffectiveMiterLimit : 4;
            integers[6] = line ? (uint)style.Outline.Join : 0;
            integers[7] = number;
            numbers[8] = size;
            numbers[9] = x;
            numbers[10] = y;
            numbers[11] = style.ScaleX == 0 ? 1 : style.ScaleX;
            numbers[12] = style.Skew;
            numbers[13] = fill ? style.BoldWidth : 0;
            integers[14] = (uint)count;
            integers[15] = (uint)text.Length;
            WriteText(body + TextHead + GlyphLength * count, text);
            return (int)(body - r.Start) + TextHead;
        }
    }

    /// <summary>Checks the glyphs while it copies them. If one is not usable, the records go away.</summary>
    private void WriteGlyphs(Recording r, in Recording.OpenGlyphs open, ReadOnlySpan<PdfGlyph> glyphs, int firstCluster = 0)
    {
        var to = (PdfGlyph*)(r.Start + open.GlyphsAt);
        var last = 0;
        var highest = Math.Max(0, open.TextLength - 1);
        var notFinite = 0f;
        var bad = false;
        uint lowestId = uint.MaxValue, highestId = 0;

        foreach (var glyph in glyphs)
        {
            var cluster = glyph.Cluster - firstCluster;
            *to++ = new PdfGlyph(glyph.Id, glyph.X, glyph.Y, cluster);
            notFinite += glyph.X * 0f + glyph.Y * 0f;
            bad |= cluster < last || cluster > highest;
            last = cluster;
            lowestId = Math.Min(lowestId, glyph.Id);
            highestId = Math.Max(highestId, glyph.Id);
        }

        if (bad || notFinite != 0 || highestId >= (uint)open.Font.GlyphCount || lowestId == 0 && Document.IsPdfA)
        {
            r.Cut(open.RecordAt);

            if (lowestId == 0 && Document.IsPdfA)
                ThrowMissing(open.Font, default);

            throw new ArgumentException(
                highestId >= (uint)open.Font.GlyphCount ? $"The font has no glyph {highestId}." :
                bad ? "The clusters of glyphs never fall, and are smaller than the length of the text." : "The place of a glyph is not a number, or infinite.");
        }

        if (open.SecondAt != 0)
            Buffer.MemoryCopy(r.Start + open.GlyphsAt, r.Start + open.SecondAt, GlyphLength * (long)open.Count, GlyphLength * (long)open.Count);
    }

    [DoesNotReturn]
    private static void ThrowMissing(PdfFont font, ReadOnlySpan<char> text)
    {
        var name = "a character";

        for (var i = 0; i < text.Length; i++)
        {
            var codepoint = char.IsSurrogatePair(text[i], i + 1 < text.Length ? text[i + 1] : '\0') ? char.ConvertToUtf32(text[i], text[++i]) : text[i];

            if (font.GetGlyph(codepoint) == 0)
            {
                name = $"U+{codepoint:X4}";
                break;
            }
        }

        throw new PdfException(PdfError.NotSupported, $"The font {font} has no glyph for {name}. PDF/A does not allow text with missing glyphs.");
    }

    // ---- Shaped glyphs ----

    /// <summary>Adds a part of a shaped text in one color. The usual path, and the fastest.</summary>
    private void AddRun(Recording r, PdfFont font, in GlyphRun run, int start, int end, float size, float x, float y, PdfColor color, bool hasHyphen)
    {
        if (start == end)
            return;

        // A place in a text can be up to 2^62, so a greater size might give one that a float cannot hold.
        if (hasHyphen || run.HasBlanks || !run.Runs.IsEmpty || size > 1e19f)
        {
            AddConverted(r, font, run, start, end, size, x, y, color, hasHyphen);
            return;
        }

        var text = TextOf(run, start, end, out var textStart);
        var count = end - start;
        var number = NumberOf(font);
        var body = r.Add(Op.Glyphs, Check.Length(GlyphsHead + (long)GlyphLength * count + 2L * (text.Length + (text.Length & 1))));
        WriteHead(body, number, size, x, y, color, 0, 0, count, text.Length);
        WriteText(body + GlyphsHead + GlyphLength * count, text);

        var to = (PdfGlyph*)(body + GlyphsHead);
        var step = run.IsReversed ? -1 : 1;
        var from = run.At(start);
        var scale = (double)size / font.ShapingScale;
        var space = font.SpaceGlyph;
        var pen = run.IsReversed ? run.GetAdvance(start, end) : 0;
        uint lowestId = uint.MaxValue, highestId = 0;
        var invisible = false;

        for (var i = 0; i < count; i++, from += step, to++)
        {
            var id = from->Id;
            var advance = from->XAdvance;
            lowestId = Math.Min(lowestId, id);
            highestId = Math.Max(highestId, id);
            invisible |= (id ^ space | (uint)advance) == 0;

            if (step < 0)
                pen -= advance;

            *to = new PdfGlyph(id, (float)((pen + from->XOffset) * scale), (float)(from->YOffset * -scale), from->Cluster - textStart);

            if (step > 0)
                pen += advance;
        }

        if (invisible || font.HasColorGlyphs || highestId >= (uint)font.GlyphCount || lowestId == 0 && Document.IsPdfA)
        {
            r.Cut((int)(body - r.Start) - Recording.HeadLength);
            AddConverted(r, font, run, start, end, size, x, y, color, hasHyphen: false);
        }
    }

    /// <summary>The characters that a part of a text shows.</summary>
    private static ReadOnlySpan<char> TextOf(in GlyphRun run, int start, int end, out int textStart)
    {
        textStart = start == 0 ? 0 : run.TextAt(start);

        // When the part ends inside of a cluster, both sides have its text.
        var textEnd = Math.Max(run.TextAt(end), run.TextAt(end - 1) + 1);
        return run.Text.Slice(textStart, textEnd - textStart);
    }

    /// <summary>
    /// The same for everything unusual: other paints, a hyphen at the end, words of both directions, characters that are not seen, glyphs that do not exist. Characters that
    /// are not seen, such as soft hyphens, are left out: HarfBuzz shows them as an empty space glyph, and then copied text would have them for spaces.
    /// </summary>
    private void AddConverted(Recording r, PdfFont font, in GlyphRun run, int start, int end, float size, float x, float y, in PdfTextStyle style, bool hasHyphen, double room = 0)
    {
        if (start == end)
            return;

        var text = TextOf(run, start, end, out var textStart);
        var glyphs = r.Glyphs(end - start + 1);
        var characters = r.Text(text.Length + 1);
        var (count, length) = (0, 0);
        var scale = (double)size / font.ShapingScale;
        var space = 0.0;

        if (room != 0 && run.CountSpaces(start, end) is > 0 and var spaces)
            space = room / scale / spaces;

        var pieces = run.Arrange(start, end, hasHyphen ? font.HyphenAdvance : 0, space, ref r.Pieces);

        foreach (ref readonly var piece in pieces)
        {
            var pen = piece.IsRightToLeft ? piece.Left + piece.Width : piece.Left;

            for (int i = piece.Start, next; i < piece.End; i = next)
            {
                var cluster = run.TextAt(i);
                next = i + 1;

                while (next < piece.End && run.TextAt(next) == cluster)
                    next++;

                var from = i == start ? 0 : cluster - textStart;
                var to = next < end ? run.TextAt(next) - textStart : text.Length;

                if (next == i + 1 && run.At(i)->XAdvance == 0 && run.At(i)->Id == font.SpaceGlyph && IsInvisible(text[from]))
                    continue;

                var gap = space != 0 && GlyphRun.IsWordSpace(text[from]) ? space : 0;

                if (piece.IsRightToLeft)
                    pen -= gap;

                for (var k = i; k < next; k++)
                {
                    var glyph = run.At(k);
                    var id = glyph->Id < (uint)font.GlyphCount ? glyph->Id : 0;

                    if (id == 0 && Document.IsPdfA)
                        ThrowMissing(font, text.Slice(from, to - from));

                    if (piece.IsRightToLeft)
                        pen -= glyph->XAdvance;

                    glyphs[count++] = new PdfGlyph(id, (float)((pen + glyph->XOffset) * scale), (float)(glyph->YOffset * -scale), length);

                    if (!piece.IsRightToLeft)
                        pen += glyph->XAdvance;
                }

                if (!piece.IsRightToLeft)
                    pen += gap;

                foreach (var c in text.Slice(from, to - from))
                    characters[length++] = run.HasBlanks && RunShaper.IsBlank(c) ? ' ' : c;
            }
        }

        if (hasHyphen && font.HyphenGlyph != 0)
        {
            var last = pieces[pieces.Length - 1];
            glyphs[count++] = new PdfGlyph(font.HyphenGlyph, (float)((last.IsRightToLeft ? last.Left : last.Left + last.Width - font.HyphenAdvance) * scale), 0, length);
            characters[length++] = '-';
        }

        if (count > 0)
            AddPlaced(r, font, size, x, y, glyphs.Slice(0, count), characters.Slice(0, length), style);
    }

    /// <summary>The characters that Unicode calls "default ignorable", without rare ones.</summary>
    private static bool IsInvisible(char c) =>
        c is '\u00AD' or '\u034F' or '\u061C' or >= '\u180B' and <= '\u180F' or >= '\u200B' and <= '\u200F' or >= '\u202A' and <= '\u202E'
            or >= '\u2060' and <= '\u206F' or >= '\uFE00' and <= '\uFE0F' or '\uFEFF' or '\uDB40';

    // ---- Parts of records ----

    private static void CheckText(PdfFont font, float size, float x, float y)
    {
        Check.NotNull(font, nameof(font));
        Check.FontSize(size);

        if (!Check.IsFinite(x, y))
            Check.NotFinite();
    }

    private uint NumberOf(PdfFont font)
    {
        if (ReferenceEquals(font, font1))
            return number1;

        if (ReferenceEquals(font, font2))
            return number2;

        var number = Document.NumberOf(font);
        (font2, number2) = (font1, number1);
        (font1, number1) = (font, number);
        return number;
    }

    /// <summary>clefw_op_glyphs</summary>
    private static void WriteHead(byte* body, uint font, float size, float x, float y, PdfColor color, float skew, float boldWidth, int count, int textLength)
    {
        var integers = (uint*)body;
        var numbers = (float*)body;
        integers[0] = font;
        numbers[1] = size;
        numbers[2] = x;
        numbers[3] = y;
        integers[4] = color.Value;
        numbers[5] = skew;
        numbers[6] = boldWidth;
        integers[7] = (uint)count;
        integers[8] = (uint)textLength;
    }

    /// <summary>clefw_paint</summary>
    private static void WritePaint(uint* body, in PdfFill paint, uint gradient)
    {
        body[0] = paint.Color.Value;
        body[1] = gradient;
        body[2] = (uint)paint.Blend;
    }

    private static void WriteText(byte* body, ReadOnlySpan<char> text)
    {
        text.CopyTo(new Span<char>(body, text.Length));

        if ((text.Length & 1) != 0)
            ((char*)body)[text.Length] = '\0';
    }
}
