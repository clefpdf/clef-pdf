// Outlines, and glyphs with colors: `COLR` versions 0 and 1, and the pictures of `sbix` and `CBDT`.
//
// HarfBuzz walks through the paint tree of a COLR glyph and calls back. A page stream knows no Porter-Duff operators, so the calls first
// become lists of items, and each operator rewrites those lists: "source in backdrop" becomes a layer with the source as the content and
// the backdrop as the mask, and so on. All coordinates end up in em with y down.
#include "clef_font_internal.h"

#include <math.h>
#include <string.h>

#include "hb-ot.h"

#define NONE UINT32_MAX
#define MAX_STOPS 4096
#define MAX_DEPTH 48                      // of layers; below CLEFW_MAX_NESTING
#define MAX_WORK ((size_t)8 << 20)        // bytes of outlines
#define MAX_RECORDS ((size_t)16 << 20)
#define PI 3.14159265358979323846

typedef struct {
  double a, b, c, d, e, f;  // x' = a x + c y + e, y' = b x + d y + f
} matrix;

static matrix multiply(matrix m, matrix n) {  // n first
  return (matrix){m.a * n.a + m.c * n.b,       m.b * n.a + m.d * n.b,       m.a * n.c + m.c * n.d,
                  m.b * n.c + m.d * n.d,       m.a * n.e + m.c * n.f + m.e, m.b * n.e + m.d * n.f + m.f};
}

// ---- Outlines ----------------------------------------------------------------------------------------------------------

typedef struct {
  clef_bytes verbs, numbers;
  matrix to_em;
  double x, y;  // the current point, before to_em
  float x_min, y_min, x_max, y_max;  // of all points
} outline;

static void outline_begin(outline* o, size_t limit) {
  memset(o, 0, sizeof *o);
  o->verbs.limit = o->numbers.limit = limit;
  o->x_min = o->y_min = INFINITY;
  o->x_max = o->y_max = -INFINITY;
}

static void add_verb(outline* o, uint8_t verb) { clef_bytes_put(&o->verbs, &verb, 1); }

static void add_point(outline* o, double x, double y) {
  const matrix* m = &o->to_em;
  // + 0 turns -0 into 0.
  float p[2] = {(float)(m->a * x + m->c * y + m->e) + 0.0f, (float)(m->b * x + m->d * y + m->f) + 0.0f};
  if (!isfinite(p[0]) || !isfinite(p[1])) o->numbers.failed = 1;
  if (p[0] < o->x_min) o->x_min = p[0];
  if (p[0] > o->x_max) o->x_max = p[0];
  if (p[1] < o->y_min) o->y_min = p[1];
  if (p[1] > o->y_max) o->y_max = p[1];
  clef_bytes_put(&o->numbers, p, sizeof p);
}

static void draw_move(hb_draw_funcs_t* funcs, void* data, hb_draw_state_t* state, float x, float y, void* user) {
  outline* o = data;
  (void)funcs, (void)state, (void)user;
  add_verb(o, CLEFW_VERB_MOVE);
  add_point(o, o->x = x, o->y = y);
}
static void draw_line(hb_draw_funcs_t* funcs, void* data, hb_draw_state_t* state, float x, float y, void* user) {
  outline* o = data;
  (void)funcs, (void)state, (void)user;
  add_verb(o, CLEFW_VERB_LINE);
  add_point(o, o->x = x, o->y = y);
}
static void draw_quadratic(hb_draw_funcs_t* funcs, void* data, hb_draw_state_t* state, float cx, float cy, float x, float y, void* user) {
  outline* o = data;
  (void)funcs, (void)state, (void)user;
  add_verb(o, CLEFW_VERB_CUBIC);
  add_point(o, o->x + (cx - o->x) * 2 / 3, o->y + (cy - o->y) * 2 / 3);
  add_point(o, x + ((double)cx - x) * 2 / 3, y + ((double)cy - y) * 2 / 3);
  add_point(o, o->x = x, o->y = y);
}
static void draw_cubic(hb_draw_funcs_t* funcs, void* data, hb_draw_state_t* state, float ax, float ay, float bx, float by, float x, float y,
                       void* user) {
  outline* o = data;
  (void)funcs, (void)state, (void)user;
  add_verb(o, CLEFW_VERB_CUBIC);
  add_point(o, ax, ay);
  add_point(o, bx, by);
  add_point(o, o->x = x, o->y = y);
}
static void draw_close(hb_draw_funcs_t* funcs, void* data, hb_draw_state_t* state, void* user) {
  (void)funcs, (void)state, (void)user;
  add_verb(data, CLEFW_VERB_CLOSE);
}

static hb_draw_funcs_t* g_draw;
static hb_paint_funcs_t* g_paint;

static matrix em_matrix(const clef_face* face) {
  double scale = 1.0 / face->sfnt.units_per_em;
  return (matrix){scale, 0, 0, -scale, 0, 0};
}

static int32_t enter(clefw_handle face, clefw_handle buffer, uint32_t glyph, clef_face** f, clef_buffer** b) {
  clef_held* held;
  int32_t status = clef_enter(face, buffer, &held, b);
  if (status != CLEFW_OK) return status;
  *f = held->face;
  if (glyph >= held->face->glyph_count) {
    table_leave((*b)->slot);
    return clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  }
  clef_begin(held->face);
  return CLEFW_OK;
}

static int32_t leave(clef_buffer* buffer, int32_t status) {
  int32_t memory = clef_end();
  if (memory != CLEFW_OK) status = memory;
  if (status != CLEFW_OK) clef_buffer_clear(buffer);
  table_leave(buffer->slot);
  return status;
}

int32_t clefw_face_outline(clefw_handle number, clefw_handle buffer_number, uint32_t glyph, clefw_outline* result) {
  if (!result) return clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  memset(result, 0, sizeof *result);
  clef_face* face;
  clef_buffer* buffer;
  int32_t status = enter(number, buffer_number, glyph, &face, &buffer);
  if (status != CLEFW_OK) return status;
  outline o;
  outline_begin(&o, MAX_WORK);
  o.to_em = em_matrix(face);
  hb_font_draw_glyph(face->units, glyph, g_draw, &o);
  if ((o.verbs.failed || o.numbers.failed) && !clef_out_of_memory()) status = clef_fail(CLEFW_ERR_FORMAT, "The outline is too large.");
  size_t length = o.numbers.length + o.verbs.length;
  if (status == CLEFW_OK && length) {
    buffer->data = hb_malloc_impl(length);  // numbers first, for their alignment
    if (buffer->data) {
      if (o.numbers.length) memcpy(buffer->data, o.numbers.data, o.numbers.length);
      if (o.verbs.length) memcpy(buffer->data + o.numbers.length, o.verbs.data, o.verbs.length);
    }
  }
  hb_free_impl(o.verbs.data);
  hb_free_impl(o.numbers.data);
  clefw_outline found = {buffer->data ? buffer->data + o.numbers.length : NULL, (const float*)(const void*)buffer->data, (uint32_t)o.verbs.length,
                         (uint32_t)(o.numbers.length / sizeof(float))};
  status = leave(buffer, status);
  if (status == CLEFW_OK && length) *result = found;
  return status;
}

// ---- Paint trees -------------------------------------------------------------------------------------------------------

// A range of the linked cells. Later items go behind it without changing it.
typedef struct {
  uint32_t first, count;
} list;
typedef struct {
  uint32_t item, next;
} cell;

typedef struct {
  uint32_t parent;  // or NONE
  uint32_t verbs, verb_count, numbers, number_count;
  int implied;  // the box that HarfBuzz has computed itself: cuts nothing off
} clip;

enum { ITEM_PATH, ITEM_LAYER };
enum { MASK_NONE, MASK_INSIDE, MASK_OUTSIDE };  // where the mask is, or where it is not

typedef struct {
  uint32_t kind, blend;
  // PATH: the innermost clip is the shape.
  uint32_t shape, color, gradient;  // gradient: from 1
  // LAYER
  list content, mask;
  uint32_t mask_kind;
} item;

typedef struct {
  clefw_op_gradient header;
  uint32_t stops;  // the first, in `stops`
} gradient;

typedef struct {
  list items;
  uint32_t last;
  int has_blend;  // an item that must not see what is below the group
} group;

typedef struct {
  outline paths;
  clef_bytes clips, items, cells, gradients, stops, transforms, groups;
  uint32_t clip, clip_depth;
  int has_clip_list, too_complex;
} painter;

#define AT(array, type, i) (&((type*)(void*)(array).data)[i])
#define COUNT(array, type) ((uint32_t)((array).length / sizeof(type)))

static group* top(painter* p) { return AT(p->groups, group, COUNT(p->groups, group) - 1); }
static matrix current(painter* p) { return *AT(p->transforms, matrix, COUNT(p->transforms, matrix) - 1); }
static int is_bad(const painter* p) {
  return p->too_complex || p->paths.verbs.failed || p->paths.numbers.failed || p->clips.failed || p->items.failed || p->cells.failed ||
         p->gradients.failed || p->stops.failed || p->transforms.failed || p->groups.failed;
}

static void append_item(painter* p, group* g, uint32_t i, int blends) {
  cell c = {i, NONE};
  uint32_t at = COUNT(p->cells, cell);
  clef_bytes_put(&p->cells, &c, sizeof c);
  if (p->cells.failed) return;
  if (g->items.count++) AT(p->cells, cell, g->last)->next = at;
  else g->items.first = at;
  g->last = at;
  g->has_blend |= blends;
}

static void add_item(painter* p, group* g, item i) {
  uint32_t at = COUNT(p->items, item);
  clef_bytes_put(&p->items, &i, sizeof i);
  if (!p->items.failed) append_item(p, g, at, i.blend != CLEFW_BLEND_NORMAL);
}

static void add_layer(painter* p, group* g, list content, uint32_t mask_kind, list mask, uint32_t blend) {
  if (!content.count || (mask_kind == MASK_INSIDE && !mask.count)) return;
  if (mask_kind == MASK_OUTSIDE && !mask.count) mask_kind = MASK_NONE;
  add_item(p, g, (item){.kind = ITEM_LAYER, .blend = blend, .content = content, .mask = mask, .mask_kind = mask_kind});
}

// Draws one group on another. Cells are copied, because the list of `from` may also be in use as a mask.
static void add_group(painter* p, group* to, const group* from) {
  if (from->has_blend) {
    add_layer(p, to, from->items, MASK_NONE, (list){0, 0}, CLEFW_BLEND_NORMAL);
    return;
  }
  uint32_t at = from->items.first;
  for (uint32_t i = 0; i < from->items.count && !is_bad(p); i++) {
    cell c = *AT(p->cells, cell, at);
    append_item(p, to, c.item, 0);
    at = c.next;
  }
}

static void compose(painter* p, hb_paint_composite_mode_t mode, const group* source, group* target) {
  static const uint8_t blends[] = {
      [HB_PAINT_COMPOSITE_MODE_PLUS] = CLEFW_BLEND_SCREEN,  // the closest that PDF has
      [HB_PAINT_COMPOSITE_MODE_SCREEN] = CLEFW_BLEND_SCREEN,
      [HB_PAINT_COMPOSITE_MODE_OVERLAY] = CLEFW_BLEND_OVERLAY,
      [HB_PAINT_COMPOSITE_MODE_DARKEN] = CLEFW_BLEND_DARKEN,
      [HB_PAINT_COMPOSITE_MODE_LIGHTEN] = CLEFW_BLEND_LIGHTEN,
      [HB_PAINT_COMPOSITE_MODE_COLOR_DODGE] = CLEFW_BLEND_COLOR_DODGE,
      [HB_PAINT_COMPOSITE_MODE_COLOR_BURN] = CLEFW_BLEND_COLOR_BURN,
      [HB_PAINT_COMPOSITE_MODE_HARD_LIGHT] = CLEFW_BLEND_HARD_LIGHT,
      [HB_PAINT_COMPOSITE_MODE_SOFT_LIGHT] = CLEFW_BLEND_SOFT_LIGHT,
      [HB_PAINT_COMPOSITE_MODE_DIFFERENCE] = CLEFW_BLEND_DIFFERENCE,
      [HB_PAINT_COMPOSITE_MODE_EXCLUSION] = CLEFW_BLEND_EXCLUSION,
      [HB_PAINT_COMPOSITE_MODE_MULTIPLY] = CLEFW_BLEND_MULTIPLY,
      [HB_PAINT_COMPOSITE_MODE_HSL_HUE] = CLEFW_BLEND_HUE,
      [HB_PAINT_COMPOSITE_MODE_HSL_SATURATION] = CLEFW_BLEND_SATURATION,
      [HB_PAINT_COMPOSITE_MODE_HSL_COLOR] = CLEFW_BLEND_COLOR,
      [HB_PAINT_COMPOSITE_MODE_HSL_LUMINOSITY] = CLEFW_BLEND_LUMINOSITY};
  const group backdrop = *target;
  const list s = source->items, b = backdrop.items;
  const group empty = {{0, 0}, 0, 0};
  switch (mode) {
    case HB_PAINT_COMPOSITE_MODE_CLEAR: *target = empty; break;
    case HB_PAINT_COMPOSITE_MODE_SRC: *target = *source; break;
    case HB_PAINT_COMPOSITE_MODE_DEST: break;
    case HB_PAINT_COMPOSITE_MODE_SRC_OVER: add_group(p, target, source); break;
    case HB_PAINT_COMPOSITE_MODE_DEST_OVER:
      *target = empty;
      add_group(p, target, source);
      add_group(p, target, &backdrop);
      break;
    case HB_PAINT_COMPOSITE_MODE_SRC_IN:
      *target = empty;
      add_layer(p, target, s, MASK_INSIDE, b, CLEFW_BLEND_NORMAL);
      break;
    case HB_PAINT_COMPOSITE_MODE_DEST_IN:
      *target = empty;
      add_layer(p, target, b, MASK_INSIDE, s, CLEFW_BLEND_NORMAL);
      break;
    case HB_PAINT_COMPOSITE_MODE_SRC_OUT:
      *target = empty;
      add_layer(p, target, s, MASK_OUTSIDE, b, CLEFW_BLEND_NORMAL);
      break;
    case HB_PAINT_COMPOSITE_MODE_DEST_OUT:
      *target = empty;
      add_layer(p, target, b, MASK_OUTSIDE, s, CLEFW_BLEND_NORMAL);
      break;
    case HB_PAINT_COMPOSITE_MODE_SRC_ATOP: add_layer(p, target, s, MASK_INSIDE, b, CLEFW_BLEND_NORMAL); break;
    case HB_PAINT_COMPOSITE_MODE_DEST_ATOP:
      *target = empty;
      add_group(p, target, source);
      add_layer(p, target, b, MASK_INSIDE, s, CLEFW_BLEND_NORMAL);
      break;
    case HB_PAINT_COMPOSITE_MODE_XOR:
      *target = empty;
      add_layer(p, target, s, MASK_OUTSIDE, b, CLEFW_BLEND_NORMAL);
      add_layer(p, target, b, MASK_OUTSIDE, s, CLEFW_BLEND_NORMAL);
      break;
    default:
      if ((unsigned)mode >= sizeof blends) break;
      if (s.count == 1) {
        item only = *AT(p->items, item, AT(p->cells, cell, s.first)->item);
        if (only.blend == CLEFW_BLEND_NORMAL) {
          only.blend = blends[mode];
          add_item(p, target, only);
          break;
        }
      }
      add_layer(p, target, s, MASK_NONE, (list){0, 0}, blends[mode]);
  }
}

// ---- Callbacks ---------------------------------------------------------------------------------------------------------

#define UNUSED (void)funcs, (void)user

static void push_transform(hb_paint_funcs_t* funcs, void* data, float xx, float yx, float xy, float yy, float dx, float dy, void* user) {
  painter* p = data;
  UNUSED;
  if (is_bad(p)) return;
  matrix m = multiply(current(p), (matrix){xx, yx, xy, yy, dx, dy});
  clef_bytes_put(&p->transforms, &m, sizeof m);
}
static void pop_transform(hb_paint_funcs_t* funcs, void* data, void* user) {
  painter* p = data;
  UNUSED;
  if (is_bad(p)) return;
  if (p->transforms.length > sizeof(matrix)) p->transforms.length -= sizeof(matrix);
}

static void push_clip(painter* p, uint32_t verbs, uint32_t numbers, int implied) {
  clip c = {p->clip, verbs, (uint32_t)p->paths.verbs.length - verbs, numbers, COUNT(p->paths.numbers, float) - numbers, implied};
  p->clip = COUNT(p->clips, clip);
  p->clip_depth++;
  clef_bytes_put(&p->clips, &c, sizeof c);
}
static void push_clip_glyph(hb_paint_funcs_t* funcs, void* data, hb_codepoint_t glyph, hb_font_t* font, void* user) {
  painter* p = data;
  UNUSED;
  if (is_bad(p)) return;
  uint32_t verbs = (uint32_t)p->paths.verbs.length, numbers = COUNT(p->paths.numbers, float);
  p->paths.to_em = current(p);
  hb_font_draw_glyph(font, glyph, g_draw, &p->paths);
  push_clip(p, verbs, numbers, 0);
}
static void push_clip_rectangle(hb_paint_funcs_t* funcs, void* data, float x0, float y0, float x1, float y1, void* user) {
  painter* p = data;
  UNUSED;
  if (is_bad(p)) return;
  uint32_t verbs = (uint32_t)p->paths.verbs.length, numbers = COUNT(p->paths.numbers, float);
  p->paths.to_em = current(p);
  if (x0 < x1 && y0 < y1) {
    const float x[4] = {x0, x1, x1, x0}, y[4] = {y0, y0, y1, y1};
    for (int i = 0; i < 4; i++) {
      add_verb(&p->paths, i ? CLEFW_VERB_LINE : CLEFW_VERB_MOVE);
      add_point(&p->paths, x[i], y[i]);
    }
    add_verb(&p->paths, CLEFW_VERB_CLOSE);
  }
  push_clip(p, verbs, numbers, p->clip_depth == 0 && !p->has_clip_list);
}
static void pop_clip(hb_paint_funcs_t* funcs, void* data, void* user) {
  painter* p = data;
  UNUSED;
  if (is_bad(p) || p->clip == NONE) return;
  p->clip = AT(p->clips, clip, p->clip)->parent;
  p->clip_depth--;
}

static void push_group(hb_paint_funcs_t* funcs, void* data, void* user) {
  painter* p = data;
  UNUSED;
  group g = {{0, 0}, 0, 0};
  if (!is_bad(p)) clef_bytes_put(&p->groups, &g, sizeof g);
}
static void pop_group(hb_paint_funcs_t* funcs, void* data, hb_paint_composite_mode_t mode, void* user) {
  painter* p = data;
  UNUSED;
  if (is_bad(p) || COUNT(p->groups, group) < 2) return;
  group source = *top(p);
  p->groups.length -= sizeof source;
  compose(p, mode, &source, top(p));
}

static uint32_t to_rgba(hb_color_t c) {
  return (uint32_t)hb_color_get_red(c) | (uint32_t)hb_color_get_green(c) << 8 | (uint32_t)hb_color_get_blue(c) << 16 |
         (uint32_t)hb_color_get_alpha(c) << 24;
}

// Without a clip there is nothing that a color could fill.
static void fill(painter* p, uint32_t color, uint32_t gradient_number) {
  if (is_bad(p) || p->clip == NONE || !(color >> 24) || !AT(p->clips, clip, p->clip)->verb_count) return;
  add_item(p, top(p), (item){.kind = ITEM_PATH, .shape = p->clip, .color = color, .gradient = gradient_number});
}
static void paint_color(hb_paint_funcs_t* funcs, void* data, hb_bool_t is_foreground, hb_color_t color, void* user) {
  UNUSED;
  (void)is_foreground;
  fill(data, to_rgba(color), 0);
}

// ---- Gradients ---------------------------------------------------------------------------------------------------------

typedef struct {
  clefw_stop* list;
  uint32_t count;
  hb_paint_extend_t extend;
} stops;

static uint32_t mix(uint32_t a, uint32_t b, double t) {
  uint32_t result = 0;
  for (int shift = 0; shift < 32; shift += 8) {
    double from = a >> shift & 255, to = b >> shift & 255;
    result |= (uint32_t)(from + (to - from) * t + 0.5) << shift;
  }
  return result;
}

// In order, equal offsets as in the font.
static int read_stops(hb_color_line_t* line, stops* s) {
  memset(s, 0, sizeof *s);
  unsigned total = hb_color_line_get_color_stops(line, 0, NULL, NULL);
  s->extend = hb_color_line_get_extend(line);
  if (!total || total > MAX_STOPS) return 0;
  hb_color_stop_t* found = hb_malloc_impl(total * sizeof *found);
  s->list = hb_malloc_impl(total * sizeof *s->list);
  if (found && s->list) {
    unsigned count = total;
    hb_color_line_get_color_stops(line, 0, &count, found);
    for (unsigned i = 0; i < count; i++) {
      if (!isfinite(found[i].offset)) continue;
      unsigned at = s->count++;
      for (; at && s->list[at - 1].offset > found[i].offset; at--) s->list[at] = s->list[at - 1];
      s->list[at] = (clefw_stop){found[i].offset, to_rgba(found[i].color)};
    }
  }
  hb_free_impl(found);
  if (s->count == 0) {
    hb_free_impl(s->list);
    s->list = NULL;
    return 0;
  }
  return 1;
}

// The color at t, for a line without repetition. `after` chooses the later one of two at the same offset.
static uint32_t color_at(const stops* s, double t, int after) {
  uint32_t i = 0;
  while (i < s->count && (after ? s->list[i].offset <= t : s->list[i].offset < t)) i++;
  if (i == 0) return s->list[0].color;
  if (i == s->count) return s->list[i - 1].color;
  double from = s->list[i - 1].offset, to = s->list[i].offset;
  return mix(s->list[i - 1].color, s->list[i].color, to > from ? (t - from) / (to - from) : 0);
}

// Writes the stops between two offsets, with repetitions. Offsets in `out` go from 0 to 1.
typedef struct {
  painter* p;
  double from, to;
  uint32_t first, count;
} stop_writer;

static void write_stop(stop_writer* w, double t, uint32_t color) {
  double offset = (t - w->from) / (w->to - w->from);
  clefw_stop s = {(float)(offset < 0 ? 0 : offset > 1 ? 1 : offset), color};
  if (w->count && s.offset < AT(w->p->stops, clefw_stop, w->first + w->count - 1)->offset)
    s.offset = AT(w->p->stops, clefw_stop, w->first + w->count - 1)->offset;
  clef_bytes_put(&w->p->stops, &s, sizeof s);
  if (++w->count > 2 * MAX_STOPS) w->p->too_complex = 1;
}

static void write_range(stop_writer* w, const stops* s) {
  double start = s->list[0].offset, length = (double)s->list[s->count - 1].offset - start;
  if (s->extend == HB_PAINT_EXTEND_PAD || !(length > 0)) {
    // Stops at the very ends are all written, because the colors beyond them depend on their order.
    double first = s->list[0].offset, last = s->list[s->count - 1].offset;
    if (w->from != first) write_stop(w, w->from, color_at(s, w->from, 1));
    for (uint32_t i = 0; i < s->count; i++) {
      double t = s->list[i].offset;
      if ((t > w->from || (t == w->from && t == first)) && (t < w->to || (t == w->to && t == last))) write_stop(w, t, s->list[i].color);
    }
    if (w->to != last) write_stop(w, w->to, color_at(s, w->to, 0));
    return;
  }
  // Each period is written between the ends of the range.
  double first = floor((w->from - start) / length), last = ceil((w->to - start) / length);
  for (double k = first; k < last && !is_bad(w->p); k++) {
    int mirrored = s->extend == HB_PAINT_EXTEND_REFLECT && fmod(fabs(k), 2) == 1;
    double base = start + k * length, a = fmax(w->from, base), b = fmin(w->to, base + length);
    if (!(b > a)) continue;
    double ta = mirrored ? base + length - a + start : a - base + start, tb = mirrored ? base + length - b + start : b - base + start;
    write_stop(w, a, color_at(s, ta, !mirrored));
    for (uint32_t i = 0; i < s->count; i++) {
      const clefw_stop* stop = &s->list[mirrored ? s->count - 1 - i : i];
      double t = mirrored ? base + length - (stop->offset - start) : base + (stop->offset - start);
      if (t > a && t < b) write_stop(w, t, stop->color);
    }
    write_stop(w, b, color_at(s, tb, mirrored));
  }
}

// The corners of the shape that is filled, in the coordinates of the gradient.
static int get_corners(painter* p, matrix m, double x[4], double y[4]) {
  double det = m.a * m.d - m.b * m.c;
  if (p->clip == NONE || !(fabs(det) > 1e-18)) return 0;
  const clip* c = AT(p->clips, clip, p->clip);
  if (!c->number_count) return 0;
  const float* n = AT(p->paths.numbers, float, c->numbers);
  double box[4] = {n[0], n[1], n[0], n[1]};
  for (uint32_t i = 0; i < c->number_count; i += 2) {
    box[0] = fmin(box[0], n[i]);
    box[1] = fmin(box[1], n[i + 1]);
    box[2] = fmax(box[2], n[i]);
    box[3] = fmax(box[3], n[i + 1]);
  }
  for (int i = 0; i < 4; i++) {
    double u = box[i & 1 ? 2 : 0] - m.e, v = box[i & 2 ? 3 : 1] - m.f;
    x[i] = (m.d * u - m.c * v) / det;
    y[i] = (m.a * v - m.b * u) / det;
  }
  return 1;
}

static void add_gradient(painter* p, uint32_t kind, matrix m, const double geometry[6], uint32_t extend, stop_writer* w) {
  gradient g = {{kind, extend, (float)m.a, (float)m.b, (float)m.c, (float)m.d, (float)m.e, (float)m.f, {0}, w->count}, w->first};
  int good = isfinite(g.header.a) && isfinite(g.header.b) && isfinite(g.header.c) && isfinite(g.header.d) && isfinite(g.header.e) &&
             isfinite(g.header.f) && (float)(g.header.a * g.header.d) != (float)(g.header.b * g.header.c);
  for (int i = 0; i < 6; i++) {
    g.header.geometry[i] = (float)geometry[i];
    good = good && isfinite(g.header.geometry[i]);
  }
  if (is_bad(p) || !good) return;
  clef_bytes_put(&p->gradients, &g, sizeof g);
  fill(p, 0xFF000000, COUNT(p->gradients, gradient));
}

// The range of t that the stops must cover: their own, or for repetitions all of the shape.
static int get_range(const stops* s, double low, double high, double* from, double* to) {
  *from = s->list[0].offset;
  *to = s->list[s->count - 1].offset;
  if (s->extend == HB_PAINT_EXTEND_PAD) {
    if (!(*to > *from)) *to = *from + 1;  // a sharp edge at the start
    return 1;
  }
  double length = *to - *from;
  if (!(length > 0) || !(high >= low)) return 0;
  double first = floor((low - *from) / length), last = ceil((high - *from) / length);
  if (last <= first) last = first + 1;
  if (!((last - first) * (s->count + 2) <= MAX_STOPS)) return 0;  // finer than any device shows
  *to = *from + last * length;
  *from += first * length;
  return 1;
}

static void average_fill(painter* p, const stops* s) {
  double sum[4] = {0};
  for (uint32_t i = 0; i < s->count; i++)
    for (int k = 0; k < 4; k++) sum[k] += s->list[i].color >> 8 * k & 255;
  uint32_t color = 0;
  for (int k = 0; k < 4; k++) color |= (uint32_t)(sum[k] / s->count + 0.5) << 8 * k;
  fill(p, color, 0);
}

static void paint_linear(hb_paint_funcs_t* funcs, void* data, hb_color_line_t* line, float x0, float y0, float x1, float y1, float x2, float y2,
                         void* user) {
  painter* p = data;
  stops s;
  UNUSED;
  if (is_bad(p) || !read_stops(line, &s)) return;
  matrix m = current(p);
  // The third point turns the lines of equal color; without it they stand at a right angle on the first two.
  double qx = (double)x2 - x0, qy = (double)y2 - y0, dx = (double)x1 - x0, dy = (double)y1 - y0, square = qx * qx + qy * qy;
  if (square > 1e-6) {
    double k = (qx * dx + qy * dy) / square;
    dx -= k * qx;
    dy -= k * qy;
  }
  double x[4], y[4], low = INFINITY, high = -INFINITY, from, to;
  square = dx * dx + dy * dy;
  if (s.count == 1) {
    fill(p, s.list[0].color, 0);
  } else if (square > 1e-6 && get_corners(p, m, x, y)) {
    for (int i = 0; i < 4; i++) {
      double t = ((x[i] - x0) * dx + (y[i] - y0) * dy) / square;
      low = fmin(low, t);
      high = fmax(high, t);
    }
    if (get_range(&s, low, high, &from, &to)) {
      stop_writer w = {p, from, to, COUNT(p->stops, clefw_stop), 0};
      write_range(&w, &s);
      add_gradient(p, CLEFW_GRADIENT_LINEAR, m, (double[6]){x0 + from * dx, y0 + from * dy, x0 + to * dx, y0 + to * dy, 0, 0}, 3, &w);
    } else if (s.list[s.count - 1].offset > s.list[0].offset) {
      average_fill(p, &s);
    }
  }
  hb_free_impl(s.list);
}

static void paint_radial(hb_paint_funcs_t* funcs, void* data, hb_color_line_t* line, float x0, float y0, float r0, float x1, float y1, float r1,
                         void* user) {
  painter* p = data;
  stops s;
  UNUSED;
  if (is_bad(p) || !read_stops(line, &s)) return;
  matrix m = current(p);
  double dx = (double)x1 - x0, dy = (double)y1 - y0, dr = (double)r1 - r0, x[4], y[4], low = INFINITY, high = -INFINITY, from, to;
  if ((dx || dy || dr) && get_corners(p, m, x, y)) {
    // Circle t has the center (x0 + t dx, y0 + t dy) and the radius r0 + t dr. The circles through the corners.
    double a = dx * dx + dy * dy - dr * dr;
    for (int i = 0; i < 4; i++) {
      double px = x[i] - x0, py = y[i] - y0, b = px * dx + py * dy + r0 * dr, c = px * px + py * py - (double)r0 * r0, t[2];
      if (fabs(a) < 1e-9) {
        t[0] = t[1] = b != 0 ? c / (2 * b) : 0;
      } else {
        double root = sqrt(fmax(0, b * b - a * c));
        t[0] = (b - root) / a;
        t[1] = (b + root) / a;
      }
      for (int k = 0; k < 2; k++) {
        if (r0 + t[k] * dr < 0) continue;
        low = fmin(low, t[k]);
        high = fmax(high, t[k]);
      }
    }
    // The centers may be inside the shape: then all smaller circles are too.
    double none = dr != 0 ? -r0 / dr : 0;
    if (dr > 0) low = none;
    else if (dr < 0) high = none;
    else low = fmin(low, 0), high = fmax(high, 1);
    if (get_range(&s, low, high, &from, &to)) {
      // There are no circles with a negative radius.
      int cut_start = dr > 0 && from < none, cut_end = dr < 0 && to > none;
      if (cut_start) from = none;
      if (cut_end) to = none;
      if (to > from) {
        stop_writer w = {p, from, to, COUNT(p->stops, clefw_stop), 0};
        write_range(&w, &s);
        add_gradient(p, CLEFW_GRADIENT_RADIAL, m,
                     (double[6]){x0 + from * dx, y0 + from * dy, fmax(0, r0 + from * dr), x0 + to * dx, y0 + to * dy, fmax(0, r0 + to * dr)}, 3, &w);
      } else {
        fill(p, cut_start ? s.list[s.count - 1].color : s.list[0].color, 0);
      }
    } else if (s.list[s.count - 1].offset > s.list[0].offset) {
      average_fill(p, &s);
    }
  }
  hb_free_impl(s.list);
}

// Angles come in radians, counterclockwise with y up. The record wants them clockwise from 0 to 360, so everything is written backwards for
// the whole circle.
static void paint_sweep(hb_paint_funcs_t* funcs, void* data, hb_color_line_t* line, float x0, float y0, float start, float end, void* user) {
  painter* p = data;
  stops s;
  UNUSED;
  if (is_bad(p) || !read_stops(line, &s)) return;
  double turn = ((double)end - start) / (2 * PI), begin = start / (2 * PI);  // t = (angle - begin) / turn, with angles from 0 to 1
  int is_line = s.list[s.count - 1].offset > s.list[0].offset && turn != 0;
  matrix m = multiply(current(p), (matrix){1, 0, 0, -1, 0, 0});
  double geometry[6] = {x0, -(double)y0, 0, 360, 0, 0};
  uint32_t first = COUNT(p->stops, clefw_stop);
  if (s.count == 1) {
    fill(p, s.list[0].color, 0);
  } else if (!is_line) {
    if (s.extend == HB_PAINT_EXTEND_PAD) {
      // The first color before the edge and the last one behind it.
      double edge = 1 - (begin + (turn != 0 ? s.list[0].offset * turn : 0));
      uint32_t before = s.list[turn < 0 ? s.count - 1 : 0].color, after = s.list[turn < 0 ? 0 : s.count - 1].color;
      stop_writer w = {p, 0, 1, first, 0};
      write_stop(&w, 0, after);
      write_stop(&w, edge, after);
      write_stop(&w, edge, before);
      write_stop(&w, 1, before);
      add_gradient(p, CLEFW_GRADIENT_SWEEP, m, geometry, 3, &w);
    }
  } else {
    double t0 = (0 - begin) / turn, t1 = (1 - begin) / turn, length = (double)s.list[s.count - 1].offset - s.list[0].offset;
    if (s.extend != HB_PAINT_EXTEND_PAD && !(fabs(t1 - t0) / length * (s.count + 2) <= MAX_STOPS)) {
      average_fill(p, &s);
    } else {
      // From the angle 0 on, so t may fall.
      stop_writer w = {p, fmin(t0, t1), fmax(t0, t1), first, 0};
      write_range(&w, &s);
      // Clockwise angles run against those of the font.
      if (turn > 0 && !is_bad(p)) {
        clefw_stop* list = AT(p->stops, clefw_stop, first);
        for (uint32_t i = 0, k = w.count - 1; i < k; i++, k--) {
          clefw_stop swapped = list[i];
          list[i] = list[k];
          list[k] = swapped;
        }
        for (uint32_t i = 0; i < w.count; i++) list[i].offset = 1 - list[i].offset;
      }
      add_gradient(p, CLEFW_GRADIENT_SWEEP, m, geometry, 3, &w);
    }
  }
  hb_free_impl(s.list);
}

// Pictures come from another function, and SVG is not drawn.
static hb_bool_t paint_image(hb_paint_funcs_t* funcs, void* data, hb_blob_t* image, unsigned width, unsigned height, hb_tag_t format, float slant,
                             hb_glyph_extents_t* extents, void* user) {
  UNUSED;
  (void)data, (void)image, (void)width, (void)height, (void)format, (void)slant, (void)extents;
  return 0;
}

int clef_paint_prepare(void) {
  g_draw = hb_draw_funcs_create();
  g_paint = hb_paint_funcs_create();
  if (clef_out_of_memory()) return 0;
  hb_draw_funcs_set_move_to_func(g_draw, draw_move, NULL, NULL);
  hb_draw_funcs_set_line_to_func(g_draw, draw_line, NULL, NULL);
  hb_draw_funcs_set_quadratic_to_func(g_draw, draw_quadratic, NULL, NULL);
  hb_draw_funcs_set_cubic_to_func(g_draw, draw_cubic, NULL, NULL);
  hb_draw_funcs_set_close_path_func(g_draw, draw_close, NULL, NULL);
  hb_draw_funcs_make_immutable(g_draw);
  hb_paint_funcs_set_push_transform_func(g_paint, push_transform, NULL, NULL);
  hb_paint_funcs_set_pop_transform_func(g_paint, pop_transform, NULL, NULL);
  hb_paint_funcs_set_push_clip_glyph_func(g_paint, push_clip_glyph, NULL, NULL);
  hb_paint_funcs_set_push_clip_rectangle_func(g_paint, push_clip_rectangle, NULL, NULL);
  hb_paint_funcs_set_pop_clip_func(g_paint, pop_clip, NULL, NULL);
  hb_paint_funcs_set_color_func(g_paint, paint_color, NULL, NULL);
  hb_paint_funcs_set_image_func(g_paint, paint_image, NULL, NULL);
  hb_paint_funcs_set_linear_gradient_func(g_paint, paint_linear, NULL, NULL);
  hb_paint_funcs_set_radial_gradient_func(g_paint, paint_radial, NULL, NULL);
  hb_paint_funcs_set_sweep_gradient_func(g_paint, paint_sweep, NULL, NULL);
  hb_paint_funcs_set_push_group_func(g_paint, push_group, NULL, NULL);
  hb_paint_funcs_set_pop_group_func(g_paint, pop_group, NULL, NULL);
  hb_paint_funcs_make_immutable(g_paint);
  return !clef_out_of_memory();
}

void clef_paint_unprepare(void) {
  hb_draw_funcs_destroy(g_draw);
  hb_paint_funcs_destroy(g_paint);
  g_draw = NULL;
  g_paint = NULL;
}

// ---- Records -----------------------------------------------------------------------------------------------------------

typedef struct {
  painter* p;
  clef_bytes out;
  uint32_t gradients;  // written so far, with those that were in the page before
  int too_deep;
} writer;

static void put_record(writer* w, uint32_t op, const void* body, size_t length, size_t more) {
  clefw_record r = {op, (uint32_t)(length + more)};
  clef_bytes_put(&w->out, &r, sizeof r);
  clef_bytes_put(&w->out, body, length);
}

static size_t path_size(uint32_t verbs, uint32_t numbers) { return ((verbs + 3) & ~(size_t)3) + 4 * (size_t)numbers; }

static void put_path(writer* w, const clip* c) {
  clef_bytes_put(&w->out, w->p->paths.verbs.data + c->verbs, c->verb_count);
  clef_bytes_put(&w->out, "\0\0\0", (0u - c->verb_count) & 3);
  clef_bytes_put(&w->out, AT(w->p->paths.numbers, float, c->numbers), 4 * (size_t)c->number_count);
}

static void put_clip(writer* w, uint32_t i) {
  const clip* c = AT(w->p->clips, clip, i);
  clefw_op_clip body = {0, c->verb_count, c->number_count};
  put_record(w, CLEFW_OP_CLIP, &body, sizeof body, path_size(c->verb_count, c->number_count));
  put_path(w, c);
}

// Outermost first. Returns how many there are, and only counts without `write`.
static uint32_t put_clips(writer* w, uint32_t i, int write) {
  uint32_t chain[MAX_DEPTH * 2], count = 0;
  for (; i != NONE; i = AT(w->p->clips, clip, i)->parent) {
    if (AT(w->p->clips, clip, i)->implied) continue;
    if (count == sizeof chain / sizeof *chain) {
      w->too_deep = 1;
      return 0;
    }
    chain[count++] = i;
  }
  for (uint32_t k = count; write && k-- > 0;) put_clip(w, chain[k]);
  return count;
}

// `silhouette`: everything in black, only the alpha counts.
static void put_item(writer* w, const item* i, int silhouette) {
  clefw_op_path body = {.paint = {silhouette ? i->color & 0xFF000000 : i->color, 0, silhouette ? CLEFW_BLEND_NORMAL : i->blend},
                        .flags = CLEFW_PAINT_FILL, .miter_limit = 4};
  if (i->gradient) {
    const gradient* g = AT(w->p->gradients, gradient, i->gradient - 1);
    put_record(w, CLEFW_OP_GRADIENT, &g->header, sizeof g->header, g->header.stop_count * sizeof(clefw_stop));
    for (uint32_t k = 0; k < g->header.stop_count; k++) {
      clefw_stop s = *AT(w->p->stops, clefw_stop, g->stops + k);
      // The offsets must go from 0 to 1.
      if (k == 0) s.offset = 0;
      if (k == g->header.stop_count - 1) s.offset = 1;
      if (silhouette) s.color &= 0xFF000000;
      clef_bytes_put(&w->out, &s, sizeof s);
    }
    body.paint.gradient = ++w->gradients;
  }
  const clip* shape = AT(w->p->clips, clip, i->shape);
  body.verb_count = shape->verb_count;
  body.number_count = shape->number_count;
  put_record(w, CLEFW_OP_PATH, &body, sizeof body, path_size(shape->verb_count, shape->number_count));
  put_path(w, shape);
}

static void put_layer(writer* w, uint32_t alpha, uint32_t blend) {
  clefw_op_layer body = {0, 0, 0, 0, alpha, blend, CLEFW_LAYER_ISOLATED};
  put_record(w, CLEFW_OP_LAYER, &body, sizeof body, 0);
}

// A box around everything, in white.
static void put_background(writer* w) {
  const outline* o = &w->p->paths;
  float x0 = floorf(o->x_min) - 1, y0 = floorf(o->y_min) - 1, x1 = ceilf(o->x_max) + 1, y1 = ceilf(o->y_max) + 1;
  clefw_op_rect body = {x0, y0, x1 - x0, y1 - y0, 0xFFFFFFFF};
  put_record(w, CLEFW_OP_RECT, &body, sizeof body, 0);
}

static void put_list(writer* w, list l, int silhouette, int depth) {
  uint32_t open = NONE, at = l.first;  // open: the clip that is in force
  if (depth > MAX_DEPTH) w->too_deep = 1;
  for (uint32_t n = 0; n < l.count && !w->out.failed && !w->too_deep; n++) {
    cell c = *AT(w->p->cells, cell, at);
    const item* i = AT(w->p->items, item, c.item);
    at = c.next;
    uint32_t wanted = i->kind == ITEM_PATH ? AT(w->p->clips, clip, i->shape)->parent : NONE;
    if (wanted != NONE && !put_clips(w, wanted, 0)) wanted = NONE;
    if (wanted != open) {
      if (open != NONE) put_record(w, CLEFW_OP_RESTORE, NULL, 0, 0);
      if (wanted != NONE) {
        put_record(w, CLEFW_OP_SAVE, NULL, 0, 0);
        put_clips(w, wanted, 1);
      }
      open = wanted;
    }
    if (i->kind == ITEM_PATH) {
      put_item(w, i, silhouette);
      continue;
    }
    put_layer(w, 255, silhouette ? CLEFW_BLEND_NORMAL : i->blend);
    put_list(w, i->content, silhouette, depth + 1);
    if (i->mask_kind != MASK_NONE) {
      clefw_op_layer_mask mask = {i->mask_kind == MASK_OUTSIDE};
      put_record(w, CLEFW_OP_LAYER_MASK, &mask, sizeof mask, 0);
      if (i->mask_kind == MASK_OUTSIDE) put_background(w);
      put_list(w, i->mask, i->mask_kind == MASK_OUTSIDE || silhouette, depth + 1);
    }
    put_record(w, CLEFW_OP_LAYER_END, NULL, 0, 0);
  }
  if (open != NONE) put_record(w, CLEFW_OP_RESTORE, NULL, 0, 0);
}

static int has_colr(hb_face_t* face, uint32_t glyph) {
  return hb_ot_color_glyph_has_paint(face, glyph) || hb_ot_color_glyph_get_layers(face, glyph, 0, NULL, NULL) != 0;
}

// Null when there is none.
static hb_blob_t* get_picture(hb_font_t* font, uint32_t glyph) {
  hb_blob_t* blob = hb_ot_color_glyph_reference_png(font, glyph);
  if (hb_blob_get_length(blob)) return blob;
  hb_blob_destroy(blob);
  return NULL;
}

int32_t clefw_face_has_color(clefw_handle number, const uint32_t* glyphs, uint32_t count, uint8_t* has_color) {
  if (count && has_color) memset(has_color, 0, count);
  if (count && (!glyphs || !has_color)) return clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  int32_t status;
  clef_face* face = table_enter(KIND_FACE, number, &status);
  if (!face) return status;
  clef_begin(face);
  int layers = hb_ot_color_has_layers(face->face) || hb_ot_color_has_paint(face->face), pictures = hb_ot_color_has_png(face->face);
  for (uint32_t i = 0; i < count && (layers || pictures); i++) {
    if (glyphs[i] >= face->glyph_count) continue;
    has_color[i] = layers && has_colr(face->face, glyphs[i]);
    if (!has_color[i] && pictures) {
      hb_blob_t* blob = get_picture(face->units, glyphs[i]);
      has_color[i] = blob != NULL;
      hb_blob_destroy(blob);
    }
  }
  status = clef_end();
  table_leave(face->slot);
  if (status != CLEFW_OK && count) memset(has_color, 0, count);
  return status;
}

static int32_t paint_layers(clef_face* face, uint32_t glyph, uint32_t foreground, uint32_t gradients, clef_bytes* out) {
  painter p;
  memset(&p, 0, sizeof p);
  outline_begin(&p.paths, MAX_WORK);
  p.clips.limit = p.items.limit = p.cells.limit = p.gradients.limit = p.stops.limit = MAX_WORK;
  p.transforms.limit = p.groups.limit = 1 << 16;
  p.clip = NONE;
  hb_blob_t* colr = hb_face_reference_table(face->face, HB_TAG('C', 'O', 'L', 'R'));
  unsigned length;
  const uint8_t* data = (const uint8_t*)hb_blob_get_data(colr, &length);
  // Version 1 has the offset of a list of boxes at 22.
  p.has_clip_list = length >= 26 && (data[0] || data[1]) && (data[22] || data[23] || data[24] || data[25]);
  hb_blob_destroy(colr);
  matrix m = em_matrix(face);
  group page = {{0, 0}, 0, 0};
  clef_bytes_put(&p.transforms, &m, sizeof m);
  clef_bytes_put(&p.groups, &page, sizeof page);
  // The alpha of the foreground is for the glyph as a whole.
  hb_font_paint_glyph(face->units, glyph, g_paint, &p, 0,
                      HB_COLOR(foreground >> 16 & 255, foreground >> 8 & 255, foreground & 255, 255));
  writer w = {.p = &p, .gradients = gradients};
  w.out.limit = MAX_RECORDS;
  uint32_t alpha = foreground >> 24;
  if (!is_bad(&p)) {
    page = *top(&p);
    if (page.items.count == 1 && alpha != 255 && AT(p.items, item, AT(p.cells, cell, page.items.first)->item)->kind == ITEM_PATH) {
      item* only = AT(p.items, item, AT(p.cells, cell, page.items.first)->item);
      only->color = (only->color & 0xFFFFFF) | ((only->color >> 24) * alpha + 127) / 255 << 24;
      only->blend = CLEFW_BLEND_NORMAL;
      page.has_blend = 0;
      if (alpha) alpha = 255;
    }
    if (page.items.count && alpha) {
      int layer = page.has_blend || alpha != 255;
      if (layer) put_layer(&w, alpha, CLEFW_BLEND_NORMAL);
      put_list(&w, page.items, 0, layer);
      if (layer) put_record(&w, CLEFW_OP_LAYER_END, NULL, 0, 0);
    }
  }
  int bad = is_bad(&p) || w.too_deep || w.out.failed;
  hb_free_impl(p.paths.verbs.data);
  hb_free_impl(p.paths.numbers.data);
  hb_free_impl(p.clips.data);
  hb_free_impl(p.items.data);
  hb_free_impl(p.cells.data);
  hb_free_impl(p.gradients.data);
  hb_free_impl(p.stops.data);
  hb_free_impl(p.transforms.data);
  hb_free_impl(p.groups.data);
  *out = w.out;
  return bad && !clef_out_of_memory() ? clef_fail(CLEFW_ERR_FORMAT, "The colors of the glyph are too complex.") : CLEFW_OK;
}

int32_t clefw_face_paint(clefw_handle number, clefw_handle buffer_number, uint32_t glyph, uint32_t foreground, uint32_t gradients,
                         clefw_painting* result) {
  if (!result) return clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  memset(result, 0, sizeof *result);
  clef_face* face;
  clef_buffer* buffer;
  int32_t status = enter(number, buffer_number, glyph, &face, &buffer);
  if (status != CLEFW_OK) return status;
  clef_bytes out = {NULL, 0, 0, 0, 0};
  if (has_colr(face->face, glyph)) {
    status = paint_layers(face, glyph, foreground, gradients, &out);
  } else if ((buffer->image = get_picture(face->units, glyph)) != NULL) {
    hb_glyph_extents_t e;
    double scale = 1.0 / face->sfnt.units_per_em;
    if (hb_font_get_glyph_extents(face->units, glyph, &e) && e.width > 0 && e.height < 0) {
      int32_t x, y;
      clef_sfnt_picture_origin(face->file, &face->sfnt, glyph, &x, &y);
      writer w = {0};
      w.out.limit = MAX_RECORDS;
      clefw_op_image_blend body = {0, (float)(((double)e.x_bearing + x) * scale), (float)(-((double)e.y_bearing + y) * scale), (float)(e.width * scale),
                                   (float)(-e.height * scale), foreground >> 24, CLEFW_BLEND_NORMAL};
      put_record(&w, CLEFW_OP_IMAGE_BLEND, &body, sizeof body, 0);
      out = w.out;
    }
  }
  buffer->data = out.data;
  clefw_painting found = {out.data, NULL, (uint32_t)out.length, 0};
  if (buffer->image && out.length) {
    unsigned length;
    found.image = (const uint8_t*)hb_blob_get_data(buffer->image, &length);
    found.image_length = length;
  }
  status = leave(buffer, status);
  if (status == CLEFW_OK && out.length) *result = found;
  return status;
}
