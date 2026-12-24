using System;

namespace Clef.Pdf;

/// <summary>Pages and margins for <see cref="PdfFlow"/>.</summary>
public sealed class PdfFlowOptions
{
    /// <summary>The width of a page in points. A4 at first.</summary>
    public float PageWidth { get; set; } = 595;

    /// <summary>The height of a page in points. A4 at first.</summary>
    public float PageHeight { get; set; } = 842;

    /// <summary>The left margin.</summary>
    public float MarginLeft { get; set; } = 50;

    /// <summary>The top margin.</summary>
    public float MarginTop { get; set; } = 50;

    /// <summary>The right margin.</summary>
    public float MarginRight { get; set; } = 50;

    /// <summary>The bottom margin.</summary>
    public float MarginBottom { get; set; } = 50;

    /// <summary>Sets all four margins.</summary>
    public float Margin
    {
        set => MarginLeft = MarginTop = MarginRight = MarginBottom = value;
    }

    /// <summary>Called with each new page and its number, from 1, before anything else is drawn on it: for what is in the margins or below the text. It cannot start another page.</summary>
    public Action<PdfPage, int>? OnPageStart { get; set; }

    /// <summary>Called with each page and its number, from 1, before it is finished: for what is above the text, or needs to know what the page has. It cannot start another page.</summary>
    public Action<PdfPage, int>? OnPageEnd { get; set; }
}

/// <summary>Where the lines of a paragraph stand.</summary>
public enum PdfTextAlignment
{
    /// <summary>Where the text begins: at the left margin, or at the right one for text from right to left.</summary>
    Start = 0,

    /// <summary>At the left margin.</summary>
    Left = 1,

    /// <summary>In the middle.</summary>
    Center = 2,

    /// <summary>At the right margin.</summary>
    Right = 3,

    /// <summary>From margin to margin, with wider spaces. The last line, and those before a line break, are as with <see cref="Start"/>.</summary>
    Justify = 4,
}

/// <summary>How <see cref="PdfFlow.DrawParagraph(TextShaper, PdfFont, float, ReadOnlySpan{char}, in PdfParagraphStyle)"/> draws a text.</summary>
public readonly struct PdfParagraphStyle
{
    /// <summary>How the letters are painted.</summary>
    public PdfTextStyle Text { get; init; }

    /// <summary>Where the lines stand.</summary>
    public PdfTextAlignment Alignment { get; init; }

    /// <summary>The distance of two lines in points; 0 takes it from the font.</summary>
    public float LineHeight { get; init; }

    /// <summary>Direction, language and features of the font.</summary>
    public ShapingOptions Shaping { get; init; }

    /// <summary>A paragraph.</summary>
    /// <param name="text">How the letters are painted; a color will do.</param>
    public PdfParagraphStyle(PdfTextStyle text) : this() => Text = text;
}

/// <summary>
/// Puts blocks and paragraphs below each other and starts a new page when one is full. A small helper on top of the rest of the API; <see cref="Page"/>
/// and <see cref="Y"/> can be used for anything else in between.
/// </summary>
public sealed class PdfFlow
{
    // Sums of heights are not exact. Without this, 20 rows of 37.1 points would not fit where 20 * 37.1 does.
    private const float Tolerance = 0.01f;

    private readonly PdfWriter writer;
    private readonly Action<PdfPage, int>? onPageStart, onPageEnd;
    private readonly float pageWidth, pageHeight, top, bottom;

    private PdfPage? page;
    private PdfBlock? header;
    private float headerHeight;
    private float y;
    private bool finished;

    // A handler that needs another page would be called for that one too, without an end.
    private bool inHandler;

    /// <summary>Starts with an empty page, which exists from the first use of <see cref="Page"/> on.</summary>
    /// <param name="writer">The document. Pages that are added to it in between become part of the order.</param>
    /// <param name="options">Page size and margins. Read now; later changes have no effect.</param>
    public PdfFlow(PdfWriter writer, PdfFlowOptions? options = null)
    {
        Check.NotNull(writer, nameof(writer));
        options ??= new PdfFlowOptions();
        PdfWriter.CheckSize(options.PageWidth, options.PageHeight, isPdfA: false);

        if (!Check.IsFinite(options.MarginLeft, options.MarginTop, options.MarginRight, options.MarginBottom))
            Check.NotFinite();

        this.writer = writer;
        pageWidth = options.PageWidth;
        pageHeight = options.PageHeight;
        X = options.MarginLeft;
        Width = pageWidth - options.MarginLeft - options.MarginRight;
        top = options.MarginTop;
        bottom = pageHeight - options.MarginBottom;
        onPageStart = options.OnPageStart;
        onPageEnd = options.OnPageEnd;
        y = top;

        if (Width <= 0 || bottom <= top)
            throw new ArgumentException("The margins leave no room.", nameof(options));
    }

    /// <summary>The page in work.</summary>
    public PdfPage Page
    {
        get
        {
            if (page is null)
                StartPage();

            return page!;
        }
    }

    /// <summary>The number of the page in work, from 1; 0 before the first one.</summary>
    public int PageNumber { get; private set; }

    /// <summary>The left margin: where blocks and lines begin.</summary>
    public float X { get; }

    /// <summary>The room between the margins.</summary>
    public float Width { get; }

    /// <summary>Where the next thing goes. Can be changed, for example to leave a gap.</summary>
    public float Y
    {
        get => y;
        set
        {
            // A page that starts later would set it back.
            _ = Page;
            y = value;
        }
    }

    /// <summary>The room that is left on the page.</summary>
    public float Remaining => Math.Max(0, bottom - Y);

    /// <summary>The room on a new page, below the repeated header.</summary>
    public float RoomOnNewPage => bottom - top - headerHeight;

    /// <summary>
    /// Draws a block at the top of each new page from now on, such as the header row of a table. It is not drawn on the page in work; use <see cref="Place"/> for that.
    /// </summary>
    /// <param name="block">The block, or null to stop.</param>
    /// <param name="height">Its height.</param>
    public void RepeatHeader(PdfBlock? block, float height = 0)
    {
        if (block != null)
            CheckHeight(height, bottom - top);

        header = block;
        headerHeight = block is null ? 0 : height;
    }

    /// <summary>Ends the page in work and starts another one.</summary>
    public void NewPage()
    {
        EndPage();
        StartPage();
    }

    /// <summary>Starts a new page if there is less room than this.</summary>
    /// <param name="height">The room that is needed.</param>
    /// <returns>Whether there is a new page.</returns>
    /// <exception cref="ArgumentException">Not even a new page has so much room.</exception>
    public bool Need(float height)
    {
        CheckHeight(height, float.PositiveInfinity);

        // The first page also counts its handler and header.
        _ = Page;

        if (Y + height <= bottom + Tolerance)
            return false;

        CheckHeight(height, RoomOnNewPage);
        NewPage();

        if (Y + height <= bottom + Tolerance)
            return true;

        throw new ArgumentException($"{height} points are needed, and the start of a new page has left only {Remaining}.", nameof(height));
    }

    /// <summary>Puts a block on this page if it fits, else on the next one, and moves on by its height.</summary>
    /// <param name="block">Its origin goes to the left margin.</param>
    /// <param name="height">Its height.</param>
    /// <exception cref="ArgumentException">The block is higher than a page.</exception>
    public void Place(PdfBlock block, float height)
    {
        Need(height);
        Page.DrawBlock(block, X, Y);
        Y += height;
    }

    /// <summary>Breaks a text into lines and draws them, on more pages if needed. Text from right to left stands at the right margin. An empty text takes one line.</summary>
    /// <param name="shaper">Any shaper. Handlers for new pages may use the same one.</param>
    /// <param name="font">The font.</param>
    /// <param name="size">The font size in points.</param>
    /// <param name="text">The text. A line break in it begins a new line.</param>
    /// <param name="color">The color.</param>
    /// <param name="lineHeight">The distance of two lines in points; 0 takes it from the font.</param>
    public void DrawParagraph(TextShaper shaper, PdfFont font, float size, ReadOnlySpan<char> text, PdfColor color, float lineHeight = 0) =>
        DrawParagraph(shaper, font, size, text, new PdfParagraphStyle(color) { LineHeight = lineHeight });

    /// <summary>The same with a choice of alignment, direction, language, features of the font and paint.</summary>
    /// <param name="shaper">Any shaper. Handlers for new pages may use the same one.</param>
    /// <param name="font">The font.</param>
    /// <param name="size">The font size in points.</param>
    /// <param name="text">The text. A line break in it begins a new line.</param>
    /// <param name="style">How it looks.</param>
    public void DrawParagraph(TextShaper shaper, PdfFont font, float size, ReadOnlySpan<char> text, in PdfParagraphStyle style)
    {
        Check.NotNull(shaper, nameof(shaper));
        Check.NotNull(font, nameof(font));
        Check.FontSize(size);
        var metrics = font.Metrics;
        var height = style.LineHeight == 0 ? metrics.LineHeight * size : style.LineHeight;

        if ((uint)style.Alignment > (uint)PdfTextAlignment.Justify)
            throw new ArgumentOutOfRangeException(nameof(style), style.Alignment, "There is no such alignment.");

        CheckHeight(height, RoomOnNewPage);

        // A greater distance than that of the font is divided above and below the letters.
        var baseline = (height - (metrics.Descent - metrics.Ascent) * size) / 2 - metrics.Ascent * size;
        var shaped = shaper.Shape(font, text, style.Shaping);

        if (shaped.Count == 0)
        {
            Need(height);
            Y += height;
        }

        for (var next = 0; next < shaped.Count;)
        {
            var line = shaped.FitLine(next, size, Width);
            Need(height);

            // The handlers may have shaped other text.
            if (!shaped.IsCurrent)
                shaped = shaper.Shape(font, text, style.Shaping);

            if (line.End > line.Start)
            {
                var room = Width - line.Width;
                var justify = style.Alignment == PdfTextAlignment.Justify && !line.IsForced && line.Next < shaped.Count && room > 0;
                var share = style.Alignment switch
                {
                    PdfTextAlignment.Left => 0,
                    PdfTextAlignment.Center => .5f,
                    PdfTextAlignment.Right => 1,
                    _ => shaped.IsRightToLeft ? 1 : 0f,
                };

                if (justify && shaped.Run.CountSpaces(line.Start, line.End) > 0)
                    page!.DrawJustified(shaped, line, size, X, Y + baseline, Width, style.Text);
                else if (style.Text.IsColor)
                    page!.DrawGlyphs(shaped, line, size, X + room * share, Y + baseline, style.Text.Fill.Color);
                else
                    page!.DrawGlyphs(shaped, line, size, X + room * share, Y + baseline, style.Text);
            }

            Y += height;
            next = line.Next;
        }
    }

    /// <summary>Finishes the last page. Call it before <see cref="PdfWriter.Finish"/>.</summary>
    public void Finish()
    {
        EndPage();
        finished = true;
    }

    private static void CheckHeight(float height, float room)
    {
        if (!(height >= 0))
            throw new ArgumentOutOfRangeException(nameof(height), height, "A height is not negative.");

        if (height > room + Tolerance)
            throw new ArgumentException($"{height} points are needed, and a new page has room for {room}.", nameof(height));
    }

    private void StartPage()
    {
        if (finished)
            throw new InvalidOperationException("The flow is finished.");

        page = writer.BeginPage(pageWidth, pageHeight);
        PageNumber++;
        y = top;
        Call(onPageStart);

        if (header != null)
        {
            page.DrawBlock(header, X, Y);
            Y += headerHeight;
        }
    }

    private void EndPage()
    {
        if (inHandler)
            throw new InvalidOperationException("OnPageStart and OnPageEnd cannot start or finish a page: what they draw must fit on theirs.");

        if (page is null)
            return;

        Call(onPageEnd);
        page.Finish();
        page = null;
    }

    private void Call(Action<PdfPage, int>? handler)
    {
        if (handler is null)
            return;

        inHandler = true;

        try
        {
            handler(page!, PageNumber);
        }
        finally
        {
            inHandler = false;
        }
    }
}
