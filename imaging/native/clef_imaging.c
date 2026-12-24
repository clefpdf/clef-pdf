// The C ABI of native/include/clef_imaging.h on top of the stateless cwi_* exports of imaging/src/abi.stv.
// Compiled for plain x86_64 on x64 targets so every entry point can verify CPU support before running engine code.
#include "clef_host.h"
#include "clef_pool.h"
#include "clef_table.h"
#define CLEFI_API RT_EXPORT
#include "clef_imaging.h"

#include <math.h>
#include <stdlib.h>
#include <string.h>

static int32_t fail(int32_t status) {
  const char* text;
  switch (status) {
    case CLEFI_ERR_ARGUMENT: text = "a pointer is null, a side is 0, or a buffer is too small"; break;
    case CLEFI_ERR_MEMORY: text = "not enough memory"; break;
    case CLEFI_ERR_CPU: text = "clef_writer needs a CPU with SSE4.2 and POPCNT"; break;
    case CLEFI_ERR_FORMAT: text = "the file is not an image of a known format, or it is damaged"; break;
    case CLEFI_ERR_LIMIT: text = "the image is too large"; break;
    default: text = "the image decoder failed"; break;
  }
  return clef_fail(status, text);
}

static int32_t finish_call(const clef_call_frame* frame, int32_t status) {
  if (clef_host_panicked()) {
    int oom = clef_host_panic_is_oom();
    uint32_t len = 0;
    const char* msg = clef_host_panic_msg(&len);
    int32_t res = oom ? CLEFI_ERR_MEMORY : CLEFI_ERR_TRAP;
    if (oom) fail(res);
    else clef_fail_bytes(res, msg, len);
    clef_host_leave(frame);
    return res;
  }
  clef_host_leave(frame);
  return status == CLEFI_OK ? status : fail(status);
}

CLEFI_API void clefi_trim(void) {
  // No pooled engine instances exist with the direct native Stave library build.
}

CLEFI_API int32_t clefi_read_info(const uint8_t* data, uint32_t length, clefi_info* info) {
  if (info) memset(info, 0, sizeof *info);
  if (!info || (!data && length)) return fail(CLEFI_ERR_ARGUMENT);
  if (!clef_host_init()) return fail(CLEFI_ERR_CPU);
  clef_call_frame frame;
  clef_host_enter(NULL, &frame);
  int32_t status = CLEFI_ERR_FORMAT;
  for (uint32_t size = 0;;) {
    size = clef_window(data, length, size);
    uint32_t out[6] = {0};
    status = (int32_t)cwi_info(data, size, length, out);
    if (clef_host_panicked()) return finish_call(&frame, CLEFI_ERR_TRAP);
    if (status == CLEFI_OK) {
      info->format = out[0];
      info->stored_width = out[1];
      info->stored_height = out[2];
      info->orientation = out[3];
      info->channels = out[4];
      info->flags = out[5];
    }
    if (status != CLEFI_ERR_FORMAT || size == length) return finish_call(&frame, status);
  }
}

#define MAX_PIXELS ((uint32_t)1 << 28)

CLEFI_API int32_t clefi_decode(const uint8_t* data, uint32_t length, uint32_t flags, uint8_t* rgba, uint64_t capacity, uint32_t* width,
                               uint32_t* height) {
  if (width) *width = 0;
  if (height) *height = 0;
  if (!rgba || !width || !height || (!data && length) || flags > CLEFI_AS_STORED) return fail(CLEFI_ERR_ARGUMENT);
  if (!clef_host_init()) return fail(CLEFI_ERR_CPU);
  clef_call_frame frame;
  clef_host_enter(NULL, &frame);
  int32_t status = (int32_t)cwi_decode(data, length, flags & CLEFI_AS_STORED, rgba, capacity, width, height);
  return finish_call(&frame, status);
}

// ---- Files --------------------------------------------------------------------------------------------------------------

typedef struct {
  uint32_t id;
} img_buf;

static void end_result(void* object) {
  img_buf* b = object;
  if (b->id) {
    clef_call_frame frame;
    clef_host_enter(NULL, &frame);
    (void)cwi_buf_free(b->id);
    clef_host_leave(&frame);
  }
  free(b);
}

static int32_t end_file(const clef_call_frame* frame, int32_t status, uint32_t buf_id, const uint8_t* bytes, uint32_t len,
                        clefw_handle* result, const uint8_t** file, uint32_t* length) {
  if (clef_host_panicked() || status != CLEFW_OK) {
    return finish_call(frame, status);
  }
  clef_host_leave(frame);
  img_buf* b = malloc(sizeof *b);
  if (!b) {
    if (buf_id) {
      clef_call_frame f2;
      clef_host_enter(NULL, &f2);
      (void)cwi_buf_free(buf_id);
      clef_host_leave(&f2);
    }
    return fail(CLEFI_ERR_MEMORY);
  }
  b->id = buf_id;
  clef_slot* slot;
  status = table_add(KIND_RESULT, b, end_result, &slot, result);
  if (status != CLEFW_OK) return status;
  *file = len ? bytes : NULL;
  *length = len;
  return CLEFI_OK;
}

static int has_place(clefw_handle* result, const uint8_t** file, uint32_t* length) {
  if (result) *result = 0;
  if (file) *file = NULL;
  if (length) *length = 0;
  return result && file && length;
}

CLEFI_API int32_t clefi_make_clean(const uint8_t* data, uint32_t length, clefw_handle* result, const uint8_t** file, uint32_t* file_length) {
  if (!has_place(result, file, file_length) || (!data && length)) return fail(CLEFI_ERR_ARGUMENT);
  if (!clef_host_init()) return fail(CLEFI_ERR_CPU);
  clef_call_frame frame;
  clef_host_enter(NULL, &frame);
  uint32_t buf_id = 0, out_len = 0;
  const uint8_t* out_ptr = NULL;
  int32_t status = (int32_t)cwi_clean(data, length, &buf_id, &out_ptr, &out_len);
  return end_file(&frame, status, buf_id, out_ptr, out_len, result, file, file_length);
}

enum { TO_PNG = -1 };

static int32_t encode(const uint8_t* rgba, uint32_t width, uint32_t height, uint32_t stride, int64_t quality, clefw_handle* result, const uint8_t** file,
                      uint32_t* length) {
  uint64_t row = (uint64_t)width * 4;
  if (!has_place(result, file, length) || !rgba || width == 0 || height == 0 || stride < row) return fail(CLEFI_ERR_ARGUMENT);
  if (width > MAX_PIXELS / height) return fail(CLEFI_ERR_LIMIT);
  if (!clef_host_init()) return fail(CLEFI_ERR_CPU);
  uint8_t* tmp = NULL;
  if (quality == TO_PNG || stride != row) {
    tmp = malloc((size_t)(row * height));
    if (!tmp) return fail(CLEFI_ERR_MEMORY);
    for (uint32_t y = 0; y < height; y++) memcpy(tmp + row * y, rgba + (uint64_t)stride * y, (size_t)row);
  }
  clef_call_frame frame;
  clef_host_enter(NULL, &frame);
  uint32_t buf_id = 0, out_len = 0;
  const uint8_t* out_ptr = NULL;
  int32_t status = (int32_t)(quality == TO_PNG
                                 ? cwi_encode_png(tmp, width, height, &buf_id, &out_ptr, &out_len)
                                 : cwi_encode_jpeg(tmp ? tmp : rgba, width, height, (uint32_t)quality, &buf_id, &out_ptr, &out_len));
  free(tmp);
  return end_file(&frame, status, buf_id, out_ptr, out_len, result, file, length);
}

CLEFI_API int32_t clefi_make_jpeg(const uint8_t* rgba, uint32_t width, uint32_t height, uint32_t stride, uint32_t quality, clefw_handle* result,
                                  const uint8_t** jpeg, uint32_t* length) {
  return encode(rgba, width, height, stride, quality, result, jpeg, length);
}

CLEFI_API int32_t clefi_make_png(const uint8_t* rgba, uint32_t width, uint32_t height, uint32_t stride, clefw_handle* result, const uint8_t** png,
                                 uint32_t* length) {
  return encode(rgba, width, height, stride, TO_PNG, result, png, length);
}

// ---- Pixels -------------------------------------------------------------------------------------------------------------

CLEFI_API uint32_t clefi_is_opaque(const uint8_t* rgba, uint64_t pixels) {
  if (!rgba) return 0;
  for (uint64_t i = 0; i < pixels; i++)
    if (rgba[4 * i + 3] != 255) return 0;
  return 1;
}

#define RESIZE_MEMORY ((double)(32 << 20))
#define RESIZE_ROWS 8

CLEFI_API int32_t clefi_resize(const uint8_t* rgba, uint32_t width, uint32_t height, uint32_t filter, uint8_t* out, uint32_t new_width,
                               uint32_t new_height) {
  if (!rgba || !out || !width || !height || !new_width || !new_height || filter > CLEFI_CUBIC) return fail(CLEFI_ERR_ARGUMENT);
  if (width > MAX_PIXELS / height || new_width > MAX_PIXELS / new_height) return fail(CLEFI_ERR_LIMIT);
  if (width == new_width && height == new_height) {
    memmove(out, rgba, (size_t)width * height * 4);
    return CLEFI_OK;
  }
  return clef_resize(rgba, width, height, 4 * width, filter, out, new_width, new_height);
}

int32_t clef_resize(const uint8_t* rgba, uint32_t width, uint32_t height, uint32_t stride, uint32_t filter, uint8_t* out, uint32_t new_width, uint32_t new_height) {
  if (!clef_host_init()) return fail(CLEFI_ERR_CPU);
  double ratio = (double)height / new_height, reach = (filter == CLEFI_CUBIC ? 2 : 1) * (ratio > 1 ? ratio : 1);
  double wanted = RESIZE_MEMORY / (ratio * (4.0 * width + 16.0 * new_width) + 4.0 * new_width);
  uint32_t rows = wanted < RESIZE_ROWS ? RESIZE_ROWS : wanted < new_height ? (uint32_t)wanted : new_height;
  if (rows > new_height) rows = new_height;
  double most_old = ceil((rows - 1) * ratio + 2 * reach) + 4;
  uint32_t old_rows = most_old < height ? (uint32_t)most_old : height;
  uint64_t row = (uint64_t)width * 4, new_row = (uint64_t)new_width * 4;
  uint8_t* tmp = NULL;
  if (stride != row) {
    tmp = malloc((size_t)(row * old_rows));
    if (!tmp) return fail(CLEFI_ERR_MEMORY);
  }
  clef_call_frame frame;
  clef_host_enter(NULL, &frame);
  int32_t status = CLEFI_OK;
  for (uint32_t y = 0; y < new_height && status == CLEFI_OK;) {
    uint32_t last = new_height - y < rows ? new_height : y + rows;
    double first_old = floor((y + 0.5) * ratio - 0.5 - reach) - 1, end_old = ceil((last - 0.5) * ratio - 0.5 + reach) + 2;
    uint32_t a = first_old > 0 ? (uint32_t)first_old : 0, b = end_old < height ? (uint32_t)end_old : height;
    if (b - a > old_rows) {
      status = CLEFI_ERR_TRAP;
      break;
    }
    const uint8_t* src = rgba + (uint64_t)stride * a;
    if (tmp) {
      for (uint32_t i = a; i < b; i++) memcpy(tmp + row * (i - a), rgba + (uint64_t)stride * i, (size_t)row);
      src = tmp;
    }
    status = (int32_t)cwi_resize(src, width, a, b - a, height, new_width, new_height, y, last, filter, out + new_row * y);
    if (clef_host_panicked()) break;
    y = last;
  }
  free(tmp);
  return finish_call(&frame, status);
}

static int32_t blur(const uint8_t* rgba, uint32_t width, uint32_t height, double sigma_x, double sigma_y, int64_t style, uint32_t color,
                    uint8_t* out) {
  if (!rgba || !out || !width || !height || !(sigma_x >= 0) || !(sigma_y >= 0) || style > CLEFI_SHADOW_INNER) return fail(CLEFI_ERR_ARGUMENT);
  if (width > MAX_PIXELS / height) return fail(CLEFI_ERR_LIMIT);
  if (!clef_host_init()) return fail(CLEFI_ERR_CPU);
  size_t bytes = (size_t)width * (size_t)height * 4;
  uint8_t* work = malloc(bytes);
  if (!work) return fail(CLEFI_ERR_MEMORY);
  memcpy(work, rgba, bytes);
  clef_call_frame frame;
  clef_host_enter(NULL, &frame);
  int32_t status = (int32_t)(style < 0 ? cwi_blur(work, width, height, sigma_x, sigma_y)
                                       : cwi_shadow(work, width, height, sigma_x, sigma_y, (uint32_t)style, color));
  if (!clef_host_panicked() && status == CLEFI_OK) memcpy(out, work, bytes);
  free(work);
  return finish_call(&frame, status);
}

CLEFI_API int32_t clefi_blur(const uint8_t* rgba, uint32_t width, uint32_t height, double sigma_x, double sigma_y, uint8_t* out) {
  return blur(rgba, width, height, sigma_x, sigma_y, -1, 0, out);
}

CLEFI_API int32_t clefi_shadow(const uint8_t* rgba, uint32_t width, uint32_t height, double sigma_x, double sigma_y, uint32_t style,
                               uint32_t color, uint8_t* out) {
  return blur(rgba, width, height, sigma_x, sigma_y, style, color, out);
}

#define BAND ((uint64_t)1 << 18)

CLEFI_API int32_t clefi_convert(const uint8_t* pixels, uint32_t width, uint32_t height, uint64_t stride, uint32_t kind, uint32_t wanted,
                                uint8_t* out) {
  uint64_t row = (uint64_t)width * 4;
  if (!pixels || !out || !width || !height || stride < row || kind > 7 || wanted > 15) return fail(CLEFI_ERR_ARGUMENT);
  if (!clef_host_init()) return fail(CLEFI_ERR_CPU);
  uint32_t extra = wanted & CLEFI_FILL ? 1 : 0, rows = (uint32_t)(BAND / width);
  if (rows == 0) rows = 1;
  if (extra && pixels == out) rows = height;
  if (row * ((uint64_t)rows + 2) > UINT32_MAX) return fail(CLEFI_ERR_LIMIT);
  uint32_t most = rows < height ? rows + 2 * extra : height;
  uint8_t* tmp = malloc((size_t)(row * most));
  if (!tmp) return fail(CLEFI_ERR_MEMORY);
  clef_call_frame frame;
  clef_host_enter(NULL, &frame);
  int32_t status = CLEFI_OK;
  for (uint32_t y = 0; y < height && status == CLEFI_OK;) {
    uint32_t count = height - y < rows ? height - y : rows, first = y < extra ? 0 : y - extra;
    uint32_t last = height - y - count < extra ? height : y + count + extra;
    for (uint32_t i = first; i < last; i++) memcpy(tmp + row * (i - first), pixels + stride * i, (size_t)row);
    status = (int32_t)cwi_convert(tmp, width, last - first, kind, wanted, extra);
    if (clef_host_panicked()) break;
    if (status == CLEFI_OK) memcpy(out + row * y, tmp + row * (y - first), (size_t)(row * count));
    y += count;
  }
  free(tmp);
  return finish_call(&frame, status);
}

CLEFI_API int32_t clefi_cover(uint8_t* pixels, uint64_t count, uint32_t pixel, const uint8_t* mask) {
  if (!count) return CLEFI_OK;
  if (!pixels) return fail(CLEFI_ERR_ARGUMENT);
  if (!clef_host_init()) return fail(CLEFI_ERR_CPU);
  clef_call_frame frame;
  clef_host_enter(NULL, &frame);
  int32_t status = CLEFI_OK;
  uint64_t most = count < BAND ? count : BAND;
  for (uint64_t at = 0; at < count && status == CLEFI_OK; at += most) {
    uint64_t n = count - at < most ? count - at : most;
    status = (int32_t)cwi_cover(pixels + at * 4, (uint32_t)n, pixel, mask ? mask + at * 4 : NULL);
    if (clef_host_panicked()) break;
  }
  return finish_call(&frame, status);
}

CLEFI_API int32_t clefi_keep_changes(const uint8_t* before, uint8_t* after, uint64_t count, uint32_t background) {
  if (!count) return CLEFI_OK;
  if (!before || !after) return fail(CLEFI_ERR_ARGUMENT);
  if (!clef_host_init()) return fail(CLEFI_ERR_CPU);
  clef_call_frame frame;
  clef_host_enter(NULL, &frame);
  int32_t status = CLEFI_OK;
  uint64_t most = count < BAND ? count : BAND;
  for (uint64_t at = 0; at < count && status == CLEFI_OK; at += most) {
    uint64_t n = count - at < most ? count - at : most;
    status = (int32_t)cwi_keep_changes(before + at * 4, after + at * 4, (uint32_t)n, background);
    if (clef_host_panicked()) break;
  }
  return finish_call(&frame, status);
}

CLEFI_API int32_t clefi_light_to_alpha(uint8_t* pixels, uint64_t count) {
  if (!count) return CLEFI_OK;
  if (!pixels) return fail(CLEFI_ERR_ARGUMENT);
  if (!clef_host_init()) return fail(CLEFI_ERR_CPU);
  clef_call_frame frame;
  clef_host_enter(NULL, &frame);
  int32_t status = CLEFI_OK;
  uint64_t most = count < BAND ? count : BAND;
  for (uint64_t at = 0; at < count && status == CLEFI_OK; at += most) {
    uint64_t n = count - at < most ? count - at : most;
    status = (int32_t)cwi_light_to_alpha(pixels + at * 4, (uint32_t)n);
    if (clef_host_panicked()) break;
  }
  return finish_call(&frame, status);
}

CLEFI_API int32_t clefi_gradient(const clefi_gradient_info* g, const clefi_stop* stops, uint32_t stop_count, uint8_t* out, uint32_t width,
                                 uint32_t height) {
  if (!g || !stops || !out || !width || !height || stop_count < 2 || stop_count > 1 << 20 || g->kind > CLEFI_SWEEP || g->tile > CLEFI_DECAL)
    return fail(CLEFI_ERR_ARGUMENT);
  for (int i = 0; i < 6; i++)
    if (!isfinite(g->matrix[i]) || !isfinite(g->geometry[i])) return fail(CLEFI_ERR_ARGUMENT);
  for (uint32_t i = 0; i < stop_count; i++)
    if (!(stops[i].offset >= (i ? stops[i - 1].offset : 0)) || !(stops[i].offset <= 1)) return fail(CLEFI_ERR_ARGUMENT);
  if (!clef_host_init()) return fail(CLEFI_ERR_CPU);
  uint32_t rows = (uint32_t)(BAND / width);
  if (rows == 0) rows = 1;
  if (rows > height) rows = height;
  double numbers[12];
  memcpy(numbers, g->matrix, 48);
  memcpy(numbers + 6, g->geometry, 48);
  uint8_t* list = malloc((size_t)stop_count * 16);
  if (!list) return fail(CLEFI_ERR_MEMORY);
  for (uint32_t i = 0; i < stop_count; i++) {
    double offset = stops[i].offset;
    memcpy(list + 16 * (size_t)i, &offset, 8);
    memcpy(list + 16 * (size_t)i + 8, &stops[i].color, 4);
    memset(list + 16 * (size_t)i + 12, 0, 4);
  }
  uint64_t row = (uint64_t)width * 4;
  clef_call_frame frame;
  clef_host_enter(NULL, &frame);
  int32_t status = CLEFI_OK;
  for (uint32_t y = 0; y < height && status == CLEFI_OK; y += rows) {
    uint32_t n = height - y < rows ? height - y : rows;
    status = (int32_t)cwi_gradient(g->kind, g->tile, numbers, (const double*)list, stop_count, width, y, n, out + row * y);
    if (clef_host_panicked()) break;
    if (height - y < rows) break;
  }
  free(list);
  return finish_call(&frame, status);
}

static int64_t tiled(int64_t position, int64_t size, uint32_t tile) {
  if (position >= 0 && position < size) return position;
  if (tile == CLEFI_CLAMP) return position < 0 ? 0 : size - 1;
  if (tile == CLEFI_REPEAT) return (position % size + size) % size;
  if (tile == CLEFI_MIRROR) {
    int64_t in_pair = (position % (2 * size) + 2 * size) % (2 * size);
    return in_pair < size ? in_pair : 2 * size - 1 - in_pair;
  }
  return -1;
}

CLEFI_API int32_t clefi_tile(const uint8_t* rgba, uint32_t width, uint32_t height, uint32_t tile_x, uint32_t tile_y, int64_t left, int64_t top,
                             uint32_t step, uint8_t* out, uint32_t new_width, uint32_t new_height) {
  const int64_t limit = (int64_t)1 << 62;
  if (!rgba || !out || !width || !height || !step || !new_width || !new_height || tile_x > CLEFI_DECAL || tile_y > CLEFI_DECAL || left < -limit ||
      left > limit || top < -limit || top > limit)
    return fail(CLEFI_ERR_ARGUMENT);
  if (new_width > SIZE_MAX / 8) return fail(CLEFI_ERR_MEMORY);
  int64_t* columns = malloc((size_t)new_width * 8);
  if (!columns) return fail(CLEFI_ERR_MEMORY);
  for (uint32_t x = 0; x < new_width; x++) columns[x] = tiled(left + (int64_t)x * step, width, tile_x);
  uint64_t row = (uint64_t)new_width * 4;
  for (uint32_t y = 0; y < new_height; y++) {
    int64_t from = tiled(top + (int64_t)y * step, height, tile_y);
    uint8_t* to = out + row * y;
    if (from < 0) memset(to, 0, (size_t)row);
    for (uint32_t x = 0; x < new_width && from >= 0; x++) {
      if (columns[x] < 0) memset(to + 4 * (size_t)x, 0, 4);
      else memcpy(to + 4 * (size_t)x, rgba + 4 * ((uint64_t)from * width + (uint64_t)columns[x]), 4);
    }
  }
  free(columns);
  return CLEFI_OK;
}

// ---- For the other C files: clef_pool.h ---------------------------------------------------------------------------------

uint32_t clef_window(const uint8_t* data, uint32_t length, uint32_t seen) {
  if (length < 4 || data[0] != 0xFF || data[1] != 0xD8 || data[length - 2] != 0xFF || data[length - 1] != 0xD9) return length;
  uint64_t size = seen ? 8 * (uint64_t)seen : 1 << 16;
  return size < length ? (uint32_t)size : length;
}

int32_t clef_inflate(const uint8_t* data, uint32_t length, uint8_t* out, uint32_t out_length) {
  if (!clef_host_init()) return CLEFI_ERR_CPU;
  clef_call_frame frame;
  clef_host_enter(NULL, &frame);
  int32_t status = (int32_t)cwi_inflate(data, length, out, out_length);
  return finish_call(&frame, status);
}

int32_t clef_split(const uint16_t* text, uint32_t length, uint32_t direction, int by_script, void* runs, uint32_t* count, uint32_t* level) {
  if (!clef_host_init()) return fail(CLEFI_ERR_CPU);
  uint32_t stack_buf[1 + 2 * 256];
  uint32_t* out = stack_buf;
  if (length > 256) {
    if ((size_t)length > (SIZE_MAX - 1) / 2 / sizeof(uint32_t)) return fail(CLEFI_ERR_MEMORY);
    out = malloc((1 + 2 * (size_t)length) * sizeof(uint32_t));
    if (!out) return fail(CLEFI_ERR_MEMORY);
  }
  clef_call_frame frame;
  clef_host_enter(NULL, &frame);
  uint32_t n = cwt_split(text, length, direction, (uint32_t)by_script, out);
  if (!clef_host_panicked()) {
    *count = n;
    *level = out[0];
    memcpy(runs, out + 1, 8 * (size_t)n);
  }
  if (out != stack_buf) free(out);
  return finish_call(&frame, CLEFI_OK);
}

// ---- Old names ----------------------------------------------------------------------------------------------------------

typedef struct {
  clefw_handle result;
  const uint8_t* bytes;
  uint32_t length;
} made_file;

static int32_t copy_out(int32_t status, const made_file* made, uint8_t** file, uint32_t* length) {
  if (file) *file = NULL;
  if (length) *length = 0;
  if (status != CLEFI_OK) return status;
  if (!(*file = malloc(made->length ? made->length : 1))) status = fail(CLEFI_ERR_MEMORY);
  else {
    if (made->length) memcpy(*file, made->bytes, made->length);
    *length = made->length;
  }
  clefw_close(made->result);
  return status;
}

CLEFI_API int32_t clefi_clean(const uint8_t* data, uint32_t length, uint8_t** file, uint32_t* file_length) {
  made_file made;
  return copy_out(clefi_make_clean(data, length, file && file_length ? &made.result : NULL, &made.bytes, &made.length), &made, file, file_length);
}

CLEFI_API int32_t clefi_encode_jpeg(const uint8_t* rgba, uint32_t width, uint32_t height, uint32_t stride, uint32_t quality, uint8_t** jpeg, uint32_t* length) {
  made_file made;
  return copy_out(clefi_make_jpeg(rgba, width, height, stride, quality, jpeg && length ? &made.result : NULL, &made.bytes, &made.length), &made, jpeg, length);
}

CLEFI_API int32_t clefi_encode_png(const uint8_t* rgba, uint32_t width, uint32_t height, uint32_t stride, uint8_t** png, uint32_t* length) {
  made_file made;
  return copy_out(clefi_make_png(rgba, width, height, stride, png && length ? &made.result : NULL, &made.bytes, &made.length), &made, png, length);
}

CLEFI_API void clefi_free(uint8_t* data) { free(data); }

CLEFI_API uint32_t clefi_error(uint8_t* utf8, uint32_t capacity) { return clefw_last_error(utf8, capacity); }
