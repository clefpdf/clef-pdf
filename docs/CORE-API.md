# Clef.Pdf: the .NET API

Our own API for making PDF files: pages, text, shapes, images, fonts. It has no layout engine and knows no other product. APIs that look like other
libraries are adapters in packages of their own (`Clef.Pdf.Adapters.*`) and use only what is public here.

Goals, in this order: correct files, speed, a small API that is hard to use wrongly.

## Rules

1. **No managed allocation per drawing call.** Per page one small object is allowed. Tests check it with `GC.GetAllocatedBytesForCurrentThread`.
2. **No managed copies.** Input is `ReadOnlySpan<T>` (strings convert by themselves). Recordings are in native memory, taken from a pool of the writer. Output
   is handed out as spans of the engine's memory. One copy into the engine's own memory stays, because the engine is a sandbox; a JPEG file that stays as it is does
   not even need that one (see "Images"). A page that another thread turns into PDF is copied once more, into the memory of its recording.
3. **One native call per page and per shaped text**, never per glyph or shape.
4. **Fonts are shared.** No document copies a font file: the engine gets the few tables that it reads for pages, and at the end the library makes the subset from the
   shared face.
5. **Misuse gives an exception, never damaged memory:** use after the end, from two threads, of parts of another document, not a number, out of order.
   A page or block that was handed in stays unusable forever; its memory may serve another page, its object may not. Whatever a page cannot take is refused
   by the call that draws it, not by a later one that ends the document. The library gives out numbers for its objects and never the same one twice, so a late call
   gets an error and not the memory of something else.
6. Units are points, origin top left, y down, `float`. Colors are not premultiplied.
7. `net8.0` and `net10.0` (`LibraryImport`, no reflection, trimming and AOT without warnings) and `netstandard2.0` (`DllImport`, made of the same list when it is
   built; System.Memory, System.Numerics.Vectors). The same public API, except overloads that need types netstandard2.0 does not have.
8. What only one adapter wants does not come in here: rounded page sizes, the fallback fonts of a system, rules for images. But an adapter needs nothing else than
   this API: no other package calls the native library, and `Clef.Pdf` is the only one that ships it. So its zip files and its work on pixels are here too.

## Example

```csharp
using var font = PdfFont.Open(File.ReadAllBytes("Inter.ttf"));   // any number of documents and threads

using var pdf = new PdfWriter(stream);
var total = pdf.CreateTemplate();                                 // filled later

var page = pdf.BeginPage(595, 842);
page.FillRectangle(50, 50, 200, 20, PdfColor.FromRgb(230, 230, 230));
page.DrawText(font, 12, 50, 100, "Hello", PdfColor.Black);
page.DrawTemplate(total, 540, 820);
page.Finish();

total.Content.DrawText(font, 9, 0, 0, "of 1", PdfColor.Black);
total.Finish();
pdf.Finish();
```

## Types

The exact list is `tests/Clef.Pdf.Tests/PublicApi.txt`; a test compares it. Where this differs from the first draft, "Decisions" below says why.

```csharp
namespace Clef.Pdf;

public sealed class PdfException : Exception { public PdfError Error { get; } }
public enum PdfError { Internal, InvalidData, OutOfMemory, TooLarge, NotSupported, PlatformNotSupported }
// Wrong use: ArgumentException, InvalidOperationException, ObjectDisposedException.

public readonly struct PdfColor : IEquatable<PdfColor>   // 4 bytes, layout of the page stream
{
    public static PdfColor FromRgb(byte r, byte g, byte b); public static PdfColor FromRgba(byte r, byte g, byte b, byte a);
    public static PdfColor Parse(ReadOnlySpan<char> hex); public static bool TryParse(...); // #RGB #RRGGBB #AARRGGBB
    public PdfColor WithOpacity(float opacity); public static PdfColor Black, White, Transparent { get; }
}
public readonly struct PdfRect { public float X, Y, Width, Height; ... }          // points use System.Numerics.Vector2, transforms Matrix3x2

// ---- Fonts and text ----
public sealed class PdfFont : IDisposable                 // never changes; all threads
{
    public static PdfFont Open(ReadOnlySpan<byte> file, int faceIndex = 0, int shapingScale = 0);   // 0: units per em
    public static int CountFaces(ReadOnlySpan<byte> file);
    public string FamilyName { get; } public string StyleName { get; } public int Weight { get; } public int Width { get; } public PdfFontSlant Slant { get; }
    public int UnitsPerEm { get; } public int GlyphCount { get; } public bool HasColorGlyphs { get; }
    public PdfFontMetrics Metrics { get; }                // in em, y down
    public PdfLineMetrics GetMetrics(float size);         // for text of one size; what the font does not say is measured or estimated
    public uint GetGlyph(int codepoint); public void GetGlyphs(ReadOnlySpan<int> codepoints, Span<uint> glyphs);
    public float GetAdvance(uint glyph);
    public bool HasColorGlyph(uint glyph);
    public void GetOutline(uint glyph, PdfPath path);     // em, y down; replaces the content of path
    public void VisitColorGlyph(uint glyph, PdfColor color, ColorGlyphVisitor visitor);   // the parts of an emoji, for output that is not a PdfCanvas
    public int ShapingScale { get; }
    public byte[] ToArray();                              // a copy of the file
    public byte[] CreateSubset(ReadOnlySpan<uint> glyphs, bool keepTables = false);       // for other kinds of documents
    // Several fonts from one file, without a copy of it for each:
    public static PdfFont[] OpenAll(ReadOnlySpan<byte> file, int shapingScale = 0); public PdfFont OpenFace(int faceIndex, int shapingScale = 0);
    // Variable fonts. Glyph ids are those of the font it comes from:
    public IReadOnlyList<FontAxis> Axes { get; } public PdfFont CreateInstance(ReadOnlySpan<FontAxisValue> values, int shapingScale = 0);
    public string PostScriptName { get; } public IReadOnlyList<string> FamilyNames { get; } public PdfEmbeddingRights? EmbeddingRights { get; }
    public bool CanEmbed { get; } public bool HasAllTables { get; } public bool IsIncomplete { get; }
}
public sealed class InstalledFonts                        // reads names and styles only; never changes
{
    public static InstalledFonts Load(); public static InstalledFonts Load(IEnumerable<string> paths); public static IReadOnlyList<string> GetFolders();
    public IReadOnlyList<string> Families { get; } public IReadOnlyList<InstalledFontFace> Faces { get; }
    public InstalledFontFace? Find(string family, int weight = 400, int width = 5, PdfFontSlant slant = Upright); // as in CSS
    public IReadOnlyList<InstalledFontFace> FindAll(...); public InstalledFontFace? FindFor(int codepoint, ...);
}
public sealed class InstalledFontFace { FamilyName FamilyNames StyleName PostScriptName Weight Width Slant Path FaceIndex; HasGlyph(int codepoint); PdfFont Open(int shapingScale = 0); }

public sealed class TextShaper : IDisposable              // one thread at a time; keeps its working memory
{
    // The result is a view of native memory, valid until the next call on this shaper. ref struct, so it cannot be stored by mistake.
    public ShapedText Shape(PdfFont font, ReadOnlySpan<char> text, in ShapingOptions options = default);
}
public readonly ref struct ShapedText
{
    public PdfFont Font { get; } public ReadOnlySpan<char> Text { get; } public int Count { get; } public bool IsRightToLeft { get; }
    public ReadOnlySpan<ShapedGlyph> Glyphs { get; }      // from left to right; a copy, made at the first use
    // Numbers of glyphs (start, end) are in reading order everywhere, also for text from right to left.
    public float GetWidth(float size); public float GetWidth(float size, int start, int end);
    // The longest part from glyph `start` that fits: where the line ends, where the next one starts (after the spaces), its width.
    // Breaks after spaces, hyphens and soft hyphens, and between ideographs; `anywhere` for a word that is longer than the line.
    public LineBreak FitLine(int start, float size, float width, bool anywhere = true);
}
public readonly struct LineBreak { public int Start, End, Next; public float Width; public bool HasHyphen, IsForced; }
public readonly struct ShapingOptions { TextDirection Direction; bool IsSingleRun; string? Language, Script; ReadOnlyMemory<FontFeature> Features; }
public readonly struct ShapedGlyph { public uint Id; public int Cluster; /* lengths in 1/shapingScale em */ public int XAdvance, YAdvance, XOffset, YOffset; } // native layout

// ---- Recording ----
public class PdfCanvas                                    // base of page and block; one thread at a time, any thread
{
    public int Save(); public void Restore(); public void RestoreTo(int depth);
    public void Transform(in Matrix3x2 matrix); public void Translate(float x, float y); public Matrix3x2 CurrentTransform { get; set; }
    public void ClipRectangle(in PdfRect r); public void ClipPath(PdfPath path, PdfFillRule rule = NonZero);
    public void FillRectangle(float x, float y, float width, float height, PdfColor color);
    public void DrawPath(PdfPath path, in PdfFill fill, in PdfStroke stroke); public void FillPath(...); public void StrokePath(...); public void DrawLine(...);
    public void DrawText(PdfFont font, float size, float x, float y, ReadOnlySpan<char> text, PdfColor color);           // shapes; x, y on the baseline
    public void DrawGlyphs(in ShapedText text, in LineBreak line, float size, float x, float y, PdfColor color);         // a line, with its hyphen
    public void DrawGlyphs(in ShapedText text, int start, int end, float size, float x, float y, PdfColor color);        // both also in PdfTextStyle
    public void DrawJustified(in ShapedText text, in LineBreak line, float size, float x, float y, float width, in PdfTextStyle style);
    public void DrawGlyphs(PdfFont font, float size, float x, float y, ReadOnlySpan<PdfGlyph> glyphs, ReadOnlySpan<char> text, in PdfTextStyle style);
    public Span<PdfGlyph> AddGlyphs(PdfFont font, float size, float x, float y, int count, ReadOnlySpan<char> text, in PdfTextStyle style); // fill the span; the next call takes it
    public void DrawImage(PdfImage image, float x, float y, float width, float height, float opacity = 1, PdfBlendMode blend = Normal);
    public void DrawImageUpright(...);                              // the same, turned the way the camera was held
    public void DrawTemplate(PdfTemplate template, float x, float y); public void DrawTemplate(PdfTemplate template, in Matrix3x2 matrix);
    public void DrawBlock(PdfBlock block, float x, float y); public void DrawBlock(PdfBlock block, in Matrix3x2 matrix);   // copies the recording
    public void BeginLayer(float opacity = 1, PdfBlendMode blend = Normal, PdfRect? bounds = null, bool isolated = true);
    public void BeginMask(PdfMaskKind kind = Alpha); public void EndLayer();
    public void LinkToUri(in PdfRect area, ReadOnlySpan<char> uri); public void LinkToDestination(in PdfRect area, ReadOnlySpan<char> name);
    public void AddDestination(ReadOnlySpan<char> name, float x, float y);
    public PdfMark Mark(); public void RollBack(PdfMark mark);      // the recording is as it was at Mark: content, state, gradients, links
    public void InsertBlock(PdfMark mark, PdfBlock block, float x, float y);   // as if DrawBlock had been called right after Mark: below all that came since
    public bool IsEmpty { get; }
}
// PdfFill and PdfStroke are readonly structs: color or PdfGradient, blend mode; width, cap, join, miter limit, dashes. A PdfGradient can be read: Kind, Start, End, Stops ...

public sealed class PdfPath { MoveTo LineTo CurveTo QuadTo Arc Close AddRectangle AddRoundedRectangle AddEllipse AddPath Clear Transform Bounds; Verbs Points; }  // reusable, keeps its memory

public sealed class PdfPage : PdfCanvas                   // several may be open; the page number is the order of Finish
{
    public float Width { get; set; } public float Height { get; set; }   // until Finish: a page as high as its content
    public void Finish(); public void Discard();
}
public sealed class PdfBlock : PdfCanvas, IDisposable     // a movable piece: table row, repeated header. Not tied to a page
{
    public void Clear();                                  // empty again, keeps its memory
}
public sealed class PdfTemplate                           // written once, shown on any number of pages, before or after it is filled
{
    public PdfCanvas Content { get; } public void Finish(); public void Finish(PdfBlock block);
}

// ---- Document ----
public sealed class PdfWriterOptions
{
    public bool PdfA { get; set; }
    public string? Title, Author, Subject, Keywords, Language, Creator, Producer; public DateTimeOffset? Created, Modified;
    public int MaxParallelism { get; set; } = 1;          // more: finished pages are turned into PDF on other threads. The bytes are the same
    public int MaxWaitingPages { get; set; }              // bounds memory; Finish of a page works or waits when it is reached. 0: 4 for each thread
    public bool AutoFlush { get; set; } = true;           // false: only Flush and Finish write, for asynchronous output
}
public sealed class PdfWriter : IDisposable, IAsyncDisposable // the second one not on netstandard2.0. Calls from one thread at a time; pages and blocks may be recorded on others
{
    public PdfWriter(Stream output, PdfWriterOptions? options = null, bool leaveOpen = true);
    public PdfWriter(IBufferWriter<byte> output, PdfWriterOptions? options = null);
    public PdfImage AddImage(ReadOnlySpan<byte> file, in PdfImageOptions options = default);       // JPEG and PNG as they are, others decoded in native code
    public PdfImage AddImage(ReadOnlySpan<byte> rgba, int width, int height, int stride = 0, in PdfImageOptions options = default);
    public PdfImage AddPdfPage(ReadOnlySpan<byte> pdf, int page = 0);
    public PdfPage BeginPage(float width, float height); public PdfBlock CreateBlock(); public PdfTemplate CreateTemplate();
    public void AddBookmark(string title, string destination, int level = 0);   // the outline beside the pages; destination as in AddDestination
    public void SetInformation(PdfWriterOptions options); // replaces title, author, dates, language ... until Finish: they stand at the end of the file
    public int PageCount { get; }                         // finished pages
    public void Flush(); public void Finish(); public Task FlushAsync(CancellationToken c = default); public Task FinishAsync(CancellationToken c = default);
    // Dispose without Finish: nothing more is written, everything is freed.
}
public sealed class PdfImage { public int PixelWidth, PixelHeight, Orientation; public float Width, Height, DisplayWidth, DisplayHeight; }   // belongs to its writer; Width and Height of a PDF page are points
public readonly struct PdfImageOptions { public int MaxPixels, JpegQuality; public bool Reencode; public PdfImageScaling Scaling; }
public readonly struct PdfImageInfo { public static bool TryRead(ReadOnlySpan<byte> file, out PdfImageInfo info); }

public static class PdfPixels                             // images without a document; R G B A, not premultiplied
{
    Decode EncodePng EncodeJpeg StripMetadata IsOpaque Resize Blur Shadow Convert Cover KeepChanges LightToAlpha Tile Gradient
}

// ---- Other files ----
public sealed class PackageWriter : IDisposable           // a zip file, such as an XPS or Office document. Calls from one thread at a time
{
    public PackageWriter(Stream output);                  // stays open
    public void AddPart(string name, ReadOnlySpan<char> text);                                // as UTF-8, compressed
    public void AddPart(string name, ReadOnlySpan<byte> data, bool compress = true);          // false: straight from the caller's memory to the stream
    public void Finish();                                 // without it the file cannot be read
}

public static class PdfLibrary { public static void Load(); }   // throws when the native library does not work here; other calls load it themselves

// ---- Pages as pictures ----
public sealed class PageRenderer : IDisposable            // one page at a time, no PDF file
{
    public PdfPage BeginPage(float width, float height); /* images, templates and blocks as in PdfWriter; no pages of other PDF files */
    public void Render(PdfPage page, Span<byte> rgba, int width, int height, float scale, PdfColor background = default, int stride = 0);
    public void RenderPng(PdfPage page, Stream output, float scale, PdfColor background = default); // encoded in native code
    public void RenderPng(PdfPage page, Stream output, int width, int height, float scale, PdfColor background = default);
    public void RemoveImage(PdfImage image);                         // a renderer keeps its images; this frees one
}

// ---- Flowing over pages ----
public sealed class PdfFlow                               // small helper on the public API; tables and columns are for adapters
{
    public PdfFlow(PdfWriter writer, PdfFlowOptions? options = null); // page size, margins, OnPageStart(page, number), OnPageEnd(page, number)
    public PdfPage Page { get; } public float X { get; } public float Width { get; } public float Y { get; set; }
    public float Remaining { get; } public float RoomOnNewPage { get; } public int PageNumber { get; }
    public void NewPage(); public bool Need(float height);           // true when it started a new page
    public void Place(PdfBlock block, float height);                 // on this page if it fits, else on the next one. The text is not shaped again
    public void DrawParagraph(TextShaper shaper, PdfFont font, float size, ReadOnlySpan<char> text, PdfColor color, float lineHeight = 0); // goes on over pages
    public void DrawParagraph(TextShaper shaper, PdfFont font, float size, ReadOnlySpan<char> text, in PdfParagraphStyle style); // alignment, direction, language, paint
    public void RepeatHeader(PdfBlock? block, float height = 0);     // such as the header row of a table, drawn on top of each new page
    public void Finish();                                            // ends the last page
}
```

## Decisions

Memory that a caller could hold too long:

- `PdfFont.ToArray` and not a span `Data`: a span would be left behind when the font is disposed.
- `ShapedText.Glyphs` is a copy, for the same reason. Everything else on `ShapedText` works on native memory without it, and checks before each use that the
  shaper has not been used since.
- `AddGlyphs` hands out managed memory of the recording. The next call on the canvas checks and copies it. So the span is harmless however long it lives, and
  the recording may grow or go to another page. Glyphs that are not usable make that next call throw; they are dropped, and the rest stays.

Recording:

- Matrices are written only when something is drawn with them, and `Save` only before a clip. So state alone leaves no trace.
- What is still saved at the end of a page, block or layer ends with it. An open layer is an error.
- A block takes nothing from its page and leaves nothing behind, not even a clip outside of every `Save`.
- Pages hold numbers of the document for fonts and late images. `Finish` puts in those of the engine. So the file depends on the order of `Finish` only, and
  what was rolled back is not in it.
- `DrawImage` stretches the stored pixels to the box. `DrawImageUpright` applies `Orientation`.
- Templates are at most 8 inside each other. `Finish` of the one that goes too far throws, and the document can go on. A block counts with what it shows.
- Emoji and other glyphs with their own colors are drawn by all text methods, over text that is not seen, so that it can be found and copied. Each document
  makes the drawing of a glyph once. SVG glyphs are not supported.

Text:

- Line breaking is the part of UAX 14 that needs no dictionary: spaces, hyphens, soft hyphens, no-break characters, ideographs with the punctuation that may
  not begin or end a line. Thai and similar scripts break at spaces only.
- One `Shape` is for text of one font. The native library splits the text by direction (UAX 9) and script, and each line puts its own words in order; `IsSingleRun` switches that off for a
  caller who has done it. Choosing another font for characters that this one does not have is for the layer above; `InstalledFonts.FindFor` helps.
- A tab, and a line break that is not at the end of a line, are drawn as a space.
- Where the glyphs of a letter do not give its text one by one, as in Arabic, the file says what they mean together (ActualText).
- `PdfFont.CanEmbed` asks the engine once for each font. Drawing with a font that fails throws, so a damaged font never ends a document.
- In PDF/A, text with a missing glyph throws, because the file would not be valid.

`PdfFlow.RepeatHeader` is a method because a block does not know its height. `OnPageStart` and `OnPageEnd` cannot start another page; that throws, because it would never end.

## Images

- JPEG and PNG that a PDF file can contain stay as they are, unless `MaxPixels` or `Reencode` says otherwise. All others are decoded in native code, straight into the
  engine; no pixels pass through .NET. A decoded JPEG file becomes JPEG again, of quality 90 if nothing else is said.
- JPEG files in CMYK are always decoded, with their profile. Otherwise each viewer would show other colors.
- `Orientation` is what the file says, also for decoded files. The pixels are never turned.
- `Scaling` is only for pictures of pages: a PDF file leaves it to the viewer.
- `PdfWriter.AddImage` writes the image into the file at once, so nobody holds it. For the order of the file, that call first brings all pages before it into the
  file. So with `MaxParallelism`, add images before the pages, or many at a time: one new image before each page leaves nothing to do for other threads.
- A JPEG file that stays as it is goes from the memory of the caller straight to the output; the engine reads only its first bytes, and all of it once for the identifier of
  PDF/A. Without `AutoFlush` it is copied, because the output is written later and the caller may change the memory after the call.

## Pages as pictures

- `Render` draws straight into the memory of the caller, with a stride if wanted. `RenderPng` encodes in native code and writes to the stream.
- The rules are those of the writer, but one page is open at a time, and a page can be drawn again, larger or on another background.
- Only the fonts, images and templates that the page shows are given to the engine. A template must be filled only if the page shows it.
- What cannot be drawn (too many pixels, more than 6 layers inside each other, a damaged image) throws. The same page can then be drawn smaller, or another one.
- A renderer keeps a copy of each image for all its pages. A program that shows a new image on each page calls `RemoveImage`.

## Zip files

- The same parts always give the same file: no part has a date but 1980-01-01. The library compresses; System.IO.Compression is not used.
- As with `PdfWriter`, a stream that calls the writer from inside of `Write` gets an exception, and after a failure nothing more is written: a directory with wrong
  places would look like a good file. Exceptions of the stream come through as they are.

## Virtual pages

- A page is a recording until `Finish`. So several can be open, content can be moved, tried and taken back, and later pages can be made first.
- `DrawBlock` copies records and gives them another matrix. Links, destinations, gradients and clips move too.
- `Mark` and `RollBack` cost nothing but a few numbers.
- The size of a page counts at `Finish`. Until then `Width` and `Height` can be set, and nothing moves: the origin is at the top.
- `InsertBlock` draws a block at a mark, below everything since: a background or a frame whose size is known only when its content is drawn. The records are the same as
  those of `DrawBlock` right after `Mark`, and they have the matrix, clip and layer of the mark. All marks stay good. It moves the records since the mark once, so mark
  the place just before the content: many calls with marks at the beginning of a long page each move the whole page. A template cannot do this job: it can have no
  links, and each one is an object of its own in the file.

## Templates: "page 3 of 12"

A template is a form XObject with a reserved object number. Pages refer to the number and are written at once; the object is written when it is filled, at
the latest before the end. The output is never rewound.

- A template that a page of the file shows, itself or through another one, must be filled before `Finish`, which throws otherwise and can be called again.
  One that nothing shows, or only what was rolled back or discarded, need not be.
- A template can show those that were created before it, so there are no circles, up to 8 inside each other. It cannot have links or destinations, nor
  show a page of another PDF file that has some.
- It takes no recording before `Content` is used. A thousand of them cost next to nothing.
- A page gets a transparency group only if something on it blends, also in its templates. Showing a template is not enough.
- The width of a late text is unknown when the page is made. One shared template serves a total that stands at the right end of its text; for centered or
  right-aligned "3 / 12", make one template for each page. `samples/Table` does so; in the measurement below it adds 2 % of the time.

## Parallel pages

With `MaxParallelism` above 1, `Finish` of a page puts the recording into a queue. Workers, each with an engine of its own, turn it into compressed content,
used glyphs, resources and links. The thread that calls the writer adds the results in page order. The file is byte for byte the same for every setting.

- **Threads of the thread pool, not our own.** Starting 7 threads takes 0.2 ms, a quarter of the time for a document of one page; and many documents at once would start
  many times more threads than there are processors. The pool shares the processors, but it may have no thread for us, for example when all of them
  are making documents. So nobody waits for a page that has not been begun: the calling thread makes it itself. It waits only for a page that another
  thread is working on, and workers wait for nothing. So there is no deadlock, however small the pool is.
- **The calling thread works too.** `MaxParallelism` counts it, and is limited to the number of processors. A worker starts only when two pages wait, so small
  documents do not pay for one.
- **Bounded memory.** At most `MaxWaitingPages` pages are in the queue. When it is full, `Finish` of the next page helps or waits. `BeginPage` never does. Fewer
  than 2 for each thread cost speed; the default of 4 is as fast as any larger number.
- **Output only inside of calls.** The stream is used by the thread that is inside of a call on the writer, never by a worker. `Flush` writes what is done and
  waits for nothing; `Finish` waits for all.
- **The first failure in page order wins,** whichever thread found it first. It is thrown by the next call that comes to that page. A page or template that the
  engine refuses, or a stream that fails, ends the document, with one thread as well: all later calls throw `InvalidOperationException` with the first failure
  inside. Nothing more is written.
- **`Dispose` at any time**, also half way and from another thread. It does not wait: a worker that is busy frees its page and its engine when it is done.
- **Cancellation** of `FinishAsync` between two pages leaves the document as it was, and `FinishAsync` can be called again. While the stream writes or flushes, it
  damages the file, and the document ends.

No output on a thread of its own: see the numbers.

## Memory that nobody disposed

A document, a font or a block that is not disposed is freed by its finalizer. But the garbage collector sees only a small object and may not run for a long time. So the
native memory of all of them is counted, and one collection is started when it passes 256 MB, and again at twice of what stays then (`Native/MemoryWatch.cs`).

## Left out, and why

- Tables, columns, styles by name: a layout engine, above this one.
- Reading the content of a `PdfBlock` back (a visitor for all records): only an adapter that draws the same content twice would use it, and it can draw twice itself.
- Page labels, tags for accessibility, attachments, encryption: each needs work in the engine first.
- Rules of Skia, such as hinted widths: for adapters, which can compute them from what is here.
- Images, subsets and zip files into an `IBufferWriter<byte>`, and the version of the engine: nobody needs them yet.

## Numbers

`bench/Core` on 2026-12-23, M4 Pro with 12 threads, .NET 10, output to nowhere, quiet computer on battery. Milliseconds, medians of one run:

| One document, `MaxParallelism` | 1 | 2 | 4 | 8 | 12 |
| --- | --- | --- | --- | --- | --- |
| Table, 10,000 rows on 286 pages | 118 | 61 | 32 | 24 | 24 |
| The same with "Page x of y", a template for each page | 122 | 63 | 33 | 25 | 25 |
| The same table by `PdfFlow` | 119 | 62 | 32 | 24 | 24 |
| 8,048 paragraphs of text | 218 | 121 | 122 | 122 | 122 |
| 50 photos of 300 KB | 1.5 | 1.5 | 1.5 | 1.5 | 1.5 |

- The target was 170 ms on 1 thread and below 50 on 8. Before the engine's speed step, the table took 183 ms on 1 thread and 31 on 8, and the text 582 and 121.
- Above 8 threads for tables, and above 2 for text, nothing becomes faster, because one thread draws and shapes. Pages can be drawn on several threads.
- .NET memory for the whole table: 25 KB on 1 thread and 34 KB on 8, and nothing for what is on the pages.
- Many small documents at once, each on one thread: 1,310 a second on 1 thread, 8,970 on 8, 10,000 on 12. Each takes 2.4 KB of .NET memory.
- From before the speed step, not repeated: one new image before each of 280 pages: 90 ms with any number of threads. All images added first: 91 on 1 thread, 25 on 4, 23 on 8.
- Also from then: output written by a thread of its own, tried with a stream that copies and writes behind: 50 photos of 300 KB to a file 3.7 -> 6.6 ms, 40 of 3 MB 21 -> 32 ms,
  20 of 12 MB 51 -> 66 ms; no difference with a slow stream of 200 MB/s, where the output is all there is to wait for. The copy costs more than the wait, so it
  is not built in.
