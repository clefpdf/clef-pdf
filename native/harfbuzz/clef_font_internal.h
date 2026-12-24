// Shared by the .c files of this directory and native/src/clef_writer.c. Nothing here is exported.
#ifndef CLEF_FONT_INTERNAL_H
#define CLEF_FONT_INTERNAL_H

#include "clef_table.h"
#include "clef_font.h"

#include <stdatomic.h>
#include <stddef.h>
#include <stdint.h>

#include "hb.h"
#include "clef_plans.h"

// ---- Memory ------------------------------------------------------------------------------------------------------------
// Everything is allocated with HarfBuzz's functions, which are in clef_font.c and remember a failure for clef_end.

void* hb_malloc_impl(size_t size);
void* hb_calloc_impl(size_t count, size_t size);
void* hb_realloc_impl(void* p, size_t size);
void hb_free_impl(void* p);

typedef struct clef_face clef_face;

// Around work with a face, or with null when it only allocates. clef_end gives CLEFW_ERR_MEMORY if an allocation has failed.
void clef_begin(clef_face* face);
int32_t clef_end(void);
int clef_out_of_memory(void);  // since clef_begin

// Bytes that grow. After a failure `failed` is set and nothing more is added.
typedef struct {
  uint8_t* data;
  size_t length, capacity, limit;
  int failed;
} clef_bytes;
void* clef_bytes_add(clef_bytes* b, size_t length);  // room for so many bytes at the end, or null
void clef_bytes_put(clef_bytes* b, const void* data, size_t length);

// ---- Files (clef_sfnt.c) -----------------------------------------------------------------------------------------------

// A font file in memory, shared by the faces that were opened from it.
typedef struct {
  atomic_uint references;
  uint32_t length;
  uint8_t data[];
} clef_file;

// A copy of `data`, or what `read` puts straight into its place when that is not null. A WOFF file is unpacked. *file stays null on failure.
int32_t clef_file_create(const uint8_t* data, clefw_read read, void* context, uint64_t length, clef_file** file);
void clef_file_release(clef_file* file);
int32_t clef_file_count(const uint8_t* data, uint32_t length, uint32_t* count);

// One table. `data` is null for a table that the font does not have, and for one that lies outside the file.
typedef struct {
  const uint8_t* data;
  uint32_t length;
} clef_table;

typedef struct {
  clef_table table;
  int kind, format;
  uint32_t count, glyph_count;
} clef_characters;

typedef struct {
  uint32_t start, length;  // in `text`
  uint16_t id, rank;
} clef_name;
typedef struct {
  uint16_t* text;
  clef_name* list;
  uint32_t count;
  uint16_t family, subfamily;  // the name ids that count
} clef_names;

typedef struct {
  uint32_t weight, width, slant;
} clef_style;

typedef struct {
  uint32_t directory;
  uint32_t units_per_em, glyph_count, long_advances;
  clef_table advances;
  clef_characters characters;
  clef_names names;
  clef_style style;
  int32_t ascent, descent, line_gap, x_height;
  int32_t underline_thickness, underline_position;  // 0 when the font has no underline
  int32_t average_width;
  int32_t cap_height;  // 0 when OS/2 does not have it
  uint32_t flags;      // CLEFW_FACE_LOST_TABLES, CLEFW_FACE_PLAIN_STYLE, CLEFW_FACE_XPS
} clef_sfnt;

// Reads face `index`. CLEFW_ERR_ARGUMENT when there is none.
int32_t clef_sfnt_read(const clef_file* file, uint32_t index, clef_sfnt* face);
void clef_names_free(clef_names* names);
void clef_names_get(const clef_names* names, uint32_t kind, uint32_t index, const uint16_t** text, uint32_t* length);
uint32_t clef_characters_find(const clef_characters* characters, uint32_t codepoint);
uint32_t clef_sfnt_advance(const clef_sfnt* face, uint32_t glyph);  // 0 for a glyph that does not exist

// Where the origin of a picture from `sbix` lies, in units of the em: at the lower left corner of the outline if the glyph has one too.
// 0, 0 for a font without `sbix`.
void clef_sfnt_picture_origin(const clef_file* file, const clef_sfnt* face, uint32_t glyph, int32_t* x, int32_t* y);

// Copies the face as a file of its own to `out`, unless that is null, and gives its length. `for_pages`: tables that the writer does not read before it gets the
// glyphs are there, but empty.
uint32_t clef_sfnt_copy(const clef_file* file, uint32_t directory, int for_pages, uint8_t* out);
// The same in memory of its own, with all tables. Null if there is no memory.
clef_file* clef_sfnt_extract(const clef_file* file, uint32_t directory);

// ---- Subsets for XPS (clef_xps.c) --------------------------------------------------------------------------------------

// The file of clefw_face_data made smaller, or a copy if it cannot be. Null if there is no memory. `length` as in the file or less.
uint8_t* clef_xps_subset(const clef_file* file, const uint32_t* glyphs, uint32_t count, uint32_t* length);

// ---- Faces (clef_font.c) -----------------------------------------------------------------------------------------------

struct clef_face {
  clef_slot* slot;
  clef_file* file;
  uint32_t index;
  clef_sfnt sfnt;
  _Atomic(clef_file*) single;  // the face as a file of its own: made on first use for a collection
  hb_face_t* face;
  hb_font_t* font;   // in the scale of clefw_face_open
  hb_font_t* units;  // in units of the em
  // For clefw_shape: `font`, or for an instance the variable font it comes from, at the same place of the axes. That one has the layout tables.
  hb_font_t* layout;
  uint32_t glyph_count;
  atomic_int failed;  // HarfBuzz may have cached a table as missing because memory ran out
};

// A face that a buffer is a user of, with what the buffer remembers about it.
typedef struct {
  clefw_handle number;
  clef_face* face;  // null for an empty place
  uint64_t since;   // 0 for an empty place
  clef_plans plans;
} clef_held;

#define CLEF_HELD 4
typedef struct {
  clef_slot* slot;
  hb_buffer_t* text;
  clef_held held[CLEF_HELD];
  uint64_t taken;    // faces so far, for `since`
  clefw_shaped_glyph* glyphs;
  size_t capacity;
  clefw_text_run* runs;
  size_t run_capacity;
  clefw_feature* features;  // those for a run
  size_t feature_capacity;
  hb_blob_t* subset;
  uint8_t* data;     // result of the other calls, or null
  hb_blob_t* image;  // belongs to `data`
} clef_buffer;

// Enters a buffer, frees the results in it, and finds a face among those that it holds: threads that count themselves in and out of a face for each text wait for
// each other. Only the buffer has to be left.
int32_t clef_enter(clefw_handle face, clefw_handle buffer, clef_held** held, clef_buffer** b);
void clef_buffer_clear(clef_buffer* buffer);

// clefw_face_subset for PDF without a buffer. The caller destroys the blob, which is null on failure.
int32_t clef_face_cut(clef_face* face, const uint32_t* glyphs, uint32_t count, hb_blob_t** blob);

// ---- Outlines and colors (clef_paint.c) --------------------------------------------------------------------------------

// Shared tables of callbacks, made once. 0 when there is no memory.
int clef_paint_prepare(void);
void clef_paint_unprepare(void);

#endif
