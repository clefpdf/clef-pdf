// Between clef_font.c and clef_harfbuzz.cc, so in C and C++.
#ifndef CLEF_PLANS_H
#define CLEF_PLANS_H

#include <stdint.h>

#include "hb.h"

#ifdef __cplusplus
extern "C" {
#endif

// How to shape a kind of text with a font. HarfBuzz keeps the plans of a face in a list and counts who uses them, which slows down threads
// that share a font. A buffer remembers the last ones of each face that it holds, so it does not ask.
#define CLEF_PLANS 4
typedef struct {
  hb_shape_plan_t* plan[CLEF_PLANS];  // null for an empty place
  unsigned next;
} clef_plans;

// hb_shape_full with these plans, which are of no other font.
hb_bool_t clef_hb_shape(hb_font_t* font, hb_buffer_t* buffer, const hb_feature_t* features, unsigned count, clef_plans* plans);

int clef_out_of_memory(void);  // since clef_begin

#ifdef __cplusplus
}
#endif

#endif
