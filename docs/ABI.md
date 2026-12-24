# Native ABI v1

The C interface between C# and the PDF writer. **[`native/include/clef_writer.h`](../native/include/clef_writer.h) is the contract**: signatures, status codes,
order of calls and record layouts are defined there and not repeated here. This file adds the rules for both sides, a byte-level example, and the private
interface between the C wrapper and the engine.

**Status: implemented completely**, by `native/src/clef_writer.c`, `native/src/clef_host.c`, `engine/`, and `imaging/`, and used by `src/Clef.Pdf`, whose own API is described in [CORE-API.md](CORE-API.md). Live now for `linux-x64` and `linux-musl-x64` via direct Stave `kind = "lib"` (`host = "hooks"`, `panic = "return"`, `stack = "1MiB"`); macOS, ARM64, and Windows targets are planned once Stave adds those native library targets. What has run where: [native/README.md](../native/README.md#tests).

Library name: `clef_writer` (`libclef_writer.so`, and planned `libclef_writer.dylib` / `clef_writer.dll`).

The same library holds HarfBuzz with the calls of [`native/include/clef_font.h`](../native/include/clef_font.h): font faces, shaping, whole texts of several directions and scripts, and subsets. The writer uses one of them itself,
see [Fonts](#fonts). The calls of [`native/include/clef_zip.h`](../native/include/clef_zip.h) write zip files.

## Rules

1. **Only host pointers.** Engine exports take native 64-bit host pointers directly, with no 32-bit linear-memory truncation.
2. Results go to out parameters. Only fixed-size integers, `float` and pointers: no callbacks, varargs or structs by value.
3. `clefw_options` starts with its size, so fields can be added at its end. The library reads only the fields that `size` covers.
4. New calls, flags, status codes and opcodes may be added in v1. Changing an existing one needs `CLEFW_ABI_VERSION` 2.
5. `UNSUPPORTED` is returned only for unknown flags.

## Startup and the CPU check

`clefw_init` must be the first native call, before any font is registered, because on x64 the engine code uses SSE4.2 and an older CPU would kill the
process with an illegal instruction.

- C#: `Clef.Pdf.Native.NativeError.EnsureLibrary()` calls `clefw_init` lazily before any other native call.
- C: `native/src/clef_host.c`, `clef_writer.c`, `clef_zip.c`, and `imaging/native/clef_imaging.c` compile for plain `x86_64`, and the link step also uses plain `x86_64`, because zig may build the C startup code for
  the CPU given there. `clefw_create` returns `STATE` until `clefw_init` has succeeded.
- Test: `scripts/native/check-x64.sh` disassembles all C host/wrapper object files and verifies zero instructions beyond SSE2.

## Status codes in C#

| Code | Writer afterwards | C# throws |
|---|---|---|
| 1 `TRAP` | failed, or unchanged when work outside of it trapped: `clefw_image_pixels` makes a new size and a JPEG file in imaging | `PdfException(PdfError.Internal)` with the text of `clefw_last_error` |
| 2 `POISONED` | failed | the same; a bug in the caller/wrapper, which must not call a failed writer |
| 3 `BUSY` | usable | `PdfException(PdfError.Internal)`; concurrent access to one handle |
| 4 `ARGUMENT` | unchanged | `PdfException(PdfError.Internal)` with the text |
| 5 `MEMORY` | as after `TRAP` | `PdfException(PdfError.OutOfMemory)` with the text |
| 6 `CPU` | | `PdfException(PdfError.PlatformNotSupported)` that names SSE4.2 |
| 7 `FORMAT` | unchanged | `PdfException(PdfError.InvalidData)` with the text |
| 8 `STATE` | unchanged | `PdfException(PdfError.Internal)`; wrong call order |
| 9 `VERSION` | | `PdfException(PdfError.PlatformNotSupported)`: a `clef_writer` of another ABI version was loaded |
| 10 `UNSUPPORTED` | unchanged | `PdfException(PdfError.NotSupported)` |
| 11 `LIMIT` | failed | `PdfException(PdfError.TooLarge)` with the text |
| 12 `HANDLE` | closed, or never one | `ObjectDisposedException` |

**`PdfWriter` never calls `clefw_finish` after a failure**, so `STATE` or `POISONED` cannot replace the first error.

**Out of memory.** A refused `clef_account` allocation returns `NULL` to Stave, which panics with `OutOfMemory` (caught by `panic = "return"`). The wrapper returns `MEMORY` when:

- the engine itself returns 5 (from `try_` allocations, which it uses for fonts, images, output and pixels), or
- the call ends in a panic whose kind is `STAVE_PANIC_OOM` or whose text starts with `panic: OutOfMemory`, or `clef_account_refused(acct) != CLEF_GROWN`.

The wrapper remembers why the last allocation was refused, and the text says which it was: the 2 GiB limit of one document, or the operating system. It clears that note at the start
of each call. An allocation failure the engine recovered from is not an error.

**The process.** Engine code cannot exit it, print, or install signal handlers. That does not cover ordinary native code: a memory error in the C wrapper or in HarfBuzz can
still crash the process. HarfBuzz reads user files in the baseline too.

## Ownership and threads

- **In:** C# pins input with `fixed` for the call. The library keeps no pointer to it.
- **Out:** the views of `clefw_output` and `clefw_render` are copied before the next call on that writer. Because a view does not keep the writer alive, C# calls
  `GC.KeepAlive(handle)` after copying.
- **Handles:** C# holds a writer in a `SafeHandle` and declares **every** import with that type, never `IntPtr`. The marshaller then counts references, so a finalizer cannot destroy a writer while a
  call runs. Two exceptions: `clefw_create` returns a number that goes into the handle at once, and `clefw_destroy` takes one from `ReleaseHandle`. The native
  signatures are blittable; the managed ones with `SafeHandle` are not, which both `[LibraryImport]` and `DllImport` handle.
- The library gives out numbers instead of addresses (`native/src/clef_table.h`), and a closed or invented one gives `HANDLE`. Closing an object that another thread is using succeeds: its call ends normally, and then the object is freed.
- One writer per document. Writers share nothing, may move between threads, and need no setup per thread. The library starts no threads.
- A worker (`clefw_worker_create`) shares with its writer only a list of facts about fonts, images and templates, behind a lock. Both may run at the same time, and either may be destroyed first.

## Fonts

`clefw_font_add` takes the **whole face before the first page that uses it**. The writer needs its glyph count, advances and CIDs while it writes a page: to reject bad
glyph ids, to place glyphs with `TJ`, and to write codes for CID-keyed CFF fonts. An earlier version of this document sent the font only at the end, which cannot work.

- The engine notes used glyphs itself and subsets TrueType outlines in `clefw_finish`. It has no subsetter for CFF outlines, so `clefw_finish` makes that subset with HarfBuzz in the C wrapper. C# sends no subset
  and no glyph list. If HarfBuzz cannot read the font, it is embedded whole. `CLEFW_FLAG_WHOLE_CFF` turns this off; tests need it to compare the library with the engine alone.
- Page content uses the original CID of each glyph, so it stays valid whatever the subset is. TrueType gets a `/CIDToGIDMap`.
- `/W` and the `TJ` corrections both use the advance rounded to 1/1000 em, so their rounding cancels out.
- Cost: a copy of each used face per document, in the session's tracked heap. For Lato that is well under 1 MB; for a CJK font it can be 20 MB or more.
- A CFF subset keeps the glyph ids and CIDs, so pages do not change.

**Font data at the end.** With `CLEFW_FONT_LATE` the writer keeps only what it needs for pages, not the file. After the last page C# asks for `clefw_font_glyphs`, makes a subset with `clefw_face_subset`, and gives it to
`clefw_font_data`; there is no second layout. This saves the copy of a large font in session memory. It is optional: `clefw_font_data` also works for other fonts, and replaces what the engine would embed. The engine embeds
the given file as it is. It checks that the file has the same kind of outlines, and that each used glyph exists with the same CID and width.

**Fonts from open faces.** `clefw_font_face` does all of this in one call. The writer is a user of the face (see `clef_table.h`) until `clefw_finish` has succeeded or the writer ends, so the caller may close the face at once.
It copies only the tables that pages need; of the others the engine sees the names, which tell it the kind of font. `clefw_finish` asks HarfBuzz for the subsets, anew each time, because pages may follow a refused one. A face that
HarfBuzz cannot make smaller is embedded whole, and so is a damaged one whose subset the engine refuses. So a face that `clefw_face_check` accepts does not end a document. If the caller knows the glyphs already, it gives them, and the font gets its subset at once. A raster document needs the outlines for its pages and gets the whole file.
`clefw_face_check` tells whether a face can be used so, without a document.

**Color fonts.** `CLEFW_FONT_COLOR` accepts fonts with `COLR`, `sbix` or `CBDT`. The engine draws only their plain outlines; C# sends color glyphs as `PATH`, `GRADIENT` and `IMAGE` records.

**ToUnicode.** Glyphs that share a cluster belong together. Their text runs from `cluster` to the next larger cluster in the run, or to the end of the run's text. If it has as many
characters as the cluster has glyphs, they map one to one, else the first glyph gets all of it. The first mapping of a glyph in a document wins. Where that would give a cluster another text than it has,
as for one Arabic mark that comes from different letters, the page says the text itself (`/ActualText`).

## Memory

A writer has a 2 GiB per-session memory quota tracked via `clef_account` in `native/src/clef_host.c`. An earlier prototype kept every object until the end and then built the file next to them, so a 700 MB JPEG or a long document would hit the limit.
clef-pdf's `CosStore` cannot release single objects.

**Decision: in this stage the engine writes the file as a stream.**

- `clefw_page` and the image calls serialize their objects at once, from a `CosStore` made for that call and dropped after it.
- Kept until `clefw_finish`: the 32-bit file offset of each object, page numbers, destinations, Info, and per font its file, used glyphs and ToUnicode text.
- Object numbers 1 and 2 are the catalog and the page tree; fonts get theirs in `clefw_font_add`. All are written by `clefw_finish`. Objects need not be in numerical order in the file.
- clef-pdf already exports `write_header`, `begin_indirect`, `write_obj` and `end_indirect`. Its `write_dense_xref_trailer` takes the offset of the table from the length of its buffer, which is wrong once
  pieces have been taken away, so the engine writes the table and trailer itself.
- C# calls `clefw_output` after every page, after every image and after `clefw_finish`. If it never does, the whole file stays in memory, which `clefw_render` needs.

| Limit in this stage | Result |
|---|---|
| Everything one writer holds at a time: 2 GiB. Mostly a single image; the target for a JPEG of n bytes is a peak of 2n plus a small constant, against about 3n in the prototype | `MEMORY` |
| Size of the PDF: 4 GiB - 1 bytes (32-bit PDF file offsets in the streaming writer) | `LIMIT` |
| PNG output: one page at a time, since each page gets its own writer | `MEMORY` for extremely large pages |

Tests: after a warm-up of 100 text pages without links, `clefw_memory_size` grows by less than 1 KiB per page up to 10,000 pages: run by `writer_test`, it did not grow at all. That 30 images of 100 MB
each, taken after each call, fit in one writer is tested only with the argument `big`.

**Images** need more than their size while they are added: pixels from `clefw_image_rgba` about 13 bytes each, which allows some 150 million. C# makes larger ones smaller. `clefw_image_pixels` copies three bytes for an opaque
pixel instead of four, and makes a new size or a JPEG file outside of the writer's internal Rust-style/Stave buffers (still quota-checked for resized scratch buffers).

**JPEG files that are not copied.** With `CLEFW_IMAGE_REFER`, `clefw_image_add` reads only the start of a JPEG file that stays as it is: 64 KiB, or more if its header is longer. It writes the object up to `stream`, counts the
length of the file, and answers `CLEFW_IMAGE_REFERRED`. The caller writes the bytes of `clefw_output`, then its file; the next output begins with `endstream`. Until `clefw_output` every other call gives `STATE`, because
nothing else may come between. The identifier of a PDF/A file is a hash of the whole file, so there the JPEG passes through the engine in blocks. Test: 20 files of 12 MB leave `clefw_memory_size` as it was.

## Documents that are only drawn

The renderer leaves out images of more than 33,554,432 pixels or 16,384 on a side, JPEG files that it cannot decode, and progressive ones. In a PDF file that is no fault of the file, but on a
picture the image would be missing without a word. So `clefw_create` takes `CLEFW_FLAG_RASTER` for documents that are only made for `clefw_render`: image calls then return `FORMAT` for such images, JPEG files are
decoded when they are added, and streams stay uncompressed. C# answers `FORMAT` with pixels from the decoders in `imaging/`, reduced to the limits if needed. `clefw_output` still gives a valid file, but a large one, in which gradients are
missing.

The renderer simplifies some things, so with this flag the engine works them out itself, and C# must use the flag for PNG output and the previewer:

- Strokes and dashes become filled outlines, at most 0.01 pt away from the exact curve. Paths that would need more than about 200,000 points get coarser. A line with more than 20,000 dashes is drawn solid.
- Gradients are computed for each pixel. The page holds a marker image of the same area, which `clefw_render` replaces; this is why the file itself is not useful.
- Bold text, outlined text, text with a gradient, and text under a clip that is not a rectangle are drawn as outlines.
- At most 6 layers inside each other, a limit of the renderer. A deeper page gives `ARGUMENT`.
- A hairline with a gradient is 0.5 pt wide.

## Templates

A template is a form XObject. `clefw_template_reserve` gives an id, and the first page that shows the template gives it an object number; the form itself is written by `clefw_template_fill`, whenever that comes.

- Glyphs of a template count as used from the moment it is filled, so `clefw_font_glyphs` is complete only after the last fill. A copy of the text in a template is found on every page that shows it, also by search and copy.
- There can be no cycle, because a template shows only templates that were reserved before it.
- Nesting is checked when it becomes known: by the page or template that makes it too deep, in whatever order they are filled. In a document that is only drawn, the layers around and inside templates count together, and so does a template under a clip
  that is not a rectangle, which needs a layer of its own.
- `clefw_finish` checks for templates that are shown and empty before it does anything else, so the document can still be completed.
- A template begins with black, opaque, thin lines, and cannot see what was set on the page. So do forms of layers.
- A template alone gives a page no transparency group, only one that blends does (blend modes, layers, masks), itself or through another one. A page that shows a template which is not filled yet names an object that all such pages share;
  `clefw_finish` writes the group there, or `null`, which is the same as no group.

## Pages made on several threads

`clefw_page` is `clefw_worker_page` and `clefw_part_add` in one engine; there is no second way. That is why the file cannot depend on workers.

- The part has everything that needs no document: the stream is checked, content is compressed, objects are hashed, and what the page refers to is a number that `clefw_part_add` replaces. Adding a page of the table benchmark takes 0.01 ms, making it 0.5 ms.
- A worker gets widths, CIDs and the character map of a font when a page first uses it, not the file. Only in a document that is only drawn it gets the file, because text can become outlines. Of images and templates it knows sizes and numbers.
- A worker has its own 2 GiB `clef_account` quota (using minimal initial memory until pages arrive).
- The engine does not trust a part: it checks lengths, numbers and references before it adds anything. It does not check PDF text and compressed data inside. The checksum finds accidents, not intent, so parts must not come from outside the process.

## PDF/A

`CLEFW_FLAG_PDFA` makes the file PDF/A-2b: XMP metadata equal to the Info dictionary, a file identifier, and an output intent with an sRGB profile. The engine computes that profile from the published sRGB numbers;
no profile of somebody else is copied. The page stream is the same as in other documents, because PDF/A-2 allows transparency.

- `CLEFW_INFO_LANGUAGE` becomes `/Lang` of the catalog, in every kind of file.
- Refused with `FORMAT`: `clefw_form_pdf`, because the other file may not conform, and CMYK JPEG files, because the output intent is RGB.
- **Duties of C#:** draw no glyph 0, and keep page sides between 3 and 14400 pt. The engine does not check them.

## Pages of other PDF files

`clefw_form_pdf` turns a page into an image id, for the `IMAGE` record. It is meant for the files that Skia writes for `Canvas` elements, not for any PDF: encrypted files and files with object streams are not tested.

- Everything the page needs is copied. Objects that occur again, in the same file or in a later one, such as fonts, are stored once.
- Links to addresses and to names, and named destinations, move to the page that shows the form, with its matrix. Other annotations are dropped.
- `FORMAT` leaves the writer unchanged. In a document that is only drawn, a page with an image that cannot be drawn is refused too.

## Page stream

The structs in the header are the byte layout. Offsets are in bytes from the start of the body; all fields are 4 bytes, little-endian.

| Op | Name | Body length | Fields: offset name |
|---|---|---|---|
| | every record | | before the body: `u32` op, `u32` body length, a multiple of 4 |
| 1 | `MATRIX` | 24 | `f32` 0 a, 4 b, 8 c, 12 d, 16 e, 20 f |
| 2 | `RECT` | 20 | `f32` 0 x, 4 y, 8 w, 12 h; `u32` 16 color |
| 3 | `GLYPHS` | 36 + 16 n + pad4(2 t) | `u32` 0 font; `f32` 4 size, 8 x, 12 y; `u32` 16 color; `f32` 20 skew_x, 24 bold_width; `u32` 28 n = glyph count, 32 t = text length in UTF-16 units; from 36 the glyphs; from 36 + 16 n the text, zero padded |
| | one glyph | 16 | `u32` 0 id; `f32` 4 x, 8 y; `u32` 12 cluster |
| 4 | `IMAGE` | 20 | `u32` 0 image; `f32` 4 x, 8 y, 12 w, 16 h |
| 5 | `LINK_URI` | 20 + pad4(t) | `f32` 0 x, 4 y, 8 w, 12 h; `u32` 16 t = text length in bytes; from 20 UTF-8, zero padded |
| 6 | `LINK_DEST` | 20 + pad4(t) | the same, with a destination name |
| 7 | `DEST` | 12 + pad4(t) | `f32` 0 x, 4 y; `u32` 8 t; from 12 UTF-8, zero padded |
| 8 | `SAVE` | 0 | |
| 9 | `RESTORE` | 0 | |
| 10 | `CLIP` | 12 + path(v, n) | `u32` 0 rule, 4 v = verbs, 8 n = numbers; from 12 the path |
| 11 | `PATH` | 48 + 4 d + path(v, n) | 0 paint; `u32` 12 flags; `f32` 16 width, 20 miter_limit; `u32` 24 cap, 28 join; `f32` 32 dash_phase; `u32` 36 d = dash count, 40 v, 44 n; from 48 the dashes as `f32`, then the path |
| 12 | `GRADIENT` | 60 + 8 s | `u32` 0 kind, 4 extend; `f32` 8 to 31 matrix, 32 to 55 geometry; `u32` 56 s = stop count; from 60 the stops |
| | one stop | 8 | `f32` 0 offset; `u32` 4 color |
| 13 | `TEXT` | 64 + 16 n + pad4(2 t) | 0 paint; `u32` 12 flags; `f32` 16 line_width, 20 miter_limit; `u32` 24 join, 28 font; `f32` 32 size, 36 x, 40 y, 44 scale_x, 48 skew_x, 52 bold_width; `u32` 56 n, 60 t; then glyphs and text as in `GLYPHS` |
| 14 | `IMAGE_BLEND` | 28 | `u32` 0 image; `f32` 4 x, 8 y, 12 w, 16 h; `u32` 20 alpha, 24 blend |
| 15 | `LAYER` | 28 | `f32` 0 x, 4 y, 8 w, 12 h; `u32` 16 alpha, 20 blend, 24 flags |
| 16 | `LAYER_MASK` | 4 | `u32` 0 kind |
| 17 | `LAYER_END` | 0 | |
| 18 | `TEMPLATE` | 12 | `u32` 0 template; `f32` 4 x, 8 y |
| | paint | 12 | `u32` 0 color, 4 gradient, 8 blend |

`pad4(n)` is n rounded up to a multiple of 4. `path(v, n)` is pad4(v) + 4 n: the verbs as bytes, zero padded, then the numbers as `f32`. A color is one `u32`, so its bytes in memory are r, g, b, a.

**The engine rejects the whole page with `ARGUMENT`, and adds nothing, when** a record is cut off or its length is not exactly the one above; the op is unknown; a float is not finite; a font or
image id was not returned by this writer; `size` is not greater than 0; `bold_width` is negative; a glyph id is not below the font's glyph count; clusters decrease or are out of range; a link or destination
has no text; UTF-8 is malformed; or padding is not zero. Counts are checked against the body length before they are multiplied, in 64-bit arithmetic. Lone UTF-16 surrogates are allowed and become U+FFFD.
For records 8 to 17 also when:

- `RESTORE`, `LAYER_MASK` or `LAYER_END` does not fit what is open, a layer has a second mask, something is still open at the end of the page, or the nesting limits of the header are passed;
- a verb, kind, rule, cap, join, blend mode or flag is unknown, or neither fill nor stroke is asked for;
- a path does not begin with `MOVE`, goes on after `CLOSE` without one, or its count of numbers does not fit its verbs;
- a width, dash, dash phase or radius is negative, `miter_limit` is below 1, `scale_x` is 0, or `bold_width` is used without a fill;
- the number of dashes is odd, or all dashes are 0;
- a gradient is used before its record, has fewer than 2 stops, offsets that do not rise from 0 to 1, a singular matrix, sweep angles outside 0 <= start < end <= 360, or a value other than 0 in an unused geometry field.

For record 18, and for the stream of a template, also when a template id was not returned by this writer; or, in a template, when it shows itself or one with a higher id, or has a link, a destination, or an imported page with such.

The text of the error is `page stream, byte N: reason`, where N is the start of the record. All of this was checked before anything was drawn.

**Allowed and harmless:** an empty stream (a blank page), 0 glyphs, zero or negative widths and heights, a singular matrix, links to a name that is never defined.

Meaning of the records:

- `MATRIX` is absolute and is written only when the matrix differs from the last one written. It applies to all later records, links and destinations included. A link area is the bounding box of the
  transformed corners.
- C# keeps the matrix. With the current matrix (a b c d e f): `Translate(x, y)` adds `a x + c y` to e and `b x + d y` to f. `Scale(x, y)` multiplies a and b by x, c and d by y. `Rotate(t)` gives
  `a' = a cos t + c sin t`, `b' = b cos t + d sin t`, `c' = c cos t - a sin t`, `d' = d cos t - b sin t`.
- `RECT` with alpha 0 may be dropped by either side.
- `GLYPHS`: glyph i is at run origin plus its own x and y. Glyphs come in reading order for both directions, so in right-to-left runs x falls. The engine uses only these positions, never the font's
  advances, to decide where a glyph goes.
- `skew_x` has Skia's sign; the text matrix of the PDF gets `-skew_x`. `bold_width` is `FakeBold.StrokeWidth(size)` in C#: size / 32, as measured in the baseline's PDF. The engine writes it as fill and stroke with miter limit 4. When the color
  is not opaque, the run becomes a transparency group, so that fill and stroke do not darken each other where they overlap.
- `DEST` becomes `/XYZ x y 0` at the transformed point.

Records 8 to 17 are described in the header. What it leaves open:

- `RECT`, `GLYPHS` and `IMAGE` follow the clip and the layer too. Links and destinations do not.
- **Fill and stroke together** are one shape. With a transparent color or a blend mode the engine draws them as a transparency group. The same holds for text.
- **Gradients.** A linear or radial one becomes a PDF shading; a sweep becomes a mesh of at most 1024 triangles. If the stops differ in alpha, a soft mask is added. A gradient without length (equal points, equal circles) paints the last
  color if it is extended after the end, else nothing.
- **Text with an outline, a gradient or bold width** stays text in a PDF, so it can be selected and searched.
- **A layer** always becomes a form of its own, even when it could be left out.
- Empty paths and unused gradients cost nothing in the file.

### Numbers

The input is 32-bit floats; the PDF has decimals. What the engine writes:

| Numbers | Decimals |
|---|---:|
| Coordinates in points | 6 |
| Glyph corrections in `TJ`, in 1/1000 em; none below 0.05 | 6 |
| Matrices, font sizes, line widths; coordinates under a matrix that enlarges more than 6 times | 8 |

Trailing zeros are left out. The numbers were chosen by measuring: with 4 decimals and corrections of whole 1/1000 em, 115 of the 252 baseline compatibility scenarios differed from the reference; with these, 79. The PDF files grew by 0.43 %.
The worst case is text in which every glyph is off its advance, as in the 10,000 made-up pages of `writer_test`: 36 % larger (65.1 to 88.7 MB) and 0.54 instead of 0.35 ms per page.
A correction below 0.05/1000 em, which is 0.0006 pt at 12 pt, is left out, and the error is seen again at the next glyph, so it cannot add up. Most of these came only from rounding to 32-bit floats.
That was not part of the comparison above.
Other pairs: 5 and 6 gave 82, 6 and 2 gave 91, 6 and 5 gave 79 with a slightly larger file; 7 and 8 decimals for coordinates gave no improvement.

### Example

A `MATRIX` that moves by (10, 20), a `GLYPHS` record with font 1 at 12 pt, origin (0, 30), opaque red, glyphs 43 and 76 at x 0 and 9, text "Hi", and a `DEST` named "ab" at the origin. 136 bytes, written by a C program from the header's structs:

```
01 00 00 00  18 00 00 00  00 00 80 3f  00 00 00 00
00 00 00 00  00 00 80 3f  00 00 20 41  00 00 a0 41
03 00 00 00  48 00 00 00  01 00 00 00  00 00 40 41
00 00 00 00  00 00 f0 41  ff 00 00 ff  00 00 00 00
00 00 00 00  02 00 00 00  02 00 00 00  2b 00 00 00
00 00 00 00  00 00 00 00  00 00 00 00  4c 00 00 00
00 00 10 41  00 00 00 00  01 00 00 00  48 00 69 00
07 00 00 00  10 00 00 00  00 00 00 00  00 00 00 00
02 00 00 00  61 62 00 00
```

`SAVE`; a `CLIP` to a 50 x 50 rectangle; a linear `GRADIENT` from red to blue; a `PATH` that fills a 30 x 30 rectangle with it; `RESTORE`. 256 bytes. `writer_test` draws this example and checks that damaged copies are refused:

```
08 00 00 00  00 00 00 00  0a 00 00 00  34 00 00 00
00 00 00 00  05 00 00 00  08 00 00 00  00 01 01 01
03 00 00 00  00 00 00 00  00 00 00 00  00 00 48 42
00 00 00 00  00 00 48 42  00 00 48 42  00 00 00 00
00 00 48 42  0c 00 00 00  4c 00 00 00  01 00 00 00
03 00 00 00  00 00 80 3f  00 00 00 00  00 00 00 00
00 00 80 3f  00 00 00 00  00 00 00 00  00 00 00 00
00 00 00 00  00 00 48 42  00 00 00 00  00 00 00 00
00 00 00 00  02 00 00 00  00 00 00 00  ff 00 00 ff
00 00 80 3f  00 00 ff ff  0b 00 00 00  58 00 00 00
00 00 00 ff  01 00 00 00  00 00 00 00  01 00 00 00
00 00 00 00  00 00 80 40  00 00 00 00  00 00 00 00
00 00 00 00  00 00 00 00  05 00 00 00  08 00 00 00
00 01 01 01  03 00 00 00  00 00 20 41  00 00 20 41
00 00 20 42  00 00 20 41  00 00 20 42  00 00 20 42
00 00 20 41  00 00 20 42  09 00 00 00  00 00 00 00
```

## Engine exports (private)

Between `engine/` (plus `imaging/`) and the C wrapper only. The prefixes are `cwe_` (documents and workers), `cwz_` (zip archives),
`cwi_` (stateless imaging + buffer slots), and `cwt_` (bidi/script run splitting).
Session-backed APIs use 1-based `u32` handles stored in a Take-and-Put `Vec<Option<Entry>>` table behind a short-lived `Mutex`,
so the lock is never held during document, worker, or zip work. All pointers are native 64-bit host pointers. Every function returns `u32`:
a `CLEFW_*` status, except `cwe_error_ptr`, `cwe_error_len`, and `cwt_split`.

| Export | Meaning |
|---|---|
| `cwe_open(flags, token, out_id)` | allocates a writer session (1-based id in `*out_id`); flags as in `clefw_options`. `token` distinguishes writers for parts |
| `cwe_close(id)` | removes and drops a healthy writer session (never called on a poisoned session) |
| `cwe_error_ptr(id)`, `cwe_error_len(id)` | UTF-8 text of the last status other than 0 on session `id` |
| `cwe_info(id, key, ptr, len)` | |
| `cwe_bookmark(id, title, len, name, len, level)` | |
| `cwe_font_add(id, ptr, len, flags, out_font)` | `*out_font`: font id |
| `cwe_font_glyphs(id, font, out_ptr, out_len)` | `*out_ptr`: `*const u32` glyph ids owned by the session's `lent_u32` buffer, count in `*out_len` |
| `cwe_font_data(id, font, ptr, len, flags)` | |
| `cwe_font_whole(id, font, out_exists, out_ptr, out_len)` | asked by `clefw_finish` for font 1, 2, ..: `*out_exists` is 1 while there is such a font, pointer and length of a CFF file embedded whole |
| `cwe_image_add(id, ptr, len, length, max_pixels, quality, flags, out)` | first `len` of `length` bytes; `out`: referred flag, id, width, height, orientation (id 0 requests more bytes) |
| `cwe_image_outside(id, ptr, len)` | bytes of a referred file for the PDF/A identifier |
| `cwe_image_fit(id, width, height, max_pixels, out_w, out_h)` | at most 2^28 pixels; returns fitted width and height |
| `cwe_image_pixels(id, ptr, width, height, opaque, flags, out)` | planar RGB and optional alpha in a temporary wrapper buffer; `out` as for `cwe_image_add` |
| `cwe_image_file(id, ptr, len, flags, out)` | flags as in `clefw_image_file`; `out`: image id, width, height |
| `cwe_image_rgba(id, ptr, width, height, flags, out_image)` | mutates a temporary wrapper copy so caller's `const` pixels are never touched; `*out_image`: image id |
| `cwe_image_decode(id, ptr, len, max_pixels, quality, flags, out)` | `out`: image id, width, height, orientation |
| `cwe_form_pdf(id, ptr, len, page, out)` | `out`: image id, then width and height as `f32` bits |
| `cwe_template_reserve(id, out_template)` | `*out_template`: template id |
| `cwe_template_fill(id, template_id, ptr, len)` | |
| `cwe_page(id, width f32, height f32, ptr, len)` | page stream unchanged |
| `cwe_part_add(id, ptr, len)` | adds a worker part |
| `cwe_font_face(id, font, out_ptr, out_len)` | worker metadata for a font; `ARGUMENT` when missing |
| `cwe_image_facts(id, skip, out_ptr, out_len, out_templates)` | facts about images after `skip` bytes, plus template count |
| `cwe_check_finish(id)` | checks readiness without mutating state |
| `cwe_finish(id)` | |
| `cwe_output(id, out_ptr, out_len)` | view into the session's `lent` buffer |
| `cwe_render(id, page, width, height, scale f32, background, out_ptr, out_len)` | view into the session's `lent` buffer |
| `cwe_render_png(id, page, width, height, scale f32, background, out_ptr, out_len)` | view into the session's `lent` buffer |
| `cwe_worker_open(flags, token, out_id)` | allocates a worker session |
| `cwe_worker_close(id)` | removes and drops a healthy worker session |
| `cwe_worker_font(id, font, ptr, len)` | loads font metadata from `cwe_font_face` |
| `cwe_worker_images(id, ptr, len, templates)` | loads image facts and template count |
| `cwe_worker_make(id, template, width f32, height f32, ptr, len, out_ptr, out_len)` | makes a page or template part into `lent` |

- `cwz_*` (`engine/src/zip.stv`): `cwz_open(out_id)`, `cwz_close(id)`, `cwz_crc(id, ptr, len)`, `cwz_add(id, name, name_len, ptr, len, flags)`, `cwz_finish(id)`, `cwz_output(id, out_ptr, out_len)`.
- `cwi_*` (`imaging/src/abi.stv`): stateless `cwi_info`, `cwi_decode` (writes upright pixels directly into caller's buffer), `cwi_inflate`, `cwi_resize`, `cwi_gradient`, `cwi_keep_changes`, `cwi_light_to_alpha`, `cwi_blur`, `cwi_shadow`, `cwi_convert`, `cwi_cover`; buffer-slot `cwi_encode_jpeg`, `cwi_encode_png`, `cwi_clean`, and `cwi_buf_free(id)`.
- `cwt_split(ptr, len, direction, by_script, out)` (`engine/src/text.stv`): pooled with Take-and-Put so concurrent threads never block or poison each other.
- Memory returned by `cwe_output`, `cwe_render`, `cwe_render_png`, `cwe_font_glyphs`, `cwe_font_face`, `cwe_image_facts`, and `cwe_worker_make` stays alive on that session until the next call on that session.
- Panic text comes from the thread-local panic hook registered via `stave_set_hooks` in `native/src/clef_host.c`.
- All five `stave_*` exports are kept local by `native/src/clef_writer.vers` so multiple Stave libraries can coexist in one process.

### Parts

What `cwe_worker_make` returns and `cwe_part_add` takes, one page or one template. Only engines with the same version of the format exchange them; it may change with any build. `u32` and `f64`, little-endian, aligned to 4. *Text* is a `u32` length and bytes, zero padded to 4.

| Offset | Header |
|---|---|
| 0 | `u32` 0x50464C43 (`CLFP`), format version 1, length of the part |
| 12 | checksum, 8 bytes: h = 0xCBF29CE484222325; for each 8 bytes from offset 20 on, and the last 4 if some are left: h = (h ^ value) * 0x9E3779B97F4A7C15, then h ^= h >> 32 |
| 20 | `u32` token of the document, template id or 0 for a page, flags (1: it uses blend modes, layers or masks itself; what its templates use, the document knows); then `f64` width, height |

After the header, each list with a `u32` count before it:

1. **Entries**, in the order in which their objects get numbers. A `u32` kind, then for 1 (a font gets its number here if no page used it before) the font id; for 2 (a marker image of a gradient, see [Documents that are only drawn](#documents-that-are-only-drawn)) its index; for 3 (an object)
   and 4 (a stream) `u32` 1 if it is to be written once per document, a SHA-256 of its content, a *body*, and for 4 the data.
2. **Fonts** that it uses: id, count, and per glyph `u32` id with bit 16 set if it was drawn, and its text for ToUnicode.
3. **Placements:** links and destinations, already in the coordinates of the page, and imported pages, whose links the document knows.
4. **Markers** for gradients, only in documents that are drawn.
5. After a single `u32`, the most layers inside each other: **templates** that it shows, by rising id, each with the most layers around it.
6. The resource dictionary, a *body*, and the content, a *text*. Neither has a count.

A *body* is PDF *text* without object numbers, and a list of places where they belong: `u32` position in the text, `u32` target. The upper two bits of a target are 0 for an earlier entry (counted from 1), 1 for a font, 2 for an image, 3 for a template; the rest is its number.

## Why one call per page

Measured on 2026-12-22, Apple silicon, .NET 10, `[LibraryImport]`, with an earlier prototype (`-O2`, bounds
checks). The page has 36 runs of 44 glyphs and 74 rectangles, which is the median page of the 94-page baseline report (`mutool trace`: median
36 runs, 1572 glyphs, 74 filled paths), but its 36 lines are identical, so it compresses unusually well. Median of 300 pages, three runs, including page
compression. An independent rerun gave 109 to 121 us per run call and 876 to 880 us per glyph call.

| Way of passing the page | Native calls | Time per page |
|---|---:|---:|
| Empty page | 2 | 4.9 us |
| One call per run, inputs through separate per-call allocations | 328 | 126 us |
| One call per run, inputs through one reused buffer | 112 | 113 us |
| One call per glyph | 1660 | 880-919 us |
| Copying the page's glyph records into the session buffer | | 0.2 us |

A call that reaches the engine and does almost nothing costs 22 ns.

- **One call per glyph is ruled out:** 8 times slower than one call per run. Most of that is the engine repeating per-run work, not the transition itself.
- **Batching is estimated to gain little over one call per run:** about 3 us of 113, up to 13 us if each run also allocates. Speed alone would not justify it.
- **The reasons for batching are:** a page is drawn completely or not at all; opcodes instead of a growing list of exports; the format can be recorded,
  compared and fuzzed in tests without the engine; the engine sees the whole page and can merge state between runs, where nearly all of the time goes.
- The batched call was not part of this measurement, because it did not exist yet.

## Direct native Stave build

`engine/` builds directly as a Stave `kind = "lib"` relocatable object (`host = "hooks"`, `panic = "return"`, `stack = "1MiB"`) for `x86_64-linux-v2`,
linked with `native/src/clef_host.c`, `native/src/clef_writer.c`, `native/src/clef_zip.c`, `imaging/native/clef_imaging.c`, and HarfBuzz 7.3.0
using Zig (`scripts/native/build.sh`).

- **Live now:** `linux-x64` (`x86_64-linux-gnu.2.17`) and `linux-musl-x64` (`x86_64-linux-musl`).
- **Planned:** `osx-arm64`, `osx-x64`, `linux-arm64`, `linux-musl-arm64`, `win-x64`, and `win-arm64` once Stave supports those native library targets.
- **Per-session quota:** `clef_host.c` tracks live allocations against a reference-counted 2 GiB `clef_account` via thread-local context and returns `NULL` on limit exceed.
- **Panic isolation:** `panic = "return"` invokes the thread-local panic hook without aborting the process. Poisoned sessions are marked dead and never closed via `cwe_close` / `cwz_close`.
- **Symbol isolation:** `native/src/clef_writer.vers` exports only `clefw_*` and `clefi_*`; the five `stave_*` library exports stay local.
