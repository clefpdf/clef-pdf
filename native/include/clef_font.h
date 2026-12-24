// Fonts: faces, names, metrics, shaping, outlines, colors and subsets. Part of clef_writer, with its rules:
//
// - Every int32_t result is a CLEFW_* status. On failure, out parameters are 0 or null.
// - Input memory (font files, text, ids, options) is only read during the call. A null pointer is allowed where the count is 0.
// - Before clefw_init has succeeded, the calls that make a face or a buffer and clefw_face_count return CLEFW_ERR_STATE: on x64 HarfBuzz
//   is compiled for SSE4.2, like the engine.
//
// Memory. The library owns faces, buffers and scans; clefw_close closes them. A face keeps its own copy of the font file. Results of calls
// with a buffer belong to that buffer, and stay valid until the next call with it, or its close. They do not depend on the face, which may be closed
// before. Names and clefw_face_data belong to the face or scan. The caller frees nothing else.
//
// Threads. A face never changes after clefw_face_open: any number of threads may use it at the same time, and may close it. The same holds for scans. A
// buffer is used by one thread at a time; a second concurrent call gets CLEFW_ERR_BUSY.
//
// A buffer holds the last four faces that it was used with, so that threads with a buffer each share a face without waiting for each other. The memory of a face
// that was closed goes when the buffers that hold it are used with a face that they do not hold, or are closed. A writer holds the faces of clefw_font_face too.
//
// Out of memory. HarfBuzz reads tables on first use and remembers a table it had no memory for as missing. So when memory runs out
// inside a call that uses a face, the face has failed: that call, calls running on other threads, and all later ones return
// CLEFW_ERR_MEMORY and never wrong glyphs. Close the face and open it again.
//
// Damaged files. clefw_face_open checks what layout needs, and refuses the file otherwise. Later calls never fail because of the file, except
// where they say so; tables that only they need count as missing when they are damaged.
#ifndef CLEF_FONT_H
#define CLEF_FONT_H

#include "clef_writer.h"

#ifdef __cplusplus
extern "C" {
#endif

// "7.3.0", null terminated, static.
CLEFW_API const char* clefw_harfbuzz_version(void);

// ---- Faces -------------------------------------------------------------------------------------------------------------

// The number of faces in a font file: 1 for TrueType, OpenType and WOFF, up to 256 for a collection (.ttc). It looks at the first bytes
// only. CLEFW_ERR_FORMAT if it is not a font; so when clefw_face_open gives CLEFW_ERR_FORMAT after this has succeeded, the font is damaged.
CLEFW_API int32_t clefw_face_count(const uint8_t* data, uint32_t length, uint32_t* count);

// Opens face `index` (from 0). Lengths returned by clefw_face_advances and clefw_shape_text are in units of 1/`scale` em, rounded; `scale`
// is at most 1048576, and 0 means the face's own units per em. A variable font is used at its default instance. A WOFF file (version
// 1.0) is unpacked, if the font in it has at most 256 MiB. CLEFW_ERR_ARGUMENT: also when there is no face with this index.
CLEFW_API int32_t clefw_face_open(const uint8_t* data, uint32_t length, uint32_t index, uint32_t scale, clefw_handle* face);

// Would clefw_font_face take this face, with CLEFW_FONT_COLOR? CLEFW_OK, or CLEFW_ERR_FORMAT with the reason.
CLEFW_API int32_t clefw_face_check(clefw_handle face);

// Another face of the same file, or the same one with another scale, without a second copy of the file. Either may be closed first.
CLEFW_API int32_t clefw_face_sibling(clefw_handle face, uint32_t index, uint32_t scale, clefw_handle* sibling);

typedef struct {
  uint32_t tag;  // 'wght' is 0x77676874
  float value;   // in the units of `fvar`; brought into the range of the axis
} clefw_axis;
// One instance of a variable font with `glyf` outlines, as a font of its own without any axes: with outlines, widths, metrics, characters and names.
// Its file has no layout and color tables, but clefw_shape_text uses those of the font it comes from, which may be closed. Glyph ids stay the
// same. Axes that are not named, or that the font does not have, are at their default. CLEFW_ERR_FORMAT: not such a font.
CLEFW_API int32_t clefw_face_instance(clefw_handle face, const clefw_axis* axes, uint32_t count, uint32_t scale, clefw_handle* instance);

typedef struct {
  uint32_t tag;
  float minimum, standard, maximum;
  uint32_t name_length;  // 0 when the font gives it no name
  uint16_t name[59];     // UTF-16, English if there is that; longer ones are cut
} clefw_axis_info;
// Axis `index` (from 0) of a variable font. CLEFW_ERR_ARGUMENT: the font has no axis with this index, or is not variable.
CLEFW_API int32_t clefw_face_axis(clefw_handle face, uint32_t index, clefw_axis_info* info);

enum {
  CLEFW_FACE_TRUETYPE = 1,  // `glyf` outlines
  CLEFW_FACE_CFF = 2,       // `CFF ` outlines
  CLEFW_FACE_CFF2 = 4,      // `CFF2` outlines; cannot be subset
  CLEFW_FACE_VARIABLE = 8,  // has `fvar`
  CLEFW_FACE_COLOR = 16,    // has color or bitmap glyphs: `COLR`, `CBDT`, `sbix` or `SVG `. Its outlines may be empty
  CLEFW_FACE_OS2 = 32,      // has `OS/2`; without it the fields marked OS/2 are 0
  // The file has one face, and a table outside of it or outlines that cannot be found. Text is laid out, but glyphs may be missing.
  CLEFW_FACE_LOST_TABLES = 64,
  // The style's name has only the words Regular, Bold, Italic and Oblique. Some fonts give the same weight, width and slant to "Regular"
  // and "Ornaments"; then the plain one is meant.
  CLEFW_FACE_PLAIN_STYLE = 128,
  CLEFW_FACE_XPS = 256      // has all tables that a font in an XPS file needs
};

enum { CLEFW_SLANT_UPRIGHT = 0, CLEFW_SLANT_ITALIC = 1, CLEFW_SLANT_OBLIQUE = 2 };

// Numbers exactly as in the file, in font units and y up; missing tables and fields are 0. Which of the three ascents to use is
// the caller's choice.
typedef struct {
  uint32_t size;  // set to sizeof(clefw_face_info) before the call; only the fields it covers are written
  uint32_t flags;
  uint32_t glyph_count;
  uint32_t units_per_em;
  int32_t x_min, y_min, x_max, y_max;               // head
  int32_t mac_style;                                // head: 1 bold, 2 italic
  int32_t ascent, descent, line_gap;                // hhea; descent is negative
  int32_t typo_ascent, typo_descent, typo_line_gap; // OS/2
  int32_t win_ascent, win_descent;                  // OS/2; win_descent is positive
  int32_t x_height, cap_height;                     // OS/2 version 2 and later
  int32_t strikeout_position, strikeout_size;       // OS/2
  int32_t weight, width;                            // OS/2: 1 to 1000, 1 to 9
  int32_t selection;                                // OS/2 fsSelection
  int32_t embedding;                                // OS/2 fsType
  int32_t underline_position, underline_size;       // post
  int32_t italic_angle;                             // post, 16.16 degrees counterclockwise
  int32_t fixed_pitch;                              // post, 0 or 1
  // For choosing a face. From OS/2 and all other places that can say "bold" or "italic", corrected where fonts often are wrong.
  uint32_t style_weight, style_width, style_slant;  // 1 to 1000; 1 to 9; CLEFW_SLANT_*
} clefw_face_info;
CLEFW_API int32_t clefw_face_get_info(clefw_handle face, clefw_face_info* info);

enum { CLEFW_METRICS_UNDERLINE = 1 };  // the font itself states the underline

// For text of a given size, y down from the baseline: `ascent` is normally negative.
// ascent, descent: from `hhea`; when both are 0 there, the typographic ones of OS/2, then the Windows ones. Rounded to 1/65536 em.
// x_height: from OS/2; else the average height of x and o in `glyf`; else half an em.
// Underline: from `post`; else 0.15 and 0.2 of x_height. Strikeout: always 0.15 and -0.6 of x_height; clefw_face_info has the numbers of OS/2.
typedef struct {
  uint32_t size;  // set to sizeof(clefw_face_metrics) before the call; only the fields it covers are written
  uint32_t flags;
  float ascent, descent, x_height;
  float underline_thickness, underline_position;
  float strikeout_thickness, strikeout_position;
  // Not used by layout.
  float leading;
  float top, bottom, x_min, x_max;  // of all glyphs, from `head`
  float average_width;              // from OS/2, else maximum_width
  float maximum_width;              // x_max - x_min
  float cap_height;                 // from OS/2, else the height of H, else 0
} clefw_face_metrics;
// `em` is the font size, greater than 0.
CLEFW_API int32_t clefw_face_get_metrics(clefw_handle face, float em, clefw_face_metrics* metrics);

enum {
  CLEFW_NAME_FAMILY = 0,          // the name the font is known by, English if there is one
  CLEFW_NAME_SUBFAMILY = 1,       // of the style, such as "Bold Italic"
  CLEFW_NAME_FAMILIES = 2,        // the family in every language of the font, in file order
  CLEFW_NAME_LEGACY_FAMILIES = 3, // from before families had more than four faces, such as "Lato Light"
  CLEFW_NAME_POSTSCRIPT = 4       // such as "Lato-Bold"
};
// One name in UTF-16. Length 0 and null when there is none with this index; only the two lists have more than index 0. Belongs to the face.
CLEFW_API int32_t clefw_face_name(clefw_handle face, uint32_t kind, uint32_t index, const uint16_t** text, uint32_t* length);

// A font file with this face only, tables unchanged. For a file with one face it is that file, or what was in the WOFF file. Belongs
// to the face; the same address each time.
CLEFW_API int32_t clefw_face_data(clefw_handle face, const uint8_t** data, uint32_t* length);

// glyphs[i] is the glyph for the character codepoints[i] according to `cmap`, 0 if there is none.
CLEFW_API int32_t clefw_face_glyphs(clefw_handle face, const uint32_t* codepoints, uint32_t count, uint32_t* glyphs);

// Widths from `hmtx` in units per em, 0 for ids that are not below the glyph count.
CLEFW_API int32_t clefw_face_widths(clefw_handle face, const uint32_t* glyphs, uint32_t count, uint32_t* widths);

// Horizontal advances in the scale of the face. CLEFW_ERR_ARGUMENT if an id is not below the glyph count.
CLEFW_API int32_t clefw_face_advances(clefw_handle face, const uint32_t* glyphs, uint32_t count, int32_t* advances);

// ---- Buffers -----------------------------------------------------------------------------------------------------------

// Holds the result of one call, and working memory that is kept for the next one.
CLEFW_API int32_t clefw_buffer_create(clefw_handle* buffer);

// ---- Shaping -----------------------------------------------------------------------------------------------------------

enum { CLEFW_DIRECTION_GUESS = 0, CLEFW_DIRECTION_LTR = 1, CLEFW_DIRECTION_RTL = 2 };

// Switches an OpenType feature: value 0 is off, 1 on, more selects an alternate. Applies to the text units from start up to, not
// including, end; 0 and UINT32_MAX for all.
typedef struct {
  uint32_t tag;  // 'liga' is 0x6C696761
  uint32_t value;
  uint32_t start, end;
} clefw_feature;

typedef struct {
  uint32_t size;       // sizeof(clefw_shape_options)
  uint32_t flags;      // 0; for clefw_shape_text also CLEFW_SHAPE_SINGLE_RUN
  uint32_t direction;  // CLEFW_DIRECTION_*. GUESS: from the script, or for a text that is split from its first letter
  uint32_t script;     // ISO 15924 tag, 'Arab' is 0x41726162. 0: from the first character that has a script
  const uint8_t* language;  // BCP 47, such as "sr". Null or empty: none; the system's locale is never used
  const clefw_feature* features;
  uint32_t language_length;
  uint32_t feature_count;
} clefw_shape_options;

typedef struct {
  uint32_t id;       // glyph id. Not checked against the glyph count: a malformed font can name a glyph it does not have
  uint32_t cluster;  // index of a UTF-16 unit in the text
  int32_t x_advance, y_advance;
  int32_t x_offset, y_offset;  // y up
} clefw_shaped_glyph;

typedef struct {
  const clefw_shaped_glyph* glyphs;  // from left to right, also for right-to-left text; then clusters fall instead of rise
  uint32_t count;
  uint32_t direction;  // CLEFW_DIRECTION_LTR or CLEFW_DIRECTION_RTL, as used
  uint32_t script;     // as used; 0 if none was found
  uint32_t reserved;   // 0
} clefw_shape_result;

// Shapes one run: one face, one direction, one script. An unpaired surrogate is shaped as U+FFFD. options may be null. CLEFW_ERR_LIMIT: more than 0x0FFFFFFF units.
// CLEFW_ERR_FORMAT: the font's rules make the text grow beyond HarfBuzz's limit, which only malformed fonts do.
CLEFW_API int32_t clefw_shape(clefw_handle face, clefw_handle buffer, const uint16_t* text, uint32_t length,
                              const clefw_shape_options* options, clefw_shape_result* result);

enum { CLEFW_SHAPE_SINGLE_RUN = 1 };  // clefw_shape_options.flags: the text is not split
enum {
  CLEFW_TEXT_REVERSED = 1,  // one run from right to left: the glyphs lie from left to right, and the text runs the other way. Otherwise they lie in reading order
  CLEFW_TEXT_RTL = 2,       // the direction of the text as a whole
  CLEFW_TEXT_BLANKS = 4     // it has tabs or line breaks, which became spaces
};
typedef struct {
  uint32_t end;    // in glyphs
  uint32_t level;  // as in UAX 9: odd from right to left
} clefw_text_run;
typedef struct {
  const clefw_shaped_glyph* glyphs;
  const clefw_text_run* runs;  // null and 0 when the text runs in one direction
  uint32_t count, run_count;
  uint32_t flags;   // CLEFW_TEXT_*
  uint32_t script;  // as used, by the last run that was shaped; 0 if none was found
} clefw_text_result;
// Splits a text by direction (UAX 9, Unicode 16) and, unless the options name one, by script, shapes every run, and joins the glyphs. The result belongs to the
// buffer. Everything else as in clefw_shape.
CLEFW_API int32_t clefw_shape_text(clefw_handle face, clefw_handle buffer, const uint16_t* text, uint32_t length,
                                   const clefw_shape_options* options, clefw_text_result* result);

// ---- Subsets -----------------------------------------------------------------------------------------------------------

// Writes a font file for embedding with the outlines of these glyphs, of glyph 0, and of the parts of composite glyphs. Glyph ids stay
// the same: other glyphs become empty, and the glyph count ends after the highest id kept, parts included. The order of ids and duplicates do not
// matter. Layout, variation, color and bitmap tables are left out; hinting is kept. A variable TrueType font gives its default
// instance.
// CLEFW_ERR_ARGUMENT: an id is not below the glyph count. CLEFW_ERR_FORMAT: no `glyf` or `CFF ` outlines, or damaged ones.
//
// With CLEFW_SUBSET_XPS the file is one for an XPS package: all glyph ids stay, with empty outlines for the unused ones, and `cmap`, `name`,
// `OS/2` and `CFF ` keep their form. A font that cannot be made smaller safely is returned whole. Glyph 0 is not added.
enum { CLEFW_SUBSET_XPS = 1 };
CLEFW_API int32_t clefw_face_subset(clefw_handle face, clefw_handle buffer, const uint32_t* glyphs, uint32_t count,
                                    uint32_t flags, const uint8_t** data, uint32_t* length);

// ---- Outlines and colors -----------------------------------------------------------------------------------------------
// In em, y down, the origin on the baseline.

// A path as in the page stream (clefw_op_path), to be filled with the nonzero rule.
typedef struct {
  const uint8_t* verbs;  // CLEFW_VERB_*
  const float* numbers;
  uint32_t verb_count, number_count;
} clefw_outline;
// From `glyf`, `CFF ` or `CFF2`. Empty for a blank glyph, and for one that is only a picture. CLEFW_ERR_FORMAT: more than 8 MiB.
CLEFW_API int32_t clefw_face_outline(clefw_handle face, clefw_handle buffer, uint32_t glyph, clefw_outline* outline);

// has_color[i] is 1 if clefw_face_paint draws glyphs[i], else 0, also for ids that do not exist.
CLEFW_API int32_t clefw_face_has_color(clefw_handle face, const uint32_t* glyphs, uint32_t count, uint8_t* has_color);

typedef struct {
  const uint8_t* records;  // a part of a page stream; aligned to 4
  const uint8_t* image;    // a PNG file, or null
  uint32_t length;
  uint32_t image_length;
} clefw_painting;
// A glyph with its own colors: `COLR` version 0 or 1 with the first palette, else the largest picture of `sbix` or `CBDT`. Nothing, with
// CLEFW_OK, when it has none. SVG glyphs are not supported.
// - The records are SAVE, RESTORE, CLIP, RECT, PATH, GRADIENT, LAYER, LAYER_MASK and LAYER_END, balanced and without MATRIX: the caller sets a
//   matrix from em to the page before. `gradients` is the number of GRADIENT records that the page has already; those of the glyph go on.
// - With an image there is one record, IMAGE_BLEND. Its `image` is 0; the caller puts in the number that clefw_image_add gives.
// - `foreground` is the color of the text, as in the page stream: for the parts that the font leaves to it, and its alpha for the whole glyph.
// - PDF has no Porter-Duff operators and no "plus". The operators become layers with masks, which is exact except for half transparent edges on
//   top of each other; "plus" becomes "screen".
// CLEFW_ERR_FORMAT: the glyph needs more than 16 MiB of records or 48 layers inside each other, which only malformed fonts do.
CLEFW_API int32_t clefw_face_paint(clefw_handle face, clefw_handle buffer, uint32_t glyph, uint32_t foreground, uint32_t gradients,
                                   clefw_painting* painting);

// ---- Installed fonts ---------------------------------------------------------------------------------------------------
// Reads names and styles without loading the files. The library opens no files itself.

// Copies `length` bytes from `offset` of a file. The range is inside of the file. 0 on success; anything else counts as the end of
// the file. Called only during the call that it is given to, on the same thread; must not call this library.
typedef int32_t (*clefw_read)(void* context, uint64_t offset, uint8_t* data, uint32_t length);

// clefw_face_open for a file that the library reads itself, once and straight into its own memory. CLEFW_ERR_FORMAT also when it cannot be read.
CLEFW_API int32_t clefw_face_open_read(clefw_read read, void* context, uint64_t file_length, uint32_t index, uint32_t scale, clefw_handle* face);

// All faces up to the first damaged one: none for a file that is not a font. WOFF files are not read.
CLEFW_API int32_t clefw_scan_open(clefw_read read, void* context, uint64_t file_length, clefw_handle* scan);
CLEFW_API uint32_t clefw_scan_count(clefw_handle scan);  // faces; 0 when there is no such scan

typedef struct {
  uint32_t weight, width, slant;  // as style_* in clefw_face_info
  uint32_t flags;                 // CLEFW_FACE_PLAIN_STYLE
} clefw_style;
CLEFW_API int32_t clefw_scan_style(clefw_handle scan, uint32_t face, clefw_style* style);
CLEFW_API int32_t clefw_scan_name(clefw_handle scan, uint32_t face, uint32_t kind, uint32_t index, const uint16_t** text,
                                  uint32_t* length);  // as clefw_face_name

// The glyph of one character in face `face` of a file, 0 if there is none. Reads only `cmap`. CLEFW_ERR_FORMAT if the file is damaged.
CLEFW_API int32_t clefw_scan_glyph(clefw_read read, void* context, uint64_t file_length, uint32_t face, uint32_t codepoint, uint32_t* glyph);

// ---- Old names ---------------------------------------------------------------------------------------------------------

// clefw_close, but 0 is allowed and does nothing.
CLEFW_API void clefw_face_close(clefw_handle face);
CLEFW_API int32_t clefw_buffer_destroy(clefw_handle buffer);
CLEFW_API void clefw_scan_close(clefw_handle scan);
CLEFW_API uint32_t clefw_font_error(uint8_t* utf8, uint32_t capacity);  // clefw_last_error

#if defined(__cplusplus)
#define CLEFW_ASSERT_SIZE(type, bytes) static_assert(sizeof(type) == (bytes), #type)
#else
#define CLEFW_ASSERT_SIZE(type, bytes) _Static_assert(sizeof(type) == (bytes), #type)
#endif
CLEFW_ASSERT_SIZE(clefw_axis_info, 140);
CLEFW_ASSERT_SIZE(clefw_face_info, 128);
CLEFW_ASSERT_SIZE(clefw_face_metrics, 68);
CLEFW_ASSERT_SIZE(clefw_feature, 16);
CLEFW_ASSERT_SIZE(clefw_shape_options, 40);
CLEFW_ASSERT_SIZE(clefw_shaped_glyph, 24);
CLEFW_ASSERT_SIZE(clefw_shape_result, 24);
CLEFW_ASSERT_SIZE(clefw_text_run, 8);
CLEFW_ASSERT_SIZE(clefw_text_result, 32);
CLEFW_ASSERT_SIZE(clefw_outline, 24);
CLEFW_ASSERT_SIZE(clefw_painting, 24);
CLEFW_ASSERT_SIZE(clefw_style, 16);
#undef CLEFW_ASSERT_SIZE

#ifdef __cplusplus
}
#endif

#endif
