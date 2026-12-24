// HarfBuzz as one object file, with the settings of this library. harfbuzz-subset.cc contains the shaper as well, so
// harfbuzz.cc must not be compiled next to it.
#define HB_CUSTOM_MALLOC 1  // hb_*_impl are in clef_font.c, which must notice failed allocations
#define HB_NO_GETENV 1      // ignore HB_OPTIONS and HB_SHAPER_LIST
#define HB_NO_ATEXIT 1      // a .NET background thread may still be shaping while the process exits
#define HB_NO_MMAP 1
#define HB_NO_OPEN 1        // no file access
#ifndef _WIN32
#define HAVE_PTHREAD 1      // instead of std::mutex, which needs the C++ runtime
#endif
// HAVE_NEWLOCALE and HAVE_USELOCALE stay undefined: then the default language does not depend on the process locale. HarfBuzzSharp
// 7.3.0 does not import setlocale either.

// Rotated and slanted parts of colored glyphs. Every C library rounds these differently, and the same document must give the same
// file on every platform. The error is far below that of a float; the argument is at most a few turns.
#include <math.h>
static inline float clef_sine(double x, int quarter) {
  double turns = x * 0.63661977236758134308;  // 2 / pi
  if (!(turns > -1e6 && turns < 1e6)) return 0;
  int k = (int)(turns < 0 ? turns - 0.5 : turns + 0.5);
  double r = (turns - k) * 1.57079632679489661923, q = r * r;
  k += quarter;
  double even = 1 - q / 2 * (1 - q / 12 * (1 - q / 30 * (1 - q / 56 * (1 - q / 90 * (1 - q / 132)))));
  double odd = r * (1 - q / 6 * (1 - q / 20 * (1 - q / 42 * (1 - q / 72 * (1 - q / 110 * (1 - q / 156))))));
  double value = k & 1 ? even : odd;
  return (float)(k & 2 ? -value : value);
}
static inline float clef_sinf(float x) { return clef_sine(x, 0); }
static inline float clef_cosf(float x) { return clef_sine(x, 1); }
static inline float clef_tanf(float x) { return clef_sine(x, 0) / clef_sine(x, 1); }
#define sinf clef_sinf
#define cosf clef_cosf
#define tanf clef_tanf

// A color of COLR version 1 multiplies its alpha by a number of the font. HarfBuzz 7.3.0 makes an integer of the result as it is, which
// is undefined below 0 and gives another alpha above 255. As COLR says, the number counts as at least 0 and at most 1.
#include "hb.h"
static inline uint32_t clef_channel(float x) { return x > 0 ? x < 255 ? (uint32_t)x : 255 : 0; }
static inline uint32_t clef_channel(uint32_t x) { return x; }
static inline uint32_t clef_channel(int x) { return (uint32_t)x; }
#undef HB_COLOR
#define HB_COLOR(b, g, r, a) ((hb_color_t)HB_TAG((b), (g), (r), clef_channel(a)))

#include "harfbuzz-subset.cc"

#include "clef_plans.h"

// As hb_shape_full of HarfBuzz 7.3.0, without its test of the result, and with a plan that this buffer has used before if there is one. A plan
// has no reference to its face.
extern "C" hb_bool_t clef_hb_shape(hb_font_t* font, hb_buffer_t* buffer, const hb_feature_t* features, unsigned count, clef_plans* plans) {
  if (unlikely(!buffer->len)) return true;
  buffer->enter();
  hb_shape_plan_t* plan = nullptr;
  bool own = false;
  hb_shape_plan_key_t key;
  // The key borrows the features.
  if (key.init(false, font->face, &buffer->props, features, count, font->coords, font->num_coords, nullptr))
    for (unsigned i = 0; i < CLEF_PLANS && !plan; i++)
      if (plans->plan[i] && plans->plan[i]->key.equal(&key)) plan = plans->plan[i];
  if (!plan) {
    plan = hb_shape_plan_create_cached2(font->face, &buffer->props, features, count, font->coords, font->num_coords, nullptr);
    own = !hb_object_is_valid(plan) || clef_out_of_memory();
    if (!own) {
      unsigned at = plans->next++ % CLEF_PLANS;
      hb_shape_plan_destroy(plans->plan[at]);
      plans->plan[at] = plan;
    }
  }
  hb_bool_t shaped = hb_shape_plan_execute(plan, font, buffer, features, count);
  if (buffer->max_ops <= 0) buffer->shaping_failed = true;
  if (own) hb_shape_plan_destroy(plan);
  buffer->leave();
  return shaped;
}

// Creates HarfBuzz's shared tables of callbacks. If memory runs out it would keep an empty one for good, so undo and let the caller
// try again later. Must not run twice at the same time, nor next to other HarfBuzz calls.
extern "C" HB_INTERNAL void clef_hb_prepare(void);
extern "C" HB_INTERNAL void clef_hb_unprepare(void);

extern "C" void clef_hb_prepare(void) {
  (void)static_ot_funcs.get_unconst();
  (void)static_ucd_funcs.get_unconst();
  (void)static_draw_extents_funcs.get_unconst();
  (void)static_paint_extents_funcs.get_unconst();
}

extern "C" void clef_hb_unprepare(void) {
  static_paint_extents_funcs.free_instance();
  static_draw_extents_funcs.free_instance();
  static_ucd_funcs.free_instance();
  static_ot_funcs.free_instance();
}
