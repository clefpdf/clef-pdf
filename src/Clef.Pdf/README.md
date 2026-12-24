# Clef.Pdf

Makes PDF files: pages, text, shapes, images, fonts, and links. A low-level API without a layout engine, for programs that generate many or large documents.

**Status: early-stage / experimental (0.x)** — APIs and platform support are subject to change.

> **Experimental Stave Compiler & Security Notice**
>
> The native PDF engine and codecs shipped in this package are written in and compiled with **[Stave](https://github.com/stave-lang/stave)**, an **early-stage, pre-alpha** systems programming language and self-hosted compiler under active development.
>
> - **Compiler and soundness risks:** Compiler, code-generation, memory-safety/soundness, and security bugs may exist in both the Stave compiler and the native PDF/codec engine (including embedded parsing, font, and image code).
> - **Sandbox untrusted inputs:** Do **not** pass untrusted PDFs, fonts, or images into a privileged host process or multi-tenant server without OS or container isolation. Run untrusted workloads in a dedicated sandboxed worker process or container with strict memory, CPU, filesystem, network, and timeout limits.
> - **Defense-in-depth only:** Runtime checks, panic-return boundaries, and stack exhaustion guards help catch misuse and reduce accidental crashes, but they are **not** a security sandbox against malicious inputs or compiler soundness bugs.
> - **No warranty:** Provided **"AS IS"**, without warranty of any kind, under the [MIT License](https://github.com/clefpdf/clef-pdf/blob/main/LICENSE). See [SECURITY.md](https://github.com/clefpdf/clef-pdf/blob/main/SECURITY.md) for hardening guidance and private vulnerability reporting.

## Overview

- Drawing writes straight into native memory with minimal managed allocations per draw call.
- Fonts are embedded as subsets and shared across documents and threads. Text is shaped with HarfBuzz: ligatures, kerning, Arabic, Hebrew, CJK, and lines that mix directions.
- PDF/A-2b, transparency, gradients, masks, pages of other PDF files as images, and pages as PNG pictures.
- **Target frameworks:** `net8.0` and `net10.0` (trimming, single-file, and Native AOT compatible) and `netstandard2.0`.
- **Native binaries currently included:** `linux-x64` (glibc) and `linux-musl-x64` (musl), compiled for x86-64 with **SSE4.2 + POPCNT** (`x86_64-linux-v2`). Windows (`win-x64`, `win-arm64`), macOS (`osx-arm64`, `osx-x64`), and Linux ARM64 (`linux-arm64`, `linux-musl-arm64`) native targets are planned once [Stave](https://github.com/stave-lang/stave) adds support for them.

```csharp
using Clef.Pdf;

using var font = PdfFont.Open(File.ReadAllBytes("Inter.ttf"));   // for any number of documents and threads
using var file = File.Create("hello.pdf");
using var pdf = new PdfWriter(file);

var page = pdf.BeginPage(595, 842);                              // points; the origin is top left, and y goes down
page.FillRectangle(50, 50, 200, 20, PdfColor.FromRgb(230, 230, 230));
page.DrawText(font, 12, 54, 64, "Hello", PdfColor.Black);        // 54, 64 is the left end of the baseline
page.Finish();
pdf.Finish();
```

## Text over several lines and pages

```csharp
using var shaper = new TextShaper();
var text = shaper.Shape(font, paragraph);        // shaped once
var y = 100f;

for (var next = 0; next < text.Count;)
{
    var line = text.FitLine(next, size: 11, width: 495);
    page.DrawGlyphs(text, line, 11, 50, y, PdfColor.Black);
    next = line.Next;
    y += 15;
}
```

`PdfFlow` does this over pages, with margins, repeated table headers, and calls at the start and end of each page:

```csharp
var flow = new PdfFlow(pdf, new PdfFlowOptions { Margin = 60, OnPageEnd = (page, number) => page.DrawText(font, 9, 60, 820, $"{number}", PdfColor.Black) });
flow.DrawParagraph(shaper, font, 11, paragraph, new PdfParagraphStyle(PdfColor.Black) { Alignment = PdfTextAlignment.Justify });
flow.Finish();
```

For text that ends at a given place, ask for its width first:

```csharp
var amount = shaper.Shape(font, "1,250.00");
page.DrawGlyphs(amount, 0, amount.Count, 11, 545 - amount.GetWidth(11), y, PdfColor.Black);
```

## Fonts

A font belongs to nobody: open it once and keep it, for example in a static field. `InstalledFonts.Load()` finds those of the computer by family and style:

```csharp
using var bold = InstalledFonts.Load().Find("Arial", weight: 700)?.Open();
```

Variable fonts give one font for each style with `CreateInstance`. A text is drawn with one font; what to do about characters that it does not have is for the caller
(`GetGlyph` gives 0, and `InstalledFonts.FindFor` finds a font that has one).

## Images

```csharp
var photo = pdf.AddImage(File.ReadAllBytes("photo.jpg"));                                          // JPEG and PNG go into the file as they are
var small = pdf.AddImage(File.ReadAllBytes("scan.png"), new PdfImageOptions { MaxPixels = 1_000_000 }); // made smaller
var box = 200 / photo.DisplayWidth;
page.DrawImageUpright(photo, 50, 50, 200, photo.DisplayHeight * box);                              // turned the way the camera was held
```

Also GIF, WebP and BMP, pixels from memory, and pages of other PDF files (`AddPdfPage`). `PdfPixels` decodes, encodes and changes images without a document.

## Blocks and marks

A `PdfBlock` is a drawing that can be put anywhere, any number of times. `page.Mark()` and `page.RollBack(mark)` take back what turned out not to fit;
the file is then the same as if it had never been drawn.

A block has native memory: dispose it, or use one block for many rows with `Clear()`, which keeps its memory. It can be cleared as soon as it is drawn, because `DrawBlock` copies it.

## Templates: "page 3 of 12"

```csharp
var total = pdf.CreateTemplate();
// on each page, although the number is not known yet
page.DrawTemplate(total, 540, 820);
// at the end
total.Content.DrawText(font, 9, 0, 0, $"of {pdf.PageCount}", PdfColor.Black);
total.Finish();
pdf.Finish();
```

Pages are written as soon as they are finished, and the template follows later. Its width is not known when the page is made. So for text that is
centered, make one template for each page and draw each around its origin.

## Pages as pictures

```csharp
using var renderer = new PageRenderer();
var preview = renderer.BeginPage(595, 842);
preview.DrawText(font, 12, 54, 64, "Hello", PdfColor.Black);
renderer.RenderPng(preview, png, scale: 2, PdfColor.White);      // png: a stream; 1190 x 1684 pixels
```

## Zip files

`PackageWriter` writes the zip file of an XPS or Office document to a stream, part by part, with the same native code and without making an extra copy of images.

## PDF/A, metadata, bookmarks

```csharp
using var pdf = new PdfWriter(file, new PdfWriterOptions { PdfA = true, Title = "Report", Language = "en" });
...
page.AddDestination("summary", 0, 0);
pdf.AddBookmark("Summary", "summary");
```

PDF/A means PDF/A-2b. It needs all fonts embedded, so text with a missing glyph throws.

## Web servers

Streams that allow only asynchronous writing, such as the body of a response in ASP.NET Core, need `AutoFlush = false` (`await using` requires `net8.0+`; use `using` on `netstandard2.0`):

```csharp
await using var pdf = new PdfWriter(response.Body, new PdfWriterOptions { AutoFlush = false });
// draw pages; for long documents, now and then:
await pdf.FlushAsync(cancellationToken);
await pdf.FinishAsync(cancellationToken);
```

When accepting untrusted PDFs, fonts, or images in a web server, isolate rendering and decoding work in a separate sandboxed worker process or container rather than inside the web server process. See [SECURITY.md](https://github.com/clefpdf/clef-pdf/blob/main/SECURITY.md).

## Threads

Each page, block and shaper is used by one thread at a time. Different pages of a document can be drawn on different threads. Calls on the `PdfWriter`
itself, and `Finish` of pages and templates, come from one thread at a time. Misuse checks throw an exception rather than proceeding silently (note that in-process checks are defense-in-depth, not a guarantee against pre-alpha compiler or native soundness bugs; see the notice at the top of this README).

```csharp
using var pdf = new PdfWriter(file, new PdfWriterOptions { MaxParallelism = 8 });
```

Finished pages are then turned into PDF on up to 8 threads. The file is the same, byte for byte, and at most `MaxWaitingPages` pages are kept in memory.
Useful for documents of many pages; a server that makes many documents at once has work for its threads anyway. Above 4 to 8, tables and text gain nothing, because
one thread draws them; pages drawn on several threads do. Add images before the pages that follow
each other, because `AddImage` first completes the pages before it.

## Errors

`PdfException` is about what was given: a damaged font or image, something PDF/A does not allow, or a limit. Wrong use throws `ArgumentException`,
`InvalidOperationException` or `ObjectDisposedException`. Native errors and compiler/codec risks are documented in [SECURITY.md](https://github.com/clefpdf/clef-pdf/blob/main/SECURITY.md).

## License

MIT License — provided **"AS IS"**, without warranty of any kind. See [LICENSE](https://github.com/clefpdf/clef-pdf/blob/main/LICENSE) and [THIRD_PARTY_NOTICES.md](https://github.com/clefpdf/clef-pdf/blob/main/THIRD_PARTY_NOTICES.md). The full license texts for the native library components are also packed inside this NuGet package as `LICENSE`, `THIRD_PARTY_NOTICES.md`, and `licenses/`.
