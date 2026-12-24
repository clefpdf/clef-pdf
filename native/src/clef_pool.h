// Helpers implemented by imaging/native/clef_imaging.c on top of the direct Stave cwi_*/cwt_* exports.
#ifndef CLEF_POOL_H
#define CLEF_POOL_H

#include <stdint.h>

// Fills `out` with the first bytes of a zlib stream, for a table of a WOFF font. A status as in clef_imaging.h, without a text.
int32_t clef_inflate(const uint8_t* data, uint32_t length, uint8_t* out, uint32_t out_length);

// clefi_resize for rows that lie `stride` bytes apart.
int32_t clef_resize(const uint8_t* rgba, uint32_t width, uint32_t height, uint32_t stride, uint32_t filter, uint8_t* out, uint32_t new_width, uint32_t new_height);

// How many bytes of an image file to copy for its header, when `seen` were too few, at first 0. Less than all only of a JPEG file with its end marker at the end:
// nothing else after the header matters.
uint32_t clef_window(const uint8_t* data, uint32_t length, uint32_t seen);

// cwt_split of engine/src/text.stv for a text that is not empty. `runs`: room for two values for each unit. A status with a text.
int32_t clef_split(const uint16_t* text, uint32_t length, uint32_t direction, int by_script, void* runs, uint32_t* count, uint32_t* level);

#endif
