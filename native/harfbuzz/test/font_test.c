// Test of clef_font.h. Links to the library. usage: font_test <mode> ...
//   api <font.ttf> <collection or -> <text file>      return codes, ownership, out parameters
//   dump <corpus.txt> <font>...                       shaping of every line and of seeded random text, for comparing platforms
//   threads <corpus.txt> <threads> <rounds> <font>... new face per round, shared by all threads at once
//   close <corpus.txt> <threads> <calls> <font>...    faces that threads share while any of them closes them
//   fuzz <corpus.txt> <seed> <iterations> <font>...   seeded damage to the font file
//                                                     TRACE=1 prints the hash after each file, to find where two platforms part
//   oom <corpus.txt> <font>...                        fails every allocation in turn (library built with CLEF_FONT_TEST_ALLOC)
//   embed <corpus.txt> <seed> <iterations> <font>...  documents with clefw_font_face, against those made with the other calls; also with damaged files
//   subset <font> <out> <id>...                       writes the subset
//   pdf <font> <out.pdf> <0|1>                        a page through clef_writer; 1: with the subset font
//   colors <out.pdf> <raster 0|1> <font>...           pages with all colored glyphs through clef_writer
#ifdef STANDALONE
#include "clef_font_internal.h"
#endif
#include "clef_font.h"

#include <math.h>
#include <pthread.h>
#include <stdatomic.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

#define CHECK(x) do { if (!(x)) { printf("FAILED %s:%d: %s\n", __FILE_NAME__, __LINE__, #x); exit(1); } } while (0)

typedef struct {
  uint8_t* data;
  uint32_t length;
} bytes;

typedef struct {
  clefw_shape_options options;
  char language[32];
  clefw_feature features[8];
  uint16_t text[512];
  uint32_t length;
} line;

static line* g_lines;
static uint32_t g_count;

static bytes read_file(const char* path) {
  FILE* f = fopen(path, "rb");
  if (!f) { printf("cannot open %s\n", path); exit(1); }
  fseek(f, 0, SEEK_END);
  bytes b = {NULL, (uint32_t)ftell(f)};
  rewind(f);
  b.data = malloc(b.length ? b.length : 1);
  CHECK(fread(b.data, 1, b.length, f) == b.length);
  fclose(f);
  return b;
}

static const char* base(const char* path) {
  const char* slash = strrchr(path, '/');
  return slash ? slash + 1 : path;
}

static uint32_t tag(const char* s) {
  uint32_t t = 0;
  for (int i = 0; i < 4; i++) t = t << 8 | (uint8_t)(*s && *s != '=' && *s != '[' ? *s++ : ' ');
  return t;
}

static clefw_feature parse_feature(const char* s) {
  clefw_feature f = {0, 1, 0, UINT32_MAX};
  if (*s == '-') { f.value = 0; s++; }
  f.tag = tag(s);
  const char* at = strchr(s, '=');
  if (at) f.value = (uint32_t)atoi(at + 1);
  at = strchr(s, '[');
  if (at) sscanf(at, "[%u:%u]", &f.start, &f.end);
  return f;
}

static void append(line* l, uint32_t c) {
  CHECK(l->length + 2 <= 512);
  if (c >= 0x10000) {
    l->text[l->length++] = (uint16_t)(0xD800 + ((c - 0x10000) >> 10));
    l->text[l->length++] = (uint16_t)(0xDC00 + ((c - 0x10000) & 0x3FF));
  } else {
    l->text[l->length++] = (uint16_t)c;
  }
}

static void parse_text(line* l, const char* s) {
  while (*s) {
    unsigned c = (uint8_t)*s;
    if (c == '\\' && s[1] == 'u') {
      char hex[5] = {s[2], s[3], s[4], s[5], 0};
      append(l, (uint32_t)strtoul(hex, NULL, 16));
      s += 6;
      continue;
    }
    if (c == '\\' && s[1] == 't') { append(l, 9); s += 2; continue; }
    int more = c < 0x80 ? 0 : c < 0xE0 ? 1 : c < 0xF0 ? 2 : 3;
    uint32_t v = more == 0 ? c : c & (0x3Fu >> more);
    for (s++; more--; s++) v = v << 6 | ((uint8_t)*s & 0x3F);
    append(l, v);
  }
}

static void read_corpus(const char* path) {
  bytes b = read_file(path);
  char* text = malloc(b.length + 1);
  memcpy(text, b.data, b.length);
  text[b.length] = 0;
  g_lines = calloc(256, sizeof *g_lines);
  for (char *s = text, *next; *s; s = next) {
    char* stop = strchr(s, '\n');
    next = stop ? stop + 1 : s + strlen(s);
    if (stop) *stop = 0;
    if (*s == '#' || !*s) continue;
    CHECK(g_count < 256);
    line* l = &g_lines[g_count++];
    char* fields[5] = {s};
    for (int i = 1; i < 5; i++) {
      char* bar = strchr(fields[i - 1], '|');
      CHECK(bar);
      *bar = 0;
      fields[i] = bar + 1;
    }
    l->options.size = sizeof l->options;
    l->options.direction = !strcmp(fields[0], "ltr") ? CLEFW_DIRECTION_LTR : !strcmp(fields[0], "rtl") ? CLEFW_DIRECTION_RTL : 0;
    l->options.script = *fields[1] ? tag(fields[1]) : 0;
    snprintf(l->language, sizeof l->language, "%s", fields[2]);
    l->options.language = (const uint8_t*)l->language;
    l->options.language_length = (uint32_t)strlen(l->language);
    for (char* f = strtok(fields[3], ","); f; f = strtok(NULL, ",")) l->features[l->options.feature_count++] = parse_feature(f);
    l->options.features = l->features;
    parse_text(l, fields[4]);
  }
  free(text);
  free(b.data);
}

static uint64_t next_random(uint64_t* s) {
  uint64_t z = (*s += 0x9E3779B97F4A7C15u);
  z = (z ^ z >> 30) * 0xBF58476D1CE4E5B9u;
  z = (z ^ z >> 27) * 0x94D049BB133111EBu;
  return z ^ z >> 31;
}

static uint64_t hash(uint64_t h, const void* data, size_t length) {
  const uint8_t* p = data;
  while (length--) h = (h ^ *p++) * 0x100000001B3u;
  return h;
}

static uint64_t hash_shape(uint64_t h, int32_t status, const clefw_shape_result* r) {
  h = hash(h, &status, 4);
  h = hash(h, &r->count, 4);
  h = hash(h, &r->direction, 8);
  return r->count ? hash(h, r->glyphs, r->count * sizeof *r->glyphs) : h;
}

static double seconds(void) {
  struct timespec t;
  clock_gettime(CLOCK_MONOTONIC, &t);
  return (double)t.tv_sec + (double)t.tv_nsec / 1e9;
}

// ---- all calls except shaping and the first kind of subset ------------------------------------------------------------------

static uint64_t hash_floats(uint64_t h, const float* v, size_t count) {
  for (size_t i = 0; i < count; i++) CHECK(isfinite(v[i]));
  return hash(h, v, count * sizeof *v);
}

static uint64_t hash_path(uint64_t h, const uint8_t* verbs, uint32_t verb_count, const float* numbers, uint32_t number_count) {
  static const uint8_t sizes[4] = {2, 2, 6, 0};
  uint32_t expected = 0;
  for (uint32_t i = 0; i < verb_count; i++) {
    CHECK(verbs[i] <= CLEFW_VERB_CLOSE);
    if (i == 0 || verbs[i - 1] == CLEFW_VERB_CLOSE) CHECK(verbs[i] == CLEFW_VERB_MOVE);
    expected += sizes[verbs[i]];
  }
  CHECK(expected == number_count);
  return hash_floats(hash(h, verbs, verb_count), numbers, number_count);
}

// Checks the rules of the page stream.
static uint64_t hash_painting(uint64_t h, const clefw_painting* p, uint32_t gradients) {
  uint8_t open[CLEFW_MAX_NESTING];
  uint32_t depth = 0, at = 0;
  while (at < p->length) {
    clefw_record record;
    CHECK(p->length - at >= sizeof record);
    memcpy(&record, p->records + at, sizeof record);
    const uint8_t* body = p->records + at + sizeof record;
    CHECK(record.length % 4 == 0 && record.length <= p->length - at - sizeof record);
    at += (uint32_t)sizeof record + record.length;
    h = hash(h, &record, sizeof record);
    if (record.op == CLEFW_OP_SAVE || record.op == CLEFW_OP_LAYER) {
      CHECK(depth < CLEFW_MAX_NESTING);
      open[depth++] = (uint8_t)record.op;
    }
    if (record.op == CLEFW_OP_LAYER_MASK) {
      CHECK(depth && open[depth - 1] == CLEFW_OP_LAYER && *body <= 1);
      open[depth - 1] = CLEFW_OP_LAYER_MASK;
    } else if (record.op == CLEFW_OP_RESTORE) {
      CHECK(depth-- && open[depth] == CLEFW_OP_SAVE);
    } else if (record.op == CLEFW_OP_LAYER_END) {
      CHECK(depth-- && open[depth] != CLEFW_OP_SAVE);
    } else if (record.op == CLEFW_OP_CLIP || record.op == CLEFW_OP_PATH) {
      clefw_op_clip c = {0};
      size_t size = record.op == CLEFW_OP_CLIP ? sizeof c : sizeof(clefw_op_path);
      if (record.op == CLEFW_OP_CLIP) {
        memcpy(&c, body, sizeof c);
        CHECK(!c.rule);
      } else {
        clefw_op_path path;
        memcpy(&path, body, sizeof path);
        CHECK(path.flags == CLEFW_PAINT_FILL && !path.dash_count && path.miter_limit >= 1 && path.paint.blend <= CLEFW_BLEND_LUMINOSITY);
        CHECK(path.paint.gradient <= gradients && path.verb_count);
        h = hash(h, &path.paint, sizeof path.paint);
        c.verb_count = path.verb_count;
        c.number_count = path.number_count;
      }
      size_t verbs = (c.verb_count + 3) & ~3u;
      CHECK(record.length == size + verbs + 4 * (size_t)c.number_count);
      h = hash_path(h, body + size, c.verb_count, (const float*)(const void*)(body + size + verbs), c.number_count);
    } else if (record.op == CLEFW_OP_GRADIENT) {
      clefw_op_gradient g;
      memcpy(&g, body, sizeof g);
      CHECK(g.stop_count >= 2 && record.length == sizeof g + g.stop_count * sizeof(clefw_stop) && g.kind >= 1 && g.kind <= 3 && g.extend <= 3);
      CHECK(g.a * g.d != g.b * g.c);
      if (g.kind == CLEFW_GRADIENT_SWEEP) CHECK(g.geometry[2] >= 0 && g.geometry[2] < g.geometry[3] && g.geometry[3] <= 360);
      if (g.kind == CLEFW_GRADIENT_RADIAL) CHECK(g.geometry[2] >= 0 && g.geometry[5] >= 0);
      h = hash_floats(hash_floats(h, &g.a, 6), g.geometry, 6);
      float last = 0;
      for (uint32_t i = 0; i < g.stop_count; i++) {
        clefw_stop stop;
        memcpy(&stop, body + sizeof g + i * sizeof stop, sizeof stop);
        CHECK(i ? stop.offset >= last : stop.offset == 0);
        last = stop.offset;
      }
      CHECK(last == 1);
      gradients++;
    } else if (record.op == CLEFW_OP_IMAGE_BLEND) {
      CHECK(p->image && p->image_length && p->length == sizeof record + sizeof(clefw_op_image_blend));
      h = hash_floats(h, (const float*)(const void*)(body + 4), 4);
    } else {
      CHECK(record.op == CLEFW_OP_RECT || record.op == CLEFW_OP_LAYER || record.op == CLEFW_OP_SAVE);
    }
  }
  CHECK(!depth);
  return p->image_length ? hash(h, p->image, p->image_length) : h;
}

typedef struct {
  const uint8_t* data;
  uint32_t length;
  int calls;
} file_view;
static int32_t read_view(void* context, uint64_t offset, uint8_t* data, uint32_t length) {
  file_view* v = context;
  CHECK(offset + length <= v->length);
  v->calls++;
  memcpy(data, v->data + offset, length);
  return 0;
}

static int32_t read_nothing(void* context, uint64_t offset, uint8_t* data, uint32_t length) {
  (void)context; (void)offset; (void)data; (void)length;
  return 1;
}

static uint64_t hash_text(uint64_t h, int32_t status, const clefw_text_result* t) {
  h = hash(hash(h, &status, 4), &t->count, 16);
  if (t->run_count) h = hash(h, t->runs, t->run_count * sizeof *t->runs);
  return t->count ? hash(h, t->glyphs, t->count * sizeof *t->glyphs) : h;
}

// clefw_shape_text: as one run what clefw_shape gives when the tabs and line breaks are spaces, and otherwise runs for all glyphs.
static int32_t use_text(clefw_handle face, clefw_handle buffer, const line* l, uint64_t* h) {
  line plain = *l;
  clefw_text_result t, joined;
  clefw_shape_result r;
  uint32_t flags = 0;
  for (uint32_t i = 0; i < l->length; i++) {
    uint16_t c = l->text[i];
    if (c != 9 && c != 10 && c != 11 && c != 12 && c != 13 && c != 0x85 && c != 0x2028 && c != 0x2029) continue;
    plain.text[i] = ' ';
    flags = CLEFW_TEXT_BLANKS;
  }
  int32_t status = clefw_shape_text(face, buffer, l->text, l->length, &l->options, &joined);
  if (status != CLEFW_OK) CHECK(!joined.glyphs && !joined.runs && !joined.count && !joined.run_count && !joined.flags);
  else CHECK((joined.flags & CLEFW_TEXT_BLANKS) == flags && !joined.runs == !joined.run_count);
  if (status != CLEFW_OK && status != CLEFW_ERR_FORMAT) return status;
  for (uint32_t i = 0; i < joined.run_count; i++) {
    CHECK(i ? joined.runs[i].end >= joined.runs[i - 1].end && joined.runs[i].level != joined.runs[i - 1].level : joined.run_count > 1 || joined.runs[i].level & 1);
    CHECK(i + 1 < joined.run_count || (joined.runs[i].end == joined.count && !(joined.flags & CLEFW_TEXT_REVERSED)));
  }
  *h = hash_text(*h, status, &joined);

  plain.options.flags = CLEFW_SHAPE_SINGLE_RUN;
  status = clefw_shape_text(face, buffer, l->text, l->length, &plain.options, &t);
  if (status != CLEFW_OK && status != CLEFW_ERR_FORMAT) return status;
  uint64_t one = hash(1, t.glyphs, t.count * sizeof *t.glyphs);
  plain.options.flags = 0;
  int32_t expected = clefw_shape(face, buffer, plain.text, plain.length, &plain.options, &r);
  if (expected != CLEFW_OK && expected != CLEFW_ERR_FORMAT) return expected;
  if (r.direction == CLEFW_DIRECTION_RTL) flags |= CLEFW_TEXT_REVERSED | CLEFW_TEXT_RTL;
  CHECK(status == expected && t.count == r.count && t.script == r.script && !t.runs && !t.run_count && t.flags == (status == CLEFW_OK ? flags : 0));
  CHECK(one == hash(1, r.glyphs, r.count * sizeof *r.glyphs));
  return CLEFW_OK;
}

static _Thread_local uint64_t g_painted;

// Returns the first status other than OK. CLEFW_ERR_FORMAT is allowed where the header says so, and goes into the hash.
static int32_t use_everything(bytes font, clefw_handle face, clefw_handle buffer, uint64_t seed, uint32_t glyphs, uint64_t* result) {
  uint64_t h = 1;
  int32_t status;
  clefw_face_info info = {.size = sizeof info};
  clefw_face_metrics m = {.size = sizeof m};
#define DO(call) do { if ((status = (call)) != CLEFW_OK) return status; } while (0)
#define DO_FORMAT(call) do { status = (call); h = hash(h, &status, 4); if (status != CLEFW_OK && status != CLEFW_ERR_FORMAT) return status; } while (0)
  DO(clefw_face_get_info(face, &info));
  CHECK(info.units_per_em >= 16 && info.glyph_count && info.style_weight >= 1 && info.style_weight <= 1000 && info.style_width >= 1 && info.style_width <= 9);
  h = hash(h, &info, sizeof info);
  DO(clefw_face_get_metrics(face, 12.5f, &m));
  h = hash_floats(h, &m.ascent, 15);
  for (uint32_t kind = 0; kind <= CLEFW_NAME_POSTSCRIPT; kind++) {
    const uint16_t* text;
    uint32_t length = 1;
    for (uint32_t i = 0; length; i++) {
      DO(clefw_face_name(face, kind, i, &text, &length));
      h = hash(h, text, length * 2);
    }
  }
  const uint8_t* data;
  uint32_t length;
  DO(clefw_face_data(face, &data, &length));
  h = hash(h, data, length < 4096 ? length : 4096);
  for (uint32_t i = 0; i < glyphs; i++) {
    uint32_t glyph = glyphs >= info.glyph_count ? i % info.glyph_count : (uint32_t)(next_random(&seed) % info.glyph_count), width;
    clefw_outline outline;
    clefw_painting painting;
    uint8_t has_color;
    DO(clefw_face_widths(face, &glyph, 1, &width));
    h = hash(h, &width, 4);
    DO_FORMAT(clefw_face_outline(face, buffer, glyph, &outline));
    h = hash_path(h, outline.verbs, outline.verb_count, outline.numbers, outline.number_count);
    DO(clefw_face_has_color(face, &glyph, 1, &has_color));
    DO_FORMAT(clefw_face_paint(face, buffer, glyph, 0x80112233, 2, &painting));
    CHECK(has_color || !painting.length);
    g_painted += painting.length != 0;
    h = hash_painting(h, &painting, 2);
  }
  uint32_t ids[40];
  for (uint32_t i = 0; i < 40; i++) ids[i] = (uint32_t)(next_random(&seed) % info.glyph_count);
  DO(clefw_face_subset(face, buffer, ids, 40, CLEFW_SUBSET_XPS, &data, &length));
  CHECK(length);
  h = hash(h, data, length);
  clefw_handle other;
  DO(clefw_face_sibling(face, 0, 77, &other));
  clefw_face_close(other);
  if (info.flags & CLEFW_FACE_VARIABLE) {
    // An axis that the font has, one far out of its range, and one that it does not have.
    clefw_axis axes[] = {{0x77676874, 100 + (float)(next_random(&seed) % 900)}, {0x6F70737A, 1e9f}, {0x7A7A7A7A, NAN}};
    clefw_axis_info axis;
    status = clefw_face_axis(face, 0, &axis);
    if (status != CLEFW_OK && status != CLEFW_ERR_ARGUMENT) return status;  // a damaged font may have no axis
    CHECK(axis.name_length < 59 && !axis.name[axis.name_length]);
    h = hash(h, &axis, sizeof axis);
    clefw_handle instance;
    DO_FORMAT(clefw_face_instance(face, axes, 3, 64, &instance));
    if (instance) {
      clefw_face_info made = {.size = sizeof made};
      DO(clefw_face_get_info(instance, &made));
      CHECK(!(made.flags & CLEFW_FACE_VARIABLE) && made.units_per_em == info.units_per_em);
      for (uint32_t i = 0; i < 40; i++) {
        uint32_t width;
        clefw_outline outline;
        if (ids[i] >= made.glyph_count) continue;
        DO(clefw_face_widths(instance, &ids[i], 1, &width));
        h = hash(h, &width, 4);
        DO_FORMAT(clefw_face_outline(instance, buffer, ids[i], &outline));
        h = hash_path(h, outline.verbs, outline.verb_count, outline.numbers, outline.number_count);
      }
      clefw_shape_result shaped;
      int32_t status = clefw_shape(instance, buffer, g_lines[seed % g_count].text, g_lines[seed % g_count].length, NULL, &shaped);
      CHECK(status == CLEFW_OK || status == CLEFW_ERR_FORMAT || status == CLEFW_ERR_MEMORY);
      if (status == CLEFW_ERR_MEMORY) { clefw_face_close(instance); return status; }
      h = hash_shape(h, status, &shaped);
      clefw_face_close(instance);
    }
  }
  for (uint32_t i = 0, first = (uint32_t)next_random(&seed) & 255; i < g_count && (i < 4 || glyphs >= 3000); i++)
    DO(use_text(face, buffer, &g_lines[(first + i) % g_count], &h));
  file_view view = {font.data, font.length, 0};
  clefw_handle scan;
  DO(clefw_scan_open(read_view, &view, font.length, &scan));
  uint32_t count = clefw_scan_count(scan);
  h = hash(h, &count, 4);
  for (uint32_t i = 0; i < count; i++) {
    clefw_style style;
    const uint16_t* text;
    CHECK(clefw_scan_style(scan, i, &style) == CLEFW_OK);
    CHECK(clefw_scan_name(scan, i, CLEFW_NAME_FAMILY, 0, &text, &length) == CLEFW_OK);
    h = hash(hash(h, &style, sizeof style), text, length * 2);
  }
  clefw_scan_close(scan);
  uint32_t glyph;
  DO_FORMAT(clefw_scan_glyph(read_view, &view, font.length, 0, 'A', &glyph));
  h = hash(h, &glyph, 4);
  view.calls = 0;
  DO(clefw_face_open_read(read_view, &view, font.length, 0, 77, &other));
  CHECK(view.calls == 1);
  status = clefw_face_get_info(other, &info);
  clefw_face_close(other);
  if (status != CLEFW_OK) return status;
  h = hash(h, &info, sizeof info);
#ifdef STANDALONE
  // What a writer copies, into just as much memory.
  clef_face* f = table_enter(KIND_FACE, face, &status);
  for (int for_pages = 0; for_pages < 2; for_pages++) {
    length = clef_sfnt_copy(f->file, f->sfnt.directory, for_pages, NULL);
    uint8_t* copy = malloc(length);
    CHECK(clef_sfnt_copy(f->file, f->sfnt.directory, for_pages, copy) == length);
    free(copy);
  }
  table_leave(f->slot);
#endif
#undef DO
#undef DO_FORMAT
  *result = h;
  return CLEFW_OK;
}

// ---- files made from others -------------------------------------------------------------------------------------------------

static uint32_t get32(const uint8_t* p) { return (uint32_t)p[0] << 24 | (uint32_t)p[1] << 16 | (uint32_t)p[2] << 8 | p[3]; }
static void put32(uint8_t* p, uint32_t v) { for (int i = 0; i < 4; i++) p[i] = (uint8_t)(v >> (24 - 8 * i)); }
static uint32_t table_count(const uint8_t* font) { return (uint32_t)font[4] << 8 | font[5]; }

// The font in a file of `length` bytes, which `count` more records of the directory name as a table.
static bytes with_tables(bytes font, const char* name, uint32_t count, uint32_t length) {
  uint32_t before = table_count(font.data), directory = 12 + 16 * before, all = before + count;
  bytes made = {calloc(1, length), length};
  CHECK(length >= font.length + 16 * count);
  memcpy(made.data, font.data, directory);
  memcpy(made.data + directory + 16 * count, font.data + directory, font.length - directory);
  made.data[4] = (uint8_t)(all >> 8);
  made.data[5] = (uint8_t)all;
  for (uint32_t i = 0; i < all; i++) {
    uint8_t* record = made.data + 12 + 16 * i;
    if (i < before) {
      put32(record + 8, get32(record + 8) + 16 * count);
    } else {
      put32(record, tag(name));
      put32(record + 12, length);
    }
  }
  return made;
}

// A collection of two fonts.
static bytes collect(bytes a, bytes b) {
  uint32_t start[2] = {20, 20 + ((a.length + 3) & ~3u)};
  bytes parts[2] = {a, b}, made = {NULL, start[1] + b.length};
  made.data = calloc(1, made.length);
  put32(made.data, tag("ttcf"));
  put32(made.data + 4, 0x00010000);
  put32(made.data + 8, 2);
  for (int i = 0; i < 2; i++) {
    uint8_t* to = made.data + start[i];
    put32(made.data + 12 + 4 * i, start[i]);
    memcpy(to, parts[i].data, parts[i].length);
    for (uint32_t k = 0; k < table_count(to); k++) put32(to + 12 + 16 * k + 8, get32(to + 12 + 16 * k + 8) + start[i]);
  }
  return made;
}

// ---- dump ---------------------------------------------------------------------------------------------------------------

static void print_shape(const clefw_shape_result* r) {
  printf(" %c %08x", r->direction == CLEFW_DIRECTION_RTL ? 'R' : 'L', r->script);
  for (uint32_t i = 0; i < r->count; i++) {
    const clefw_shaped_glyph* g = &r->glyphs[i];
    printf(" %u@%u:%d,%d,%d,%d", g->id, g->cluster, g->x_advance, g->y_advance, g->x_offset, g->y_offset);
  }
  putchar('\n');
}

#ifndef STANDALONE
typedef struct {
  const char* text;
  uint32_t level;
  const char* script;  // null: guessed
} part;

// A text whose runs are known, against one call of clefw_shape for each of them.
static void check_parts(clefw_handle face, clefw_handle buffer, const part* parts, uint32_t count, clefw_shape_options options, uint32_t flags) {
  static clefw_shaped_glyph glyphs[512];
  clefw_text_run runs[16];
  clefw_text_result t;
  line all = {.length = 0};
  for (uint32_t i = 0; i < count; i++) parse_text(&all, parts[i].text);
  CHECK(clefw_shape_text(face, buffer, all.text, all.length, &options, &t) == CLEFW_OK && t.count <= 512 && t.run_count <= 16 && t.flags == flags);
  memcpy(glyphs, t.glyphs, t.count * sizeof *glyphs);
  memcpy(runs, t.runs, t.run_count * sizeof *runs);
  uint32_t at = 0, start = 0, run = 0;
  for (uint32_t i = 0; i < count; i++) {
    line l = {.length = 0};
    clefw_feature own[4];
    clefw_shape_options o = options;
    clefw_shape_result r;
    parse_text(&l, parts[i].text);
    o.direction = parts[i].level & 1 ? CLEFW_DIRECTION_RTL : CLEFW_DIRECTION_LTR;
    if (parts[i].script) o.script = tag(parts[i].script);
    o.features = own;
    o.feature_count = 0;
    for (uint32_t k = 0; k < options.feature_count; k++) {  // the part of a feature that applies here
      clefw_feature f = options.features[k];
      if (f.start >= start + l.length || f.end <= start) continue;
      f.start = f.start > start ? f.start - start : 0;
      if (f.end != UINT32_MAX) f.end -= start;
      own[o.feature_count++] = f;
    }
    for (uint32_t k = 0; k < l.length; k++) if (l.text[k] == '\t') l.text[k] = ' ';
    CHECK(clefw_shape(face, buffer, l.text, l.length, &o, &r) == CLEFW_OK && at + r.count <= t.count);
    for (uint32_t k = 0; k < r.count; k++) {
      clefw_shaped_glyph g = r.glyphs[parts[i].level & 1 ? r.count - 1 - k : k];
      g.cluster += start;
      CHECK(!memcmp(&g, &glyphs[at + k], sizeof g));
    }
    at += r.count;
    start += l.length;
    if (i + 1 == count) CHECK(t.script == r.script);
    if (i + 1 < count && parts[i + 1].level == parts[i].level) continue;
    if (t.run_count) CHECK(run < t.run_count && runs[run].end == at && runs[run].level == parts[i].level);
    run++;
  }
  CHECK(at == t.count && (t.run_count ? run == t.run_count : run == 1 && !(parts[0].level & 1)));
}

static void check_splitting(clefw_handle face, clefw_handle buffer) {
  static const part mixed[] = {{"abc ", 0, NULL}, {"שלום ", 1, NULL}, {"12", 2, "Hebr"}, {" עולם", 1, NULL}, {" (fi) AVA ", 0, NULL}, {"हिन्दी 3 ", 0, NULL}, {"ไทย\t", 0, NULL}, {"fi", 0, NULL}};
  static const part hebrew[] = {{"fi", 2, NULL}, {" ש\\u05C1לום ", 1, NULL}, {"سلام", 1, NULL}}, two[] = {{"שלום ", 1, NULL}, {"سلام", 1, NULL}}, thai[] = {{"fi 1", 0, NULL}, {"ไทย", 0, NULL}};
  static const part named[] = {{"abc ", 0, NULL}, {"שלום سلام ", 1, NULL}, {"12", 2, NULL}};
  const clefw_feature features[] = {parse_feature("-liga[20:40]"), {tag("kern"), 0, 6, UINT32_MAX}, parse_feature("salt=2[3:25]"), {tag("mark"), 0, 1, UINT32_MAX}};
  clefw_shape_options o = {.size = sizeof o, .features = features};
  for (; o.feature_count <= 4; o.feature_count++) {
    o.direction = CLEFW_DIRECTION_GUESS;
    check_parts(face, buffer, mixed, 8, o, CLEFW_TEXT_BLANKS);
    check_parts(face, buffer, two, 2, o, CLEFW_TEXT_RTL);
    check_parts(face, buffer, thai, 2, o, 0);
    o.script = tag("Hebr");
    check_parts(face, buffer, named, 3, o, 0);
    o.script = 0;
    o.direction = CLEFW_DIRECTION_RTL;
    check_parts(face, buffer, hebrew, 3, o, CLEFW_TEXT_RTL);
  }
}
#endif

static void dump_face(const char* name, bytes font, uint32_t index, uint32_t scale) {
  clefw_handle face, buffer;
  clefw_shape_result r;
  CHECK(clefw_face_open(font.data, font.length, index, scale, &face) == CLEFW_OK);
  CHECK(clefw_buffer_create(&buffer) == CLEFW_OK);
  clefw_face_info info = {.size = sizeof info};
  CHECK(clefw_face_get_info(face, &info) == CLEFW_OK);
  printf("%s#%u scale %u info", name, index, scale);
  for (uint32_t i = 1; i < sizeof info / 4; i++) printf(" %d", ((int32_t*)&info)[i]);
  putchar('\n');
  for (uint32_t i = 0; i < g_count; i++) {
    CHECK(clefw_shape(face, buffer, g_lines[i].text, g_lines[i].length, &g_lines[i].options, &r) == CLEFW_OK);
    printf("%s#%u %u line %u", name, index, scale, i);
    print_shape(&r);
  }
  // Random text from the characters the font has.
  uint32_t* map = malloc(0x20000 * 4);
  uint32_t* codes = malloc(0x20000 * 4);
  uint32_t known = 0;
  for (uint32_t c = 0; c < 0x20000; c++) codes[c] = c;
  CHECK(clefw_face_glyphs(face, codes, 0x20000, map) == CLEFW_OK);
  uint64_t h = hash(14695981039346656037u, map, 0x20000 * 4);
  for (uint32_t c = 0; c < 0x20000; c++) if (map[c] && (c & 0xFFFFF800) != 0xD800) codes[known++] = c;
  uint32_t* ids = malloc(info.glyph_count * 4);
  int32_t* advances = malloc(info.glyph_count * 4);
  for (uint32_t i = 0; i < info.glyph_count; i++) ids[i] = i;
  CHECK(clefw_face_advances(face, ids, info.glyph_count, advances) == CLEFW_OK);
  printf("%s#%u %u characters %u hash %016llx advances %016llx\n", name, index, scale, known, (unsigned long long)h,
         (unsigned long long)hash(14695981039346656037u, advances, info.glyph_count * 4));
  uint64_t seed = 20261222;
  for (uint32_t i = 0; known && i < 200; i++) {
    line l = {.length = 0};
    uint32_t near = (uint32_t)(next_random(&seed) % known), n = 1 + (uint32_t)(next_random(&seed) % 40);
    while (n--) append(&l, codes[(near + next_random(&seed) % 60) % known]);
    CHECK(clefw_shape(face, buffer, l.text, l.length, NULL, &r) == CLEFW_OK);
    printf("%s#%u %u random %u", name, index, scale, i);
    print_shape(&r);
  }
#ifndef STANDALONE
  check_splitting(face, buffer);
#endif
  // Subsets are compared as hashes.
  for (uint32_t i = 0; i < 8; i++) {
    uint32_t some[20], n = 1 + (uint32_t)(next_random(&seed) % 20), length;
    const uint8_t* data;
    for (uint32_t k = 0; k < n; k++) some[k] = (uint32_t)(next_random(&seed) % info.glyph_count);
    int32_t status = clefw_face_subset(face, buffer, some, n, 0, &data, &length);
    printf("%s#%u subset %u: status %d, %u bytes, %016llx\n", name, index, i, status, length,
           (unsigned long long)hash(14695981039346656037u, data, length));
  }
  uint64_t everything = 0;
  CHECK(use_everything(font, face, buffer, 1, 3000, &everything) == CLEFW_OK);
  printf("%s#%u %u everything else %016llx\n", name, index, scale, (unsigned long long)everything);
  free(map); free(codes); free(ids); free(advances);
  CHECK(clefw_buffer_destroy(buffer) == CLEFW_OK);
  clefw_face_close(face);
}

static void dump(int count, char** fonts) {
  for (int i = 0; i < count; i++) {
    bytes font = read_file(fonts[i]);
    uint32_t faces;
    CHECK(clefw_face_count(font.data, font.length, &faces) == CLEFW_OK);
    for (uint32_t k = 0; k < faces; k++) {
      dump_face(base(fonts[i]), font, k, 512);
      dump_face(base(fonts[i]), font, k, 0);
    }
    free(font.data);
  }
}

// ---- threads -------------------------------------------------------------------------------------------------------------

static struct {
  clefw_handle face;
  uint32_t glyph_count;
  uint64_t* expected;
  uint64_t expected_subset, expected_advances, expected_everything;
  bytes font;
  clefw_handle contended;
  atomic_int wait, wrong, busy, ok;
} g_shared;

static uint64_t subset_hash(clefw_handle face, clefw_handle buffer, uint32_t glyph_count) {
  uint32_t ids[50], length;
  const uint8_t* data;
  for (uint32_t i = 0; i < 50; i++) ids[i] = i * 7 % glyph_count;
  int32_t status = clefw_face_subset(face, buffer, ids, 50, 0, &data, &length);
  return hash(hash(1, &status, 4), data, length);
}

static uint64_t advances_hash(clefw_handle face, uint32_t glyph_count) {
  uint64_t h = 1;
  for (uint32_t i = 0; i < glyph_count; i += 3) {
    int32_t advance;
    if (clefw_face_advances(face, &i, 1, &advance) != CLEFW_OK) return 0;
    h = hash(h, &advance, 4);
  }
  return h;
}

static void* worker(void* argument) {
  uint32_t id = (uint32_t)(uintptr_t)argument;
  clefw_handle buffer;
  CHECK(clefw_buffer_create(&buffer) == CLEFW_OK);
  atomic_fetch_sub(&g_shared.wait, 1);
  while (atomic_load(&g_shared.wait)) {}
  if (id % 4 == 3 && subset_hash(g_shared.face, buffer, g_shared.glyph_count) != g_shared.expected_subset)
    atomic_fetch_add(&g_shared.wrong, 1);
  uint64_t everything = 0;
  if (id % 4 == 1 && (use_everything(g_shared.font, g_shared.face, buffer, 5, 20, &everything) != CLEFW_OK || everything != g_shared.expected_everything))
    atomic_fetch_add(&g_shared.wrong, 1);
  if (id % 4 == 2 && advances_hash(g_shared.face, g_shared.glyph_count) != g_shared.expected_advances)
    atomic_fetch_add(&g_shared.wrong, 1);
  clefw_shape_result r;
  for (uint32_t k = 0; k < g_count; k++) {
    uint32_t i = id % 2 ? (k + id * 5) % g_count : k;  // even threads race for the same tables
    int32_t status = clefw_shape(g_shared.face, buffer, g_lines[i].text, g_lines[i].length, &g_lines[i].options, &r);
    if (hash_shape(1, status, &r) != g_shared.expected[i]) atomic_fetch_add(&g_shared.wrong, 1);
    status = clefw_shape(g_shared.face, g_shared.contended, g_lines[i].text, g_lines[i].length, &g_lines[i].options, &r);
    if (status == CLEFW_ERR_BUSY) atomic_fetch_add(&g_shared.busy, 1);
    else if (status == CLEFW_OK) atomic_fetch_add(&g_shared.ok, 1);
    else atomic_fetch_add(&g_shared.wrong, 1);
  }
  CHECK(clefw_buffer_destroy(buffer) == CLEFW_OK);
  return NULL;
}

static void threads(uint32_t count, uint32_t rounds, int font_count, char** fonts) {
  pthread_t ids[64];
  CHECK(count <= 64);
  g_shared.expected = malloc(g_count * sizeof(uint64_t));
  CHECK(clefw_buffer_create(&g_shared.contended) == CLEFW_OK);
  for (int f = 0; f < font_count; f++) {
    bytes font = read_file(fonts[f]);
    g_shared.font = font;
    for (uint32_t round = 0; round <= rounds; round++) {
      CHECK(clefw_face_open(font.data, font.length, 0, 512, &g_shared.face) == CLEFW_OK);
      if (round == 0) {  // expected results, from one thread
        clefw_face_info info = {.size = sizeof info};
        CHECK(clefw_face_get_info(g_shared.face, &info) == CLEFW_OK);
        g_shared.glyph_count = info.glyph_count;
        for (uint32_t i = 0; i < g_count; i++) {
          clefw_shape_result r;
          int32_t status = clefw_shape(g_shared.face, g_shared.contended, g_lines[i].text, g_lines[i].length, &g_lines[i].options, &r);
          CHECK(status == CLEFW_OK);
          g_shared.expected[i] = hash_shape(1, status, &r);
        }
        g_shared.expected_subset = subset_hash(g_shared.face, g_shared.contended, info.glyph_count);
        g_shared.expected_advances = advances_hash(g_shared.face, info.glyph_count);
        CHECK(use_everything(font, g_shared.face, g_shared.contended, 5, 20, &g_shared.expected_everything) == CLEFW_OK);
      } else {
        atomic_store(&g_shared.wait, (int)count);
        for (uint32_t i = 0; i < count; i++) CHECK(!pthread_create(&ids[i], NULL, worker, (void*)(uintptr_t)i));
        for (uint32_t i = 0; i < count; i++) CHECK(!pthread_join(ids[i], NULL));
      }
      clefw_face_close(g_shared.face);
    }
    free(font.data);
  }
  CHECK(clefw_buffer_destroy(g_shared.contended) == CLEFW_OK);
  printf("threads: %u threads, %u rounds, %d fonts: %d wrong; one shared buffer: %d ok, %d busy\n", count, rounds, font_count,
         atomic_load(&g_shared.wrong), atomic_load(&g_shared.ok), atomic_load(&g_shared.busy));
  CHECK(!atomic_load(&g_shared.wrong));
}

// ---- close --------------------------------------------------------------------------------------------------------------

#define PLACES 6  // more than a buffer holds
static struct {
  _Atomic clefw_handle face[PLACES], spare;  // spare: a buffer that goes from thread to thread
  bytes font[PLACES];
  uint64_t* expected[PLACES];
  uint32_t calls;
  atomic_uint closed, ok, late;
} g_closing;

static clefw_handle open_place(uint32_t place) {
  clefw_handle face;
  CHECK(clefw_face_open(g_closing.font[place].data, g_closing.font[place].length, 0, 512, &face) == CLEFW_OK);
  return face;
}

static void* close_worker(void* argument) {
  uint64_t seed = (uintptr_t)argument + 1;
  clefw_handle buffer;
  CHECK(clefw_buffer_create(&buffer) == CLEFW_OK);
  for (uint32_t i = 0; i < g_closing.calls; i++) {
    uint32_t random = (uint32_t)next_random(&seed), place = random % PLACES, l = (random >> 8) % g_count, choice = (random >> 16) % 100;
    if (choice < 3) {
      clefw_handle before = atomic_exchange(&g_closing.face[place], open_place(place));
      CHECK(clefw_close(before) == CLEFW_OK && clefw_close(before) == CLEFW_ERR_HANDLE);
      atomic_fetch_add(&g_closing.closed, 1);
    }
    if (choice >= 98) buffer = atomic_exchange(&g_closing.spare, buffer);
    if (choice == 97) CHECK(clefw_close(buffer) == CLEFW_OK && clefw_buffer_create(&buffer) == CLEFW_OK);
    clefw_shape_result r;
    clefw_face_info info = {.size = sizeof info};
    clefw_handle face = atomic_load(&g_closing.face[place]);
    int32_t status = clefw_shape(face, buffer, g_lines[l].text, g_lines[l].length, &g_lines[l].options, &r);
    if (status == CLEFW_OK) CHECK(hash_shape(1, status, &r) == g_closing.expected[place][l]);
    else CHECK(status == CLEFW_ERR_HANDLE && face != atomic_load(&g_closing.face[place]) && !r.glyphs);  // closed only after there was a new one
    atomic_fetch_add(status == CLEFW_OK ? &g_closing.ok : &g_closing.late, 1);
    status = clefw_face_get_info(face, &info);
    CHECK(status == CLEFW_OK || (status == CLEFW_ERR_HANDLE && face != atomic_load(&g_closing.face[place])));
  }
  CHECK(clefw_close(buffer) == CLEFW_OK);
  return NULL;
}

// What a buffer holds, on one thread.
static void held_faces(void) {
  clefw_shape_result r;
  clefw_outline outline;
  clefw_handle buffer, faces[PLACES];
  const uint8_t* data;
  uint32_t length;
  CHECK(clefw_buffer_create(&buffer) == CLEFW_OK);
  for (uint32_t i = 0; i < PLACES * 3; i++) {  // the third time all are closed: some that the buffer holds, and some that it does not
    uint32_t place = i % PLACES;
    if (i < PLACES) faces[place] = open_place(place);
    if (i >= PLACES * 2) CHECK(clefw_close(faces[place]) == CLEFW_OK);
    int32_t status = clefw_shape(faces[place], buffer, g_lines[0].text, g_lines[0].length, &g_lines[0].options, &r);
    if (i < PLACES * 2) CHECK(status == CLEFW_OK && hash_shape(1, status, &r) == g_closing.expected[place][0]);
    else CHECK(status == CLEFW_ERR_HANDLE && !r.glyphs && clefw_face_outline(faces[place], buffer, 0, &outline) == CLEFW_ERR_HANDLE &&
               clefw_face_subset(faces[place], buffer, NULL, 0, 0, &data, &length) == CLEFW_ERR_HANDLE);
  }
  // A result stays when its face is closed.
  faces[0] = open_place(0);
  CHECK(clefw_shape(faces[0], buffer, g_lines[0].text, g_lines[0].length, &g_lines[0].options, &r) == CLEFW_OK && clefw_close(faces[0]) == CLEFW_OK);
  CHECK(hash_shape(1, CLEFW_OK, &r) == g_closing.expected[0][0]);
  CHECK(clefw_close(buffer) == CLEFW_OK);
}

static void close_faces(uint32_t count, uint32_t calls, int font_count, char** fonts) {
  pthread_t ids[64];
  clefw_handle buffer;
  CHECK(count <= 64 && font_count);
  g_closing.calls = calls;
  CHECK(clefw_buffer_create(&buffer) == CLEFW_OK);
  for (uint32_t place = 0; place < PLACES; place++) {
    g_closing.font[place] = read_file(fonts[place % (uint32_t)font_count]);
    g_closing.expected[place] = malloc(g_count * sizeof(uint64_t));
    clefw_handle face = open_place(place);
    for (uint32_t i = 0; i < g_count; i++) {
      clefw_shape_result r;
      CHECK(clefw_shape(face, buffer, g_lines[i].text, g_lines[i].length, &g_lines[i].options, &r) == CLEFW_OK);
      g_closing.expected[place][i] = hash_shape(1, CLEFW_OK, &r);
    }
    atomic_store(&g_closing.face[place], face);
  }
  atomic_store(&g_closing.spare, buffer);
  held_faces();
  for (uint32_t i = 0; i < count; i++) CHECK(!pthread_create(&ids[i], NULL, close_worker, (void*)(uintptr_t)i));
  for (uint32_t i = 0; i < count; i++) CHECK(!pthread_join(ids[i], NULL));
  CHECK(clefw_close(atomic_load(&g_closing.spare)) == CLEFW_OK);
  for (uint32_t place = 0; place < PLACES; place++) {
    CHECK(clefw_close(atomic_load(&g_closing.face[place])) == CLEFW_OK);
    free(g_closing.font[place].data);
    free(g_closing.expected[place]);
  }
#ifdef STANDALONE
  for (uint32_t i = 0; table_slot(i); i++) CHECK((atomic_load(&table_slot(i)->state) & (CLEF_CLOSED | CLEF_USERS)) == CLEF_CLOSED);  // all have ended
#endif
  printf("close: %u threads, %u calls each: ok\n", count, calls);
  fprintf(stderr, "%u faces closed, %u texts shaped, %u with a closed face\n", atomic_load(&g_closing.closed), atomic_load(&g_closing.ok), atomic_load(&g_closing.late));
}

// ---- fuzz ----------------------------------------------------------------------------------------------------------------

static uint32_t damage(uint8_t* p, uint32_t length, uint64_t* seed) {
  uint32_t kind = (uint32_t)(next_random(seed) % 5), at = (uint32_t)(next_random(seed) % length);
  uint32_t tables = length > 12 ? (uint32_t)(p[4] << 8 | p[5]) : 0, n = 1 + (uint32_t)(next_random(seed) % 16);
  if (kind == 0) return 1 + (uint32_t)(next_random(seed) % length);  // cut off
  if (kind == 1) while (n--) p[next_random(seed) % length] = (uint8_t)next_random(seed);
  if (kind == 2) while (n--) p[next_random(seed) % (length < 400 ? length : 400)] = (uint8_t)next_random(seed);  // directory
  if (kind == 3) memset(p + at, next_random(seed) & 1 ? 0xFF : 0, length - at < n * 16 ? length - at : n * 16);
  if (kind == 4 && tables && 12 + tables * 16 <= length) {  // inside one table, near its start
    uint8_t* e = p + 12 + next_random(seed) % tables * 16;
    uint32_t start = (uint32_t)e[8] << 24 | (uint32_t)(e[9] << 16 | e[10] << 8 | e[11]);
    while (n--) {
      uint64_t where = (uint64_t)start + next_random(seed) % 200;
      if (where < length) p[where] = (uint8_t)(next_random(seed) & 3 ? next_random(seed) : 0xFF);
    }
  }
  return length;
}

static void fuzz(uint64_t seed, uint32_t iterations, int count, char** fonts) {
  uint32_t opened = 0, shaped = 0, subsets = 0, reopened = 0, statuses[16] = {0};
  uint64_t h = 1;
  double slowest = 0;
  uint64_t state = seed, slow_case = 0;
  clefw_handle buffer;
  CHECK(clefw_buffer_create(&buffer) == CLEFW_OK);
  for (int f = 0; f < count; f++) {
    bytes font = read_file(fonts[f]);
    for (uint32_t i = 0; i < iterations; i++) {
      double start = seconds();
      uint8_t* copy = malloc(font.length);
      memcpy(copy, font.data, font.length);
      uint32_t length = damage(copy, font.length, &state);
      uint8_t* exact = malloc(length);  // so that a read past the end hits a guard with AddressSanitizer
      memcpy(exact, copy, length);
      free(copy);
      clefw_handle face;
      int32_t status = clefw_face_open(exact, length, 0, 512, &face);
      if (face) {
        uint64_t everything = 0;
        CHECK(use_everything((bytes){exact, length}, face, buffer, state, 12, &everything) == CLEFW_OK);
        h = hash(h, &everything, 8);
      } else {  // a scan reads less and may still work
        file_view view = {exact, length, 0};
        clefw_handle scan;
        uint32_t glyph;
        CHECK(clefw_scan_open(read_view, &view, length, &scan) == CLEFW_OK);
        clefw_scan_close(scan);
        int32_t found = clefw_scan_glyph(read_view, &view, length, 0, 'A', &glyph);
        CHECK(found == CLEFW_OK || found == CLEFW_ERR_FORMAT);
      }
      memset(exact, 0xDD, length);  // the face has its own copy
      free(exact);
      CHECK((status == CLEFW_OK) == (face != 0) && status >= 0 && status < 16);
      statuses[status]++;
      h = hash(h, &status, 4);
      if (face) {
        opened++;
        clefw_face_info info = {.size = sizeof info};
        CHECK(clefw_face_get_info(face, &info) == CLEFW_OK);
        h = hash(h, &info, sizeof info);
        for (uint32_t k = 0; k < 12; k++) {
          const line* l = &g_lines[next_random(&state) % g_count];
          clefw_shape_result r;
          status = clefw_shape(face, buffer, l->text, l->length, &l->options, &r);
          CHECK(status == CLEFW_OK || status == CLEFW_ERR_FORMAT);
          shaped += status == CLEFW_OK;
          h = hash_shape(h, status, &r);
        }
        uint32_t ids[32], subset_length;
        int32_t advances[32];
        const uint8_t* data;
        for (uint32_t k = 0; k < 32; k++) ids[k] = (uint32_t)(next_random(&state) % info.glyph_count);
        CHECK(clefw_face_advances(face, ids, 32, advances) == CLEFW_OK);
        h = hash(h, advances, sizeof advances);
        status = clefw_face_subset(face, buffer, ids, 32, 0, &data, &subset_length);
        CHECK(status == CLEFW_OK || status == CLEFW_ERR_FORMAT);
        h = hash(hash(h, &status, 4), data, subset_length);
        clefw_face_close(face);
        if (status == CLEFW_OK) {
          subsets++;
          if (clefw_face_open(data, subset_length, 0, 0, &face) == CLEFW_OK) {
            reopened++;
            clefw_face_close(face);
          }
        }
      }
      if (getenv("TRACE")) fprintf(stderr, "%s %u %016llx\n", base(fonts[f]), i, (unsigned long long)h);
      double took = seconds() - start;
      if (took > slowest) { slowest = took; slow_case = (uint64_t)f << 32 | i; }
    }
    free(font.data);
  }
  CHECK(clefw_buffer_destroy(buffer) == CLEFW_OK);
  printf("fuzz: seed %llu, %u damaged files: %u opened, %u texts shaped, %u subsets written, %u of them open; hash %016llx\n",
         (unsigned long long)seed, iterations * (uint32_t)count, opened, shaped, subsets, reopened, (unsigned long long)h);
  printf("fuzz: %llu colored glyphs\n", (unsigned long long)g_painted);
  printf("fuzz: open status:");
  for (int i = 0; i < 16; i++) if (statuses[i]) printf(" %d: %u", i, statuses[i]);
  putchar('\n');
  fprintf(stderr, "slowest file %.0f ms (font %u, iteration %u)\n", slowest * 1000, (unsigned)(slow_case >> 32), (unsigned)slow_case);
}

// ---- oom -----------------------------------------------------------------------------------------------------------------

#ifdef CLEF_FONT_TEST_ALLOC
int64_t* clef_font_test_alloc(void);

// Everything once. Returns the first status other than OK; *h is only complete with OK.
static int32_t scenario(bytes font, uint64_t* h, clefw_handle* face_out, clefw_handle* buffer_out) {
  clefw_handle face, buffer = 0;
  clefw_shape_result r;
  *h = 1;
  int32_t status = clefw_face_open(font.data, font.length, 0, 512, &face);
  *face_out = face;
  if (status == CLEFW_OK) status = clefw_buffer_create(&buffer);
  *buffer_out = buffer;
  for (uint32_t i = 0; status == CLEFW_OK && i < g_count; i += 3) {
    status = clefw_shape(face, buffer, g_lines[i].text, g_lines[i].length, &g_lines[i].options, &r);
    *h = hash_shape(*h, status, &r);
  }
  if (status == CLEFW_OK) {
    uint32_t ids[20], length = 0;
    const uint8_t* data = NULL;
    clefw_face_info info = {.size = sizeof info};
    status = clefw_face_get_info(face, &info);
    for (uint32_t i = 0; i < 20; i++) ids[i] = i * 3 % (info.glyph_count + !info.glyph_count);
    if (status == CLEFW_OK) status = clefw_face_subset(face, buffer, ids, 20, 0, &data, &length);
    *h = hash(*h, data, length);
  }
  uint64_t everything = 0;
  if (status == CLEFW_OK) status = use_everything(font, face, buffer, 3, 12, &everything);
  *h = hash(*h, &everything, 8);
  return status;
}

static void oom(int count, char** fonts) {
  int64_t* control = clef_font_test_alloc();
  for (int f = 0; f < count; f++) {
    bytes font = read_file(fonts[f]);
    for (int once = 0; once < 2; once++) {
      uint64_t expected = 0, h;
      uint32_t failed = 0, unnoticed = 0, poisoned = 0;
      clefw_handle face, buffer;
      // First without a warm library, so that failures hit the shared tables too.
      for (int64_t at = 0;; at++) {
        control[1] = once;
        control[0] = at;
        int32_t status = scenario(font, &h, &face, &buffer);
        int fired = control[0] <= 0 && !(control[0] == 0 && status == CLEFW_OK);
        control[0] = -1;
        CHECK(status == CLEFW_OK || status == CLEFW_ERR_MEMORY);
        if (status == CLEFW_ERR_MEMORY) {
          failed++;
          if (face && buffer) {  // a failed face stays failed; or, if only the buffer had no memory, it works
            clefw_shape_result r;
            int32_t again = clefw_shape(face, buffer, g_lines[0].text, g_lines[0].length, NULL, &r);
            CHECK(again == CLEFW_OK || again == CLEFW_ERR_MEMORY);
            poisoned += again == CLEFW_ERR_MEMORY;
          }
        } else {
          if (!expected) {
            clefw_handle face2, buffer2;
            CHECK(scenario(font, &expected, &face2, &buffer2) == CLEFW_OK);
            clefw_buffer_destroy(buffer2);
            clefw_face_close(face2);
          }
          CHECK(h == expected);
          unnoticed += fired != 0;
        }
        clefw_buffer_destroy(buffer);
        clefw_face_close(face);
        if (status == CLEFW_OK) break;
      }
      printf("oom: %s, %s: %u failing positions gave MEMORY, %u of them with a face that stayed failed; then OK with the right result\n",
             base(fonts[f]), once ? "one failure" : "all later fail too", failed, poisoned);
      CHECK(!unnoticed);
    }
    free(font.data);
  }
}
#endif

// ---- api -----------------------------------------------------------------------------------------------------------------

// A buffer that remembers plans gives the same as a new one: with more kinds of text than it remembers, two faces in turn, and a face that is
// opened where a closed one was.
static void plans(const char* font_path) {
  bytes font = read_file(font_path);
  static const uint16_t text[] = {'f', 'i', 'V', 'A', ' ', '1', '/', '2', 'T', 'o'};
  clefw_feature features[2] = {{0x6B65726E, 0, 0, UINT32_MAX}, {0x6C696761, 0, 2, 5}};
  const uint8_t* languages[2] = {(const uint8_t*)"de", (const uint8_t*)"tr"};
  clefw_handle kept, fresh, faces[2];
  uint64_t seed = 5;
  CHECK(clefw_buffer_create(&kept) == CLEFW_OK);
  CHECK(clefw_face_open(font.data, font.length, 0, 500, &faces[0]) == CLEFW_OK && clefw_face_open(font.data, font.length, 0, 700, &faces[1]) == CLEFW_OK);
  for (int round = 0; round < 3000; round++) {
    uint64_t random = next_random(&seed);
    clefw_handle* face = &faces[random & 1];
    if ((random >> 1) % 50 == 0) {
      clefw_face_close(*face);
      CHECK(clefw_face_open(font.data, font.length, 0, 100 + (random >> 8) % 900, face) == CLEFW_OK);
    }
    uint32_t kind = (uint32_t)(random >> 20);
    clefw_shape_options o = {.size = sizeof o, .features = features + (kind & 1), .feature_count = kind >> 1 & 1, .direction = kind >> 2 & 1 ? CLEFW_DIRECTION_RTL : 0,
                             .language = languages[kind >> 3 & 1], .language_length = kind >> 4 & 1 ? 2 : 0};
    clefw_shape_result a, b;
    CHECK(clefw_buffer_create(&fresh) == CLEFW_OK);
    CHECK(clefw_shape(*face, kept, text, 10, &o, &a) == CLEFW_OK && clefw_shape(*face, fresh, text, 10, &o, &b) == CLEFW_OK);
    CHECK(a.count == b.count && a.direction == b.direction && a.script == b.script && !memcmp(a.glyphs, b.glyphs, a.count * sizeof *a.glyphs));
    CHECK(clefw_buffer_destroy(fresh) == CLEFW_OK);
  }
  clefw_face_close(faces[0]);
  clefw_face_close(faces[1]);
  CHECK(clefw_buffer_destroy(kept) == CLEFW_OK);
  free(font.data);
}

static void api(const char* font_path, const char* collection, const char* junk_path) {
  bytes font = read_file(font_path), junk = read_file(junk_path);
  clefw_handle face = 1, buffer = 1;
  uint32_t count = 9;
#ifndef STANDALONE
  CHECK(clefw_face_open(font.data, font.length, 0, 0, &face) == CLEFW_ERR_STATE && !face);
  CHECK(clefw_buffer_create(&buffer) == CLEFW_ERR_STATE && !buffer);
  CHECK(clefw_face_count(font.data, font.length, &count) == CLEFW_ERR_STATE && !count);
  CHECK(clefw_init(CLEFW_ABI_VERSION) == CLEFW_OK);
#endif
  CHECK(!strcmp(clefw_harfbuzz_version(), "7.3.0"));
  CHECK(clefw_face_count(font.data, font.length, &count) == CLEFW_OK && count == 1);
  CHECK(clefw_face_count(junk.data, junk.length, &count) == CLEFW_ERR_FORMAT && count == 0);
  CHECK(clefw_face_count(NULL, 0, &count) == CLEFW_ERR_FORMAT);
  CHECK(clefw_face_count(NULL, 5, &count) == CLEFW_ERR_ARGUMENT);
  CHECK(clefw_face_open(junk.data, junk.length, 0, 0, &face) == CLEFW_ERR_FORMAT && !face);
  CHECK(clefw_face_open(NULL, 0, 0, 0, &face) == CLEFW_ERR_FORMAT && !face);
  CHECK(clefw_face_open(font.data, 3, 0, 0, &face) == CLEFW_ERR_FORMAT && !face);
  CHECK(clefw_face_open(font.data, font.length, 1, 0, &face) == CLEFW_ERR_ARGUMENT && !face);
  CHECK(clefw_face_open(font.data, font.length, 0x10000, 0, &face) == CLEFW_ERR_ARGUMENT && !face);
  CHECK(clefw_face_open(font.data, font.length, 0, 1048577, &face) == CLEFW_ERR_ARGUMENT && !face);
  CHECK(clefw_face_open(font.data, font.length, 0, 0, NULL) == CLEFW_ERR_ARGUMENT);
  if (strcmp(collection, "-")) {
    bytes ttc = read_file(collection);
    CHECK(clefw_face_count(ttc.data, ttc.length, &count) == CLEFW_OK && count > 1);
    CHECK(clefw_face_open(ttc.data, ttc.length, count - 1, 0, &face) == CLEFW_OK);
    clefw_face_close(face);
    CHECK(clefw_face_open(ttc.data, ttc.length, count, 0, &face) == CLEFW_ERR_ARGUMENT && !face);
    free(ttc.data);
  }
  CHECK(clefw_face_open(font.data, font.length, 0, 0, &face) == CLEFW_OK && face);
  memset(font.data, 0xDD, font.length);  // the face must have its own copy
  clefw_face_info info = {.size = sizeof info}, part;
  CHECK(clefw_face_get_info(face, &info) == CLEFW_OK);
  CHECK(info.flags & (CLEFW_FACE_TRUETYPE | CLEFW_FACE_CFF) && info.units_per_em >= 16 && info.glyph_count > 0);
  CHECK(info.size == sizeof info && info.ascent > 0 && info.descent < 0 && info.weight > 0);
  memset(&part, 0x55, sizeof part);
  part.size = 16;
  CHECK(clefw_face_get_info(face, &part) == CLEFW_OK && part.units_per_em == info.units_per_em && part.x_min == 0x55555555);
  part.size = 4;
  CHECK(clefw_face_get_info(face, &part) == CLEFW_ERR_ARGUMENT);
  part.size = 16;
  CHECK(clefw_face_get_info(0, &part) == CLEFW_ERR_HANDLE && part.size == 16 && !part.flags && !part.glyph_count && !part.units_per_em && part.x_min == 0x55555555);
  part.size = 4;

  uint32_t codes[3] = {'A', 'B', 0x10FFFF}, ids[3] = {7, 7, 7};
  int32_t advances[3];
  CHECK(clefw_face_glyphs(face, codes, 3, ids) == CLEFW_OK && ids[0] && ids[1] && ids[0] != ids[1] && !ids[2]);
  CHECK(clefw_face_glyphs(face, NULL, 0, NULL) == CLEFW_OK && clefw_face_glyphs(face, NULL, 1, ids) == CLEFW_ERR_ARGUMENT);
  CHECK(clefw_face_glyphs(face, codes, 3, ids) == CLEFW_OK);
  CHECK(clefw_face_advances(face, ids, 3, advances) == CLEFW_OK && advances[0] > 0);
  uint32_t bad = info.glyph_count;
  CHECK(clefw_face_advances(face, &bad, 1, advances) == CLEFW_ERR_ARGUMENT && !advances[0]);
  CHECK(clefw_face_advances(face, NULL, 0, NULL) == CLEFW_OK);

  CHECK(clefw_buffer_create(NULL) == CLEFW_ERR_ARGUMENT);
  CHECK(clefw_buffer_create(&buffer) == CLEFW_OK);
  clefw_shape_result r;
  uint16_t text[2] = {'A', 'B'};
  CHECK(clefw_shape(face, buffer, text, 2, NULL, &r) == CLEFW_OK && r.count == 2);
  CHECK(r.glyphs[0].id == ids[0] && r.glyphs[1].cluster == 1 && r.direction == CLEFW_DIRECTION_LTR && r.script == 0x4C61746E);
  CHECK(clefw_shape(face, buffer, NULL, 0, NULL, &r) == CLEFW_OK && r.count == 0 && r.direction == CLEFW_DIRECTION_LTR);
  clefw_text_result whole;
  CHECK(clefw_shape_text(face, buffer, text, 0x10000000, NULL, &whole) == CLEFW_ERR_LIMIT && !whole.glyphs);
  clefw_shape_options o = {.size = sizeof o, .direction = CLEFW_DIRECTION_RTL};
  CHECK(clefw_shape(face, buffer, text, 2, &o, &r) == CLEFW_OK && r.glyphs[0].cluster == 1 && r.direction == CLEFW_DIRECTION_RTL);
  o.direction = 3;
  CHECK(clefw_shape(face, buffer, text, 2, &o, &r) == CLEFW_ERR_ARGUMENT && !r.glyphs);
  o.direction = 0; o.flags = 1;
  CHECK(clefw_shape(face, buffer, text, 2, &o, &r) == CLEFW_ERR_UNSUPPORTED);
  o.flags = 0; o.size = 8;
  CHECK(clefw_shape(face, buffer, text, 2, &o, &r) == CLEFW_ERR_ARGUMENT);
  o.size = sizeof o; o.feature_count = 1;
  CHECK(clefw_shape(face, buffer, text, 2, &o, &r) == CLEFW_ERR_ARGUMENT);
  CHECK(clefw_shape(face, buffer, NULL, 2, NULL, &r) == CLEFW_ERR_ARGUMENT);
  CHECK(clefw_shape(face, buffer, text, 0x10000000, NULL, &r) == CLEFW_ERR_LIMIT);
  clefw_text_result t;
  o = (clefw_shape_options){.size = sizeof o, .direction = CLEFW_DIRECTION_RTL, .flags = CLEFW_SHAPE_SINGLE_RUN};
  CHECK(clefw_shape_text(face, buffer, text, 2, &o, &t) == CLEFW_OK && t.count == 2 && t.glyphs[0].cluster == 1 && t.flags == (CLEFW_TEXT_REVERSED | CLEFW_TEXT_RTL) && !t.runs);
  CHECK(clefw_shape_text(face, buffer, text, 0, &o, &t) == CLEFW_OK && !t.count);
  CHECK(clefw_shape_text(face, buffer, NULL, 0, NULL, &t) == CLEFW_OK && !t.count && !t.flags && !t.script);
  CHECK(clefw_shape_text(face, buffer, text, 2, NULL, &t) == CLEFW_OK && t.count == 2 && t.glyphs[1].cluster == 1 && !t.runs && !t.run_count && !t.flags && t.script == 0x4C61746E);
  o.flags = 2;
  CHECK(clefw_shape_text(face, buffer, text, 2, &o, &t) == CLEFW_ERR_UNSUPPORTED && !t.glyphs);
  CHECK(clefw_shape_text(face, buffer, NULL, 2, NULL, &t) == CLEFW_ERR_ARGUMENT && clefw_shape_text(face, buffer, text, 2, NULL, NULL) == CLEFW_ERR_ARGUMENT);
  CHECK(clefw_shape_text(0, buffer, text, 2, NULL, &t) == CLEFW_ERR_HANDLE && clefw_shape_text(face, face, text, 2, NULL, &t) == CLEFW_ERR_HANDLE);
  o = (clefw_shape_options){.size = sizeof o};

  const uint8_t* data;
  uint32_t length;
  uint8_t error[200] = {0}, has_color = 7;
  clefw_handle other = 1;
  CHECK(clefw_face_open(junk.data, junk.length, 0, 0, &other) == CLEFW_ERR_FORMAT && !other);
  CHECK(clefw_font_error(error, sizeof error) == 23 && !strcmp((char*)error, "The data is not a font."));
  CHECK(clefw_font_error(NULL, 0) == 23);
  // Each failure has a text of its own, not that of one before.
  CHECK(clefw_face_advances(face, &bad, 1, advances) == CLEFW_ERR_ARGUMENT && clefw_last_error(error, sizeof error) && strstr((char*)error, "argument"));
  CHECK(clefw_face_advances(buffer, ids, 1, advances) == CLEFW_ERR_HANDLE && clefw_last_error(error, sizeof error) && strstr((char*)error, "closed"));
  o.feature_count = 0; o.flags = 1;
  CHECK(clefw_shape(face, buffer, text, 2, &o, &r) == CLEFW_ERR_UNSUPPORTED && clefw_last_error(error, sizeof error) && strstr((char*)error, "flag"));
  CHECK(clefw_face_sibling(face, 0, 100, &other) == CLEFW_OK && other);
  CHECK(clefw_face_advances(other, ids, 1, advances) == CLEFW_OK && advances[0] < 100);
  clefw_handle missing;
  CHECK(clefw_face_sibling(face, 1, 100, &missing) == CLEFW_ERR_ARGUMENT && !missing);
  CHECK(clefw_face_sibling(0, 0, 100, &missing) == CLEFW_ERR_HANDLE);
  clefw_axis axis = {0x77676874, 700};
  CHECK(clefw_face_instance(face, &axis, 1, 0, &missing) == CLEFW_ERR_FORMAT && !missing);  // not a variable font
  CHECK(clefw_face_instance(face, NULL, 1, 0, &missing) == CLEFW_ERR_ARGUMENT && clefw_face_instance(0, &axis, 1, 0, &missing) == CLEFW_ERR_HANDLE);
  CHECK(clefw_face_instance(face, &axis, 1, 0, NULL) == CLEFW_ERR_ARGUMENT);
  clefw_axis_info facts;
  CHECK(clefw_face_axis(face, 0, &facts) == CLEFW_ERR_ARGUMENT && !facts.tag && clefw_face_axis(0, 0, &facts) == CLEFW_ERR_HANDLE && clefw_face_axis(face, 0, NULL) == CLEFW_ERR_ARGUMENT);
  plans(font_path);
  // A WOFF file of 270 KB that says it holds 270 MB.
  uint8_t* bomb = calloc(1, 270000);
  memcpy(bomb, "wOFF\0\1\0\0\0\4\x1E\xB0\0\1", 14);
  const uint32_t entry[4] = {64, 268000, 268000u * 1032};
  memcpy(bomb + 44, "glyf", 4);
  for (int i = 0; i < 12; i++) bomb[48 + i] = (uint8_t)(entry[i / 4] >> (24 - 8 * (i % 4)));
  CHECK(clefw_face_open(bomb, 270000, 0, 0, &missing) == CLEFW_ERR_FORMAT && !missing);
  memset(error, 0, sizeof error);
  clefw_font_error(error, sizeof error);
  CHECK(strstr((char*)error, "too large"));
  free(bomb);
  clefw_face_metrics metrics = {.size = sizeof metrics};
  CHECK(clefw_face_get_metrics(face, 10, &metrics) == CLEFW_OK && metrics.ascent < 0 && metrics.descent > 0 && metrics.x_height > 0);
  CHECK(clefw_face_get_metrics(0, 10, &metrics) == CLEFW_ERR_HANDLE && metrics.size == sizeof metrics && !metrics.ascent && !metrics.cap_height);
  CHECK(clefw_face_get_metrics(face, 0, &metrics) == CLEFW_ERR_ARGUMENT && clefw_face_get_metrics(face, NAN, &metrics) == CLEFW_ERR_ARGUMENT);
  metrics.size = 4;
  CHECK(clefw_face_get_metrics(face, 10, &metrics) == CLEFW_ERR_ARGUMENT);
  const uint16_t* name;
  CHECK(clefw_face_name(face, CLEFW_NAME_FAMILY, 0, &name, &length) == CLEFW_OK && length && name);
  CHECK(clefw_face_name(face, CLEFW_NAME_FAMILY, 1, &name, &length) == CLEFW_OK && !length && !name);
  CHECK(clefw_face_name(face, 5, 0, &name, &length) == CLEFW_ERR_ARGUMENT && clefw_face_name(0, 0, 0, &name, &length) == CLEFW_ERR_HANDLE);
  const uint8_t* again;
  CHECK(clefw_face_data(face, &data, &length) == CLEFW_OK && length == font.length && clefw_face_data(face, &again, &length) == CLEFW_OK && again == data);
  uint32_t widths[3];
  CHECK(clefw_face_widths(face, (uint32_t[]){ids[0], bad, UINT32_MAX}, 3, widths) == CLEFW_OK && widths[0] && !widths[1] && !widths[2]);
  clefw_outline outline;
  clefw_painting painting;
  CHECK(clefw_face_outline(face, buffer, ids[0], &outline) == CLEFW_OK && outline.verb_count && outline.number_count);
  CHECK(clefw_face_outline(face, buffer, bad, &outline) == CLEFW_ERR_ARGUMENT && !outline.verbs && clefw_face_outline(face, 0, 0, &outline) == CLEFW_ERR_HANDLE);
  CHECK(clefw_face_has_color(face, ids, 1, &has_color) == CLEFW_OK && !has_color && clefw_face_has_color(face, NULL, 1, &has_color) == CLEFW_ERR_ARGUMENT);
  CHECK(clefw_face_paint(face, buffer, ids[0], 0, 0, &painting) == CLEFW_OK && !painting.length && !painting.records);
  CHECK(clefw_face_paint(face, buffer, bad, 0, 0, &painting) == CLEFW_ERR_ARGUMENT);
  clefw_handle scan;
  file_view view = {junk.data, junk.length, 0};
  CHECK(clefw_scan_open(read_view, &view, junk.length, &scan) == CLEFW_OK && !clefw_scan_count(scan));
  CHECK(clefw_scan_style(scan, 0, &(clefw_style){0}) == CLEFW_ERR_ARGUMENT && clefw_scan_name(scan, 0, 0, 0, &name, &length) == CLEFW_ERR_ARGUMENT);
  clefw_scan_close(scan);
  clefw_scan_close(0);
  CHECK(!clefw_scan_count(0) && clefw_scan_open(NULL, NULL, 5, &scan) == CLEFW_ERR_ARGUMENT);
  CHECK(clefw_scan_open(read_view, &view, 0, &scan) == CLEFW_OK && !clefw_scan_count(scan));
  clefw_scan_close(scan);
  CHECK(clefw_face_subset(face, buffer, &bad, 1, 0, &data, &length) == CLEFW_ERR_ARGUMENT && !data && !length);
  CHECK(clefw_face_subset(face, buffer, ids, 1, 2, &data, &length) == CLEFW_ERR_UNSUPPORTED);
  CHECK(clefw_face_subset(face, buffer, NULL, 0, 0, &data, &length) == CLEFW_OK && length);
  CHECK(clefw_face_subset(face, buffer, ids, 2, 0, &data, &length) == CLEFW_OK && length < font.length);
  clefw_face_close(face);  // the result belongs to the buffer
  CHECK(clefw_face_open(data, length, 0, 0, &face) == CLEFW_OK);
  int32_t kept[2];
  CHECK(clefw_face_advances(face, ids, 2, kept) == CLEFW_OK && clefw_face_get_info(face, &part) == CLEFW_ERR_ARGUMENT);
  clefw_face_close(face);
  CHECK(clefw_face_data(other, &data, &length) == CLEFW_OK && length == font.length);  // works without the face that it was made from
  clefw_face_close(other);
  clefw_face_close(0);
  free(font.data);
  font = read_file(font_path);
  file_view all = {font.data, font.length, 0};
  CHECK(clefw_face_open_read(read_view, &all, font.length, 0, 0, &face) == CLEFW_OK && all.calls == 1);
  CHECK(clefw_face_data(face, &data, &length) == CLEFW_OK && length == font.length && !memcmp(data, font.data, length));
  clefw_face_close(face);
  CHECK(clefw_face_open_read(read_nothing, NULL, font.length, 0, 0, &face) == CLEFW_ERR_FORMAT && !face);
  CHECK(clefw_last_error(error, sizeof error) && strstr((char*)error, "cannot be read"));
  CHECK(clefw_face_open_read(read_nothing, NULL, UINT64_C(5) << 32, 0, 0, &face) == CLEFW_ERR_FORMAT && !face);
  CHECK(clefw_last_error(error, sizeof error) && strstr((char*)error, "too large"));
  CHECK(clefw_face_open_read(read_nothing, NULL, 0, 0, 0, &face) == CLEFW_ERR_FORMAT && clefw_face_open_read(NULL, NULL, 5, 0, 0, &face) == CLEFW_ERR_ARGUMENT);
  CHECK(clefw_face_open_read(read_view, &all, font.length, 1, 0, &face) == CLEFW_ERR_ARGUMENT && clefw_face_open_read(read_view, &all, 5, 0, 0, NULL) == CLEFW_ERR_ARGUMENT);
  // Tables that lie on each other and have more than 4 GiB together. And a collection, of which no face is the file.
  bytes made[2] = {with_tables(font, "name", 512, 1 << 23), collect(font, font)};
  for (int i = 0; i < 2; i++) {
    uint64_t everything;
    CHECK(clefw_face_open(made[i].data, made[i].length, (uint32_t)i, 0, &face) == CLEFW_OK);
    CHECK(use_everything(made[i], face, buffer, 1, 5, &everything) == CLEFW_OK);
    clefw_face_close(face);
    free(made[i].data);
  }
  CHECK(clefw_buffer_destroy(buffer) == CLEFW_OK && clefw_buffer_destroy(0) == CLEFW_OK);
  free(font.data);
  free(junk.data);
  printf("api: ok\n");
}

// ---- subset, pdf ---------------------------------------------------------------------------------------------------------

static void write_file(const char* path, const uint8_t* data, uint32_t length, const char* mode) {
  FILE* f = fopen(path, mode);
  CHECK(f && fwrite(data, 1, length, f) == length && !fclose(f));
}

static void subset(const char* path, const char* out, int count, char** list) {
  bytes font = read_file(path);
  uint32_t* ids = malloc((size_t)count * 4), length;
  const uint8_t* data;
  clefw_handle face, buffer;
  for (int i = 0; i < count; i++) ids[i] = (uint32_t)atoi(list[i]);
  CHECK(clefw_face_open(font.data, font.length, 0, 0, &face) == CLEFW_OK && clefw_buffer_create(&buffer) == CLEFW_OK);
  int32_t status = clefw_face_subset(face, buffer, ids, (uint32_t)count, 0, &data, &length);
  printf("%s: status %d, %u -> %u bytes\n", base(path), status, font.length, length);
  if (status == CLEFW_OK) write_file(out, data, length, "wb");
  clefw_buffer_destroy(buffer);
  clefw_face_close(face);
  free(ids);
  free(font.data);
}

#ifndef STANDALONE
// ---- embed ---------------------------------------------------------------------------------------------------------------

typedef struct {
  int32_t added, status;  // of the call that adds the font, and of the first call that failed
  bytes file;             // or the text of the failure
} document;

// A page with these glyphs. `ours`: with clefw_font_face, and the face is closed before the page. Else with the calls that do the same step by step.
// `listed`: the font gets the glyphs at once.
static document embed(clefw_handle face, int ours, int listed, uint32_t flags, const uint32_t* ids, uint32_t count) {
  struct { clefw_record record; clefw_op_glyphs run; clefw_glyph glyphs[20]; } page = {0};
  clefw_options options = {sizeof options, flags};
  clefw_handle writer, buffer;
  const uint8_t* data;
  const uint32_t* used;
  uint32_t length, id;
  document d;
  CHECK(clefw_create(&options, &writer) == CLEFW_OK && clefw_buffer_create(&buffer) == CLEFW_OK);
  // Gives the writer the subset with `call`, or the whole font if there is none, or if the writer refuses it.
#define GIVE_FONT(glyphs, count, call) \
  d.status = clefw_face_subset(face, buffer, glyphs, count, 0, &data, &length); \
  CHECK(d.status == CLEFW_OK || d.status == CLEFW_ERR_FORMAT); \
  if (d.status == CLEFW_OK) d.status = call; \
  if (d.status == CLEFW_ERR_FORMAT) { \
    CHECK(clefw_face_data(face, &data, &length) == CLEFW_OK); \
    d.status = call; \
  }
  if (ours) {
    d.status = clefw_font_face(writer, face, CLEFW_FONT_COLOR, ids, listed ? count : 0, &id);
    CHECK(clefw_close(face) == CLEFW_OK);
  } else if (listed) {
    GIVE_FONT(ids, count, clefw_font_add(writer, data, length, CLEFW_FONT_COLOR, &id));
  } else {
    CHECK(clefw_face_data(face, &data, &length) == CLEFW_OK);
    d.status = clefw_font_add(writer, data, length, CLEFW_FONT_COLOR | CLEFW_FONT_LATE, &id);
  }
  d.added = d.status;
  page.record = (clefw_record){CLEFW_OP_GLYPHS, (uint32_t)(sizeof page.run + count * sizeof *page.glyphs)};
  page.run = (clefw_op_glyphs){.font = id, .size = 20, .x = 20, .y = 50, .color = 0xFF000000, .glyph_count = count};
  for (uint32_t i = 0; i < count; i++) page.glyphs[i] = (clefw_glyph){ids[i], 20 * (float)i, 0, 0};
  if (d.status == CLEFW_OK) d.status = clefw_page(writer, 450, 80, (const uint8_t*)&page, (uint32_t)sizeof page.record + page.record.length);
  if (d.status == CLEFW_OK && !ours && !listed && !(flags & CLEFW_FLAG_RASTER)) {
    CHECK(clefw_font_glyphs(writer, id, &used, &count) == CLEFW_OK);
    GIVE_FONT(used, count, clefw_font_data(writer, id, data, length, 0));
  }
  if (d.status == CLEFW_OK) d.status = clefw_finish(writer);
  if (d.status == CLEFW_OK) CHECK(clefw_output(writer, &data, &length) == CLEFW_OK);
  else length = clefw_last_error(NULL, 0);
  d.file = (bytes){malloc(length), length};
  if (d.status == CLEFW_OK) memcpy(d.file.data, data, length);
  else clefw_last_error(d.file.data, length);
  CHECK(clefw_close(writer) == CLEFW_OK && clefw_close(buffer) == CLEFW_OK);
  return d;
}

static uint32_t g_documents, g_refused;
static uint64_t embed_all(bytes file, uint64_t* seed, int all_flags) {
  uint64_t h = 1;
  uint32_t faces;
  if (clefw_face_count(file.data, file.length, &faces) != CLEFW_OK) return h;
  for (uint32_t k = 0; k < faces; k++) {
    clefw_handle face, own;
    clefw_face_info info = {.size = sizeof info};
    if (clefw_face_open(file.data, file.length, k, 0, &face) != CLEFW_OK) continue;
    CHECK(clefw_face_get_info(face, &info) == CLEFW_OK);
    uint32_t letters[20], ids[20];
    for (uint32_t i = 0; i < 20; i++) letters[i] = 'a' + i;
    CHECK(clefw_face_glyphs(face, letters, 20, ids) == CLEFW_OK);
    for (uint32_t i = 0; i < 20; i++) if (!ids[i] || i > 12) ids[i] = (uint32_t)(next_random(seed) % info.glyph_count);
    for (uint32_t flags = 0; flags <= (all_flags ? CLEFW_FLAG_PDFA : 0); flags++) {
      for (int listed = 0; listed < 2; listed++) {
        CHECK(clefw_face_sibling(face, k, 0, &own) == CLEFW_OK);
        document a = embed(face, 0, listed, flags, ids, 20), b = embed(own, 1, listed, flags, ids, 20);
        CHECK(a.added == b.added && a.status == b.status && a.file.length == b.file.length && !memcmp(a.file.data, b.file.data, a.file.length));
        if (!flags && !listed) CHECK(clefw_face_check(face) == a.added);
        if (!listed) CHECK(a.status == a.added);  // no damage is found later
        h = hash(hash(h, &a.status, 4), a.file.data, a.file.length);
        g_documents++;
        g_refused += a.status != CLEFW_OK;
        free(a.file.data);
        free(b.file.data);
      }
    }
    clefw_face_close(face);
  }
  return h;
}

static void embed_fonts(uint64_t seed, uint32_t iterations, int count, char** fonts) {
  uint64_t h = 1, one;
  bytes last = {NULL, 0};
  for (int f = 0; f < count; f++) {
    bytes font = read_file(fonts[f]);
    one = embed_all(font, &seed, 1);
    h = hash(h, &one, 8);
    for (uint32_t i = 0; f == 0 && i < table_count(font.data); i++) {
      // Not a format of `loca`. HarfBuzz then makes a font without outlines, which the writer refuses.
      const uint8_t* record = font.data + 12 + 16 * i;
      if (get32(record) != tag("head")) continue;
      uint8_t* format = font.data + get32(record + 8) + 51, before = *format;
      *format = 0xFF;
      one = embed_all(font, &seed, 1);
      h = hash(h, &one, 8);
      *format = before;
    }
    for (uint32_t i = 0; i < iterations; i++) {
      bytes copy = {malloc(font.length), 0};
      memcpy(copy.data, font.data, font.length);
      copy.length = damage(copy.data, font.length, &seed);
      one = embed_all(copy, &seed, 0);
      h = hash(h, &one, 8);
      free(copy.data);
    }
    if (font.data[0] == 'w' || font.data[0] == 't') { free(font.data); continue; }  // WOFF, or a collection already
    if (last.data) {
      bytes both = collect(last, font);
      one = embed_all(both, &seed, 1);
      h = hash(h, &one, 8);
      free(both.data);
    }
    free(last.data);
    last = font;
  }
  // Tables that lie on each other and have more than 4 GiB together.
  bytes made = with_tables(last, "name", 512, 1 << 23);
  one = embed_all(made, &seed, 1);
  h = hash(h, &one, 8);
  free(made.data);
  // A writer does not grow with tables that it does not need.
  made = with_tables(last, "junk", 1, 50000000);
  clefw_handle face, writer;
  uint32_t id;
  CHECK(clefw_create(NULL, &writer) == CLEFW_OK && clefw_face_open(made.data, made.length, 0, 0, &face) == CLEFW_OK);
  uint64_t empty = clefw_memory_size(writer);
  CHECK(clefw_font_face(writer, face, CLEFW_FONT_COLOR, NULL, 0, &id) == CLEFW_OK && clefw_memory_size(writer) - empty < (1u << 20));
  CHECK(clefw_close(face) == CLEFW_OK && clefw_close(writer) == CLEFW_OK);
  free(made.data);
  free(last.data);
  printf("embed: %u documents, %u of them refused, all the same as step by step; hash %016llx\n", g_documents, g_refused, (unsigned long long)h);
}

static void pdf(const char* path, const char* out, int use_subset) {
  static const char text[] = "AVATAR office fjord Wa To 123";
  bytes font = read_file(path);
  clefw_handle face;
  clefw_handle buffer, subset_buffer;
  clefw_shape_result r;
  uint16_t utf16[64];
  uint32_t length = sizeof text - 1, id, output_length;
  for (uint32_t i = 0; i < length; i++) utf16[i] = (uint8_t)text[i];
  CHECK(clefw_face_open(font.data, font.length, 0, 1000, &face) == CLEFW_OK);
  CHECK(clefw_buffer_create(&buffer) == CLEFW_OK && clefw_buffer_create(&subset_buffer) == CLEFW_OK);
  CHECK(clefw_shape(face, buffer, utf16, length, NULL, &r) == CLEFW_OK);
  uint32_t ids[64];
  struct { clefw_record record; clefw_op_glyphs run; } head = {0};
  uint8_t page[4096];
  float x = 0;
  clefw_glyph glyphs[64];
  for (uint32_t i = 0; i < r.count; i++) {
    ids[i] = r.glyphs[i].id;
    glyphs[i] = (clefw_glyph){ids[i], x + (float)r.glyphs[i].x_offset * 0.024f, 0, r.glyphs[i].cluster};
    x += (float)r.glyphs[i].x_advance * 0.024f;
  }
  const uint8_t* data = font.data;
  uint32_t data_length = font.length;
  if (use_subset) CHECK(clefw_face_subset(face, subset_buffer, ids, r.count, 0, &data, &data_length) == CLEFW_OK);
  clefw_handle writer;
  CHECK(clefw_create(NULL, &writer) == CLEFW_OK);
  CHECK(clefw_font_add(writer, data, data_length, 0, &id) == CLEFW_OK);
  uint32_t text_bytes = (length * 2 + 3) & ~3u;
  head.record = (clefw_record){CLEFW_OP_GLYPHS, (uint32_t)(sizeof head.run + r.count * sizeof *glyphs + text_bytes)};
  head.run = (clefw_op_glyphs){.font = id, .size = 24, .x = 20, .y = 50, .color = 0xFF000000, .glyph_count = r.count, .text_length = length};
  memset(page, 0, sizeof page);
  memcpy(page, &head, sizeof head);
  memcpy(page + sizeof head, glyphs, r.count * sizeof *glyphs);
  memcpy(page + sizeof head + r.count * sizeof *glyphs, utf16, length * 2);
  int32_t status = clefw_page(writer, 420, 80, page, (uint32_t)sizeof(clefw_record) + head.record.length);
  if (status != CLEFW_OK) {
    uint8_t message[1024];
    printf("page: status %d: %.*s\n", status, (int)clefw_error(writer, message, sizeof message), (char*)message);
    exit(1);
  }
  CHECK(clefw_finish(writer) == CLEFW_OK);
  write_file(out, NULL, 0, "wb");
  uint32_t total = 0;
  while (clefw_output(writer, &data, &output_length) == CLEFW_OK && output_length) {
    write_file(out, data, output_length, "ab");
    total += output_length;
  }
  printf("%s: font file given to the writer %u bytes, PDF %u bytes\n", base(path), data_length, total);
  clefw_destroy(writer);
  clefw_buffer_destroy(buffer);
  clefw_buffer_destroy(subset_buffer);
  clefw_face_close(face);
  free(font.data);
}

// Eight glyphs in a row; the writer checks the records.
static void colors(const char* out, int raster, int count, char** fonts) {
  clefw_options options = {.size = sizeof options, .flags = raster ? CLEFW_FLAG_RASTER : 0};
  clefw_handle writer, buffer;
  CHECK(clefw_create(&options, &writer) == CLEFW_OK && clefw_buffer_create(&buffer) == CLEFW_OK);
  uint32_t pages = 0, painted = 0, refused = 0;
  uint8_t message[1024];
  for (int f = 0; f < count; f++) {
    bytes font = read_file(fonts[f]);
    clefw_handle face;
    clefw_face_info info = {.size = sizeof info};
    if (clefw_face_open(font.data, font.length, 0, 0, &face) != CLEFW_OK) { free(font.data); continue; }
    CHECK(clefw_face_get_info(face, &info) == CLEFW_OK);
    uint32_t glyph = 0;
    while (glyph < info.glyph_count && pages < 60) {
      // In raster files a page of its own for each, so that one that is too deep takes no others along.
      uint32_t place = 0, gradients = 0, size = 0, places = 64;
      uint8_t* page = malloc(1);
      for (; glyph < info.glyph_count && place < places; glyph++) {
        clefw_painting p;
        CHECK(clefw_face_paint(face, buffer, glyph, 0xFF0000C0, gradients, &p) == CLEFW_OK);
        if (!p.length || p.length > 1 << 20) continue;
        uint32_t start = size;
        page = realloc(page, size + 32 + p.length);
        clefw_record record = {CLEFW_OP_MATRIX, 24};
        clefw_op_matrix m = {40, 0, 0, 40, 20 + 50 * (float)(place % 8), 60 + 50 * (float)(place / 8)};
        memcpy(page + size, &record, 8);
        memcpy(page + size + 8, &m, 24);
        memcpy(page + size + 32, p.records, p.length);
        size += 32 + p.length;
        if (p.image_length) {
          uint32_t id, width, height;
          int32_t status = clefw_image_file(writer, p.image, p.image_length, 0, &id, &width, &height);
          if (status != CLEFW_OK) {
            printf("%s, glyph %u: %.*s\n", base(fonts[f]), glyph, (int)clefw_error(writer, message, sizeof message), (char*)message);
            refused++;
            size = start;
            continue;
          }
          memcpy(page + size - sizeof(clefw_op_image_blend), &id, 4);
        }
        for (uint32_t at = start + 32; at < size;) {
          memcpy(&record, page + at, 8);
          gradients += record.op == CLEFW_OP_GRADIENT;
          at += 8 + record.length;
        }
        place++;
        painted++;
      }
      if (place) {
        int32_t status = clefw_page(writer, 440, 480, page, size);
        if (status != CLEFW_OK) {
          printf("%s, up to glyph %u: status %d: %.*s\n", base(fonts[f]), glyph, status, (int)clefw_error(writer, message, sizeof message), (char*)message);
          exit(1);
        }
        pages++;
      }
      free(page);
    }
    clefw_face_close(face);
    free(font.data);
  }
  CHECK(clefw_finish(writer) == CLEFW_OK);
  const uint8_t* data;
  uint32_t length, total = 0;
  if (raster) {
    for (uint32_t i = 0; i < pages; i++) {
      CHECK(clefw_render(writer, i, 880, 960, 2, 0xFFFFFFFF, &data, &length) == CLEFW_OK);
      char path[1024];
      snprintf(path, sizeof path, "%s-%u.ppm", out, i);
      FILE* file = fopen(path, "wb");
      CHECK(file);
      fprintf(file, "P6 880 960 255\n");
      for (uint32_t k = 0; k < length; k += 4) fwrite(data + k, 1, 3, file);
      CHECK(!fclose(file));
    }
  } else {
    write_file(out, NULL, 0, "wb");
    while (clefw_output(writer, &data, &length) == CLEFW_OK && length) {
      write_file(out, data, length, "ab");
      total += length;
    }
  }
  printf("colors: %u glyphs on %u pages, %u images refused, PDF %u bytes\n", painted, pages, refused, total);
  clefw_destroy(writer);
  clefw_buffer_destroy(buffer);
}
#endif

int main(int argc, char** argv) {
  CHECK(argc > 3);
  const char* mode = argv[1];
  if (!strcmp(mode, "api")) { CHECK(argc == 5); api(argv[2], argv[3], argv[4]); return 0; }
#ifndef STANDALONE
  CHECK(clefw_init(CLEFW_ABI_VERSION) == CLEFW_OK);
  if (!strcmp(mode, "pdf")) { CHECK(argc == 5); pdf(argv[2], argv[3], atoi(argv[4])); return 0; }
  if (!strcmp(mode, "colors")) { colors(argv[2], atoi(argv[3]), argc - 4, argv + 4); return 0; }
#endif
  if (!strcmp(mode, "subset")) { subset(argv[2], argv[3], argc - 4, argv + 4); return 0; }
  read_corpus(argv[2]);
  if (!strcmp(mode, "dump")) dump(argc - 3, argv + 3);
  else if (!strcmp(mode, "threads")) threads((uint32_t)atoi(argv[3]), (uint32_t)atoi(argv[4]), argc - 5, argv + 5);
  else if (!strcmp(mode, "close")) close_faces((uint32_t)atoi(argv[3]), (uint32_t)atoi(argv[4]), argc - 5, argv + 5);
#ifndef STANDALONE
  else if (!strcmp(mode, "embed")) embed_fonts(strtoull(argv[3], NULL, 10), (uint32_t)atoi(argv[4]), argc - 5, argv + 5);
#endif
  else if (!strcmp(mode, "fuzz")) fuzz(strtoull(argv[3], NULL, 10), (uint32_t)atoi(argv[4]), argc - 5, argv + 5);
#ifdef CLEF_FONT_TEST_ALLOC
  else if (!strcmp(mode, "oom")) oom(argc - 3, argv + 3);
#endif
  else CHECK(!"mode");
  return 0;
}
