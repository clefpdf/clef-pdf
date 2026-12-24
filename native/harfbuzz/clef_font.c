// The calls of native/include/clef_font.h, those for outlines, colors and scans excepted, on top of HarfBuzz's C API and clef_sfnt.c.
#include "clef_font_internal.h"
#include "clef_pool.h"

#include <math.h>
#include <stdlib.h>
#include <string.h>

#include "hb-ot.h"
#include "hb-subset.h"

void clef_hb_prepare(void);
void clef_hb_unprepare(void);

// Inside clef_writer: 1 after clefw_init has succeeded. This file is compiled for plain x86_64, so it can refuse to call HarfBuzz, which
// is compiled for SSE4.2. The other calls need a face or a buffer, so checking where those are made is enough.
#ifdef CLEF_FONT_READY
int CLEF_FONT_READY(void);
#else
#define CLEF_FONT_READY() 1
#endif

// ---- Allocation --------------------------------------------------------------------------------------------------------
// HarfBuzz mostly hides failed allocations, so they are recorded here, per thread for the running call and in the face it uses. The
// face is marked before HarfBuzz sees the null pointer: whoever sees a missing table afterwards also sees the mark.

static _Thread_local int t_failed;
static _Thread_local clef_face* t_face;

#ifdef CLEF_FONT_TEST_ALLOC
// For the test: [0] counts down; at 0 the allocation fails, and all later ones too unless [1] is set. Negative: off.
static _Thread_local int64_t t_test[2] = {-1, 0};
CLEFW_API int64_t* clef_font_test_alloc(void);
int64_t* clef_font_test_alloc(void) { return t_test; }
static int allowed(void) {
  if (t_test[0] < 0) return 1;
  if (t_test[0] > 0) return t_test[0]--, 1;
  if (t_test[1]) t_test[0] = -1;
  return 0;
}
#else
static int allowed(void) { return 1; }
#endif

static void* checked(void* p) {
  if (!p) {
    t_failed = 1;
    if (t_face) atomic_store(&t_face->failed, 1);
  }
  return p;
}

void* hb_malloc_impl(size_t size) { return checked(allowed() ? malloc(size ? size : 1) : NULL); }
void* hb_calloc_impl(size_t count, size_t size) {
  return checked(allowed() ? calloc(count ? count : 1, size ? size : 1) : NULL);
}
void* hb_realloc_impl(void* p, size_t size) { return checked(allowed() ? realloc(p, size ? size : 1) : NULL); }
void hb_free_impl(void* p) { free(p); }

void clef_begin(clef_face* face) {
  t_failed = 0;
  t_face = face;
}

int clef_out_of_memory(void) { return t_failed; }

int32_t clef_end(void) {
  int32_t failed = t_failed || (t_face && atomic_load(&t_face->failed));
  t_face = NULL;
  return failed ? clef_fail(CLEFW_ERR_MEMORY, NULL) : CLEFW_OK;
}

void* clef_bytes_add(clef_bytes* b, size_t length) {
  if (b->failed) return NULL;
  if (length > b->limit - b->length) {
    b->failed = 1;
    return NULL;
  }
  if (length > b->capacity - b->length) {
    size_t capacity = b->capacity * 2 > b->length + length ? b->capacity * 2 : b->length + length + 256;
    uint8_t* grown = hb_realloc_impl(b->data, capacity);
    if (!grown) {
      b->failed = 1;
      return NULL;
    }
    b->data = grown;
    b->capacity = capacity;
  }
  b->length += length;
  return b->data + b->length - length;
}

void clef_bytes_put(clef_bytes* b, const void* data, size_t length) {
  if (!length) return;
  void* target = clef_bytes_add(b, length);
  if (target) memcpy(target, data, length);
}

// ---- Tables ------------------------------------------------------------------------------------------------------------

typedef struct {
  hb_blob_t* blob;
  const uint8_t* data;
  unsigned length;
} table;

static table table_open(hb_face_t* face, hb_tag_t tag) {
  table t = {hb_face_reference_table(face, tag), NULL, 0};
  t.data = (const uint8_t*)hb_blob_get_data(t.blob, &t.length);
  return t;
}

static int32_t u16(const table* t, unsigned at) {
  return at + 2 <= t->length ? t->data[at] << 8 | t->data[at + 1] : 0;
}

static int32_t s16(const table* t, unsigned at) { return (int16_t)u16(t, at); }

static int has_table(hb_face_t* face, hb_tag_t tag) {
  hb_blob_t* blob = hb_face_reference_table(face, tag);
  int found = hb_blob_get_length(blob) != 0;
  hb_blob_destroy(blob);
  return found;
}

// ---- Faces -------------------------------------------------------------------------------------------------------------

const char* clefw_harfbuzz_version(void) { return hb_version_string(); }

int32_t clefw_face_count(const uint8_t* data, uint32_t length, uint32_t* count) {
  if (!count) return clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  *count = 0;
  if (!CLEF_FONT_READY()) return clef_fail(CLEFW_ERR_STATE, NULL);
  if (!data && length) return clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  return clef_file_count(data, length, count);
}

static int32_t prepare(void) {
  static atomic_int ready;
  static atomic_flag lock = ATOMIC_FLAG_INIT;
  if (atomic_load(&ready)) return CLEFW_OK;
  while (atomic_flag_test_and_set(&lock)) {  // held for microseconds, once per process
  }
  int32_t status = CLEFW_OK;
  if (!atomic_load(&ready)) {
    clef_begin(NULL);
    clef_hb_prepare();
    clef_paint_prepare();
    status = clef_end();
    if (status == CLEFW_OK) atomic_store(&ready, 1);
    else clef_paint_unprepare(), clef_hb_unprepare();
  }
  atomic_flag_clear(&lock);
  return status;
}

// The face as a file of its own. 0 when there is no memory.
static int single_file(clef_face* f, const uint8_t** data, uint32_t* length) {
  clef_file* file = f->file;
  if (f->sfnt.directory) {
    file = atomic_load(&f->single);
    if (!file) {
      file = clef_sfnt_extract(f->file, f->sfnt.directory);
      if (!file) return 0;
      clef_file* before = NULL;
      if (!atomic_compare_exchange_strong(&f->single, &before, file)) {  // another thread was faster
        clef_file_release(file);
        file = before;
      }
    }
  }
  *data = file->data;
  *length = file->length;
  return 1;
}

static void release_file(void* file) { clef_file_release(file); }

// The blob keeps the file alive.
static hb_face_t* make_face(clef_file* file, uint32_t index) {
  atomic_fetch_add(&file->references, 1);
  hb_blob_t* blob = hb_blob_create_or_fail((const char*)file->data, file->length, HB_MEMORY_MODE_READONLY, file, release_file);
  hb_face_t* face = blob && index < hb_face_count(blob) ? hb_face_create(blob, index) : NULL;
  hb_blob_destroy(blob);
  return face;
}

static hb_font_t* make_font(hb_face_t* face, uint32_t scale) {
  hb_font_t* font = hb_font_create(face);
  hb_font_set_scale(font, (int)scale, (int)scale);
  hb_ot_font_set_funcs(font);
  hb_font_make_immutable(font);
  return font;
}

// Null if there is no memory. HarfBuzz is stricter with the header of a collection than clef_sfnt.c.
static hb_face_t* open_tables(clef_face* f) {
  hb_face_t* face = make_face(f->file, f->index);
  const uint8_t* data;
  uint32_t length;
  if (!face && !clef_out_of_memory() && single_file(f, &data, &length)) face = make_face(atomic_load(&f->single), 0);
  if (face) hb_face_make_immutable(face);
  return face;
}

static void end_face(void* object) {
  clef_face* f = object;
  hb_font_destroy(f->font);
  hb_font_destroy(f->units);
  hb_font_destroy(f->layout);
  hb_face_destroy(f->face);
  clef_file_release(atomic_load(&f->single));
  clef_file_release(f->file);
  clef_names_free(&f->sfnt.names);
  free(f);
}

// Takes over one reference to the file. The face has no number yet.
static int32_t open_face(clef_file* file, uint32_t index, uint32_t scale, clef_face** face) {
  clef_face* f = hb_calloc_impl(1, sizeof *f);
  if (!f) {
    clef_file_release(file);
    return clef_fail(CLEFW_ERR_MEMORY, NULL);
  }
  atomic_init(&f->failed, 0);
  atomic_init(&f->single, NULL);
  f->file = file;
  f->index = index;
  clef_begin(f);
  int32_t status = clef_sfnt_read(file, index, &f->sfnt);
  if (status == CLEFW_OK) {
    f->glyph_count = f->sfnt.glyph_count;
    f->face = open_tables(f);
    if (!f->face && !clef_out_of_memory()) status = clef_fail(CLEFW_ERR_FORMAT, "The font is damaged: it cannot be opened.");
  }
  if (f->face) {
    uint32_t em = f->sfnt.units_per_em;
    f->font = make_font(f->face, scale ? scale : em);
    f->units = scale && scale != em ? make_font(f->face, em) : hb_font_reference(f->font);
    f->layout = hb_font_reference(f->font);
  }
  int32_t memory = clef_end();
  if (memory != CLEFW_OK) status = memory;
  if (status != CLEFW_OK) {
    end_face(f);
    return status;
  }
  *face = f;
  return CLEFW_OK;
}

// The file is `data`, or comes from `read` when that is not null.
static int32_t open_data(const uint8_t* data, clefw_read read, void* context, uint64_t length, uint32_t index, uint32_t scale, clef_face** face) {
  clef_file* file;
  clef_begin(NULL);
  int32_t status = clef_file_create(data, read, context, length, &file);
  int32_t memory = clef_end();
  if (memory != CLEFW_OK || status != CLEFW_OK) {
    clef_file_release(file);
    return memory != CLEFW_OK ? memory : status;
  }
  return open_face(file, index, scale, face);
}

static int32_t open_number(const uint8_t* data, clefw_read read, void* context, uint64_t length, uint32_t index, uint32_t scale, clefw_handle* face) {
  if (!face) return clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  *face = 0;
  if (!CLEF_FONT_READY()) return clef_fail(CLEFW_ERR_STATE, NULL);
  if ((!data && !read && length) || scale > 1048576) return clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  int32_t status = prepare();
  if (status != CLEFW_OK) return status;
  clef_face* f;
  status = open_data(data, read, context, length, index, scale, &f);
  return status == CLEFW_OK ? table_add(KIND_FACE, f, end_face, &f->slot, face) : status;
}

int32_t clefw_face_open(const uint8_t* data, uint32_t length, uint32_t index, uint32_t scale, clefw_handle* face) {
  return open_number(data, NULL, NULL, length, index, scale, face);
}

int32_t clefw_face_open_read(clefw_read read, void* context, uint64_t file_length, uint32_t index, uint32_t scale, clefw_handle* face) {
  return open_number(NULL, read, context, file_length, index, scale, face);
}

int32_t clefw_face_sibling(clefw_handle face, uint32_t index, uint32_t scale, clefw_handle* sibling) {
  if (!sibling) return clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  *sibling = 0;
  if (scale > 1048576) return clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  int32_t status;
  clef_face *f = table_enter(KIND_FACE, face, &status), *made;
  if (!f) return status;
  atomic_fetch_add(&f->file->references, 1);
  clef_begin(NULL);
  status = open_face(f->file, index, scale, &made);
  table_leave(f->slot);
  return status == CLEFW_OK ? table_add(KIND_FACE, made, end_face, &made->slot, sibling) : status;
}

int32_t clefw_face_data(clefw_handle face, const uint8_t** data, uint32_t* length) {
  if (data) *data = NULL;
  if (length) *length = 0;
  if (!data || !length) return clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  int32_t status;
  clef_face* f = table_enter(KIND_FACE, face, &status);
  if (!f) return status;
  clef_begin(NULL);  // a failure here is not one of HarfBuzz's tables
  single_file(f, data, length);
  status = clef_end();
  table_leave(f->slot);
  return status;
}

int32_t clefw_face_name(clefw_handle face, uint32_t kind, uint32_t index, const uint16_t** text, uint32_t* length) {
  if (text) *text = NULL;
  if (length) *length = 0;
  if (!text || !length || kind > CLEFW_NAME_POSTSCRIPT) return clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  int32_t status;
  clef_face* f = table_enter(KIND_FACE, face, &status);
  if (!f) return status;
  clef_names_get(&f->sfnt.names, kind, index, text, length);
  table_leave(f->slot);
  return CLEFW_OK;
}

// In 1/65536 em, as Skia on macOS: 0.98699951 for Lato's 0.987. The difference is far below what can be seen, but it decides on which pixel
// a line of text lands, and whether content that fits exactly stays on its page.
static float to_fixed(int32_t length, uint32_t em) { return (float)(rint(length * 65536.0 / em) / 65536); }

// For structs that begin with their size, as the caller knows them: everything behind it becomes 0. 0 for one that is null or too small.
static int clear_sized(void* result, size_t most) {
  uint32_t size = result ? *(uint32_t*)result : 0;
  if (size >= 8) memset((uint32_t*)result + 1, 0, (size < most ? size : most) - 4);
  return size >= 8;
}

int32_t clefw_face_get_metrics(clefw_handle number, float em, clefw_face_metrics* metrics) {
  if (!clear_sized(metrics, sizeof *metrics) || !(em > 0) || !isfinite(em)) return clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  int32_t status;
  clef_face* face = table_enter(KIND_FACE, number, &status);
  if (!face) return status;
  const clef_sfnt* f = &face->sfnt;
  clefw_face_metrics m = {0};
  clef_begin(face);
  const float scale = em / (float)f->units_per_em;
  m.ascent = -to_fixed(f->ascent, f->units_per_em) * em;
  m.descent = to_fixed(f->descent, f->units_per_em) * em;
  m.x_height = (float)f->x_height * scale;
  m.underline_thickness = m.x_height * 0.15f;
  m.underline_position = m.x_height * 0.2f;
  if (f->underline_thickness) {
    m.flags = CLEFW_METRICS_UNDERLINE;
    m.underline_thickness = (float)f->underline_thickness * scale;
    m.underline_position = (float)-f->underline_position * scale;
  }
  m.strikeout_thickness = m.x_height * 0.15f;
  m.strikeout_position = -m.x_height * 0.6f;
  m.leading = (float)f->line_gap * scale;
  table head = table_open(face->face, HB_TAG('h', 'e', 'a', 'd'));
  m.x_min = (float)s16(&head, 36) * scale;
  m.bottom = (float)-s16(&head, 38) * scale;
  m.x_max = (float)s16(&head, 40) * scale;
  m.top = (float)-s16(&head, 42) * scale;
  hb_blob_destroy(head.blob);
  m.maximum_width = m.x_max - m.x_min;
  m.average_width = f->average_width ? (float)f->average_width * scale : m.maximum_width;
  int32_t cap_height = f->cap_height;
  hb_glyph_extents_t e;
  uint32_t glyph = cap_height ? 0 : clef_characters_find(&f->characters, 'H');
  if (glyph && hb_font_get_glyph_extents(face->units, glyph, &e)) cap_height = e.y_bearing;
  m.cap_height = (float)cap_height * scale;
  status = clef_end();
  table_leave(face->slot);
  m.size = metrics->size;
  if (status == CLEFW_OK) memcpy(metrics, &m, m.size < sizeof m ? m.size : sizeof m);
  return status;
}

int32_t clefw_face_widths(clefw_handle face, const uint32_t* glyphs, uint32_t count, uint32_t* widths) {
  if (count && (!glyphs || !widths)) return clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  int32_t status;
  clef_face* f = table_enter(KIND_FACE, face, &status);
  if (!f) return status;
  for (uint32_t i = 0; i < count; i++) widths[i] = clef_sfnt_advance(&f->sfnt, glyphs[i]);
  table_leave(f->slot);
  return CLEFW_OK;
}

int32_t clefw_face_get_info(clefw_handle number, clefw_face_info* info) {
  if (!clear_sized(info, sizeof *info)) return clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  int32_t status;
  clef_face* face = table_enter(KIND_FACE, number, &status);
  if (!face) return status;
  hb_face_t* f = face->face;
  clefw_face_info out = {0};
  clef_begin(face);
  out.glyph_count = face->glyph_count;
  out.units_per_em = face->sfnt.units_per_em;
  if (has_table(f, HB_TAG('g', 'l', 'y', 'f')) && has_table(f, HB_TAG('l', 'o', 'c', 'a'))) out.flags |= CLEFW_FACE_TRUETYPE;
  if (has_table(f, HB_TAG('C', 'F', 'F', ' '))) out.flags |= CLEFW_FACE_CFF;
  if (has_table(f, HB_TAG('C', 'F', 'F', '2'))) out.flags |= CLEFW_FACE_CFF2;
  if (has_table(f, HB_TAG('f', 'v', 'a', 'r'))) out.flags |= CLEFW_FACE_VARIABLE;
  if (has_table(f, HB_TAG('C', 'O', 'L', 'R')) || has_table(f, HB_TAG('C', 'B', 'D', 'T')) ||
      has_table(f, HB_TAG('s', 'b', 'i', 'x')) || has_table(f, HB_TAG('S', 'V', 'G', ' '))) out.flags |= CLEFW_FACE_COLOR;

  table t = table_open(f, HB_TAG('h', 'e', 'a', 'd'));
  out.x_min = s16(&t, 36);
  out.y_min = s16(&t, 38);
  out.x_max = s16(&t, 40);
  out.y_max = s16(&t, 42);
  out.mac_style = u16(&t, 44);
  hb_blob_destroy(t.blob);

  t = table_open(f, HB_TAG('h', 'h', 'e', 'a'));
  out.ascent = s16(&t, 4);
  out.descent = s16(&t, 6);
  out.line_gap = s16(&t, 8);
  hb_blob_destroy(t.blob);

  t = table_open(f, HB_TAG('O', 'S', '/', '2'));
  if (t.length) out.flags |= CLEFW_FACE_OS2;
  out.weight = u16(&t, 4);
  out.width = u16(&t, 6);
  out.embedding = u16(&t, 8);
  out.strikeout_size = s16(&t, 26);
  out.strikeout_position = s16(&t, 28);
  out.selection = u16(&t, 62);
  out.typo_ascent = s16(&t, 68);
  out.typo_descent = s16(&t, 70);
  out.typo_line_gap = s16(&t, 72);
  out.win_ascent = u16(&t, 74);
  out.win_descent = u16(&t, 76);
  if (u16(&t, 0) >= 2) {
    out.x_height = s16(&t, 86);
    out.cap_height = s16(&t, 88);
  }
  hb_blob_destroy(t.blob);

  t = table_open(f, HB_TAG('p', 'o', 's', 't'));
  out.italic_angle = (int32_t)((uint32_t)u16(&t, 4) << 16 | (uint32_t)u16(&t, 6));
  out.underline_position = s16(&t, 8);
  out.underline_size = s16(&t, 10);
  out.fixed_pitch = u16(&t, 12) || u16(&t, 14);
  hb_blob_destroy(t.blob);

  out.flags |= face->sfnt.flags;
  out.style_weight = face->sfnt.style.weight;
  out.style_width = face->sfnt.style.width;
  out.style_slant = face->sfnt.style.slant;
  status = clef_end();
  table_leave(face->slot);
  out.size = info->size;
  if (status == CLEFW_OK) memcpy(info, &out, out.size < sizeof out ? out.size : sizeof out);
  return status;
}

int32_t clefw_face_glyphs(clefw_handle face, const uint32_t* codepoints, uint32_t count, uint32_t* glyphs) {
  if (count && glyphs) memset(glyphs, 0, (size_t)count * sizeof *glyphs);
  if (count && (!codepoints || !glyphs)) return clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  int32_t status;
  clef_face* f = table_enter(KIND_FACE, face, &status);
  if (!f) return status;
  for (uint32_t i = 0; i < count; i++) glyphs[i] = clef_characters_find(&f->sfnt.characters, codepoints[i]);
  table_leave(f->slot);
  return CLEFW_OK;
}

static int valid_ids(const clef_face* face, const uint32_t* glyphs, uint32_t count) {
  for (uint32_t i = 0; i < count; i++)
    if (glyphs[i] >= face->glyph_count) return 0;
  return 1;
}

int32_t clefw_face_advances(clefw_handle face, const uint32_t* glyphs, uint32_t count, int32_t* advances) {
  if (count && advances) memset(advances, 0, (size_t)count * sizeof *advances);
  if (count && (!glyphs || !advances)) return clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  int32_t status;
  clef_face* f = table_enter(KIND_FACE, face, &status);
  if (!f) return status;
  if (!valid_ids(f, glyphs, count)) {
    status = clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  } else if (count) {
    clef_begin(f);
    hb_font_get_glyph_h_advances(f->font, count, glyphs, sizeof *glyphs, advances, sizeof *advances);
    status = clef_end();
    if (status != CLEFW_OK) memset(advances, 0, (size_t)count * sizeof *advances);
  }
  table_leave(f->slot);
  return status;
}

// ---- Buffers -----------------------------------------------------------------------------------------------------------

void clef_buffer_clear(clef_buffer* b) {
  hb_blob_destroy(b->subset);
  hb_blob_destroy(b->image);
  free(b->data);
  b->subset = b->image = NULL;
  b->data = NULL;
}

// The plans go first: a later face may get the same address.
static void let_go(clef_held* h) {
  if (!h->face) return;
  for (int i = 0; i < CLEF_PLANS; i++) hb_shape_plan_destroy(h->plans.plan[i]);
  table_leave(h->face->slot);
  memset(h, 0, sizeof *h);
}

static void end_buffer(void* object) {
  clef_buffer* b = object;
  clef_buffer_clear(b);
  hb_buffer_destroy(b->text);
  for (int i = 0; i < CLEF_HELD; i++) let_go(&b->held[i]);
  free(b->glyphs);
  free(b->runs);
  free(b->features);
  free(b);
}

int32_t clefw_buffer_create(clefw_handle* buffer) {
  if (!buffer) return clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  *buffer = 0;
  if (!CLEF_FONT_READY()) return clef_fail(CLEFW_ERR_STATE, NULL);
  clef_begin(NULL);
  clef_buffer* b = hb_calloc_impl(1, sizeof *b);
  int32_t status = clef_end();
  return status == CLEFW_OK ? table_add(KIND_BUFFER, b, end_buffer, &b->slot, buffer) : status;
}

static clef_held* hold(clef_buffer* b, clefw_handle number, int32_t* status) {
  for (int i = 0; i < CLEF_HELD; i++) {
    clef_held* h = &b->held[i];
    if (h->face && h->number == number && table_is_open(h->face->slot, number)) return h;
  }
  clef_held* place = b->held;  // an empty one, or the oldest
  for (int i = 0; i < CLEF_HELD; i++) {
    clef_held* h = &b->held[i];
    if (h->face && !table_is_open(h->face->slot, h->number)) let_go(h);
    if (h->since < place->since) place = h;
  }
  clef_face* face = table_enter(KIND_FACE, number, status);
  if (!face) return NULL;
  let_go(place);
  *place = (clef_held){.number = number, .face = face, .since = ++b->taken};
  return place;
}

int32_t clef_enter(clefw_handle face, clefw_handle buffer, clef_held** held, clef_buffer** b) {
  int32_t status;
  *b = table_enter(KIND_BUFFER, buffer, &status);
  if (!*b) return status;
  clef_buffer_clear(*b);
  *held = hold(*b, face, &status);
  if (!*held) table_leave((*b)->slot);
  return status;
}

// ---- Shaping -----------------------------------------------------------------------------------------------------------

_Static_assert(sizeof(hb_feature_t) == sizeof(clefw_feature) && offsetof(hb_feature_t, value) == offsetof(clefw_feature, value) &&
                   offsetof(hb_feature_t, start) == offsetof(clefw_feature, start) &&
                   offsetof(hb_feature_t, end) == offsetof(clefw_feature, end),
               "clefw_feature is passed on as hb_feature_t");

// Fonts have no glyphs for them.
static int is_blank(uint32_t c) { return (c >= 9 && c <= 13) || c == 0x85 || c == 0x2028 || c == 0x2029; }

// Room for `needed` elements. Null: clef_end has the reason, and the array is still there. At least twice as much as before, so that adding to an array costs little.
static void* grow(void* array, size_t* capacity, size_t needed, size_t size) {
  if (array && needed <= *capacity) return array;
  clef_begin(NULL);
  if (needed < 2 * *capacity) needed = 2 * *capacity;
  array = hb_realloc_impl(array, needed * size);
  if (array) *capacity = needed;
  return array;
}

// Shapes the units from `start` to `end` of a text, and adds the glyphs to those of `result`. With `blanks`, tabs and line breaks become spaces.
static int32_t shape(clef_held* held, clef_buffer* b, const uint16_t* text, uint32_t start, uint32_t end, int blanks, const clefw_shape_options* options,
                     clefw_shape_result* result) {
  clef_begin(NULL);
  if (!b->text) {
    hb_buffer_t* created = hb_buffer_create();  // an inert buffer if there was no memory
    if (t_failed) return clef_end();
    b->text = created;
  }
  hb_buffer_t* buffer = b->text;
  hb_buffer_clear_contents(buffer);  // everything that is set below; a reset also counts who uses shared objects
  hb_buffer_add_utf16(buffer, start ? text + start : text, (int)(end - start), 0, (int)(end - start));
  unsigned count = 0;
  hb_glyph_info_t* infos = hb_buffer_get_glyph_infos(buffer, &count);
  for (unsigned i = 0; i < count && (start || blanks); i++) {
    infos[i].cluster += start;  // as in the whole text, like the features
    if (blanks && is_blank(infos[i].codepoint)) infos[i].codepoint = ' ';
  }
  if (options->direction)
    hb_buffer_set_direction(buffer, options->direction == CLEFW_DIRECTION_RTL ? HB_DIRECTION_RTL : HB_DIRECTION_LTR);
  if (options->script) hb_buffer_set_script(buffer, hb_script_from_iso15924_tag(options->script));
  if (options->language_length)
    hb_buffer_set_language(buffer, hb_language_from_string((const char*)options->language, (int)options->language_length));
  hb_buffer_guess_segment_properties(buffer);
  int32_t status = clef_end();
  if (status != CLEFW_OK) return status;

  clef_begin(held->face);
  hb_bool_t shaped = clef_hb_shape(held->face->layout, buffer, (const hb_feature_t*)options->features, options->feature_count, &held->plans);
  status = clef_end();
  if (status != CLEFW_OK) return status;
  infos = hb_buffer_get_glyph_infos(buffer, &count);
  if (!shaped || !hb_buffer_allocation_successful(buffer) || count > UINT32_MAX - result->count)
    return clef_fail(CLEFW_ERR_FORMAT, "The font makes the text too long.");
  const hb_glyph_position_t* positions = hb_buffer_get_glyph_positions(buffer, NULL);
  clefw_shaped_glyph* glyphs = grow(b->glyphs, &b->capacity, (size_t)result->count + count, sizeof *glyphs);
  if (!glyphs) return clef_end();
  b->glyphs = glyphs;
  for (unsigned i = 0; i < count; i++) {
    const hb_glyph_position_t* p = &positions[i];
    glyphs[result->count + i] = (clefw_shaped_glyph){infos[i].codepoint, infos[i].cluster, p->x_advance, p->y_advance, p->x_offset, p->y_offset};
  }
  result->glyphs = glyphs;
  result->count += count;
  result->direction = hb_buffer_get_direction(buffer) == HB_DIRECTION_RTL ? CLEFW_DIRECTION_RTL : CLEFW_DIRECTION_LTR;
  result->script = hb_script_to_iso15924_tag(hb_buffer_get_script(buffer));
  return CLEFW_OK;
}

static const clefw_shape_options default_options = {.size = sizeof default_options};

static int32_t check_text(const uint16_t* text, uint32_t length, const clefw_shape_options* options, uint32_t flags) {
  if (length > 0x0FFFFFFF) return clef_fail(CLEFW_ERR_LIMIT, "a text has at most 268435455 UTF-16 units");
  if ((!text && length) || options->size < sizeof *options ||
      options->direction > CLEFW_DIRECTION_RTL || (options->language_length && !options->language) ||
      options->language_length > INT32_MAX || (options->feature_count && !options->features)) return clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  return options->flags & ~flags ? clef_fail(CLEFW_ERR_UNSUPPORTED, NULL) : CLEFW_OK;
}

int32_t clefw_shape(clefw_handle face, clefw_handle buffer, const uint16_t* text, uint32_t length,
                    const clefw_shape_options* options, clefw_shape_result* result) {
  if (!result) return clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  memset(result, 0, sizeof *result);
  if (!options) options = &default_options;
  clef_held* held;
  clef_buffer* b;
  int32_t status = check_text(text, length, options, 0);
  if (status == CLEFW_OK) status = clef_enter(face, buffer, &held, &b);
  if (status != CLEFW_OK) return status;
  status = shape(held, b, text, 0, length, 0, options, result);
  table_leave(b->slot);
  return status;
}

// ---- Whole texts -------------------------------------------------------------------------------------------------------

// Whether a unit may run from right to left or need a run for its script. Not the first scripts, punctuation, symbols, emoji, ideographs and kana. Of a pair of
// surrogates the first one tells.
static int needs_split(uint32_t c) {
  static const uint16_t simple[][2] = {{0, 0x058F}, {0x2000, 0x200E}, {0x2010, 0x2029}, {0x202F, 0x2065}, {0x206A, 0x312F}, {0x3190, 0xA4CF}, {0xD83C, 0xD83E},
                                       {0xD840, 0xD8BF}, {0xDC00, 0xDFFF}, {0xF900, 0xFAFF}, {0xFE00, 0xFE6F}, {0xFF00, 0xFF9F}, {0xFFE0, 0xFFFF}};
  size_t i = 0;
  while (c > simple[i][1]) i++;
  return c < simple[i][0];
}

// The features for the units from `start` to `end`. One that has begun before begins at 0: HarfBuzz works in another way when a feature is on or off for all of a run.
static uint32_t cut_features(const clefw_shape_options* options, uint32_t start, uint32_t end, clefw_feature* own) {
  uint32_t count = 0;
  for (uint32_t i = 0; i < options->feature_count; i++) {
    clefw_feature f = options->features[i];
    if (f.start < start) f.start = start;
    if (f.start >= f.end || f.start >= end) continue;
    if (f.start == start) f.start = 0;
    own[count++] = f;
  }
  return count;
}

static int32_t shape_text(clef_held* held, clef_buffer* b, const uint16_t* text, uint32_t length, const clefw_shape_options* given, clefw_text_result* result) {
  int blanks = 0, split = given->direction == CLEFW_DIRECTION_RTL && length;
  for (uint32_t i = 0; i < length; i++) {
    uint32_t c = text[i];
    if (c > 13 && c < 0x85) continue;
    blanks |= is_blank(c);
    split = split || needs_split(c);
  }
  uint32_t count = 0, text_level = 0;
  if (split && !(given->flags & CLEFW_SHAPE_SINGLE_RUN)) {
    clefw_text_run* runs = grow(b->runs, &b->run_capacity, length, sizeof *runs);
    if (!runs) return clef_end();
    b->runs = runs;
    int32_t status = clef_split(text, length, given->direction, !given->script, runs, &count, &text_level);
    if (status != CLEFW_OK) return status;
    clefw_feature* features = grow(b->features, &b->feature_capacity, given->feature_count, sizeof *features);
    if (!features) return clef_end();
    b->features = features;
  }

  clefw_shape_options options = *given;
  clefw_shape_result shaped = {0};
  uint32_t scripts[128] = {0}, kept = 0;  // scripts: the last one of each level
  for (uint32_t i = 0, start = 0; i == 0 || i < count; i++) {
    clefw_text_run run = count ? b->runs[i] : (clefw_text_run){length, 0};
    uint32_t level = run.level & 127, first = shaped.count;
    if (count) options.direction = level & 1 ? CLEFW_DIRECTION_RTL : CLEFW_DIRECTION_LTR;
    // Digits and brackets go with the letters that they belong to, because a font can have others for each script.
    options.script = given->script || run.level != level ? given->script : scripts[level] ? scripts[level] : shaped.script;
    if (count > 1) {
      options.features = b->features;
      options.feature_count = cut_features(given, start, run.end, b->features);
    }
    int32_t status = shape(held, b, text, start, run.end, blanks, &options, &shaped);
    if (status != CLEFW_OK) return status;
    if (count <= 1) break;
    scripts[level] = shaped.script;
    for (uint32_t last = shaped.count; level & 1 && first + 1 < last; first++) {  // to reading order
      clefw_shaped_glyph glyph = b->glyphs[first];
      b->glyphs[first] = b->glyphs[--last];
      b->glyphs[last] = glyph;
    }
    if (kept && b->runs[kept - 1].level == level) kept--;
    b->runs[kept++] = (clefw_text_run){shaped.count, level};
    start = run.end;
  }

  int reversed = count <= 1 && shaped.direction == CLEFW_DIRECTION_RTL, rtl = count ? text_level != 0 : reversed;
  *result = (clefw_text_result){.glyphs = shaped.glyphs, .count = shaped.count, .script = shaped.script};
  result->flags = (reversed ? CLEFW_TEXT_REVERSED : 0) | (rtl ? CLEFW_TEXT_RTL : 0) | (blanks ? CLEFW_TEXT_BLANKS : 0);
  if (kept > 1 || (kept && b->runs->level & 1)) {
    result->runs = b->runs;
    result->run_count = kept;
  }
  return CLEFW_OK;
}

int32_t clefw_shape_text(clefw_handle face, clefw_handle buffer, const uint16_t* text, uint32_t length, const clefw_shape_options* options, clefw_text_result* result) {
  if (!result) return clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  memset(result, 0, sizeof *result);
  if (!options) options = &default_options;
  clef_held* held;
  clef_buffer* b;
  int32_t status = check_text(text, length, options, CLEFW_SHAPE_SINGLE_RUN);
  if (status == CLEFW_OK) status = clef_enter(face, buffer, &held, &b);
  if (status != CLEFW_OK) return status;
  status = shape_text(held, b, text, length, options, result);
  table_leave(b->slot);
  return status;
}

// ---- Subsets -----------------------------------------------------------------------------------------------------------

static const hb_tag_t kept_tables[] = {
    HB_TAG('h', 'e', 'a', 'd'), HB_TAG('h', 'h', 'e', 'a'), HB_TAG('h', 'm', 't', 'x'), HB_TAG('v', 'h', 'e', 'a'),
    HB_TAG('v', 'm', 't', 'x'), HB_TAG('m', 'a', 'x', 'p'), HB_TAG('g', 'l', 'y', 'f'), HB_TAG('l', 'o', 'c', 'a'),
    HB_TAG('c', 'v', 't', ' '), HB_TAG('f', 'p', 'g', 'm'), HB_TAG('p', 'r', 'e', 'p'), HB_TAG('g', 'a', 's', 'p'),
    HB_TAG('C', 'F', 'F', ' '), HB_TAG('V', 'O', 'R', 'G'), HB_TAG('c', 'm', 'a', 'p'), HB_TAG('n', 'a', 'm', 'e'),
    HB_TAG('O', 'S', '/', '2'), HB_TAG('p', 'o', 's', 't')};

static void keep_tables(hb_subset_input_t* input) {
  hb_set_t* drop = hb_subset_input_set(input, HB_SUBSET_SETS_DROP_TABLE_TAG);
  hb_set_clear(drop);
  hb_set_invert(drop);
  for (size_t i = 0; i < sizeof kept_tables / sizeof *kept_tables; i++) hb_set_del(drop, kept_tables[i]);
}

// Null when it is not possible, or when there is no memory.
static hb_blob_t* run_subset(clef_face* face, hb_subset_input_t* input) {
  hb_blob_t* blob = NULL;
  hb_face_t* made = t_failed ? NULL : hb_subset_or_fail(face->face, input);
  if (made) {
    blob = hb_face_reference_blob(made);
    hb_face_destroy(made);
  }
  hb_subset_input_destroy(input);
  return blob;
}

static hb_blob_t* subset(clef_face* face, const uint32_t* glyphs, uint32_t count) {
  if (!has_table(face->face, HB_TAG('g', 'l', 'y', 'f')) && !has_table(face->face, HB_TAG('C', 'F', 'F', ' '))) return NULL;
  hb_subset_input_t* input = hb_subset_input_create_or_fail();
  if (!input) return NULL;
  hb_subset_input_set_flags(input, HB_SUBSET_FLAGS_RETAIN_GIDS | HB_SUBSET_FLAGS_NOTDEF_OUTLINE | HB_SUBSET_FLAGS_NO_LAYOUT_CLOSURE);
  keep_tables(input);
  hb_set_t* set = hb_subset_input_glyph_set(input);
  for (uint32_t i = 0; i < count; i++) hb_set_add(set, glyphs[i]);
  return run_subset(face, input);
}

static float place_on_axis(const hb_ot_var_axis_info_t* axis, const clefw_axis* axes, uint32_t count) {
  float value = axis->default_value;
  for (uint32_t k = 0; k < count; k++)
    if (axes[k].tag == axis->tag && isfinite(axes[k].value)) value = axes[k].value;
  if (value < axis->min_value) value = axis->min_value;
  if (value > axis->max_value) value = axis->max_value;
  return value;
}

static int read_axis(hb_face_t* face, unsigned index, hb_ot_var_axis_info_t* axis) {
  unsigned one = 1;
  hb_ot_var_get_axis_infos(face, index, &one, axis);
  return one == 1;
}

int32_t clefw_face_axis(clefw_handle number, uint32_t index, clefw_axis_info* info) {
  if (!info) return clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  memset(info, 0, sizeof *info);
  int32_t status;
  clef_face* face = table_enter(KIND_FACE, number, &status);
  if (!face) return status;
  hb_ot_var_axis_info_t axis;
  clef_begin(face);
  int found = read_axis(face->face, index, &axis);
  if (found) {
    info->tag = axis.tag;
    info->minimum = axis.min_value;
    info->standard = axis.default_value;
    info->maximum = axis.max_value;
    unsigned capacity = sizeof info->name / sizeof *info->name;  // with a 0 at the end
    hb_ot_name_get_utf16(face->face, axis.name_id, HB_LANGUAGE_INVALID, &capacity, info->name);
    info->name_length = capacity;
  }
  status = clef_end();
  table_leave(face->slot);
  if (status != CLEFW_OK) memset(info, 0, sizeof *info);
  return status != CLEFW_OK || found ? status : clef_fail(CLEFW_ERR_ARGUMENT, NULL);
}

static hb_blob_t* instantiate(clef_face* face, const clefw_axis* axes, uint32_t count) {
  if (!has_table(face->face, HB_TAG('g', 'l', 'y', 'f')) || !hb_ot_var_has_data(face->face)) return NULL;
  hb_subset_input_t* input = hb_subset_input_create_or_fail();
  if (!input) return NULL;
  hb_subset_input_set_flags(input, HB_SUBSET_FLAGS_RETAIN_GIDS | HB_SUBSET_FLAGS_NOTDEF_OUTLINE | HB_SUBSET_FLAGS_NO_LAYOUT_CLOSURE |
                                       HB_SUBSET_FLAGS_GLYPH_NAMES | HB_SUBSET_FLAGS_NAME_LEGACY);
  keep_tables(input);
  hb_set_add_range(hb_subset_input_glyph_set(input), 0, face->glyph_count - 1);
  hb_set_t* characters = hb_subset_input_unicode_set(input);
  hb_set_clear(characters);
  hb_set_invert(characters);
  for (int i = 0; i < 2; i++) {
    hb_set_t* names = hb_subset_input_set(input, i ? HB_SUBSET_SETS_NAME_LANG_ID : HB_SUBSET_SETS_NAME_ID);
    hb_set_clear(names);
    hb_set_invert(names);
  }
  unsigned total = hb_ot_var_get_axis_count(face->face);
  for (unsigned i = 0; i < total; i++) {
    hb_ot_var_axis_info_t axis;
    if (read_axis(face->face, i, &axis)) hb_subset_input_pin_axis_location(input, face->face, axis.tag, place_on_axis(&axis, axes, count));
  }
  return run_subset(face, input);
}

// Text of the instance is shaped with the tables of the variable font. The instance gets an hb_face_t of its own for them: when memory runs out
// while HarfBuzz reads a table, only one of the two faces has failed.
static int32_t lend_layout(clef_face* face, const clefw_axis* axes, uint32_t count, clef_face* instance) {
  clef_begin(instance);
  hb_face_t* tables = open_tables(face);
  hb_font_t* font = tables ? hb_font_create(tables) : NULL;
  unsigned total = font ? hb_ot_var_get_axis_count(tables) : 0;
  hb_variation_t* places = font ? hb_calloc_impl(total, sizeof *places) : NULL;
  if (places) {
    for (unsigned i = 0; i < total; i++) {
      hb_ot_var_axis_info_t axis;
      if (read_axis(tables, i, &axis)) places[i] = (hb_variation_t){axis.tag, place_on_axis(&axis, axes, count)};
    }
    int scale;
    hb_font_get_scale(instance->font, &scale, NULL);
    hb_font_set_scale(font, scale, scale);
    hb_font_set_variations(font, places, total);
    hb_ot_font_set_funcs(font);
    hb_font_make_immutable(font);
    hb_font_destroy(instance->layout);
    instance->layout = hb_font_reference(font);
  }
  hb_free_impl(places);
  hb_font_destroy(font);
  hb_face_destroy(tables);
  return clef_end();
}

int32_t clefw_face_instance(clefw_handle number, const clefw_axis* axes, uint32_t count, uint32_t scale, clefw_handle* instance) {
  if (!instance) return clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  *instance = 0;
  if ((count && !axes) || scale > 1048576) return clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  int32_t status;
  clef_face *face = table_enter(KIND_FACE, number, &status), *made;
  if (!face) return status;
  clef_begin(face);
  hb_blob_t* blob = instantiate(face, axes, count);
  status = clef_end();
  unsigned length = 0;
  const char* data = blob ? hb_blob_get_data(blob, &length) : NULL;
  if (status == CLEFW_OK && !length) status = clef_fail(CLEFW_ERR_FORMAT, "The font has no instances that can be made.");
  if (status == CLEFW_OK) status = open_data((const uint8_t*)data, NULL, NULL, length, 0, scale, &made);
  hb_blob_destroy(blob);
  if (status == CLEFW_OK && (status = lend_layout(face, axes, count, made)) != CLEFW_OK) end_face(made);
  table_leave(face->slot);
  return status == CLEFW_OK ? table_add(KIND_FACE, made, end_face, &made->slot, instance) : status;
}

int32_t clef_face_cut(clef_face* face, const uint32_t* glyphs, uint32_t count, hb_blob_t** blob) {
  *blob = NULL;
  if (!valid_ids(face, glyphs, count)) return clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  clef_begin(face);
  hb_blob_t* made = subset(face, glyphs, count);
  int32_t status = clef_end();
  if (status == CLEFW_OK && !(made && hb_blob_get_length(made))) status = clef_fail(CLEFW_ERR_FORMAT, "The font has no outlines that can be made smaller.");
  if (status == CLEFW_OK) *blob = made;
  else hb_blob_destroy(made);
  return status;
}

static int32_t cut_for_xps(clef_face* face, clef_buffer* buffer, const uint32_t* glyphs, uint32_t count, const uint8_t** data, uint32_t* length) {
  if (!valid_ids(face, glyphs, count)) return clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  clef_begin(NULL);
  clef_file* single = face->sfnt.directory ? clef_sfnt_extract(face->file, face->sfnt.directory) : NULL;
  const clef_file* file = face->sfnt.directory ? single : face->file;
  if (file) buffer->data = clef_xps_subset(file, glyphs, count, length);
  clef_file_release(single);
  int32_t status = clef_end();
  if (status == CLEFW_OK) *data = buffer->data;
  else *length = 0;
  return status;
}

int32_t clefw_face_subset(clefw_handle face, clefw_handle buffer, const uint32_t* glyphs, uint32_t count, uint32_t flags,
                          const uint8_t** data, uint32_t* length) {
  if (data) *data = NULL;
  if (length) *length = 0;
  if ((count && !glyphs) || !data || !length) return clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  if (flags & ~(uint32_t)CLEFW_SUBSET_XPS) return clef_fail(CLEFW_ERR_UNSUPPORTED, NULL);
  clef_held* held;
  clef_buffer* b;
  int32_t status = clef_enter(face, buffer, &held, &b);
  if (status != CLEFW_OK) return status;
  if (flags) {
    status = cut_for_xps(held->face, b, glyphs, count, data, length);
  } else {
    status = clef_face_cut(held->face, glyphs, count, &b->subset);
    if (b->subset) *data = (const uint8_t*)hb_blob_get_data(b->subset, length);
  }
  table_leave(b->slot);
  return status;
}

// ---- Old names ---------------------------------------------------------------------------------------------------------

void clefw_face_close(clefw_handle face) { if (face) clefw_close(face); }
int32_t clefw_buffer_destroy(clefw_handle buffer) { return buffer ? clefw_close(buffer) : CLEFW_OK; }
void clefw_scan_close(clefw_handle scan) { if (scan) clefw_close(scan); }
uint32_t clefw_font_error(uint8_t* utf8, uint32_t capacity) { return clefw_last_error(utf8, capacity); }
