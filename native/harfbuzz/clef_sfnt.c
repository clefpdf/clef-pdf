// TrueType and OpenType files as layout sees them: which faces a file has, their names, style, metrics and characters. HarfBuzz does not
// offer these, or not with the rules that decide which font QuestPDF takes and where a line lands. Everything is checked when the face
// is opened, and nothing can fail later. test/Compare compares the results with the C# code that this replaced.
#include "clef_font_internal.h"
#include "clef_pool.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define TAG(a, b, c, d) ((uint32_t)(a) << 24 | (uint32_t)(b) << 16 | (uint32_t)(c) << 8 | (uint32_t)(d))
#define DIRECTORY_HEADER 12
#define TABLE_RECORD 16
#define MAX_FACES 256
#define MAX_FILE 0x7FFFFFFFu

static int32_t damaged(const char* reason) {
  char text[160];
  snprintf(text, sizeof text, "The font is damaged: %s.", reason);
  return clef_fail(CLEFW_ERR_FORMAT, text);
}

// ---- Tables ------------------------------------------------------------------------------------------------------------

static int contains(clef_table t, uint64_t at, uint64_t size) { return at + size <= t.length; }

// These two check nothing.
static uint32_t get16(const uint8_t* p) { return (uint32_t)p[0] << 8 | p[1]; }
static uint32_t get32(const uint8_t* p) { return get16(p) << 16 | get16(p + 2); }

// 0 beyond the end.
static uint32_t u16(clef_table t, uint64_t at) { return contains(t, at, 2) ? get16(t.data + at) : 0; }
static int32_t s16(clef_table t, uint64_t at) { return (int16_t)u16(t, at); }
static uint32_t u32(clef_table t, uint64_t at) { return contains(t, at, 4) ? get32(t.data + at) : 0; }

static void put16(uint8_t* p, uint32_t v) {
  p[0] = (uint8_t)(v >> 8);
  p[1] = (uint8_t)v;
}
static void put32(uint8_t* p, uint32_t v) {
  put16(p, v >> 16);
  put16(p + 2, v);
}

static const char* const CUT = "a table is cut off";
static const char* const OUTSIDE = "a table lies outside the file";

static int is_face_signature(uint32_t s) {
  return s == 0x00010000 || s == TAG('O', 'T', 'T', 'O') || s == TAG('t', 'r', 'u', 'e') || s == TAG('t', 'y', 'p', '1');
}
static int is_collection(const uint8_t* data, uint32_t length) { return length >= 12 && get32(data) == TAG('t', 't', 'c', 'f'); }
static int is_woff(const uint8_t* data, uint32_t length) { return length >= 44 && get32(data) == TAG('w', 'O', 'F', 'F'); }

// The first with this tag counts. The directory has been checked.
static clef_table find_table(const clef_file* file, uint32_t directory, uint32_t tag) {
  const uint8_t* d = file->data + directory;
  uint32_t count = get16(d + 4);
  for (uint32_t i = 0; i < count; i++) {
    const uint8_t* record = d + DIRECTORY_HEADER + TABLE_RECORD * i;
    if (get32(record) != tag) continue;
    uint32_t offset = get32(record + 8), length = get32(record + 12);
    if ((uint64_t)offset + length > file->length) break;
    return (clef_table){file->data + offset, length};
  }
  return (clef_table){NULL, 0};
}

// ---- Files -------------------------------------------------------------------------------------------------------------

static clef_file* new_file(uint32_t length) {
  clef_file* file = hb_malloc_impl(sizeof *file + length);
  if (!file) return NULL;
  atomic_init(&file->references, 1);
  file->length = length;
  return file;
}

void clef_file_release(clef_file* file) {
  if (file && atomic_fetch_sub(&file->references, 1) == 1) hb_free_impl(file);
}

// WOFF 1.0: a font file whose tables are compressed one by one.
enum { WOFF_HEADER = 44, WOFF_ENTRY = 20 };
// Deflate cannot do better, so a table that claims more is damaged.
#define MAX_RATIO 1032
// Of the font file inside. A small WOFF file must not be able to take gigabytes; the largest fonts there are need about 60 MB.
#define MAX_UNPACKED (256u << 20)

// Everything but the compressed data. *total is the size of the font file inside.
static int32_t check_woff(const uint8_t* data, uint32_t length, uint64_t* total) {
  clef_table source = {data, length};
  uint32_t count = u16(source, 12);
  *total = DIRECTORY_HEADER + TABLE_RECORD * (uint64_t)count;
  for (uint32_t i = 0; i < count; i++) {
    uint64_t entry = WOFF_HEADER + WOFF_ENTRY * (uint64_t)i;
    if (!contains(source, entry, 16)) return damaged(CUT);
    uint64_t packed = u32(source, entry + 8), unpacked = u32(source, entry + 12);
    if (!contains(source, u32(source, entry + 4), packed) || packed > unpacked || unpacked > (packed + 1) * MAX_RATIO) return damaged(OUTSIDE);
    *total += (unpacked + 3) & ~(uint64_t)3;
  }
  if (!contains(source, WOFF_HEADER, WOFF_ENTRY * (uint64_t)count)) return damaged(CUT);
  return *total > MAX_UNPACKED ? damaged("it is too large") : CLEFW_OK;
}

static int32_t unpack_woff(const uint8_t* data, uint32_t length, clef_file** out) {
  uint64_t total;
  int32_t checked = check_woff(data, length, &total);
  if (checked != CLEFW_OK) return checked;
  uint32_t count = get16(data + 12), directory = DIRECTORY_HEADER + TABLE_RECORD * count;
  clef_file* file = new_file((uint32_t)total);
  if (!file) return CLEFW_ERR_MEMORY;
  uint8_t* d = file->data;
  uint32_t power = 0;
  while (2u << power <= count) power++;
  memcpy(d, data + 4, 4);
  put16(d + 4, count);
  put16(d + 6, 16u << power);
  put16(d + 8, power);
  put16(d + 10, 16 * count - (16u << power));
  uint32_t position = directory;
  for (uint32_t i = 0; i < count; i++) {
    const uint8_t* entry = data + WOFF_HEADER + WOFF_ENTRY * i;
    uint8_t* record = d + DIRECTORY_HEADER + TABLE_RECORD * i;
    uint32_t offset = get32(entry + 4), packed = get32(entry + 8), unpacked = get32(entry + 12);
    memcpy(record, entry, 4);           // tag
    memcpy(record + 4, entry + 16, 4);  // checksum of the unpacked table
    put32(record + 8, position);
    put32(record + 12, unpacked);
    if (packed == unpacked) {
      memcpy(d + position, data + offset, unpacked);
    } else {
      int32_t status = clef_inflate(data + offset, packed, d + position, unpacked);
      if (status != CLEFW_OK) {
        clef_file_release(file);
        return status == CLEFW_ERR_FORMAT ? damaged(CUT) : status;
      }
    }
    memset(d + position + unpacked, 0, (0u - unpacked) & 3);
    position += (unpacked + 3) & ~3u;
  }
  *out = file;
  return CLEFW_OK;
}

int32_t clef_file_create(const uint8_t* data, clefw_read read, void* context, uint64_t size, clef_file** out) {
  *out = NULL;
  if (size > MAX_FILE) return damaged("it is too large");
  uint32_t length = (uint32_t)size;
  if (!read && is_woff(data, length)) return unpack_woff(data, length, out);
  clef_file* file = new_file(length);
  if (!file) return CLEFW_ERR_MEMORY;
  int32_t status = CLEFW_OK;
  if (length && !read) memcpy(file->data, data, length);
  if (length && read && read(context, 0, file->data, length) != 0) status = damaged("it cannot be read");
  else if (is_woff(file->data, length)) status = unpack_woff(file->data, length, out);
  else *out = file;
  if (*out != file) clef_file_release(file);
  return status;
}

static uint32_t count_faces(const uint8_t* data, uint32_t length) {
  if (length < 4) return 0;
  if (is_face_signature(get32(data))) return 1;
  if (!is_collection(data, length)) return 0;
  uint32_t count = get32(data + 8);
  return count < MAX_FACES ? count : MAX_FACES;
}

int32_t clef_file_count(const uint8_t* data, uint32_t length, uint32_t* count) {
  uint64_t total;
  *count = !is_woff(data, length) ? count_faces(data, length)
         : is_face_signature(get32(data + 4)) || check_woff(data, length, &total) != CLEFW_OK;
  return *count ? CLEFW_OK : clef_fail(CLEFW_ERR_FORMAT, "The data is not a font.");
}

// What the writer reads of a font that gets its glyphs later. Of the other tables it only wants to know that they are there.
static int is_for_pages(uint32_t tag) {
  static const uint32_t tags[] = {TAG('h', 'e', 'a', 'd'), TAG('h', 'h', 'e', 'a'), TAG('m', 'a', 'x', 'p'), TAG('h', 'm', 't', 'x'), TAG('O', 'S', '/', '2'),
                                  TAG('p', 'o', 's', 't'), TAG('n', 'a', 'm', 'e'), TAG('c', 'm', 'a', 'p'), TAG('l', 'o', 'c', 'a'), TAG('C', 'F', 'F', ' ')};
  for (size_t i = 0; i < sizeof tags / sizeof *tags; i++)
    if (tags[i] == tag) return 1;
  return 0;
}

uint32_t clef_sfnt_copy(const clef_file* file, uint32_t directory, int for_pages, uint8_t* out) {
  const uint8_t* from = file->data + directory;
  uint32_t count = get16(from + 4), position = DIRECTORY_HEADER + TABLE_RECORD * count;
  uint64_t total = position;
  int lost = 0;
  for (uint32_t i = 0; i < count; i++) {
    const uint8_t* record = from + DIRECTORY_HEADER + TABLE_RECORD * i;
    uint32_t length = get32(record + 12);
    lost |= (uint64_t)get32(record + 8) + length > file->length;
    if (!for_pages || is_for_pages(get32(record))) total += ((uint64_t)length + 3) & ~(uint64_t)3;
  }
  // A file with one face is copied as it is, unless less is enough. For a face of a collection, check_table_sizes has set the limits.
  if (!directory && (!for_pages || lost || total > file->length)) {
    if (out) memcpy(out, file->data, file->length);
    return file->length;
  }
  if (!out) return (uint32_t)total;
  memcpy(out, from, position);
  for (uint32_t i = 0; i < count; i++) {
    uint8_t* record = out + DIRECTORY_HEADER + TABLE_RECORD * i;
    uint32_t offset = get32(record + 8), length = !for_pages || is_for_pages(get32(record)) ? get32(record + 12) : 0;
    put32(record + 8, position);
    put32(record + 12, length);
    memcpy(out + position, file->data + offset, length);
    memset(out + position + length, 0, (0u - length) & 3);
    position += (length + 3) & ~3u;
  }
  return position;
}

clef_file* clef_sfnt_extract(const clef_file* file, uint32_t directory) {
  clef_file* result = new_file(clef_sfnt_copy(file, directory, 0, NULL));
  if (result) clef_sfnt_copy(file, directory, 0, result->data);
  return result;
}

// ---- Characters --------------------------------------------------------------------------------------------------------

// Mac OS Roman from 128 on.
static const uint16_t MAC_ROMAN[128] = {
    0x00C4, 0x00C5, 0x00C7, 0x00C9, 0x00D1, 0x00D6, 0x00DC, 0x00E1, 0x00E0, 0x00E2, 0x00E4, 0x00E3, 0x00E5, 0x00E7, 0x00E9, 0x00E8,
    0x00EA, 0x00EB, 0x00ED, 0x00EC, 0x00EE, 0x00EF, 0x00F1, 0x00F3, 0x00F2, 0x00F4, 0x00F6, 0x00F5, 0x00FA, 0x00F9, 0x00FB, 0x00FC,
    0x2020, 0x00B0, 0x00A2, 0x00A3, 0x00A7, 0x2022, 0x00B6, 0x00DF, 0x00AE, 0x00A9, 0x2122, 0x00B4, 0x00A8, 0x2260, 0x00C6, 0x00D8,
    0x221E, 0x00B1, 0x2264, 0x2265, 0x00A5, 0x00B5, 0x2202, 0x2211, 0x220F, 0x03C0, 0x222B, 0x00AA, 0x00BA, 0x03A9, 0x00E6, 0x00F8,
    0x00BF, 0x00A1, 0x00AC, 0x221A, 0x0192, 0x2248, 0x2206, 0x00AB, 0x00BB, 0x2026, 0x00A0, 0x00C0, 0x00C3, 0x00D5, 0x0152, 0x0153,
    0x2013, 0x2014, 0x201C, 0x201D, 0x2018, 0x2019, 0x00F7, 0x25CA, 0x00FF, 0x0178, 0x2044, 0x20AC, 0x2039, 0x203A, 0xFB01, 0xFB02,
    0x2021, 0x00B7, 0x201A, 0x201E, 0x2030, 0x00C2, 0x00CA, 0x00C1, 0x00CB, 0x00C8, 0x00CD, 0x00CE, 0x00CF, 0x00CC, 0x00D3, 0x00D4,
    0xF8FF, 0x00D2, 0x00DA, 0x00DB, 0x00D9, 0x0131, 0x02C6, 0x02DC, 0x00AF, 0x02D8, 0x02D9, 0x02DA, 0x00B8, 0x02DD, 0x02DB, 0x02C7};

enum { UNICODE, SYMBOL, ROMAN };

// Chooses the subtable that HarfBuzz chooses, so that the check for missing glyphs agrees with shaping.
static int32_t read_characters(clef_table table, uint32_t glyph_count, clef_characters* c) {
  // Platform and encoding, best first.
  static const uint8_t preferences[][3] = {{3, 0, SYMBOL},  {3, 10, UNICODE}, {0, 6, UNICODE}, {0, 4, UNICODE}, {3, 1, UNICODE},
                                           {0, 3, UNICODE}, {0, 2, UNICODE},  {0, 1, UNICODE}, {0, 0, UNICODE}, {1, 0, ROMAN}};
  memset(c, 0, sizeof *c);
  c->glyph_count = glyph_count;
  c->format = -1;
  if (!table.data) return CLEFW_OK;
  if (!contains(table, 2, 2)) return damaged(CUT);
  uint32_t records = u16(table, 2);
  // A preferred record may be found before the end of a list that is cut off.
  int cut = !contains(table, 4, (uint64_t)8 * records);
  for (size_t p = 0; p < sizeof preferences / sizeof *preferences; p++) {
    for (uint32_t i = 0; i < records; i++) {
      uint64_t record = 4 + (uint64_t)8 * i;
      if (cut && !contains(table, record, 2)) return damaged(CUT);
      if (u16(table, record) != preferences[p][0]) continue;
      if (cut && !contains(table, record + 2, 2)) return damaged(CUT);
      if (u16(table, record + 2) != preferences[p][1]) continue;
      if (cut && !contains(table, record + 4, 4)) return damaged(CUT);
      uint32_t offset = u32(table, record + 4);
      if (!contains(table, offset, 2)) return damaged("a character map lies outside its table");
      clef_table t = {table.data + offset, table.length - offset};
      uint64_t count, size;
      int format = (int)u16(t, 0);
      uint32_t at = format == 4 ? 6 : format == 6 ? 8 : format == 10 ? 16 : 12, width = format < 10 ? 2 : 4;
      if (format != 0 && format != 4 && format != 6 && format != 10 && format != 12 && format != 13) {
        // Formats 2 and 8 are for old CJK encodings; HarfBuzz does not read them either.
        return CLEFW_OK;
      }
      if (format && !contains(t, at, width)) return damaged(CUT);
      count = format == 0 ? 256 : width == 2 ? u16(t, at) : u32(t, at);
      if (format == 4) count /= 2;
      size = format == 0 ? 6 + count
           : format == 4 ? 16 + 8 * count
           : format == 6 ? 10 + 2 * count
           : format == 10 ? 20 + 2 * count
                          : 16 + 12 * count;
      if (!contains(t, 0, size)) return damaged("a character map is cut off");
      *c = (clef_characters){t, preferences[p][2], format, (uint32_t)count, glyph_count};
      return CLEFW_OK;
    }
  }
  return CLEFW_OK;
}

static uint32_t look_up(const clef_characters* c, uint32_t codepoint) {
  const uint8_t* t = c->table.data;
  uint32_t low = 0, high = c->count;  // the answer is in [low, high)
  switch (c->format) {
    case 0: return codepoint < 256 ? t[6 + codepoint] : 0;
    case 6: codepoint -= get16(t + 6); return codepoint < c->count ? get16(t + 10 + 2 * codepoint) : 0;
    case 10: codepoint -= get32(t + 12); return codepoint < c->count ? get16(t + 20 + 2 * codepoint) : 0;
    case 4:
      if (codepoint > 0xFFFF) return 0;
      while (low < high) {
        uint32_t middle = (low + high - 1) / 2, start_at = 16 + 2 * (c->count + middle), start = get16(t + start_at);
        if (codepoint > get16(t + 14 + 2 * middle)) {
          low = middle + 1;
        } else if (codepoint < start) {
          high = middle;
        } else {
          uint32_t delta = get16(t + start_at + 2 * c->count), range_at = start_at + 4 * c->count, range = get16(t + range_at);
          if (!range) return (codepoint + delta) & 0xFFFF;
          // The offset counts from its own position. Some fonts point outside the table for unused characters.
          uint32_t glyph = u16(c->table, (uint64_t)range_at + (range & ~1u) + 2 * (codepoint - start));
          return glyph ? (glyph + delta) & 0xFFFF : 0;
        }
      }
      return 0;
    case 12:
    case 13:
      while (low < high) {
        uint32_t middle = low + (high - low - 1) / 2;
        const uint8_t* group = t + 16 + (size_t)12 * middle;
        uint32_t start = get32(group);
        if (codepoint > get32(group + 4)) {
          low = middle + 1;
        } else if (codepoint < start) {
          high = middle;
        } else {
          uint64_t glyph = (uint64_t)get32(group + 8) + (c->format == 12 ? codepoint - start : 0);
          return glyph < c->glyph_count ? (uint32_t)glyph : 0;
        }
      }
      return 0;
    default: return 0;
  }
}

uint32_t clef_characters_find(const clef_characters* c, uint32_t codepoint) {
  if (codepoint > 0x7FFFFFFF || c->format < 0) return 0;
  if (c->kind == ROMAN && codepoint >= 128) {
    uint32_t i = 0;
    while (i < 128 && MAC_ROMAN[i] != codepoint) i++;
    if (i == 128) return 0;
    codepoint = i + 128;
  }
  uint32_t glyph = look_up(c, codepoint);
  // Symbol fonts keep their characters in the private use area.
  if (!glyph && c->kind == SYMBOL && codepoint <= 0xFF) glyph = look_up(c, 0xF000 + codepoint);
  return glyph < c->glyph_count ? glyph : 0;
}

// ---- Names -------------------------------------------------------------------------------------------------------------

enum { LEGACY_FAMILY = 1, LEGACY_SUBFAMILY = 2, POSTSCRIPT = 6, TYPOGRAPHIC_FAMILY = 16, TYPOGRAPHIC_SUBFAMILY = 17, WWS_FAMILY = 21 };
// Far above real fonts. They bound the work for a damaged table.
enum { MAX_NAME_BYTES = 1024, MAX_NAMES = 512 };

static uint32_t get_rank(uint32_t platform, uint32_t language) {
  if (platform == 3) return language == 0x409 ? 0 : (language & 0x3FF) == 9 ? 1 : 3;
  if (platform == 1) return language == 0 ? 2 : 5;
  return platform == 0 ? 4 : 5;
}

// Writes at most `length` units and returns how many are left after trimming. `out` may be null.
static uint32_t decode_name(const uint8_t* data, uint32_t length, int is_roman, uint16_t* out) {
  uint32_t step = is_roman ? 1 : 2, first = 0, end = length / step;
#define UNIT(i) (is_roman ? (data[i] < 128 ? data[i] : MAC_ROMAN[data[i] - 128]) : get16(data + 2 * (i)))
  while (first < end && (UNIT(first) == 0 || UNIT(first) == ' ')) first++;
  while (end > first && (UNIT(end - 1) == 0 || UNIT(end - 1) == ' ')) end--;
  for (uint32_t i = first; out && i < end; i++) out[i - first] = (uint16_t)UNIT(i);
#undef UNIT
  return end - first;
}

// Damaged records are skipped. The first pass only counts. 0 when there is no memory.
static int read_names(clef_table table, int ignore_wws, clef_names* names) {
  memset(names, 0, sizeof *names);
  if (table.length < 6) return 1;
  uint32_t count = u16(table, 2), strings = u16(table, 4), units = 0;
  if (count > (table.length - 6) / 12) count = (table.length - 6) / 12;
  int has[WWS_FAMILY + 1] = {0};
  for (int pass = 0; pass < 2; pass++) {
    uint32_t found = 0, used = 0;
    for (uint32_t i = 0; i < count && found < MAX_NAMES; i++) {
      const uint8_t* record = table.data + 6 + 12 * i;
      uint32_t id = get16(record + 6), length = get16(record + 8), start = strings + get16(record + 10);
      if (id != LEGACY_FAMILY && id != LEGACY_SUBFAMILY && id != POSTSCRIPT && id != TYPOGRAPHIC_FAMILY && id != TYPOGRAPHIC_SUBFAMILY && id != WWS_FAMILY) continue;
      if (!length || length > MAX_NAME_BYTES || !contains(table, start, length)) continue;
      uint32_t platform = get16(record), encoding = get16(record + 2);
      int is_roman = platform == 1 && encoding == 0;
      if (!is_roman && platform != 0 && !(platform == 3 && (encoding == 0 || encoding == 1 || encoding == 10))) continue;
      uint32_t size = decode_name(table.data + start, length, is_roman, pass ? names->text + used : NULL);
      if (!size) continue;
      if (pass) names->list[found] = (clef_name){used, size, (uint16_t)id, (uint16_t)get_rank(platform, get16(record + 4))};
      has[id] = 1;
      found++;
      used += size;
    }
    if (pass) break;
    if (!found) return 1;
    units = used;
    names->text = hb_malloc_impl((size_t)units * sizeof *names->text);
    names->list = hb_malloc_impl((size_t)found * sizeof *names->list);
    if (!names->text || !names->list) {
      clef_names_free(names);
      return 0;
    }
    names->count = found;
  }
  // The order FreeType uses.
  names->family = !ignore_wws && has[WWS_FAMILY] ? WWS_FAMILY : has[TYPOGRAPHIC_FAMILY] ? TYPOGRAPHIC_FAMILY : LEGACY_FAMILY;
  names->subfamily = has[TYPOGRAPHIC_SUBFAMILY] ? TYPOGRAPHIC_SUBFAMILY : LEGACY_SUBFAMILY;
  return 1;
}

void clef_names_free(clef_names* names) {
  hb_free_impl(names->text);
  hb_free_impl(names->list);
  memset(names, 0, sizeof *names);
}

void clef_names_get(const clef_names* names, uint32_t kind, uint32_t index, const uint16_t** text, uint32_t* length) {
  const clef_name* found = NULL;
  int is_list = kind == CLEFW_NAME_FAMILIES || kind == CLEFW_NAME_LEGACY_FAMILIES;
  uint32_t id = kind == CLEFW_NAME_SUBFAMILY ? names->subfamily
              : kind == CLEFW_NAME_LEGACY_FAMILIES ? LEGACY_FAMILY : kind == CLEFW_NAME_POSTSCRIPT ? POSTSCRIPT : names->family;
  for (uint32_t i = 0; i < names->count; i++) {
    const clef_name* n = &names->list[i];
    if (n->id != id) continue;
    if (is_list) {
      if (index-- == 0) {
        found = n;
        break;
      }
    } else if (index == 0 && (!found || n->rank < found->rank)) {
      found = n;
    }
  }
  *text = found ? names->text + found->start : NULL;
  *length = found ? found->length : 0;
}

// Whether a word of the style's name is one of `words`, or with `all`, whether every word is.
static int has_words(const clef_names* names, const char* const* words, int all, int ignore_case) {
  const uint16_t* text;
  uint32_t length, start = 0;
  clef_names_get(names, CLEFW_NAME_SUBFAMILY, 0, &text, &length);
  for (uint32_t end = 0; end <= length; end++) {
    if (end < length && text[end] != ' ') continue;
    int found = 0;
    for (const char* const* w = words; *w && !found; w++) {
      uint32_t i = 0;
      for (; start + i < end && (*w)[i]; i++) {
        uint32_t unit = text[start + i], expected = (uint8_t)(*w)[i];
        if (unit != expected && !(ignore_case && unit < 128 && (unit | 32) == (expected | 32))) break;
      }
      found = start + i == end && !(*w)[i];
    }
    if (found != all) return found;
    start = end + 1;
  }
  return all;
}

// ---- Style -------------------------------------------------------------------------------------------------------------

// Weight, width and slant from OS/2. Fonts often contradict themselves, so the other places that can say "bold" or "italic" count
// too; without that, bold or slanted text would get the synthetic style on top of the real one.
static clef_style read_style(clef_table os2, clef_table head, clef_table post, const clef_names* names) {
  static const char* const bold[] = {"Bold", NULL};
  static const char* const italic[] = {"Italic", "Oblique", "Inclined", NULL};
  uint32_t mac_style = u16(head, 44), weight = 0, width = 0, selection = 0;
  if (contains(os2, 0, 64)) {
    weight = u16(os2, 4);
    width = u16(os2, 6);
    selection = u16(os2, 62);
  }
  int is_bold = (selection & 0x20) || (mac_style & 1) || has_words(names, bold, 0, 1);
  int is_italic = (selection & 1) || (mac_style & 2) || s16(post, 4) < 0 || has_words(names, italic, 0, 1);
  if (weight >= 1 && weight <= 9) weight *= 100;  // some old fonts
  if (weight == 0 || weight > 1000) weight = 400;
  // 400 is what careless fonts have in every face. Another weight was chosen, and medium faces may set the bold flag.
  if (weight == 400 && is_bold) weight = 700;
  if (width == 0 || width > 9) width = 5;
  return (clef_style){weight, width, selection & 0x200 ? CLEFW_SLANT_OBLIQUE : is_italic ? CLEFW_SLANT_ITALIC : CLEFW_SLANT_UPRIGHT};
}

static int is_plain_style(const clef_names* names) {
  static const char* const words[] = {"Regular", "Bold", "Italic", "Oblique", NULL};
  return has_words(names, words, 1, 0);
}

static int ignores_wws(clef_table os2) { return (u16(os2, 62) & 0x100) != 0; }

// ---- Faces -------------------------------------------------------------------------------------------------------------

static int read_top(const clef_sfnt* f, clef_table head, clef_table loca, clef_table glyf, uint32_t letter, int32_t* top) {
  uint32_t glyph = clef_characters_find(&f->characters, letter);
  if (!glyph) return 0;
  int is_long = u16(head, 50) != 0;
  uint32_t at = is_long ? 4 * glyph : 2 * glyph;
  if (!contains(loca, at, 4)) return 0;
  uint64_t outline = is_long ? u32(loca, at) : 2 * (uint64_t)u16(loca, at);
  if (!contains(glyf, outline, 10)) return 0;
  *top = s16(glyf, outline + 8);
  return *top > 0;
}

void clef_sfnt_picture_origin(const clef_file* file, const clef_sfnt* face, uint32_t glyph, int32_t* x, int32_t* y) {
  *x = *y = 0;
  uint32_t directory = face->directory;
  if (!find_table(file, directory, TAG('s', 'b', 'i', 'x')).data) return;
  clef_table loca = find_table(file, directory, TAG('l', 'o', 'c', 'a')), glyf = find_table(file, directory, TAG('g', 'l', 'y', 'f'));
  int is_long = u16(find_table(file, directory, TAG('h', 'e', 'a', 'd')), 50) != 0;
  uint32_t size = is_long ? 4 : 2;
  uint64_t at = (uint64_t)glyph * size;
  if (!loca.data || !glyf.data || !contains(loca, at, 2 * size)) return;
  uint64_t start = is_long ? u32(loca, at) : 2 * (uint64_t)u16(loca, at), end = is_long ? u32(loca, at + 4) : 2 * (uint64_t)u16(loca, at + 2);
  if (end <= start || !contains(glyf, start, 10)) return;
  *x = s16(glyf, start + 2);
  *y = s16(glyf, start + 4);
}

// A table lies outside the file, or the outlines cannot be found. Layout works without them, but not every system opens such a font.
static int has_lost_tables(const clef_file* file) {
  uint32_t count = get16(file->data + 4);
  for (uint32_t i = 0; i < count; i++) {
    const uint8_t* record = file->data + DIRECTORY_HEADER + TABLE_RECORD * i;
    if ((uint64_t)get32(record + 8) + get32(record + 12) > file->length) return 1;
  }
  clef_table glyf = find_table(file, 0, TAG('g', 'l', 'y', 'f')), loca = find_table(file, 0, TAG('l', 'o', 'c', 'a'));
  // One is of no use without the other. Fonts with neither have outlines of another kind, or pictures.
  if (!glyf.data || !loca.data) return !glyf.data != !loca.data;
  int is_long = u16(find_table(file, 0, TAG('h', 'e', 'a', 'd')), 50) != 0;
  uint32_t glyphs = u16(find_table(file, 0, TAG('m', 'a', 'x', 'p')), 4), offsets = loca.length / (is_long ? 4 : 2);
  uint64_t last = 0;
  for (uint32_t i = 0; i <= glyphs && i < offsets; i++) {
    uint64_t offset = is_long ? u32(loca, 4 * i) : 2 * (uint64_t)u16(loca, 2 * i);
    if (offset < last || offset > glyf.length) return 1;
    last = offset;
  }
  return 0;
}

// What clef_xps.c and the readers of XPS files need.
static int is_for_xps(const clef_file* file, uint32_t directory) {
  static const uint32_t needed[] = {TAG('c', 'm', 'a', 'p'), TAG('h', 'e', 'a', 'd'), TAG('h', 'h', 'e', 'a'), TAG('h', 'm', 't', 'x'),
                                    TAG('m', 'a', 'x', 'p'), TAG('n', 'a', 'm', 'e'), TAG('p', 'o', 's', 't')};
  for (size_t i = 0; i < sizeof needed / sizeof *needed; i++)
    if (!find_table(file, directory, needed[i]).data) return 0;
  if (find_table(file, directory, TAG('O', 'S', '/', '2')).length < 10) return 0;
  return find_table(file, directory, TAG('C', 'F', 'F', ' ')).data ||
         (find_table(file, directory, TAG('g', 'l', 'y', 'f')).data && find_table(file, directory, TAG('l', 'o', 'c', 'a')).data);
}

static int32_t require(const clef_file* file, uint32_t directory, const char* tag, uint32_t minimum, clef_table* table) {
  *table = find_table(file, directory, get32((const uint8_t*)tag));
  if (table->length >= minimum) return CLEFW_OK;
  char text[64];
  snprintf(text, sizeof text, "the table '%s' is missing or cut off", tag);
  return damaged(text);
}

static int32_t read_face(const clef_file* file, uint32_t directory, clef_sfnt* f) {
  clef_table all = {file->data + directory, file->length - directory}, head, maxp, hhea;
  if (all.length < 4 || !is_face_signature(get32(all.data))) return damaged("a face has no table directory");
  if (!contains(all, 4, 2)) return damaged(CUT);
  if (!contains(all, DIRECTORY_HEADER, (uint64_t)TABLE_RECORD * u16(all, 4))) return damaged("the table directory is cut off");
  f->directory = directory;
  int32_t status = require(file, directory, "head", 54, &head);
  if (status != CLEFW_OK) return status;
  f->units_per_em = u16(head, 18);
  // The limits of the OpenType specification.
  if (f->units_per_em < 16 || f->units_per_em > 16384) return damaged("the units per em are out of range");
  status = require(file, directory, "maxp", 6, &maxp);
  if (status != CLEFW_OK) return status;
  f->glyph_count = u16(maxp, 4);
  if (!f->glyph_count) return damaged("it has no glyphs");
  status = require(file, directory, "hhea", 36, &hhea);
  if (status == CLEFW_OK) status = require(file, directory, "hmtx", 4, &f->advances);
  if (status != CLEFW_OK) return status;
  f->long_advances = u16(hhea, 34);
  if (f->long_advances > f->advances.length / 4) f->long_advances = f->advances.length / 4;
  if (f->long_advances > f->glyph_count) f->long_advances = f->glyph_count;
  if (!f->long_advances) return damaged("it has no advance widths");

  clef_table os2 = find_table(file, directory, TAG('O', 'S', '/', '2')), post = find_table(file, directory, TAG('p', 'o', 's', 't'));
  if (!read_names(find_table(file, directory, TAG('n', 'a', 'm', 'e')), ignores_wws(os2), &f->names)) return CLEFW_ERR_MEMORY;
  f->style = read_style(os2, head, post, &f->names);
  if (is_plain_style(&f->names)) f->flags |= CLEFW_FACE_PLAIN_STYLE;
  status = read_characters(find_table(file, directory, TAG('c', 'm', 'a', 'p')), f->glyph_count, &f->characters);
  if (status != CLEFW_OK) return status;

  // Some fonts have a positive descender by mistake; macOS corrects that too.
  f->ascent = s16(hhea, 4);
  f->descent = abs(s16(hhea, 6));
  f->line_gap = s16(hhea, 8);
  if (!f->ascent && !f->descent && contains(os2, 68, 4)) {
    f->ascent = s16(os2, 68);
    f->descent = abs(s16(os2, 70));
    f->line_gap = s16(os2, 72);
  }
  if (!f->ascent && !f->descent && contains(os2, 74, 4)) {
    f->ascent = (int32_t)u16(os2, 74);
    f->descent = (int32_t)u16(os2, 76);
    f->line_gap = 0;
  }
  f->average_width = s16(os2, 2);
  if (contains(os2, 86, 2) && u16(os2, 0) >= 2) {
    f->x_height = s16(os2, 86);
    f->cap_height = s16(os2, 88);
  }
  if (!f->x_height) {
    // As macOS does: the average height of 'x' and 'o'. Half an em, the CSS fallback, when that is unknown: fonts without these
    // letters, and CFF fonts.
    clef_table loca = find_table(file, directory, TAG('l', 'o', 'c', 'a')), glyf = find_table(file, directory, TAG('g', 'l', 'y', 'f'));
    int32_t x, o;
    int known = read_top(f, head, loca, glyf, 'x', &x) && read_top(f, head, loca, glyf, 'o', &o);
    f->x_height = known ? (x + o) / 2 : (int32_t)f->units_per_em / 2;
  }
  // Fonts without an underline have zeros here. An underline of that thickness would be invisible.
  if (contains(post, 8, 4) && s16(post, 10) > 0) {
    f->underline_position = s16(post, 8);
    f->underline_thickness = s16(post, 10);
  }
  return CLEFW_OK;
}

// Refuses faces much larger than their file: a small damaged file could otherwise ask for 2 GB when the face is extracted. Some fonts do
// list one table under two names.
static int32_t check_table_sizes(const clef_file* file, uint32_t directory) {
  const uint8_t* d = file->data + directory;
  uint32_t count = get16(d + 4);
  uint64_t total = 0;
  for (uint32_t i = 0; i < count; i++) {
    const uint8_t* record = d + DIRECTORY_HEADER + TABLE_RECORD * i;
    if ((uint64_t)get32(record + 8) + get32(record + 12) > file->length) return damaged(OUTSIDE);
    total += get32(record + 12);
  }
  if (total > 2 * (uint64_t)file->length || total > MAX_FILE - 1024 * 1024 * 2) return damaged("its tables overlap");
  return CLEFW_OK;
}

int32_t clef_sfnt_read(const clef_file* file, uint32_t index, clef_sfnt* face) {
  memset(face, 0, sizeof *face);
  uint32_t count = count_faces(file->data, file->length), directory = 0;
  if (!count) return clef_fail(CLEFW_ERR_FORMAT, "The data is not a font.");
  if (index >= count) return clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  int single = !is_collection(file->data, file->length);
  if (!single) {
    clef_table all = {file->data, file->length};
    if (!contains(all, 12 + 4 * (uint64_t)index, 4)) return damaged(CUT);
    directory = u32(all, 12 + 4 * (uint64_t)index);
    if (!contains(all, directory, 12)) return damaged("a face lies outside the collection");
  }
  int32_t status = read_face(file, directory, face);
  if (status == CLEFW_OK && !single) status = check_table_sizes(file, directory);
  if (status != CLEFW_OK) {
    clef_names_free(&face->names);
    return status;
  }
  if (single && has_lost_tables(file)) face->flags |= CLEFW_FACE_LOST_TABLES;
  if (is_for_xps(file, directory)) face->flags |= CLEFW_FACE_XPS;
  return CLEFW_OK;
}

uint32_t clef_sfnt_advance(const clef_sfnt* f, uint32_t glyph) {
  if (glyph >= f->glyph_count) return 0;
  return get16(f->advances.data + 4 * (size_t)(glyph < f->long_advances ? glyph : f->long_advances - 1));
}

// ---- Fonts that stay on the disk ---------------------------------------------------------------------------------------
// For the list of installed fonts: hundreds of files, of which only a few tables are needed.

#define MAX_TABLE (1024 * 1024)  // glyph names in 'post' can be long and are not needed

typedef struct {
  clef_slot* slot;
  uint32_t count;
  struct {
    clef_names names;
    clef_style style;
    uint32_t flags;
  } faces[];
} clef_scan;

typedef struct {
  clefw_read read;
  void* context;
  uint64_t length;
} source;

// 1, 0 when the file ends before or cannot be read, -1 when there is no memory. The caller frees table->data.
static int read_part(const source* s, uint64_t offset, uint32_t length, clef_table* table) {
  *table = (clef_table){NULL, 0};
  if (offset + length > s->length) return 0;
  uint8_t* data = hb_malloc_impl(length);
  if (!data) return -1;
  if (length && s->read(s->context, offset, data, length) != 0) {
    hb_free_impl(data);
    return 0;
  }
  *table = (clef_table){data, length};
  return 1;
}

static void free_table(clef_table* t) {
  hb_free_impl((void*)t->data);
  *t = (clef_table){NULL, 0};
}

// The table records; the count of them is records->length / 16.
static int read_directory(const source* s, uint64_t offset, clef_table* records) {
  *records = (clef_table){NULL, 0};
  clef_table header;
  int found = read_part(s, offset, 12, &header);
  if (found != 1) return found;
  uint32_t count = u16(header, 4);
  free_table(&header);
  return read_part(s, offset + 12, 16 * count, records);
}

// 1 with table->data null when the font does not have the table.
static int read_table(const source* s, clef_table records, uint32_t tag, uint32_t limit, clef_table* table) {
  *table = (clef_table){NULL, 0};
  for (uint32_t at = 0; at < records.length; at += 16) {
    if (get32(records.data + at) != tag) continue;
    uint32_t length = get32(records.data + at + 12);
    return read_part(s, get32(records.data + at + 8), length < limit ? length : limit, table);
  }
  return 1;
}

static int scan_face(const source* s, uint64_t directory, clef_names* names, clef_style* style, uint32_t* flags) {
  static const uint32_t tags[4] = {TAG('O', 'S', '/', '2'), TAG('h', 'e', 'a', 'd'), TAG('p', 'o', 's', 't'), TAG('n', 'a', 'm', 'e')};
  clef_table records, t[4] = {{NULL, 0}};
  int good = read_directory(s, directory, &records);
  for (int i = 0; i < 4 && good == 1; i++) good = read_table(s, records, tags[i], MAX_TABLE, &t[i]);
  if (good == 1 && !read_names(t[3], ignores_wws(t[0]), names)) good = -1;
  if (good == 1) {
    *style = read_style(t[0], t[1], t[2], names);
    *flags = is_plain_style(names) ? CLEFW_FACE_PLAIN_STYLE : 0;
  }
  free_table(&records);
  for (int i = 0; i < 4; i++) free_table(&t[i]);
  return good;
}

static void end_scan(void* object) {
  clef_scan* scan = object;
  for (uint32_t i = 0; i < scan->count; i++) clef_names_free(&scan->faces[i].names);
  hb_free_impl(scan);
}

int32_t clefw_scan_open(clefw_read read, void* context, uint64_t file_length, clefw_handle* scan) {
  if (scan) *scan = 0;
  if (!read || !scan) return clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  clef_begin(NULL);
  source s = {read, context, file_length};
  clef_table start, offsets = {NULL, 0};
  uint32_t count = 0;
  int good = read_part(&s, 0, 12, &start);
  int single = good == 1 && is_face_signature(u32(start, 0));
  if (single) count = 1;
  if (good == 1 && u32(start, 0) == TAG('t', 't', 'c', 'f')) {
    count = u32(start, 8) < MAX_FACES ? u32(start, 8) : MAX_FACES;
    good = read_part(&s, 12, 4 * count, &offsets);
    if (good != 1) count = 0;
  }
  free_table(&start);
  clef_scan* result = clef_out_of_memory() ? NULL : hb_calloc_impl(1, sizeof *result + count * sizeof *result->faces);
  for (uint32_t i = 0; result && i < count; i++) {
    // Keeps the faces before a damaged one.
    if (scan_face(&s, single ? 0 : u32(offsets, 4 * i), &result->faces[i].names, &result->faces[i].style, &result->faces[i].flags) != 1) break;
    result->count++;
  }
  free_table(&offsets);
  int32_t status = clef_end();
  if (status != CLEFW_OK) {
    if (result) end_scan(result);
    return status;
  }
  return table_add(KIND_SCAN, result, end_scan, &result->slot, scan);
}

uint32_t clefw_scan_count(clefw_handle scan) {
  int32_t status;
  clef_scan* s = table_enter(KIND_SCAN, scan, &status);
  if (!s) return 0;
  uint32_t count = s->count;
  table_leave(s->slot);
  return count;
}

int32_t clefw_scan_style(clefw_handle scan, uint32_t face, clefw_style* style) {
  if (!style) return clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  memset(style, 0, sizeof *style);
  int32_t status;
  clef_scan* s = table_enter(KIND_SCAN, scan, &status);
  if (!s) return status;
  if (face < s->count) *style = (clefw_style){s->faces[face].style.weight, s->faces[face].style.width, s->faces[face].style.slant, s->faces[face].flags};
  else status = clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  table_leave(s->slot);
  return status;
}

int32_t clefw_scan_name(clefw_handle scan, uint32_t face, uint32_t kind, uint32_t index, const uint16_t** text, uint32_t* length) {
  if (text) *text = NULL;
  if (length) *length = 0;
  if (!text || !length || kind > CLEFW_NAME_POSTSCRIPT) return clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  int32_t status;
  clef_scan* s = table_enter(KIND_SCAN, scan, &status);
  if (!s) return status;
  if (face < s->count) clef_names_get(&s->faces[face].names, kind, index, text, length);
  else status = clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  table_leave(s->slot);
  return status;
}

int32_t clefw_scan_glyph(clefw_read read, void* context, uint64_t file_length, uint32_t face, uint32_t codepoint, uint32_t* glyph) {
  if (glyph) *glyph = 0;
  if (!read || !glyph || face >= MAX_FACES) return clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  clef_begin(NULL);
  source s = {read, context, file_length};
  clef_table part, records = {NULL, 0}, maxp = {NULL, 0}, cmap = {NULL, 0};
  uint64_t directory = 0;
  int good = read_part(&s, 0, 4, &part);
  int single = u32(part, 0) != TAG('t', 't', 'c', 'f');
  free_table(&part);
  if (good == 1 && !single) {
    good = read_part(&s, 12 + 4 * (uint64_t)face, 4, &part);
    directory = u32(part, 0);
    free_table(&part);
  }
  if (good == 1) good = read_directory(&s, directory, &records);
  if (good == 1) good = read_table(&s, records, TAG('m', 'a', 'x', 'p'), MAX_TABLE, &maxp);
  if (good == 1 && !contains(maxp, 4, 2)) good = 0;
  if (good == 1) good = read_table(&s, records, TAG('c', 'm', 'a', 'p'), MAX_FILE, &cmap);
  clef_characters characters;
  int32_t status = good == 1 ? read_characters(cmap, u16(maxp, 4), &characters) : damaged("it cannot be read");
  if (status == CLEFW_OK) *glyph = clef_characters_find(&characters, codepoint);
  free_table(&records);
  free_table(&maxp);
  free_table(&cmap);
  int32_t memory = clef_end();
  return memory != CLEFW_OK ? memory : status;
}
