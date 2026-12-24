using System;
using System.Collections.Generic;
using System.Numerics;
using Clef.Pdf.Native;

namespace Clef.Pdf;

/// <summary>
/// What a <see cref="PdfWriter"/> or <see cref="PageRenderer"/> shares with its pages and blocks: numbers for fonts and images, the pool of
/// recordings. Its methods may be called from several threads, except the Resolve methods, which call the engine.
/// </summary>
internal sealed class Document
{
    /// <summary>An image number with this bit is an index into <see cref="lateImages"/>.</summary>
    public const uint LateImage = 0x80000000;

    /// <summary>CLEFW_MAX_TEMPLATES</summary>
    private const int MaxTemplates = 8;

    private sealed class FontSlot(PdfFont font) : IDisposable
    {
        public readonly PdfFont Font = font;
        public readonly FaceHandle Face = font.Face;
        public readonly HandleUse Use = new(font.Face);

        /// <summary>The engine's number, or 0.</summary>
        public uint Id;

        public void Dispose() => Use.Dispose();
    }

    private readonly object gate = new();
    private readonly List<FontSlot> fonts = [];

    /// <summary>Null where one was removed.</summary>
    private readonly List<ImageSource?> lateImages = [];

    // Glyphs with colors of their own. Also the lock for both.
    private readonly Dictionary<(PdfFont Font, uint Glyph, PdfColor Color), Recording?> paintings = [];
    private readonly Dictionary<(PdfFont Font, uint Glyph), uint> glyphPictures = [];

    // By number, without a lock: only calls on the writer or renderer use them.
    private Template[] templates = [];
    private int templateCount;

    private struct Template
    {
        public bool IsShown, IsFilled;

        /// <summary>The most templates inside each other, from this one down, and above it.</summary>
        public int Depth, Above;

        /// <summary>Null for most.</summary>
        public List<uint>? Holds, HeldBy;
    }

    private readonly Stack<Recording> pool = new();
    private readonly int maxPooled;
    private readonly List<PdfCanvas> canvases = [];
    private volatile bool closed;

    public readonly bool IsPdfA;

    /// <summary>Where the Resolve methods add what a finished page uses. Another one for each picture.</summary>
    public Engine? Engine { get; private set; }

    /// <param name="isPdfA">Text needs all its glyphs.</param>
    /// <param name="waitingPages">So many pages may keep their recordings after they are finished.</param>
    public Document(bool isPdfA, int waitingPages = 0)
    {
        IsPdfA = isPdfA;
        maxPooled = 32 + waitingPages;
    }

    // ---- Canvases and their memory ----

    /// <summary>Gives a new canvas its recording. From then on it is closed with the document, from any thread.</summary>
    public void Open(PdfCanvas canvas)
    {
        lock (gate)
        {
            if (closed)
                throw new ObjectDisposedException(null, "The document is finished or disposed.");

            canvas.Take(pool.Count > 0 ? pool.Pop() : new Recording());
            canvas.IndexInDocument = canvases.Count;
            canvases.Add(canvas);
        }
    }

    public void Close(PdfCanvas canvas)
    {
        lock (gate)
        {
            if (closed)
                return;

            var last = canvases[canvases.Count - 1];
            canvases[canvas.IndexInDocument] = last;
            last.IndexInDocument = canvas.IndexInDocument;
            canvases.RemoveAt(canvases.Count - 1);
        }
    }

    /// <summary>Takes back a recording that nobody uses any more, from any thread.</summary>
    public void Return(Recording recording)
    {
        recording.Reset();

        lock (gate)
        {
            if (!closed && pool.Count < maxPooled)
            {
                pool.Push(recording);
                return;
            }
        }

        recording.Dispose();
    }

    /// <summary>Frees everything, and closes pages and blocks that are still open.</summary>
    public void Close()
    {
        lock (gate)
        {
            if (closed)
                return;

            closed = true;
        }

        // Nobody else gets here, and no list changes any more.
        foreach (var canvas in canvases)
            canvas.CloseWithDocument();

        foreach (var recording in pool)
            recording.Dispose();

        foreach (var font in fonts)
            font.Dispose();

        foreach (var image in lateImages)
            image?.Dispose();

        lock (paintings)
        {
            foreach (var painting in paintings.Values)
                painting?.Dispose();

            paintings.Clear();
            glyphPictures.Clear();
        }

        canvases.Clear();
        pool.Clear();
        SetEngine(null);
    }

    public void SetEngine(Engine? engine)
    {
        Engine?.Dispose();
        Engine = engine;

        // Other threads that draw may add to them.
        lock (gate)
        {
            foreach (var font in fonts)
                font.Id = 0;

            foreach (var image in lateImages)
            {
                if (image != null)
                    image.Id = 0;
            }
        }
    }

    // ---- Templates ----

    /// <summary>How many templates are shown and not filled.</summary>
    public int MissingTemplates { get; private set; }

    /// <summary>Returns the number of a new template, from 1. An engine must reserve them in the same order.</summary>
    public uint AddTemplate()
    {
        if (templateCount == templates.Length)
            Array.Resize(ref templates, Math.Max(4, 2 * templates.Length));

        templates[templateCount++].Depth = 1;
        return (uint)templateCount;
    }

    private ref Template TemplateAt(uint number) => ref templates[number - 1];

    public void ShowTemplate(uint number)
    {
        ref var template = ref TemplateAt(number);

        if (!template.IsShown && !template.IsFilled)
            MissingTemplates++;

        template.IsShown = true;
    }

    public void FillTemplate(uint number)
    {
        ref var template = ref TemplateAt(number);

        if (template.IsShown)
            MissingTemplates--;

        template.IsFilled = true;
    }

    /// <summary>
    /// Refuses a template that puts too many inside each other, whatever the order in which they are filled. The engine has the same rule, but its refusal would end the
    /// document.
    /// </summary>
    public void CheckNesting(uint number, Recording content)
    {
        if (content.HighestTemplate == 0)
            return;

        var holds = new List<uint>();
        content.ListTemplates(holds);
        var depth = 1;

        foreach (var x in holds)
            depth = Math.Max(depth, 1 + TemplateAt(x).Depth);

        var above = TemplateAt(number).Above;

        if (above + depth > MaxTemplates)
            throw new InvalidOperationException($"More than {MaxTemplates} templates would be inside each other.");

        TemplateAt(number).Holds = holds;

        foreach (var x in holds)
        {
            (TemplateAt(x).HeldBy ??= []).Add(number);
            Sink(x, above + 1);
        }

        Rise(number, depth);
    }

    // Each number rises at most 8 times, so all calls together stay few.
    private void Sink(uint number, int above)
    {
        if (above <= TemplateAt(number).Above)
            return;

        TemplateAt(number).Above = above;

        foreach (var x in TemplateAt(number).Holds ?? [])
            Sink(x, above + 1);
    }

    private void Rise(uint number, int depth)
    {
        if (depth <= TemplateAt(number).Depth)
            return;

        TemplateAt(number).Depth = depth;

        foreach (var x in TemplateAt(number).HeldBy ?? [])
            Rise(x, depth + 1);
    }

    // ---- Fonts ----

    /// <summary>The document's number of a font, from 1.</summary>
    public uint NumberOf(PdfFont font)
    {
        lock (gate)
        {
            for (var i = fonts.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(fonts[i].Font, font))
                    return (uint)i + 1;
            }

            if (closed)
                throw new ObjectDisposedException(null, "The document is finished or disposed.");

            // A document that has used the font goes on with it.
            _ = font.Face;

            if (font.IsChecked)
            {
                font.CheckEmbedding();
                fonts.Add(new FontSlot(font));
                return (uint)fonts.Count;
            }
        }

        // Without the lock, because it takes some time.
        font.CheckEmbedding();
        return NumberOf(font);
    }

    /// <summary>The engine's number for that of the document.</summary>
    public uint ResolveFont(uint number)
    {
        FontSlot slot;

        lock (gate)
            slot = fonts[(int)number - 1];

        if (slot.Id == 0)
            slot.Id = Engine!.AddFont(slot.Face, slot.Font.HasColorGlyphs);

        return slot.Id;
    }

    /// <summary>Adds the fonts of recordings to the engine, with no other glyphs than those that they show. For pictures: a font can be much larger than all else.</summary>
    public void AddUsedGlyphs(List<Recording> recordings)
    {
        var used = new Dictionary<uint, HashSet<uint>>();

        foreach (var recording in recordings)
            recording.ListGlyphs(used);

        foreach (var pair in used)
        {
            FontSlot slot;

            lock (gate)
                slot = fonts[(int)pair.Key - 1];

            slot.Id = Engine!.AddFont(slot.Face, slot.Font.HasColorGlyphs, [.. pair.Value]);
        }
    }

    /// <summary>Draws a glyph in its own colors. Not made again when it comes a second time.</summary>
    /// <param name="recording">The caller has it for itself.</param>
    /// <param name="font">The font.</param>
    /// <param name="glyph">The glyph.</param>
    /// <param name="color">Of the text: for the parts that have no color of their own, and its opacity for all.</param>
    /// <param name="matrix">From em to the page.</param>
    public void AddColorGlyph(Recording recording, PdfFont font, uint glyph, PdfColor color, in Matrix3x2 matrix)
    {
        lock (paintings)
        {
            if (closed)
                throw new ObjectDisposedException(null, "The document is finished or disposed.");

            if (!paintings.TryGetValue((font, glyph, color), out var painting))
            {
                painting = Paint(font, glyph, color);
                paintings.Add((font, glyph, color), painting);
            }

            if (painting != null)
                recording.Append(painting, matrix);
        }
    }

    private unsafe Recording? Paint(PdfFont font, uint glyph, PdfColor color)
    {
        using var buffer = BufferHandle.Create();
        NativeError.Check(NativeMethods.clefw_face_paint(font.Face, buffer, glyph, color.Value, 0, out var painted));

        if (painted.Length == 0)
            return null;

        var image = 0u;

        if (painted.Image != null && !glyphPictures.TryGetValue((font, glyph), out image))
        {
            var file = new ReadOnlySpan<byte>(painted.Image, Check.Length(painted.ImageLength));
            image = AddLate(ImageSource.OfFile(file, default));
            glyphPictures.Add((font, glyph), image);
        }

        var recording = new Recording(Check.Length(painted.Length));

        try
        {
            recording.AddPainting(painted.Records, (int)painted.Length, image);
            return recording;
        }
        catch
        {
            recording.Dispose();
            throw;
        }
    }

    // ---- Images that the engine gets when a finished page uses them ----

    public uint AddLate(ImageSource source)
    {
        lock (gate)
        {
            if (closed)
            {
                source.Dispose();
                throw new ObjectDisposedException(null, "The document is finished or disposed.");
            }

            lateImages.Add(source);
            return LateImage | (uint)lateImages.Count - 1;
        }
    }

    /// <summary>Frees its memory. The number is not used again.</summary>
    public void RemoveLate(uint number)
    {
        ImageSource? source;

        lock (gate)
        {
            source = lateImages[(int)(number & ~LateImage)];
            lateImages[(int)(number & ~LateImage)] = null;
        }

        source?.Dispose();
    }

    /// <summary>The engine's number for that of the document.</summary>
    public uint ResolveImage(uint number)
    {
        if ((number & LateImage) == 0)
            return number;

        ImageSource? source;

        lock (gate)
            source = lateImages[(int)(number & ~LateImage)];

        if (source is null)
            throw new InvalidOperationException("The page shows an image that was removed.");

        if (source.Id == 0)
            source.Id = source.AddTo(Engine!);

        return source.Id;
    }
}
