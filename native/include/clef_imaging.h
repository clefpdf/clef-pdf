// Images: files to pixels, pixels to JPEG and PNG, and work on every pixel. Part of clef_writer; docs/ABI.md has the general rules.
//
// - Every int32_t result is a status with the values of clef_writer.h. On failure, out parameters are 0 or null, and buffers of the
//   caller are not touched, unless a function says otherwise.
// - The calls share nothing that a caller could see, and may run on any number of threads at once. clefw_init is not needed before
//   them: every call checks the CPU.
// - Input memory is only read during the call. A null pointer is allowed where the length is 0. Pixels come from and go to buffers
//   of the caller; only clefi_make_* return memory of the library, as a view into an object that lives until clefw_close(result).
// - clefw_last_error has the text of a failure.
// - Pixels are rows from top to bottom without gaps, bytes R, G, B, A, alpha not premultiplied, unless a function says otherwise.
//   Input and output buffers may be the same one or not overlap at all.
//
// Memory. Imaging calls run directly on the compiled native Stave library (no pooled engine instances). Encoded output files from
// clefi_make_* stay in a buffer slot until the caller closes the returned result handle. clefi_trim is retained as a no-op for ABI v1.
#ifndef CLEF_IMAGING_H
#define CLEF_IMAGING_H

#include <stdint.h>

#include "clef_writer.h"

#ifndef CLEFI_API
#define CLEFI_API
#endif

#ifdef __cplusplus
extern "C" {
#endif

enum {
  CLEFI_OK = 0,
  CLEFI_ERR_TRAP = 1,      // a bug in the library; the process and later calls are not affected
  CLEFI_ERR_ARGUMENT = 4,  // null pointer, a side that is 0, a buffer that is too small, an unknown constant, not a number
  CLEFI_ERR_MEMORY = 5,    // the OS refused memory, or the image needs more than 2 GiB
  CLEFI_ERR_CPU = 6,       // x64 without SSE4.2
  CLEFI_ERR_FORMAT = 7,    // not an image of a known format, or damaged so that no pixel can be read
  CLEFI_ERR_LIMIT = 11     // more than 2^28 pixels, or for JPEG output a side above 65500
};

// No-op in direct native builds (retained for ABI v1 compatibility). Safe from any thread.
CLEFI_API void clefi_trim(void);

// ---- Files --------------------------------------------------------------------------------------------------------------

enum {
  CLEFI_JPEG = 0,
  CLEFI_PNG = 1,
  CLEFI_GIF = 2,
  CLEFI_BMP = 3,
  CLEFI_ICO = 4,  // and CUR
  CLEFI_WEBP = 5,
  CLEFI_WBMP = 6
};

enum {
  CLEFI_HAS_ALPHA = 1,   // an alpha channel, a transparent color or a mask; all pixels may still be opaque
  CLEFI_EMBEDDABLE = 2,  // clefw_image_add can put the file into a PDF as it is
  CLEFI_MULTISCAN = 4,   // a progressive JPEG, or one with a scan per channel: clefw_render leaves it blank
  CLEFI_CUT = 8          // a JPEG without an end marker, so probably cut off: clefw_render leaves it blank too
};

typedef struct {
  uint32_t format;
  uint32_t stored_width, stored_height;  // before the orientation is applied
  uint32_t orientation;                  // 1 to 8 as in EXIF; from 5 on, width and height change places
  uint32_t channels;                     // without alpha: 1 gray, 3 RGB or palette, 4 CMYK
  uint32_t flags;
} clefi_info;

// Reads the header only, as strictly as libpng and libjpeg, and of most JPEG files only the first 64 KiB. CLEFI_ERR_FORMAT when clefi_decode would not know the format.
CLEFI_API int32_t clefi_read_info(const uint8_t* data, uint32_t length, clefi_info* info);

enum { CLEFI_AS_STORED = 1 };  // for clefi_decode: do not apply the orientation

// The image upright, as displayed. `capacity` is the size of `rgba` in bytes, at least 4 * stored_width * stored_height. The first
// frame of an animation, the largest image of an ICO. The color profile of a CMYK JPEG is applied; other profiles and gamma are
// ignored. A file that ends too early gives what could be read, and 0 in all four bytes of the other pixels.
CLEFI_API int32_t clefi_decode(const uint8_t* data, uint32_t length, uint32_t flags, uint8_t* rgba, uint64_t capacity, uint32_t* width,
                               uint32_t* height);

// A JPEG or PNG file with only what its pixels need: no resolution, color profile or text. JFIF stays, with 96 dpi. CLEFI_ERR_FORMAT for
// other formats, and for a file that is cut off before its pixels.
CLEFI_API int32_t clefi_make_clean(const uint8_t* data, uint32_t length, clefw_handle* result, const uint8_t** file, uint32_t* file_length);

// Baseline JPEG in YCbCr 4:2:0, quality 0 to 100 on libjpeg's scale, more counts as 100. Rows are `stride` bytes apart; alpha is ignored.
CLEFI_API int32_t clefi_make_jpeg(const uint8_t* rgba, uint32_t width, uint32_t height, uint32_t stride, uint32_t quality, clefw_handle* result,
                                  const uint8_t** jpeg, uint32_t* length);

// PNG with 8 bits per channel, without an alpha channel when every pixel is opaque. Rows are `stride` bytes apart.
CLEFI_API int32_t clefi_make_png(const uint8_t* rgba, uint32_t width, uint32_t height, uint32_t stride, clefw_handle* result, const uint8_t** png,
                                 uint32_t* length);

// ---- Pixels -------------------------------------------------------------------------------------------------------------

// 1 when every alpha is 255. 0 for a null pointer.
CLEFI_API uint32_t clefi_is_opaque(const uint8_t* rgba, uint64_t pixels);

enum {
  CLEFI_NEAREST = 0,  // repeats or leaves out pixels
  CLEFI_LINEAR = 1,   // a triangle; when the image shrinks, all old pixels count
  CLEFI_CUBIC = 2     // Mitchell and Netravali, likewise
};

// Another size: `out` gets 4 * new_width * new_height bytes. Colors of transparent pixels do not count.
// The same size gives a copy. The input is worked on in parts, so an image of any size needs little more memory than its two buffers.
// When a later part fails for lack of memory, `out` has been written in part. `out` must not be the input.
CLEFI_API int32_t clefi_resize(const uint8_t* rgba, uint32_t width, uint32_t height, uint32_t filter, uint8_t* out, uint32_t new_width,
                               uint32_t new_height);

// A Gaussian blur; sigma is in pixels, and 0.03 or less leaves that direction as it is. What is outside of the image counts as
// transparent. Pixels that are still transparent afterwards get the color of their neighbors.
CLEFI_API int32_t clefi_blur(const uint8_t* rgba, uint32_t width, uint32_t height, double sigma_x, double sigma_y, uint8_t* out);

// What clefi_shadow does with the blurred alpha.
enum {
  CLEFI_SHADOW_NORMAL = 0,
  CLEFI_SHADOW_SOLID = 1,  // opaque where the image is
  CLEFI_SHADOW_OUTER = 2,  // nothing where the image is
  CLEFI_SHADOW_INNER = 3   // only where the image is
};

// The blurred alpha of the image in one color, r | g << 8 | b << 16; the highest byte is ignored. Transparent pixels have that color
// too.
CLEFI_API int32_t clefi_shadow(const uint8_t* rgba, uint32_t width, uint32_t height, double sigma_x, double sigma_y, uint32_t style,
                               uint32_t color, uint8_t* out);

// Kinds of pixels, to be combined. 0 is R, G, B, A, not premultiplied.
enum {
  CLEFI_BGRA = 1,           // B, G, R, A
  CLEFI_PREMULTIPLIED = 2,  // colors times alpha, rounded as in Skia
  CLEFI_OPAQUE = 4,         // reading: the fourth byte is ignored and becomes 255. Writing: the same as CLEFI_PREMULTIPLIED
  CLEFI_FILL = 8            // writing: transparent pixels get the average color of the visible ones next to them
};

// From one kind to another. Rows of the source are `stride` bytes apart, those of `out` have no gaps. Any number of pixels. When a
// later part fails for lack of memory, `out` has been written in part.
CLEFI_API int32_t clefi_convert(const uint8_t* pixels, uint32_t width, uint32_t height, uint64_t stride, uint32_t kind, uint32_t wanted,
                                uint8_t* out);

// Mixes one pixel, its four bytes in memory order from the lowest on, into `pixels` in place: byte = pixel * m + byte * (1 - m), where m
// is the alpha of the same pixel in `mask`. A null mask replaces all. Any kind and number of pixels; a failure as in clefi_convert.
CLEFI_API int32_t clefi_cover(uint8_t* pixels, uint64_t count, uint32_t pixel, const uint8_t* mask);

// Two pictures of one place, both put on a background, r | g << 8 | b << 16: pixels of `after` that are the same in `before` become
// transparent, all others opaque. Any number of pixels.
CLEFI_API int32_t clefi_keep_changes(const uint8_t* before, uint8_t* after, uint64_t count, uint32_t background);

// Every pixel becomes black, as opaque as it was light on a black background. Any number of pixels.
CLEFI_API int32_t clefi_light_to_alpha(uint8_t* pixels, uint64_t count);

// How something goes on beyond its edges.
enum { CLEFI_CLAMP = 0, CLEFI_REPEAT = 1, CLEFI_MIRROR = 2, CLEFI_DECAL = 3 };  // decal: with nothing

// new_width * new_height pixels of the endless pattern of an image. The first is that at (left, top) in pixels of the image, the next
// ones are `step` further to the right and down.
CLEFI_API int32_t clefi_tile(const uint8_t* rgba, uint32_t width, uint32_t height, uint32_t tile_x, uint32_t tile_y, int64_t left, int64_t top,
                             uint32_t step, uint8_t* out, uint32_t new_width, uint32_t new_height);

enum { CLEFI_LINEAR_GRADIENT = 0, CLEFI_RADIAL = 1, CLEFI_SWEEP = 2 };

typedef struct {
  uint32_t kind;
  uint32_t tile;
  double matrix[6];    // from pixels to the coordinates of the gradient: x' = m0 x + m2 y + m4, y' = m1 x + m3 y + m5
  double geometry[6];  // linear and radial: x, y and radius of the start, then of the end; sweep: x, y, 0, first and last angle in degrees, 0
} clefi_gradient_info;

typedef struct {
  float offset;    // from 0 to 1, never falling
  uint32_t color;  // r | g << 8 | b << 16 | a << 24, not premultiplied
} clefi_stop;

// The color of a gradient in the middle of each pixel; transparent where no part of it is. For the gradients that a page stream cannot
// describe. At least two stops, the first at 0 and the last at 1.
CLEFI_API int32_t clefi_gradient(const clefi_gradient_info* gradient, const clefi_stop* stops, uint32_t stop_count, uint8_t* out, uint32_t width,
                                 uint32_t height);

// ---- Old names ----------------------------------------------------------------------------------------------------------

// As clefi_make_*, but the caller frees the memory with clefi_free.
CLEFI_API int32_t clefi_clean(const uint8_t* data, uint32_t length, uint8_t** file, uint32_t* file_length);
CLEFI_API int32_t clefi_encode_jpeg(const uint8_t* rgba, uint32_t width, uint32_t height, uint32_t stride, uint32_t quality,
                                    uint8_t** jpeg, uint32_t* length);
CLEFI_API int32_t clefi_encode_png(const uint8_t* rgba, uint32_t width, uint32_t height, uint32_t stride, uint8_t** png,
                                   uint32_t* length);
CLEFI_API void clefi_free(uint8_t* data);
CLEFI_API uint32_t clefi_error(uint8_t* utf8, uint32_t capacity);  // clefw_last_error

#ifdef __cplusplus
}
#endif

#endif
