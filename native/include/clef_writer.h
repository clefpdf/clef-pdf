// C ABI v1 of the clef PDF writer library (clef_writer). Rules, page stream and threading: docs/ABI.md.
//
// - Every int32_t result is a CLEFW_* status. On failure, out parameters are 0 or null (exceptions are noted).
// - The library gives out numbers for its objects, never addresses. clefw_close closes any of them.
// - Input memory is only read during the call. A null pointer is allowed where the length is 0.
// - Strings are UTF-8 with a length, never null terminated. All data is little-endian.
// - One writer is one PDF document. Any thread may call it, one at a time; writers share nothing.
#ifndef CLEF_WRITER_H
#define CLEF_WRITER_H

#include <stdint.h>

#ifndef CLEFW_API
#define CLEFW_API
#endif

#ifdef __cplusplus
extern "C" {
#endif

#define CLEFW_ABI_VERSION 1  // clefw_init accepts 2 as well, which will be the version without the old names at the end of each header

// The number of an object of the library: a writer, worker, face, scan, buffer, result or zip. 0 is never one. A number is not given out twice in a process, and its
// parts mean nothing to the caller. Any value may be passed: what is not the number of an open object of the right kind gives CLEFW_ERR_HANDLE.
typedef uint64_t clefw_handle;

// After TRAP, MEMORY and LIMIT the object may have failed. Then its next call gives CLEFW_ERR_POISONED, and only clefw_close is useful. After all others it is unchanged.
enum {
  CLEFW_OK = 0,
  CLEFW_ERR_TRAP = 1,          // engine panic, bad memory access or stack exhausted
  CLEFW_ERR_POISONED = 2,      // the object failed in an earlier call
  CLEFW_ERR_BUSY = 3,          // another thread is inside this object; nothing was done
  CLEFW_ERR_ARGUMENT = 4,      // null pointer, bad id, not finite, malformed page stream
  CLEFW_ERR_MEMORY = 5,        // the OS refused memory, or a document needs more than 2 GiB
  CLEFW_ERR_CPU = 6,           // x64 without SSE4.2
  CLEFW_ERR_FORMAT = 7,        // the font, image or PDF cannot be used
  CLEFW_ERR_STATE = 8,         // wrong order of calls
  CLEFW_ERR_VERSION = 9,       // clefw_init: this library does not offer the requested ABI version
  CLEFW_ERR_UNSUPPORTED = 10,  // a call or flag that this build does not implement yet
  CLEFW_ERR_LIMIT = 11,        // too large: a PDF of more than 4 GiB - 1 bytes, which has failed; a text; a part of a zip
  CLEFW_ERR_HANDLE = 12        // closed, never given out, or of another kind; nothing was done
};

// ---- Library -----------------------------------------------------------------------------------------------------------

// Must be the first call in a process and succeed before any other except clefw_last_error. Checks the ABI version and
// the CPU, using only instructions every CPU of the architecture has. Cheap, may be repeated, safe from any thread.
CLEFW_API int32_t clefw_init(uint32_t abi_version);

// "engine=<sha256 of the native Stave object> rid=<rid>", null terminated, static.
CLEFW_API const char* clefw_build_info(void);

// Closes any object and frees what it returned. When other threads are inside of it, the last one to leave frees it; their calls end normally. From now on the
// number gives CLEFW_ERR_HANDLE, here too.
CLEFW_API int32_t clefw_close(clefw_handle object);

// Copies up to `capacity` bytes of the text for the last call of this thread that failed, whichever function of the library it was, and returns the full length
// (at most 1024). Every status except CLEFW_OK sets a text. POISONED gives that of the original failure.
CLEFW_API uint32_t clefw_last_error(uint8_t* utf8, uint32_t capacity);

// ---- Writer ------------------------------------------------------------------------------------------------------------

enum {
  // The document is made only to be drawn with clefw_render. Images become what the engine can draw: a damaged or progressive JPEG is decoded, and an image of more
  // than CLEFW_MAX_DRAWN_PIXELS or CLEFW_MAX_DRAWN_SIDE is made smaller. Without the flag such an image is embedded and clefw_render leaves it
  // out. The file is not compressed.
  // Strokes, gradients, outlined and bold text are exact on a picture only with this flag: the renderer behind clefw_render
  // simplifies them when it reads an ordinary file. The PDF of such a document shows gradients as empty boxes; do not keep it.
  CLEFW_FLAG_RASTER = 1,
  // The file is PDF/A-2b: XMP metadata, an sRGB output intent, a file identifier. clefw_form_pdf is refused with CLEFW_ERR_FORMAT.
  // The caller must not draw glyph 0, and keeps page sides between 3 and 14400 points.
  CLEFW_FLAG_PDFA = 2,
  // Embed CFF fonts whole. Otherwise clefw_finish makes a subset with HarfBuzz, as clefw_face_subset does. For tests that compare
  // the output with that of the engine alone. TrueType fonts are always subset.
  CLEFW_FLAG_WHOLE_CFF = 4
};
#define CLEFW_MAX_DRAWN_PIXELS 33554432
#define CLEFW_MAX_DRAWN_SIDE 16384

typedef struct {
  uint32_t size;   // sizeof(clefw_options)
  uint32_t flags;  // CLEFW_FLAG_*; an unknown one gives CLEFW_ERR_UNSUPPORTED
} clefw_options;

// options may be null.
CLEFW_API int32_t clefw_create(const clefw_options* options, clefw_handle* writer);

// Tracked heap bytes currently in use by a writer or worker (capped at 2 GiB per session). A call like any other: 0 while another thread is inside, whose calls
// may get CLEFW_ERR_BUSY meanwhile. 0 too when there is no such writer or worker.
CLEFW_API uint64_t clefw_memory_size(clefw_handle writer);

// Allowed until clefw_finish. A second call for the same key replaces the value. Dates are PDF date strings.
enum {
  CLEFW_INFO_TITLE = 0,
  CLEFW_INFO_AUTHOR = 1,
  CLEFW_INFO_SUBJECT = 2,
  CLEFW_INFO_KEYWORDS = 3,
  CLEFW_INFO_CREATOR = 4,
  CLEFW_INFO_PRODUCER = 5,
  CLEFW_INFO_CREATION_DATE = 6,
  CLEFW_INFO_MOD_DATE = 7,
  CLEFW_INFO_LANGUAGE = 8  // of the text, as in BCP 47, such as "en-GB"
};
CLEFW_API int32_t clefw_info(clefw_handle writer, uint32_t key, const uint8_t* utf8, uint32_t length);

// Adds an entry to the outline, which viewers show beside the pages. `name` is that of a CLEFW_OP_DEST on any page; without one, the entry
// leads nowhere. Entries stand in the order of the calls. `level` is 0 at the top and at most one more than that of the entry before, below which the new one
// then stands. Allowed until clefw_finish. Both texts are UTF-8. No effect with CLEFW_FLAG_RASTER.
CLEFW_API int32_t clefw_bookmark(clefw_handle writer, const uint8_t* title, uint32_t title_length, const uint8_t* name, uint32_t name_length,
                                 uint32_t level);

// ---- Resources ---------------------------------------------------------------------------------------------------------
// Allowed until clefw_finish. Ids start at 1. Fonts have their own ids; images and forms share theirs.

// `data` is a complete TrueType or OpenType font file with one face (no .ttc). The writer keeps a copy, takes glyph count,
// advances and CIDs from it, notes the glyphs used by each page, and embeds the subset in clefw_finish. An unused font is not
// embedded. CLEFW_ERR_FORMAT: not a font, a collection, no `glyf` or `CFF ` outlines, or color glyphs without CLEFW_FONT_COLOR.
enum {
  // The writer keeps no copy of the file; a font that a page uses must get clefw_font_data before clefw_finish, which else returns
  // CLEFW_ERR_STATE. For large fonts. The flag has no effect with CLEFW_FLAG_RASTER, which needs the outlines.
  CLEFW_FONT_LATE = 1,
  // Accept a font with `COLR`, `sbix` or `CBDT`. The caller draws its color glyphs itself, as paths and images.
  CLEFW_FONT_COLOR = 2
};
CLEFW_API int32_t clefw_font_add(clefw_handle writer, const uint8_t* data, uint32_t length, uint32_t flags, uint32_t* font);

// The same for an open face of clef_font.h, also one of a collection. The writer copies only the tables that pages need, and keeps the face open until clefw_finish has
// succeeded, or until its own end; the caller may close it at once. clefw_finish makes the subset with HarfBuzz. It embeds the whole font when that is not possible, or
// when the subset of a damaged font cannot be used.
// glyphs, count: if count is not 0, the font gets these glyphs now, no others, and the face is not kept. CLEFW_ERR_ARGUMENT: an id is not below the glyph count.
// flags: 0 or CLEFW_FONT_COLOR, which makes no difference with glyphs. In a CLEFW_FLAG_RASTER document the outlines are copied at once.
CLEFW_API int32_t clefw_font_face(clefw_handle writer, clefw_handle face, uint32_t flags, const uint32_t* glyphs, uint32_t count, uint32_t* font);

// The glyphs of a font that pages have used so far, rising, for clefw_face_subset of clef_font.h. Glyph 0 is included only if it was
// drawn. The view is valid until the next call on this writer other than clefw_memory_size.
CLEFW_API int32_t clefw_font_glyphs(clefw_handle writer, uint32_t font, const uint32_t** glyphs, uint32_t* count);

// The file to embed for a font, in place of what the writer would embed: the result of clefw_face_subset, or any other font file
// in which the used glyphs have the same ids, outlines and widths. Call it when all pages are done; a later page may use only
// glyphs that the file has. A second call replaces the first. Pages stay as they are. flags must be 0. Allowed for every font, but clefw_finish
// replaces the data of one from clefw_font_face. CLEFW_ERR_FORMAT: not such a font, or it numbers a used glyph differently.
CLEFW_API int32_t clefw_font_data(clefw_handle writer, uint32_t font, const uint8_t* data, uint32_t length, uint32_t flags);

enum {
  // clefw_render repeats the pixels of an image that it has to enlarge. Without the flag it mixes those next to each other. An image that becomes smaller is
  // always smooth. No effect in a PDF, where the viewer decides.
  CLEFW_IMAGE_REPEAT = 1,
  CLEFW_IMAGE_REENCODE = 2,  // jpeg_quality counts also for a file that could stay as it is
  CLEFW_IMAGE_REFER = 4      // a JPEG file that stays as it is need not be copied, see CLEFW_IMAGE_REFERRED. Only for clefw_image_add
};

typedef struct {
  uint32_t size;          // sizeof(clefw_image_options); only the fields it covers are read
  uint32_t flags;         // CLEFW_IMAGE_*; an unknown one gives CLEFW_ERR_UNSUPPORTED
  uint32_t max_pixels;    // an image with more pixels is made smaller, in proportion; 0: no limit
  uint32_t jpeg_quality;  // 1 to 100: an image without transparent pixels is stored as JPEG of this quality. 0: no pixel changes
} clefw_image_options;

enum {
  // The file was not copied. The next call on this writer must be clefw_output; only clefw_memory_size and clefw_close may come before it, any other gives
  // CLEFW_ERR_STATE. Its bytes end where the file belongs: the caller writes them, then all `length` bytes of its file, and goes on as usual.
  CLEFW_IMAGE_REFERRED = 1
};

typedef struct {
  uint32_t size;           // sizeof(clefw_image_info), set by the caller
  uint32_t flags;          // CLEFW_IMAGE_REFERRED or 0
  uint32_t image;
  uint32_t width, height;  // pixels in the document, stored the way they are in the file
  uint32_t orientation;    // 1 to 8 as in EXIF; the caller applies it
} clefw_image_info;

// Any image file that clefi_decode of clef_imaging.h reads. It stays as it is if a PDF can contain it (JPEG but CMYK, PNG with 8 bits per channel and not interlaced),
// CLEFW_IMAGE_REENCODE does not apply, and it has at most max_pixels. Otherwise it is decoded, made smaller if needed, and stored as JPEG of jpeg_quality when it is
// opaque; with quality 0 without loss, except that a JPEG file becomes a JPEG of quality 90. In a CLEFW_FLAG_RASTER document jpeg_quality has no effect.
// options may be null.
// CLEFW_ERR_FORMAT: not an image, too damaged, or more than 2^28 pixels that have to be decoded.
CLEFW_API int32_t clefw_image_add(clefw_handle writer, const uint8_t* data, uint32_t length, const clefw_image_options* options, clefw_image_info* info);

// The same for pixels: rows from top to bottom, `stride` bytes apart (at least 4 * width), bytes R, G, B, A, alpha not premultiplied. CLEFW_IMAGE_REENCODE has no
// effect. No soft mask is written when every alpha is 255.
CLEFW_API int32_t clefw_image_pixels(clefw_handle writer, const uint8_t* rgba, uint32_t width, uint32_t height, uint32_t stride, const clefw_image_options* options,
                                     clefw_image_info* info);

// A page (from 0) of another PDF, drawn with CLEFW_OP_IMAGE like an image, as vectors and text. width and height are its size
// in points, turned upright by /Rotate. It is not isolated, so its blend modes act on what is below it. Its links to URIs and
// named destinations come along, and the destinations in the catalog's /Dests that point to the page. Equal objects of
// several imports are written once. CLEFW_ERR_FORMAT: not readable, or encrypted. CLEFW_ERR_ARGUMENT: length 0, no such page.
// (Builds before this call existed answer CLEFW_ERR_UNSUPPORTED.)
CLEFW_API int32_t clefw_form_pdf(clefw_handle writer, const uint8_t* pdf, uint32_t length, uint32_t page, uint32_t* image,
                                 float* width, float* height);

// ---- Templates ---------------------------------------------------------------------------------------------------------
// Content that is written once and shown on any number of pages by CLEFW_OP_TEMPLATE. It may be filled after the pages that show it
// are done and taken by clefw_output, such as the 12 in "page 3 of 12". Templates have ids of their own, from 1.

// Allowed until clefw_finish. A template that nothing shows and that is never filled leaves nothing in the file.
CLEFW_API int32_t clefw_template_reserve(clefw_handle writer, uint32_t* id);

// Gives a template its content, once. `commands` is a page stream, checked as a whole like that of a page. Its origin comes to the point
// that CLEFW_OP_TEMPLATE names; what is farther than CLEFW_TEMPLATE_REACH points from it is cut off. Not allowed in it, with
// CLEFW_ERR_ARGUMENT: links and destinations, also those of an imported page; this template or one reserved later; and nesting beyond
// CLEFW_MAX_TEMPLATES or, with those around it, CLEFW_MAX_RASTER_LAYERS. CLEFW_ERR_STATE: it was filled before.
// clefw_finish returns CLEFW_ERR_STATE while a page or a filled template shows a template that has no content.
CLEFW_API int32_t clefw_template_fill(clefw_handle writer, uint32_t id, const uint8_t* commands, uint32_t length);
#define CLEFW_TEMPLATE_REACH 32000
#define CLEFW_MAX_TEMPLATES 8  // templates inside each other

// ---- Pages and output --------------------------------------------------------------------------------------------------

// Adds one whole page. width and height are in points, finite and greater than 0. `commands` is a page stream, see below; it
// needs no alignment. The whole stream is checked first, so on CLEFW_ERR_ARGUMENT no page is added.
CLEFW_API int32_t clefw_page(clefw_handle writer, float width, float height, const uint8_t* commands, uint32_t length);

// ---- Pages made on several threads ----
// clefw_page does two things. It turns the page stream into PDF objects, which takes nearly all of the time and depends on no other page.
// Then it adds them to the document. A worker does the first part in an engine of its own:
//
//   clefw_worker_page(worker, width, height, commands, length, &part, &part_length);  // any thread; one call at a time per worker
//   clefw_part_add(writer, part, part_length);                                        // in the order of the pages
//
// The file is the same, byte for byte, as with clefw_page in the same order, whichever worker made which page.
// A worker for the pages of this writer, with the writer's flags. It can use every font, image and template of the writer, those added
// later too, from the moment on when the call that added it has returned. It keeps no font files, only what it needs of the fonts it has
// used. Its memory does not grow with the number of pages. Counts as a call on the writer. Not after clefw_finish. Either of the two may be closed first.
CLEFW_API int32_t clefw_worker_create(clefw_handle writer, clefw_handle* worker);

// Everything that clefw_page or clefw_template_fill would do with this input before it is added, with the same checks and errors; a
// failure concerns the worker, not the writer. The part is a view with the lifetime of clefw_output, on this worker. Copy it, or add it
// before the worker is used again. It says nothing about the machine and can be added only to the writer that the worker belongs to.
CLEFW_API int32_t clefw_worker_page(clefw_handle worker, float width, float height, const uint8_t* commands, uint32_t length,
                                    const uint8_t** part, uint32_t* part_length);
CLEFW_API int32_t clefw_worker_template(clefw_handle worker, uint32_t id, const uint8_t* commands, uint32_t length,
                                        const uint8_t** part, uint32_t* part_length);

// Adds a part: the page becomes the next one, the template is filled. CLEFW_ERR_ARGUMENT: the part is damaged or of another writer, or a
// template would be nested too deeply; nothing was added. CLEFW_ERR_STATE: the template was filled before.
CLEFW_API int32_t clefw_part_add(clefw_handle writer, const uint8_t* part, uint32_t length);

// ---- The end ----

// Writes fonts, page tree, destinations and trailer. Needs at least one page. Afterwards only clefw_output, the three to draw,
// clefw_memory_size and clefw_close are allowed.
CLEFW_API int32_t clefw_finish(clefw_handle writer);

// The PDF bytes produced and not yet returned; length 0 when there are none. The pieces in order are the file. The view is
// valid until the next call on this writer other than clefw_memory_size, and that call frees the memory.
CLEFW_API int32_t clefw_output(clefw_handle writer, const uint8_t** data, uint32_t* length);

// Draws a page (from 0) of the finished document into width * height pixels, top left corner at the page's top left,
// `scale` pixels per point. The page background is `background`, a color as in the page stream; 0 is transparent.
// The view has the same lifetime as in clefw_output: 4 * width * height bytes R, G, B, A, alpha not premultiplied, no padding.
// CLEFW_ERR_STATE before clefw_finish, and when clefw_output was called before: drawing needs the whole file.
CLEFW_API int32_t clefw_render(clefw_handle writer, uint32_t page, uint32_t width, uint32_t height, float scale,
                               uint32_t background, const uint8_t** pixels, uint32_t* length);

// The same picture, written to a buffer of the caller with rows `stride` bytes apart, at least 4 * width. `capacity` is its size in bytes,
// at least stride * (height - 1) + 4 * width. Bytes between the rows are not touched, and nothing is on failure.
CLEFW_API int32_t clefw_render_into(clefw_handle writer, uint32_t page, uint32_t width, uint32_t height, float scale,
                                    uint32_t background, uint8_t* pixels, uint64_t capacity, uint32_t stride);

// The same picture as a PNG file: 8 bits per channel, no alpha channel when every pixel is opaque. The view is as in clefw_output.
CLEFW_API int32_t clefw_render_png(clefw_handle writer, uint32_t page, uint32_t width, uint32_t height, float scale,
                                   uint32_t background, const uint8_t** png, uint32_t* length);

// ---- Old names ---------------------------------------------------------------------------------------------------------

// clefw_close, but 0 is allowed and does nothing.
CLEFW_API int32_t clefw_destroy(clefw_handle writer);
CLEFW_API int32_t clefw_worker_destroy(clefw_handle worker);
// clefw_last_error. The object does not matter.
CLEFW_API uint32_t clefw_error(clefw_handle writer, uint8_t* utf8, uint32_t capacity);
CLEFW_API uint32_t clefw_worker_error(clefw_handle worker, uint8_t* utf8, uint32_t capacity);
CLEFW_API uint64_t clefw_worker_memory_size(clefw_handle worker);  // clefw_memory_size

// flags: 0 or CLEFW_IMAGE_REPEAT. A JPEG or PNG file as it is; CLEFW_ERR_FORMAT when that is not possible, or when a CLEFW_FLAG_RASTER document cannot draw it.
// A CMYK JPEG is embedded without its color profile, and refused with CLEFW_FLAG_PDFA.
CLEFW_API int32_t clefw_image_file(clefw_handle writer, const uint8_t* data, uint32_t length, uint32_t flags, uint32_t* image,
                                   uint32_t* width, uint32_t* height);
// Pixels as in clefw_image_pixels. CLEFW_ERR_ARGUMENT when a CLEFW_FLAG_RASTER document cannot draw so many.
CLEFW_API int32_t clefw_image_rgba(clefw_handle writer, const uint8_t* pixels, uint32_t width, uint32_t height,
                                   uint32_t stride, uint32_t flags, uint32_t* image);
// As clefw_image_add, but the file is always decoded, and with quality 0 stored without loss. options->flags: 0 or CLEFW_IMAGE_REPEAT.
CLEFW_API int32_t clefw_image_decode(clefw_handle writer, const uint8_t* data, uint32_t length, const clefw_image_options* options,
                                     uint32_t* image, uint32_t* width, uint32_t* height, uint32_t* orientation);

// ---- Page stream -------------------------------------------------------------------------------------------------------
// Records without gaps. Each is a clefw_record followed by `length` bytes of body, and `length` is a multiple of 4. The
// structs below are the exact byte layout: no padding, fields in this order. Lengths are points, origin top left, y down.
// Every float must be finite. Colors are r | g << 8 | b << 16 | a << 24, not premultiplied.

enum {
  CLEFW_OP_MATRIX = 1,
  CLEFW_OP_RECT = 2,
  CLEFW_OP_GLYPHS = 3,
  CLEFW_OP_IMAGE = 4,
  CLEFW_OP_LINK_URI = 5,
  CLEFW_OP_LINK_DEST = 6,
  CLEFW_OP_DEST = 7,
  CLEFW_OP_SAVE = 8,        // no body. Keeps the matrix and the clip
  CLEFW_OP_RESTORE = 9,     // no body. Brings back those of the matching SAVE
  CLEFW_OP_CLIP = 10,
  CLEFW_OP_PATH = 11,
  CLEFW_OP_GRADIENT = 12,
  CLEFW_OP_TEXT = 13,
  CLEFW_OP_IMAGE_BLEND = 14,
  CLEFW_OP_LAYER = 15,
  CLEFW_OP_LAYER_MASK = 16,
  CLEFW_OP_LAYER_END = 17,  // no body. Back to the matrix and clip at LAYER
  CLEFW_OP_TEMPLATE = 18
};

typedef struct {
  uint32_t op;
  uint32_t length;
} clefw_record;

// Replaces the current matrix: x' = a x + c y + e, y' = b x + d y + f. Identity at page start.
typedef struct {
  float a, b, c, d, e, f;
} clefw_op_matrix;

typedef struct {
  float x, y, w, h;
  uint32_t color;
} clefw_op_rect;

// Followed by glyph_count clefw_glyph, then text_length UTF-16 units, then two zero bytes if text_length is odd.
typedef struct {
  uint32_t font;
  float size;          // greater than 0
  float x, y;          // origin of the run, on the baseline
  uint32_t color;
  float skew_x;        // x' = x + skew_x * y around the glyph's origin, y down; -0.25 leans to the right
  float bold_width;    // 0, or the line width in points for also stroking the outline (miter joins, limit 4)
  uint32_t glyph_count;
  uint32_t text_length;
} clefw_op_glyphs;

typedef struct {
  uint32_t id;       // glyph id in the font file, below its glyph count
  float x, y;        // relative to the run's origin
  uint32_t cluster;  // index into the run's text; never decreasing; below text_length, or 0 when text_length is 0
} clefw_glyph;

// Stretches the whole image to the box; the first row is at y.
typedef struct {
  uint32_t image;
  float x, y, w, h;
} clefw_op_image;

// CLEFW_OP_LINK_URI and CLEFW_OP_LINK_DEST. Followed by text_length bytes of UTF-8, not 0, and zero bytes up to a multiple
// of 4. The text is the URI, or the name of a destination on any page, earlier or later.
typedef struct {
  float x, y, w, h;
  uint32_t text_length;
} clefw_op_link;

// Followed by the name, as in clefw_op_link. The last definition of a name in the document wins.
typedef struct {
  float x, y;
  uint32_t text_length;
} clefw_op_dest;

// SAVE, LAYER and LAYER_MASK nest to at most this depth, and must be closed in order, all before the page ends. A page of a
// CLEFW_FLAG_RASTER document has at most CLEFW_MAX_RASTER_LAYERS layers inside each other.
#define CLEFW_MAX_NESTING 64
#define CLEFW_MAX_RASTER_LAYERS 6

enum {
  CLEFW_BLEND_NORMAL = 0,
  CLEFW_BLEND_MULTIPLY = 1,
  CLEFW_BLEND_SCREEN = 2,
  CLEFW_BLEND_OVERLAY = 3,
  CLEFW_BLEND_DARKEN = 4,
  CLEFW_BLEND_LIGHTEN = 5,
  CLEFW_BLEND_COLOR_DODGE = 6,
  CLEFW_BLEND_COLOR_BURN = 7,
  CLEFW_BLEND_HARD_LIGHT = 8,
  CLEFW_BLEND_SOFT_LIGHT = 9,
  CLEFW_BLEND_DIFFERENCE = 10,
  CLEFW_BLEND_EXCLUSION = 11,
  CLEFW_BLEND_HUE = 12,
  CLEFW_BLEND_SATURATION = 13,
  CLEFW_BLEND_COLOR = 14,
  CLEFW_BLEND_LUMINOSITY = 15
};

typedef struct {
  uint32_t color;     // with a gradient, only its alpha counts and multiplies that of the gradient
  uint32_t gradient;  // 0, or the number (from 1) of a GRADIENT record earlier in this page
  uint32_t blend;     // CLEFW_BLEND_*
} clefw_paint;

// A path is verb_count bytes CLEFW_VERB_*, zero bytes up to a multiple of 4, then number_count floats: the points of all verbs.
// The first verb, and one after CLOSE, is MOVE.
enum {
  CLEFW_VERB_MOVE = 0,   // x y
  CLEFW_VERB_LINE = 1,   // x y
  CLEFW_VERB_CUBIC = 2,  // x1 y1 x2 y2 x y
  CLEFW_VERB_CLOSE = 3
};

// Followed by a path. Limits drawing to its inside too, under the current matrix; later matrices do not move it. An empty path leaves
// nothing to draw on. Links and destinations are not clipped.
typedef struct {
  uint32_t rule;  // 0 nonzero, 1 even-odd
  uint32_t verb_count;
  uint32_t number_count;
} clefw_op_clip;

enum { CLEFW_PAINT_FILL = 1, CLEFW_PAINT_STROKE = 2, CLEFW_PAINT_EVEN_ODD = 4 };

// Followed by dash_count floats, then a path. Fill and stroke together are one shape: a transparent color does not show the overlap.
typedef struct {
  clefw_paint paint;
  uint32_t flags;       // CLEFW_PAINT_FILL, CLEFW_PAINT_STROKE or both; CLEFW_PAINT_EVEN_ODD for the fill
  float width;          // not negative; 0 is the thinnest line of the device
  float miter_limit;    // at least 1; a longer miter becomes a bevel
  uint32_t cap;         // 0 butt, 1 round, 2 square
  uint32_t join;        // 0 miter, 1 round, 2 bevel
  float dash_phase;     // not negative
  uint32_t dash_count;  // 0, or an even number of lengths (line, gap, ..), none negative and not all 0
  uint32_t verb_count;
  uint32_t number_count;
} clefw_op_path;

// Draws nothing; defines the next gradient of this page. Followed by stop_count (at least 2) clefw_stop. The offset of the first is 0, of
// the last 1, and they never fall; equal ones make a sharp edge. Colors and alpha are interpolated separately.
typedef struct {
  uint32_t kind;              // CLEFW_GRADIENT_*
  uint32_t extend;            // 1: the first color goes on before the start; 2: the last one after the end
  float a, b, c, d, e, f;     // from the gradient's coordinates to the current ones where it is used; not singular
  float geometry[6];          // linear: x0 y0 x1 y1 0 0; radial: x0 y0 r0 x1 y1 r1; sweep: x y start end 0 0, in degrees
                              // clockwise from the right, 0 <= start < end <= 360
  uint32_t stop_count;
} clefw_op_gradient;
enum { CLEFW_GRADIENT_LINEAR = 1, CLEFW_GRADIENT_RADIAL = 2, CLEFW_GRADIENT_SWEEP = 3 };

typedef struct {
  float offset;
  uint32_t color;
} clefw_stop;

// GLYPHS with a paint, a horizontal scale and an outline. Followed by glyphs and text as in clefw_op_glyphs.
typedef struct {
  clefw_paint paint;
  uint32_t flags;     // CLEFW_PAINT_FILL, CLEFW_PAINT_STROKE or both
  float line_width;   // of the outline
  float miter_limit;
  uint32_t join;
  uint32_t font;
  float size;
  float x, y;
  float scale_x;      // not 0; widens glyphs, not the distances between them
  float skew_x;
  float bold_width;   // added to the outline; needs CLEFW_PAINT_FILL
  uint32_t glyph_count;
  uint32_t text_length;
} clefw_op_text;

typedef struct {
  uint32_t image;
  float x, y, w, h;
  uint32_t alpha;  // 0 to 255
  uint32_t blend;
} clefw_op_image_blend;

enum { CLEFW_LAYER_BOUNDS = 1, CLEFW_LAYER_ISOLATED = 2 };

// What follows is drawn on a transparent sheet, and put on the page as a whole by LAYER_END, under the clip at LAYER.
typedef struct {
  float x, y, w, h;  // with CLEFW_LAYER_BOUNDS: what is outside may be cut off
  uint32_t alpha;    // 0 to 255
  uint32_t blend;
  uint32_t flags;    // CLEFW_LAYER_*. Without ISOLATED, blend modes inside also see what is below the layer
} clefw_op_layer;

// At most once in a layer. What follows until LAYER_END is not shown: it is the mask for the layer's content. Starts with the matrix
// and clip at LAYER.
typedef struct {
  uint32_t kind;  // 0: shown where the mask is opaque; 1: where it is light, with black where it paints nothing
} clefw_op_layer_mask;

// Shows a template with its origin at x, y under the current matrix, clip and layer. The template may still be empty. What it draws does not
// depend on colors or line styles used before.
typedef struct {
  uint32_t id;
  float x, y;
} clefw_op_template;

#if defined(__cplusplus)
#define CLEFW_ASSERT_SIZE(type, bytes) static_assert(sizeof(type) == (bytes), #type)
#else
#define CLEFW_ASSERT_SIZE(type, bytes) _Static_assert(sizeof(type) == (bytes), #type)
#endif
CLEFW_ASSERT_SIZE(clefw_options, 8);
CLEFW_ASSERT_SIZE(clefw_record, 8);
CLEFW_ASSERT_SIZE(clefw_op_matrix, 24);
CLEFW_ASSERT_SIZE(clefw_op_rect, 20);
CLEFW_ASSERT_SIZE(clefw_op_glyphs, 36);
CLEFW_ASSERT_SIZE(clefw_glyph, 16);
CLEFW_ASSERT_SIZE(clefw_op_image, 20);
CLEFW_ASSERT_SIZE(clefw_op_link, 20);
CLEFW_ASSERT_SIZE(clefw_op_dest, 12);
CLEFW_ASSERT_SIZE(clefw_paint, 12);
CLEFW_ASSERT_SIZE(clefw_op_clip, 12);
CLEFW_ASSERT_SIZE(clefw_op_path, 48);
CLEFW_ASSERT_SIZE(clefw_op_gradient, 60);
CLEFW_ASSERT_SIZE(clefw_stop, 8);
CLEFW_ASSERT_SIZE(clefw_op_text, 64);
CLEFW_ASSERT_SIZE(clefw_op_image_blend, 28);
CLEFW_ASSERT_SIZE(clefw_op_layer, 28);
CLEFW_ASSERT_SIZE(clefw_op_layer_mask, 4);
CLEFW_ASSERT_SIZE(clefw_op_template, 12);
CLEFW_ASSERT_SIZE(clefw_image_options, 16);
CLEFW_ASSERT_SIZE(clefw_image_info, 24);
#undef CLEFW_ASSERT_SIZE

#ifdef __cplusplus
}
#endif

#endif
