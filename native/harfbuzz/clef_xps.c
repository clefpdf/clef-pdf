// Makes a font smaller without changing glyph ids: glyphs that are not used become empty, and tables that only layout, hinting of
// devices or variations need are left out. XPS readers want a complete font file with `cmap`, `name` and `OS/2`, which HarfBuzz's
// subsets change more than necessary; and this keeps what a font has, whatever its order of tables.
#include "clef_font_internal.h"

#include <string.h>

// In the order of the tags, which is also that of the new file.
static const char TAGS[][5] = {"CFF ", "OS/2", "cmap", "cvt ", "fpgm", "gasp", "glyf", "head", "hhea", "hmtx", "loca", "maxp", "name", "post", "prep"};
enum { CFF = 0, GLYF = 6, HEAD = 7, LOCA = 10, MAXP = 11, POST = 13, COUNT = 15 };

typedef struct {
  const uint8_t* data;  // null: missing
  size_t length;
} table;

// Reads from a table; anything outside sets `failed` and gives 0.
typedef struct {
  const uint8_t* data;
  size_t length;
  int failed;
} reader;

static uint32_t u8(reader* r, int64_t at) {
  if (at < 0 || (uint64_t)at >= r->length) return r->failed = 1, 0;
  return r->data[at];
}
static uint32_t u16(reader* r, int64_t at) { return u8(r, at) << 8 | u8(r, at + 1); }
static uint32_t u32(reader* r, int64_t at) { return u16(r, at) << 16 | u16(r, at + 2); }

static void put(uint8_t* p, uint32_t value, int size) {
  for (int i = 0; i < size; i++) p[i] = (uint8_t)(value >> 8 * (size - 1 - i));
}

static int is_used(const uint8_t* set, uint32_t glyph) { return set[glyph >> 3] >> (glyph & 7) & 1; }
static void use(uint8_t* set, uint32_t glyph) { set[glyph >> 3] |= (uint8_t)(1 << (glyph & 7)); }

// ---- glyf ----

typedef struct {
  reader loca;
  int is_long;
} offsets;
static int64_t get_offset(offsets* o, uint32_t glyph) {
  return o->is_long ? u32(&o->loca, (int64_t)glyph * 4) : (int64_t)u16(&o->loca, (int64_t)glyph * 2) * 2;
}

// `used` gets the parts of composite glyphs too. New tables are allocated; the caller frees them.
static int clear_outlines(table* t, uint8_t* used, size_t limit, clef_bytes* outlines, uint8_t** new_loca) {
  enum { WORDS = 0x0001, SCALE = 0x0008, MORE = 0x0020, TWO_SCALES = 0x0040, MATRIX = 0x0080 };
  if (!t[LOCA].data || !t[GLYF].data || !t[HEAD].data || !t[MAXP].data) return 0;
  reader head = {t[HEAD].data, t[HEAD].length, 0}, maxp = {t[MAXP].data, t[MAXP].length, 0}, glyf = {t[GLYF].data, t[GLYF].length, 0};
  offsets o = {{t[LOCA].data, t[LOCA].length, 0}, u16(&head, 50) != 0};
  uint32_t count = u16(&maxp, 4), open_count = 0;
  if (head.failed || maxp.failed) return 0;
  uint16_t* open = hb_malloc_impl(65536 * sizeof *open);  // each glyph id once
  if (!open) return 0;
  for (uint32_t i = 0; i < count; i++)
    if (is_used(used, i)) open[open_count++] = (uint16_t)i;
  for (uint32_t i = count; i < 65536; i++) used[i >> 3] &= (uint8_t)~(1 << (i & 7));
  // A damaged font can have many glyphs that all share one long list of parts.
  uint32_t work = 1 << 24;
  int good = 1;
  while (open_count && good) {
    uint32_t glyph = open[--open_count];
    int64_t start = get_offset(&o, glyph), end = get_offset(&o, glyph + 1);
    if (end > start && (u16(&glyf, start) & 0x8000)) {
      int64_t at = start + 10;
      uint32_t flags;
      do {
        flags = u16(&glyf, at);
        uint32_t part = u16(&glyf, at + 2);
        if (!is_used(used, part)) {
          use(used, part);
          open[open_count++] = (uint16_t)part;
        }
        at += (flags & WORDS ? 8 : 6) + (flags & SCALE ? 2 : flags & TWO_SCALES ? 4 : flags & MATRIX ? 8 : 0);
      } while ((flags & MORE) && !glyf.failed && --work);
    }
    good = good && work && !glyf.failed && !o.loca.failed;
  }
  hb_free_impl(open);
  int size = o.is_long ? 4 : 2;
  uint8_t* loca = good ? hb_malloc_impl(((size_t)count + 1) * (size_t)size) : NULL;
  if (!loca) return 0;
  *new_loca = loca;
  outlines->limit = o.is_long ? limit : 2 * 0xFFFF;  // what the offsets can say
  for (uint32_t glyph = 0; glyph <= count; glyph++) {
    put(loca + (size_t)glyph * (size_t)size, (uint32_t)(o.is_long ? outlines->length : outlines->length / 2), size);
    if (glyph == count || !is_used(used, glyph)) continue;
    int64_t start = get_offset(&o, glyph), end = get_offset(&o, glyph + 1);
    if (o.loca.failed) return 0;
    if (end <= start) continue;
    if ((uint64_t)end > glyf.length) return 0;
    clef_bytes_put(outlines, glyf.data + start, (size_t)(end - start));
    clef_bytes_put(outlines, "\0\0\0", (0 - outlines->length) & 3);
    if (outlines->failed) return 0;
  }
  t[LOCA] = (table){loca, ((size_t)count + 1) * (size_t)size};
  t[GLYF] = (table){outlines->data ? outlines->data : loca, outlines->length};
  return 1;
}

// ---- CFF ----

typedef struct {
  int64_t at;
  uint32_t count, size;
} cff_index;

static cff_index read_index(reader* r, int64_t at) {
  cff_index i = {at, u16(r, at), 0};
  if (i.count) i.size = u8(r, at + 2);
  if (i.size > 4) r->failed = 1, i.size = 0;
  return i;
}
// Entry i goes from its start to that of i + 1.
static int64_t get_start(reader* r, const cff_index* x, uint32_t i) {
  uint32_t offset = 0;
  for (uint32_t b = 0; b < x->size; b++) offset = offset << 8 | u8(r, x->at + 3 + (int64_t)i * x->size + b);
  int64_t start = x->at + 2 + ((int64_t)x->count + 1) * x->size + (int32_t)offset;
  if (start > INT32_MAX) r->failed = 1;
  return start;
}
static int64_t get_end(reader* r, const cff_index* x) { return x->count ? get_start(r, x, x->count) : x->at + 2; }

// The operand of operator 17 in the top dictionary, or 0.
static int32_t find_programs(reader* r, int64_t at, int64_t end) {
  int32_t operand = 0;
  while (at < end && !r->failed) {
    uint32_t b = u8(r, at);
    if (b == 17) return operand;
    if (b == 28) {
      operand = (int16_t)u16(r, at + 1);
      at += 3;
    } else if (b == 29) {
      operand = (int32_t)u32(r, at + 1);
      at += 5;
    } else if (b == 30) {
      // A real number ends with the half byte F.
      do {
        at++;
        b = u8(r, at);
      } while ((b & 15) != 15 && b >> 4 != 15 && !r->failed);
      at++;
    } else if (b >= 247) {
      int32_t low = (int32_t)u8(r, at + 1);
      operand = b < 251 ? ((int32_t)b - 247) * 256 + low + 108 : -((int32_t)b - 251) * 256 - low - 108;
      at += 2;
    } else {
      if (b >= 32) operand = (int32_t)b - 139;
      at += b == 12 ? 2 : 1;
    }
  }
  return 0;
}

// An old form that draws two other glyphs: a program that is only numbers, at least 4, and endchar.
static int is_accented(reader* r, int64_t at, int64_t end) {
  uint32_t numbers = 0;
  while (at < end && !r->failed) {
    uint32_t b = u8(r, at);
    if (b < 32 && b != 28) return b == 14 && numbers >= 4;
    at += b == 28 ? 3 : b < 247 ? 1 : b < 255 ? 2 : 5;
    numbers++;
  }
  return 0;
}

// Shortens the glyph programs in place. All offsets in the table stay valid, and the zeros behind the programs compress to nothing. Fails
// when a used glyph may need others that this does not look for.
static int clear_programs(uint8_t* cff, size_t length, const uint8_t* used, clef_bytes* output) {
  reader r = {cff, length, 0};
  // Header, names, top dictionary.
  cff_index names = read_index(&r, u8(&r, 2)), top = read_index(&r, get_end(&r, &names));
  int32_t start = find_programs(&r, get_start(&r, &top, 0), get_start(&r, &top, 1));
  if (r.failed || start <= 0) return 0;
  cff_index programs = read_index(&r, start);
  int64_t first = get_start(&r, &programs, 0), end = get_end(&r, &programs);
  if (r.failed || first < 0 || end < first || (uint64_t)end > length) return 0;
  output->limit = length - (size_t)first;
  uint32_t* starts = hb_malloc_impl(((size_t)programs.count + 1) * sizeof *starts);
  if (!starts) return 0;
  for (uint32_t glyph = 0; glyph < programs.count && !r.failed; glyph++) {
    int64_t from = get_start(&r, &programs, glyph), to = get_start(&r, &programs, glyph + 1);
    starts[glyph] = (uint32_t)output->length + 1;
    if (to < from) r.failed = 1;
    else if (!is_used(used, glyph)) clef_bytes_put(output, "\x0e", to > from);  // endchar
    else if (is_accented(&r, from, to) || from < 0 || (uint64_t)to > length) r.failed = 1;
    else clef_bytes_put(output, cff + from, (size_t)(to - from));
    if (output->failed) r.failed = 1;
  }
  starts[programs.count] = (uint32_t)output->length + 1;
  if (!r.failed) {
    for (uint32_t i = 0; i <= programs.count; i++) put(cff + start + 3 + (size_t)i * programs.size, starts[i], (int)programs.size);
    memset(cff + first, 0, (size_t)(end - first));
    if (output->length) memcpy(cff + first, output->data, output->length);
  }
  hb_free_impl(starts);
  return !r.failed;
}

// ---- File ----

static uint32_t get_checksum(const uint8_t* data, size_t length) {
  uint32_t sum = 0;
  for (size_t i = 0; i < length; i += 4) sum += (uint32_t)data[i] << 24 | (uint32_t)data[i + 1] << 16 | (uint32_t)data[i + 2] << 8 | data[i + 3];
  return sum;
}

static uint8_t* join(const uint8_t* signature, const table* t, uint32_t* length) {
  uint32_t count = 0, log = 0;
  size_t size = 12;
  for (int i = 0; i < COUNT; i++)
    if (t[i].data) count++, size += 16 + ((t[i].length + 3) & ~(size_t)3);
  if (size > 0x7FFFFFFF) return NULL;
  uint8_t* file = hb_calloc_impl(1, size);
  if (!file) return NULL;
  while (2u << log <= count) log++;
  memcpy(file, signature, 4);
  put(file + 4, count, 2);
  put(file + 6, 16u << log, 2);
  put(file + 8, log, 2);
  put(file + 10, 16 * count - (16u << log), 2);
  uint8_t* record = file + 12;
  size_t at = 12 + 16 * (size_t)count, head = 0;
  for (int i = 0; i < COUNT; i++) {
    if (!t[i].data) continue;
    size_t padded = (t[i].length + 3) & ~(size_t)3;
    if (t[i].length) memcpy(file + at, t[i].data, t[i].length);
    if (i == HEAD) {
      head = at;
      put(file + at + 8, 0, 4);
    }
    memcpy(record, TAGS[i], 4);
    put(record + 4, get_checksum(file + at, padded), 4);
    put(record + 8, (uint32_t)at, 4);
    put(record + 12, (uint32_t)t[i].length, 4);
    record += 16;
    at += padded;
  }
  put(file + head + 8, 0xB1B0AFBA - get_checksum(file, size), 4);
  *length = (uint32_t)size;
  return file;
}

uint8_t* clef_xps_subset(const clef_file* file, const uint32_t* glyphs, uint32_t count, uint32_t* length) {
  uint8_t *used = hb_calloc_impl(1, 65536 / 8), *loca = NULL, *result = NULL, *programs = NULL, post[32];
  if (!used) return NULL;
  for (uint32_t i = 0; i < count; i++)
    if (glyphs[i] < 65536) use(used, glyphs[i]);
  table t[COUNT] = {{NULL, 0}};
  reader all = {file->data, file->length, 0};
  uint32_t tables = u16(&all, 4);
  int good = 1;
  for (uint32_t i = 0; i < tables; i++) {
    int64_t record = 12 + 16 * (int64_t)i;
    uint64_t offset = u32(&all, record + 8), bytes = u32(&all, record + 12);
    if (all.failed || offset + bytes > file->length) {
      good = 0;
      break;
    }
    for (int k = 0; k < COUNT; k++)
      if (memcmp(file->data + record, TAGS[k], 4) == 0) t[k] = (table){file->data + offset, (size_t)bytes};
  }
  good = good && t[POST].data && t[HEAD].data && t[HEAD].length >= 12;
  clef_bytes output = {NULL, 0, 0, 0, 0};
  if (good && t[CFF].data) {
    programs = hb_malloc_impl(t[CFF].length);
    if (programs) memcpy(programs, t[CFF].data, t[CFF].length);
    t[CFF].data = programs;
    good = programs && clear_programs(programs, t[CFF].length, used, &output);
  } else if (good) {
    good = clear_outlines(t, used, 16 * (size_t)file->length + (1 << 20), &output, &loca);
  }
  if (good) {
    // Version 3 has no glyph names.
    if (t[POST].length >= 32) {
      memcpy(post, t[POST].data, 32);
      put(post, 0x00030000, 4);
      t[POST] = (table){post, 32};
    }
    result = join(file->data, t, length);
  }
  hb_free_impl(used);
  hb_free_impl(output.data);
  hb_free_impl(loca);
  hb_free_impl(programs);
  if (!result && !clef_out_of_memory()) {
    // A font that cannot be read is copied as it is.
    result = hb_malloc_impl(file->length);
    if (result) memcpy(result, file->data, file->length);
    *length = file->length;
  }
  return result;
}
