// The image calls of clef_writer, without .NET and SkiaSharp: wrong arguments, damaged files, threads. The hashes must be the same on
// every platform. scripts/native/test-linux.sh runs it. usage: imaging_test <damaged files> <seed> <file>...
#include <math.h>
#include <pthread.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "clef_imaging.h"
#include "clef_writer.h"

#define CHECK(x) do { if (!(x)) { printf("FAILED imaging_test.c:%d: %s\n", __LINE__, #x); exit(1); } } while (0)

typedef struct {
  uint8_t* data;
  uint32_t length;
} bytes;

static bytes g_files[256];
static uint32_t g_count;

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

// A buffer of its own size, so that a tool that watches the heap sees a wrong access.
static uint8_t* copy(const uint8_t* data, uint32_t length) {
  uint8_t* p = malloc(length ? length : 1);
  CHECK(p);
  if (length) memcpy(p, data, length);
  return p;
}

static void add(const uint8_t* data, uint32_t length) {
  CHECK(g_count < 256);
  g_files[g_count++] = (bytes){copy(data, length), length};
}

static uint8_t* picture(uint32_t width, uint32_t height, int alpha) {
  uint8_t* p = malloc((size_t)width * height * 4);
  CHECK(p);
  for (uint32_t i = 0; i < width * height; i++) {
    uint32_t x = i % width, y = i / width;
    p[4 * i] = (uint8_t)(x * 7);
    p[4 * i + 1] = (uint8_t)(y * 5);
    p[4 * i + 2] = (uint8_t)(x * y);
    p[4 * i + 3] = alpha ? (uint8_t)(x * 9 + y) : 255;
  }
  return p;
}

// Small files of the formats for which there are none on disk.
static void add_own_files(void) {
  static const uint8_t gif[] = {'G', 'I', 'F', '8', '9', 'a', 4, 0, 4, 0, 0x80, 0, 0, 255, 0, 0, 0, 0, 255, 0x21, 0xF9, 4, 1, 0, 0, 1, 0,
                                0x2C, 0, 0, 0, 0, 4, 0, 4, 0, 0, 2, 5, 0x44, 0x7E, 0x06, 0x89, 0x05, 0, 0x3B};
  static const uint8_t wbmp[] = {0, 0, 9, 3, 0xAA, 0x80, 0x55, 0, 0xFF, 0x80};
  uint8_t bmp[14 + 40 + 16 * 5 * 3] = {'B', 'M'}, ico[6 + 16 + 40 + 8 * 8 * 4 + 8 * 4] = {0, 0, 1, 0, 1, 0, 8, 8, 0, 0, 1, 0, 32, 0};
  for (uint32_t i = 54; i < sizeof bmp; i++) bmp[i] = (uint8_t)(i * 3);
  bmp[2] = sizeof bmp & 255; bmp[3] = sizeof bmp >> 8; bmp[10] = 54; bmp[14] = 40; bmp[18] = 16; bmp[22] = 5; bmp[26] = 1; bmp[28] = 24;
  for (uint32_t i = 62; i < sizeof ico - 32; i++) ico[i] = (uint8_t)(i * 5);
  ico[14] = (sizeof ico - 22) & 255; ico[15] = (sizeof ico - 22) >> 8; ico[18] = 22; ico[22] = 40; ico[26] = 8; ico[30] = 16; ico[34] = 1; ico[36] = 32;
  add(gif, sizeof gif);
  add(wbmp, sizeof wbmp);
  add(bmp, sizeof bmp);
  add(ico, sizeof ico);
  for (int i = 0; i < 4; i++) {
    uint8_t *pixels = picture(i & 1 ? 70 : 9, i & 1 ? 41 : 12, i & 1), *file;
    uint32_t length;
    int32_t status = i < 2 ? clefi_encode_png(pixels, i & 1 ? 70 : 9, i & 1 ? 41 : 12, i & 1 ? 280 : 36, &file, &length)
                           : clefi_encode_jpeg(pixels, i & 1 ? 70 : 9, i & 1 ? 41 : 12, i & 1 ? 280 : 36, 80, &file, &length);
    CHECK(status == CLEFI_OK && file && length);
    add(file, length);
    clefi_free(file);
    free(pixels);
  }
}

static uint32_t damage(uint8_t* p, uint32_t length, uint64_t* seed) {
  uint32_t kind = (uint32_t)(next_random(seed) % 5), n = 1 + (uint32_t)(next_random(seed) % 8), at = (uint32_t)(next_random(seed) % length);
  if (kind == 0) return (uint32_t)(next_random(seed) % length);
  if (kind == 1) while (n--) p[next_random(seed) % length] = (uint8_t)next_random(seed);
  if (kind == 2) while (n--) p[next_random(seed) % (length < 200 ? length : 200)] = (uint8_t)next_random(seed);
  if (kind == 3) while (n--) p[next_random(seed) % length] ^= (uint8_t)(1u << next_random(seed) % 8);
  if (kind == 4) memset(p + at, next_random(seed) & 1 ? 0xFF : 0, length - at < n ? length - at : n);
  return length;
}

typedef struct {
  uint32_t files, known, decoded, large;
} counts;

// Every call on one file. Numbers that come out of sinf and the like are not hashed: there are none here.
static uint64_t use(uint64_t h, const uint8_t* file, uint32_t length, uint64_t* seed, counts* c) {
  clefi_info info;
  c->files++;
  int32_t status = clefi_read_info(file, length, &info);
  CHECK(status == CLEFI_OK || status == CLEFI_ERR_FORMAT || status == CLEFI_ERR_LIMIT);
  h = hash(hash(h, &status, 4), &info, sizeof info);
  if (status != CLEFI_OK) {
    CHECK(!info.stored_width && clefi_error(NULL, 0));
    uint8_t rgba[64];
    uint32_t w, k;
    status = clefi_decode(file, length, 0, rgba, sizeof rgba, &w, &k);
    CHECK(status != CLEFI_OK && status != CLEFI_ERR_TRAP && !w && !k);
    return h;
  }
  c->known++;
  CHECK(info.stored_width && info.stored_height && info.orientation >= 1 && info.orientation <= 8 && info.format <= CLEFI_WBMP);
  uint64_t size = 4 * (uint64_t)info.stored_width * info.stored_height;
  if (size > 1 << 22) {
    c->large++;
    return h;
  }
  uint8_t *pixels = malloc(size), *out = malloc(size);
  uint32_t width, height;
  CHECK(pixels && out);
  int32_t too_small = clefi_decode(file, length, 0, pixels, size - 1, &width, &height);
  status = clefi_decode(file, length, 0, pixels, size, &width, &height);
  CHECK(status == CLEFI_OK || status == CLEFI_ERR_FORMAT);
  CHECK(too_small == (status == CLEFI_OK ? CLEFI_ERR_ARGUMENT : status));
  h = hash(h, &status, 4);
  if (status == CLEFI_OK) {
    c->decoded++;
    CHECK(width == (info.orientation < 5 ? info.stored_width : info.stored_height) && 4 * (uint64_t)width * height == size);
    h = hash(h, pixels, size);
    uint32_t w = 1 + (uint32_t)(next_random(seed) % 40), k = 1 + (uint32_t)(next_random(seed) % 40);
    uint8_t *small = malloc(4 * (size_t)w * k), *written;
    uint32_t written_length;
    for (uint32_t filter = 0; filter < 3; filter++) {
      CHECK(clefi_resize(pixels, width, height, filter, small, w, k) == CLEFI_OK);
      h = hash(h, small, 4 * (size_t)w * k);
    }
    uint32_t kind = (uint32_t)(next_random(seed) % 16), wanted = (uint32_t)(next_random(seed) % 16);
    CHECK(clefi_convert(pixels, width, height, 4 * (uint64_t)width, kind & 7, wanted, out) == CLEFI_OK);
    h = hash(h, out, size);
    CHECK(clefi_cover(out, (uint64_t)width * height, 0x80402010, kind & 1 ? pixels : NULL) == CLEFI_OK);
    h = hash(h, out, size);
    double sigma = (double)(next_random(seed) % 40) / 8;
    CHECK(clefi_blur(pixels, width, height, sigma, 1, out) == CLEFI_OK);
    h = hash(h, out, size);
    CHECK(clefi_shadow(pixels, width, height, 1, sigma, (uint32_t)(next_random(seed) % 4), 0x123456, out) == CLEFI_OK);
    h = hash(h, out, size);
    CHECK(clefi_encode_png(pixels, width, height, 4 * width, &written, &written_length) == CLEFI_OK);
    uint32_t w2, h2;
    CHECK(clefi_decode(written, written_length, 0, out, size, &w2, &h2) == CLEFI_OK && w2 == width && h2 == height && !memcmp(out, pixels, size));
    h = hash(h, written, written_length);
    clefi_free(written);
    status = clefi_encode_jpeg(pixels, width, height, 4 * width, 75, &written, &written_length);
    CHECK(status == (width > 65500 || height > 65500 ? CLEFI_ERR_LIMIT : CLEFI_OK) && !written == (status != CLEFI_OK));
    h = hash(h, written, written_length);
    clefi_free(written);
    CHECK(clefi_decode(file, length, CLEFI_AS_STORED, out, size, &w2, &h2) == CLEFI_OK && w2 == info.stored_width && h2 == info.stored_height);
    CHECK(info.orientation != 1 || !memcmp(out, pixels, size));
    h = hash(h, out, size);
    status = clefi_clean(file, length, &written, &written_length);
    CHECK(status == CLEFI_OK || status == CLEFI_ERR_FORMAT);
    if (status == CLEFI_OK) {
      // The same picture, but for a color profile.
      CHECK(written_length <= length + 18 && clefi_decode(written, written_length, CLEFI_AS_STORED, small = realloc(small, size), size, &w2, &h2) == CLEFI_OK);
      CHECK(w2 == info.stored_width && h2 == info.stored_height && (info.channels == 4 || !memcmp(out, small, size)));
      h = hash(h, written, written_length);
    }
    clefi_free(written);
    small = realloc(small, 4 * (size_t)w * k);
    CHECK(small && clefi_tile(pixels, width, height, kind & 3, wanted & 3, (int64_t)(next_random(seed) % 500) - 250, -(int64_t)kind, 1 + (kind >> 2), small, w, k) == CLEFI_OK);
    h = hash(h, small, 4 * (size_t)w * k);
    CHECK(clefi_keep_changes(pixels, out, (uint64_t)width * height, 0xFFFFFF) == CLEFI_OK);
    h = hash(h, out, size);
    CHECK(clefi_light_to_alpha(out, (uint64_t)width * height) == CLEFI_OK);
    h = hash(h, out, size);
    free(small);
  }
  free(pixels);
  free(out);
  return h;
}

static uint64_t fuzz(uint32_t iterations, uint64_t seed, counts* c) {
  uint64_t h = 1;
  for (uint32_t i = 0; i < iterations; i++) {
    const bytes* original = &g_files[next_random(&seed) % g_count];
    uint8_t* whole = copy(original->data, original->length);
    uint32_t length = damage(whole, original->length, &seed);
    uint8_t* exact = copy(whole, length);
    free(whole);
    h = use(h, exact, length, &seed, c);
    free(exact);
  }
  return h;
}

static clefw_handle new_document(uint32_t flags) {
  clefw_options options = {sizeof options, flags};
  clefw_handle w;
  CHECK(clefw_create(&options, &w) == CLEFW_OK);
  return w;
}

// Bytes that the caller frees.
static bytes output(clefw_handle w) {
  const uint8_t* data;
  uint32_t length;
  CHECK(clefw_output(w, &data, &length) == CLEFW_OK);
  return (bytes){copy(data, length), length};
}

// Ends a document with a page that shows image 1.
static bytes document(clefw_handle w) {
  struct { uint32_t op, length; clefw_op_image body; } page = {CLEFW_OP_IMAGE, sizeof(clefw_op_image), {.image = 1, .w = 9, .h = 9}};
  CHECK(clefw_page(w, 9, 9, (const uint8_t*)&page, sizeof page) == CLEFW_OK && clefw_finish(w) == CLEFW_OK);
  bytes b = output(w);
  CHECK(clefw_destroy(w) == CLEFW_OK);
  return b;
}

static void same(bytes a, bytes b) {
  CHECK(a.length == b.length && !memcmp(a.data, b.data, a.length));
  free(a.data);
  free(b.data);
}

// Three blocks of bytes in one; the first and the last are freed.
static bytes joined(bytes a, bytes b, bytes c) {
  bytes all = {malloc((size_t)a.length + b.length + c.length), a.length + b.length + c.length};
  CHECK(all.data);
  memcpy(all.data, a.data, a.length);
  memcpy(all.data + a.length, b.data, b.length);
  memcpy(all.data + a.length + b.length, c.data, c.length);
  free(a.data);
  free(c.data);
  return all;
}

// What clefw_image_add does, by the calls that it replaces.
static int32_t add_in_steps(clefw_handle w, bytes f, const clefw_image_options* options, clefw_image_info* added) {
  clefi_info info;
  *added = (clefw_image_info){.size = sizeof *added};
  int32_t status = clefi_read_info(f.data, f.length, &info);
  if (status != CLEFI_OK) return status;
  uint32_t repeat = options->flags & CLEFW_IMAGE_REPEAT, turn;
  added->orientation = info.orientation;
  if (info.flags & CLEFI_EMBEDDABLE && info.channels != 4 && !(options->flags & CLEFW_IMAGE_REENCODE && options->jpeg_quality) &&
      (!options->max_pixels || (uint64_t)info.stored_width * info.stored_height <= options->max_pixels)) {
    status = clefw_image_file(w, f.data, f.length, repeat, &added->image, &added->width, &added->height);
    if (status != CLEFW_ERR_FORMAT) return status;
  }
  clefw_image_options o = {sizeof o, repeat, options->max_pixels, options->jpeg_quality || info.format != CLEFI_JPEG ? options->jpeg_quality : 90};
  status = clefw_image_decode(w, f.data, f.length, &o, &added->image, &added->width, &added->height, &turn);
  CHECK(status != CLEFW_OK || turn == info.orientation);
  if (status != CLEFW_OK) added->orientation = 0;
  return status;
}

// Of a file, a document by clefw_image_add, with and without a copy, and one in steps. They are the same.
static void add_file(bytes f, uint32_t writer_flags, clefw_image_options options, uint32_t* referred, uint32_t* others) {
  clefw_handle steps = new_document(writer_flags), whole = new_document(writer_flags), refer = new_document(writer_flags);
  clefw_image_info a, b = {.size = sizeof b}, c = {.size = sizeof c};
  int32_t status = add_in_steps(steps, f, &options, &a);
  CHECK(clefw_image_add(whole, f.data, f.length, &options, &b) == status && !memcmp(&a, &b, sizeof a));
  options.flags |= CLEFW_IMAGE_REFER;
  CHECK(clefw_image_add(refer, f.data, f.length, &options, &c) == status);
  if (status != CLEFW_OK) {
    CHECK(status == CLEFW_ERR_FORMAT && clefw_close(steps) == CLEFW_OK && clefw_close(whole) == CLEFW_OK && clefw_close(refer) == CLEFW_OK);
    return;
  }
  bytes one = document(steps), two = document(whole), three;
  if (c.flags) {
    CHECK(c.flags == CLEFW_IMAGE_REFERRED && !(writer_flags & CLEFW_FLAG_RASTER) && clefw_finish(refer) == CLEFW_ERR_STATE);
    bytes start = output(refer);
    three = joined(start, f, document(refer));
    *referred += 1;
  } else {
    three = document(refer);
    *others += 1;
  }
  c.flags = 0;
  CHECK(!memcmp(&a, &c, sizeof a) && one.length == three.length && !memcmp(one.data, three.data, one.length));
  free(three.data);
  same(one, two);
}

// The JPEG file with comments of `head` bytes at the start and `tail` before the end marker, each about that long.
static bytes with_comments(bytes f, uint32_t head, uint32_t tail) {
  bytes b = {malloc((size_t)f.length + head + tail + 8 * 20), 0};
  CHECK(b.data);
  const uint32_t from[3] = {0, 2, f.length - 2}, to[3] = {2, f.length - 2, f.length}, room[3] = {head, tail, 0};
  for (int i = 0; i < 3; i++) {
    memcpy(b.data + b.length, f.data + from[i], to[i] - from[i]);
    b.length += to[i] - from[i];
    for (uint32_t left = room[i]; left;) {
      uint32_t n = left < 65000 ? left : 65000;
      uint8_t* p = b.data + b.length;
      p[0] = 0xFF, p[1] = 0xFE, p[2] = (uint8_t)((n + 2) >> 8), p[3] = (uint8_t)(n + 2);
      memset(p + 4, 'x', n);
      b.length += 4 + n;
      left -= n;
    }
  }
  return b;
}

// Only the start of a file that ends with the end marker is read. With a byte more, all of it is; the answer must be the same.
static void read_start(bytes f) {
  uint8_t* longer = malloc((size_t)f.length + 1);
  CHECK(longer);
  memcpy(longer, f.data, f.length);
  longer[f.length] = 0;
  clefi_info a, b;
  int32_t status = clefi_read_info(f.data, f.length, &a);
  CHECK(clefi_read_info(longer, f.length + 1, &b) == status && !memcmp(&a, &b, sizeof a));
  free(longer);
}

static void add_files(void) {
  static const uint32_t rooms[][2] = {{0, 0}, {0, 70000}, {65530, 1}, {100000, 700000}};
  uint32_t referred = 0, others = 0;
  for (uint32_t i = 0; i < g_count; i++) {
    bytes f = g_files[i];
    clefi_info info;
    CHECK(clefi_read_info(f.data, f.length, &info) == CLEFI_OK);
    uint32_t third = 1 + info.stored_width * info.stored_height / 3;
    for (uint32_t k = 0; k < 24; k++) {
      clefw_image_options o = {sizeof o, k & 1 ? CLEFW_IMAGE_REENCODE : CLEFW_IMAGE_REPEAT, k & 2 ? third : 0, k & 4 ? 70 : 0};
      add_file(f, k >> 3 == 0 ? 0 : k >> 3 == 1 ? CLEFW_FLAG_RASTER : CLEFW_FLAG_PDFA, o, &referred, &others);
    }
    if (info.format != CLEFI_JPEG || f.data[f.length - 2] != 0xFF || f.data[f.length - 1] != 0xD9) continue;
    for (uint32_t k = 0; k < 4; k++) {
      bytes b = with_comments(f, rooms[k][0], rooms[k][1]);
      read_start(b);
      for (uint32_t flags = 0; flags <= CLEFW_FLAG_PDFA; flags += CLEFW_FLAG_PDFA) add_file(b, flags, (clefw_image_options){sizeof(clefw_image_options), 0, 0, 0}, &referred, &others);
      // Cut off near the end of what is read first, but with an end marker.
      for (uint32_t n = 65530; n < 65545 && n < b.length; n++) {
        bytes cut = {copy(b.data, n), n};
        cut.data[n - 2] = 0xFF;
        cut.data[n - 1] = 0xD9;
        read_start(cut);
        free(cut.data);
      }
      free(b.data);
    }
  }
  printf("images: clefw_image_add is the same as in steps, %u times with a file that is not copied, %u times without\n", referred, others);
}

// clefw_image_decode makes the document that the calls above and clefw_image_rgba or clefw_image_file make together, and clefw_image_pixels too.
static uint64_t in_writer(uint64_t h, const bytes* f, uint32_t* reduced, uint32_t* jpegs) {
  clefi_info info;
  CHECK(clefi_read_info(f->data, f->length, &info) == CLEFI_OK);
  uint32_t w = info.stored_width, k = info.stored_height, width, height;
  uint64_t size = 4 * (uint64_t)w * k;
  uint8_t *upright = malloc(size), *stored = malloc(size);
  CHECK(upright && stored);
  if (clefi_decode(f->data, f->length, 0, upright, size, &width, &height) != CLEFI_OK) {
    clefw_handle one = new_document(0);
    uint32_t id, turn;
    CHECK(clefw_image_decode(one, f->data, f->length, NULL, &id, &width, &height, &turn) == CLEFW_ERR_FORMAT && !id && !width && !height && !turn);
    CHECK(clefw_destroy(one) == CLEFW_OK);
    free(upright);
    free(stored);
    return h;
  }
  for (uint32_t y = 0; y < k; y++) {
    for (uint32_t x = 0; x < w; x++) {
      uint32_t back = w - 1 - x, up = k - 1 - y;
      uint32_t to[8][2] = {{x, y}, {back, y}, {back, up}, {x, up}, {y, x}, {up, x}, {up, back}, {y, back}};
      uint32_t* at = to[info.orientation - 1];
      memcpy(stored + 4 * ((size_t)y * w + x), upright + 4 * ((size_t)at[1] * width + at[0]), 4);
    }
  }
  free(upright);
  // The same with gaps between the rows.
  uint8_t* gaps = malloc((4 * (size_t)w + 12) * k);
  CHECK(gaps);
  memset(gaps, 7, (4 * (size_t)w + 12) * k);
  for (uint32_t y = 0; y < k; y++) memcpy(gaps + (4 * (size_t)w + 12) * y, stored + 4 * (size_t)w * y, 4 * (size_t)w);
  for (uint32_t i = 0; i < 8; i++) {
    uint32_t raster = i & 4 ? CLEFW_FLAG_RASTER : 0;
    clefw_image_options options = {sizeof options, 0, i & 1 ? 1 + w * k / 3 : 0, i & 2 ? 70 : 0};
    clefw_handle one = new_document(raster), two = new_document(raster), three = new_document(raster);
    uint32_t id, turn, id2, w2, h2;
    CHECK(clefw_image_decode(one, f->data, f->length, &options, &id, &width, &height, &turn) == CLEFW_OK);
    CHECK(id == 1 && turn == info.orientation && width && height);
    clefw_image_info added = {.size = sizeof added};
    CHECK(clefw_image_pixels(three, gaps, w, k, 4 * w + 12, &options, &added) == CLEFW_OK);
    CHECK(!added.flags && added.image == 1 && added.width == width && added.height == height && added.orientation == 1);
    uint8_t* pixels = stored;
    if (i & 1) {
      CHECK((uint64_t)width * height <= options.max_pixels && width <= w && height <= k);
      // The proportions stay, as far as whole pixels allow it.
      CHECK(fabs((double)width / w - (double)height / k) <= 1.0 / w + 1.0 / k);
      if (width != w || height != k) {
        *reduced += 1;
        pixels = malloc(4 * (size_t)width * height);
        CHECK(pixels && clefi_resize(stored, w, k, CLEFI_CUBIC, pixels, width, height) == CLEFI_OK);
      }
    } else CHECK(width == w && height == k);
    if (i & 2 && !raster && clefi_is_opaque(pixels, (uint64_t)width * height)) {
      uint8_t* jpeg;
      uint32_t length;
      CHECK(clefi_encode_jpeg(pixels, width, height, 4 * width, 70, &jpeg, &length) == CLEFI_OK);
      CHECK(clefw_image_file(two, jpeg, length, 0, &id2, &w2, &h2) == CLEFW_OK && w2 == width && h2 == height);
      clefi_free(jpeg);
      *jpegs += 1;
    } else CHECK(clefw_image_rgba(two, pixels, width, height, 4 * width, 0, &id2) == CLEFW_OK);
    if (pixels != stored) free(pixels);
    bytes a = document(one);
    h = hash(h, a.data, a.length);
    bytes b = document(three);
    CHECK(a.length == b.length && !memcmp(a.data, b.data, a.length));
    free(b.data);
    same(a, document(two));
  }
  free(stored);
  free(gaps);
  return h;
}

static void* worker(void* argument) {
  counts c = {0};
  uint64_t* result = argument;
  *result = fuzz(200, 77, &c);
  return NULL;
}

static void api(void) {
  uint8_t pixels[4 * 4 * 4] = {0}, out[4 * 4 * 4], *file = (uint8_t*)1, text[200] = {0};
  uint32_t length = 1, width, height;
  clefi_info info;
  double nan = NAN;
#define WRONG(call) CHECK((call) == CLEFI_ERR_ARGUMENT)
  WRONG(clefi_read_info(NULL, 5, &info));
  WRONG(clefi_read_info(pixels, 5, NULL));
  CHECK(clefi_read_info(NULL, 0, &info) == CLEFI_ERR_FORMAT && clefi_error(text, sizeof text) == strlen((char*)text) && *text);
  WRONG(clefi_decode(pixels, 5, 0, NULL, 64, &width, &height));
  WRONG(clefi_decode(pixels, 5, 2, out, 64, &width, &height));
  WRONG(clefi_encode_png(pixels, 0, 4, 16, &file, &length));
  CHECK(!file && !length);
  WRONG(clefi_encode_png(pixels, 4, 4, 15, &file, &length));
  WRONG(clefi_encode_png(NULL, 4, 4, 16, &file, &length));
  WRONG(clefi_encode_png(pixels, 4, 4, 16, NULL, &length));
  WRONG(clefi_encode_jpeg(pixels, 4, 0, 16, 50, &file, &length));
  uint8_t* wide = picture(65501, 1, 0);
  CHECK(clefi_encode_jpeg(wide, 65501, 1, 4 * 65501, 50, &file, &length) == CLEFI_ERR_LIMIT && !file);
  free(wide);
  WRONG(clefi_resize(pixels, 4, 4, 3, out, 2, 2));
  WRONG(clefi_resize(pixels, 4, 4, 1, out, 0, 2));
  WRONG(clefi_resize(NULL, 4, 4, 1, out, 2, 2));
  WRONG(clefi_blur(pixels, 4, 4, nan, 1, out));
  WRONG(clefi_blur(pixels, 4, 4, 1, 1, NULL));
  WRONG(clefi_shadow(pixels, 4, 4, 1, 1, 4, 0, out));
  WRONG(clefi_convert(pixels, 4, 4, 15, 0, 0, out));
  WRONG(clefi_convert(pixels, 4, 4, 16, 64, 0, out));
  WRONG(clefi_cover(NULL, 1, 0, NULL));
  WRONG(clefi_clean(NULL, 5, &file, &length));
  WRONG(clefi_clean(pixels, 5, NULL, &length));
  WRONG(clefi_keep_changes(NULL, out, 1, 0));
  WRONG(clefi_light_to_alpha(NULL, 1));
  WRONG(clefi_tile(pixels, 4, 4, 0, 4, 0, 0, 1, out, 2, 2));
  WRONG(clefi_tile(pixels, 4, 4, 0, 0, INT64_MAX, 0, 1, out, 2, 2));
  WRONG(clefi_tile(pixels, 4, 4, 0, 0, 0, 0, 0, out, 2, 2));
  clefi_gradient_info g = {CLEFI_RADIAL, CLEFI_MIRROR, {1, 0, 0, 1, 0, 0}, {2, 2, 0, 2, 2, 1}};
  clefi_stop stops[2] = {{0, 0xFF000000}, {1, 0xFFFFFFFF}}, bad_stops[2] = {{0.5f, 0}, {0.25f, 0}};
  CHECK(clefi_gradient(&g, stops, 2, out, 4, 4) == CLEFI_OK && out[3] == 255);
  WRONG(clefi_gradient(&g, stops, 1, out, 4, 4));
  WRONG(clefi_gradient(&g, bad_stops, 2, out, 4, 4));
  WRONG(clefi_gradient(NULL, stops, 2, out, 4, 4));
  g.matrix[3] = nan;
  WRONG(clefi_gradient(&g, stops, 2, out, 4, 4));
#undef WRONG
  CHECK(clefi_cover(NULL, 0, 0, NULL) == CLEFI_OK && !clefi_is_opaque(pixels, 16) && !clefi_is_opaque(NULL, 1));
  uint8_t* other;
  uint32_t other_length;
  CHECK(clefi_encode_jpeg(pixels, 4, 4, 16, 100, &file, &length) == CLEFI_OK && clefi_encode_jpeg(pixels, 4, 4, 16, UINT32_MAX, &other, &other_length) == CLEFI_OK);
  CHECK(length == other_length && !memcmp(file, other, length));
  clefi_free(other);
  clefi_free(NULL);
  // The same bytes as an object.
  clefw_handle made = 1, png;
  const uint8_t* view;
  CHECK(clefi_make_jpeg(pixels, 4, 4, 16, 100, &made, &view, &other_length) == CLEFI_OK && length == other_length && !memcmp(file, view, length));
  CHECK(clefw_close(made) == CLEFW_OK && clefw_close(made) == CLEFW_ERR_HANDLE);
  clefi_free(file);
  CHECK(clefi_encode_png(pixels, 4, 4, 16, &file, &length) == CLEFI_OK);
  CHECK(clefi_make_png(pixels, 4, 4, 16, &png, &view, &other_length) == CLEFI_OK && length == other_length && !memcmp(file, view, length));
  clefi_free(file);
  CHECK(clefi_clean(view, length, &file, &length) == CLEFI_OK);
  CHECK(clefi_make_clean(view, other_length, &made, &view, &other_length) == CLEFI_OK && length == other_length && !memcmp(file, view, length));
  CHECK(clefw_close(png) == CLEFW_OK && !memcmp(file, view, length) && clefw_close(made) == CLEFW_OK);
  clefi_free(file);
  CHECK(clefi_make_clean(pixels, 5, &made, &view, &length) == CLEFI_ERR_FORMAT && !made && !view && !length);
  CHECK(clefi_make_png(pixels, 4, 4, 15, &made, &view, &length) == CLEFI_ERR_ARGUMENT && !made && !view && !length);
  CHECK(clefi_make_jpeg(pixels, 4, 4, 16, 50, NULL, &view, &length) == CLEFI_ERR_ARGUMENT && clefi_make_png(pixels, 4, 4, 16, &made, NULL, &length) == CLEFI_ERR_ARGUMENT && !made);
  // A result stays in the engine that made it, which does nothing else meanwhile.
  clefw_handle results[20];
  const uint8_t* files[20];
  uint32_t lengths[20];
  for (int i = 0; i < 20; i++) {
    pixels[0] = (uint8_t)i;
    CHECK(clefi_make_png(pixels, 4, 4, 16, &results[i], &files[i], &lengths[i]) == CLEFI_OK);
    if (i % 8 == 0) clefi_trim();
  }
  for (int i = 0; i < 20; i++) {
    pixels[0] = (uint8_t)i;
    CHECK(clefi_encode_png(pixels, 4, 4, 16, &file, &length) == CLEFI_OK && length == lengths[i] && !memcmp(file, files[i], length));
    clefi_free(file);
  }
  for (int i = 0; i < 20; i++) CHECK(clefw_close(results[i]) == CLEFW_OK);
  // The rest of the memory of a large engine is given back at once.
  uint32_t side = 2500;
  uint8_t *large = malloc(4 * (size_t)side * side), *again = malloc(4 * (size_t)side * side);
  CHECK(large && again);
  for (size_t i = 0; i < (size_t)side * side; i++) {
    uint32_t noise = (uint32_t)(i * 2654435761u) >> 8 | 0xFF000000;
    memcpy(large + 4 * i, &noise, 4);
  }
  CHECK(clefi_make_png(large, side, side, 4 * side, &png, &view, &length) == CLEFI_OK);
  CHECK(clefi_decode(view, length, 0, again, 4 * (uint64_t)side * side, &width, &height) == CLEFI_OK && width == side && height == side);
  CHECK(!memcmp(large, again, 4 * (size_t)side * side) && clefw_close(png) == CLEFW_OK);
  free(large);
  free(again);
  clefi_trim();
  clefi_trim();
}

int main(int argc, char** argv) {
  CHECK(argc >= 3);
  for (int i = 3; i < argc; i++) {
    FILE* f = fopen(argv[i], "rb");
    CHECK(f && !fseek(f, 0, SEEK_END));
    long length = ftell(f);
    CHECK(length > 0 && !fseek(f, 0, SEEK_SET));
    uint8_t* data = malloc((size_t)length);
    CHECK(data && fread(data, 1, (size_t)length, f) == (size_t)length);
    fclose(f);
    add(data, (uint32_t)length);
    free(data);
  }
  add_own_files();
  api();
  counts c = {0};
  uint64_t seed = 1, h = 1;
  for (uint32_t i = 0; i < g_count; i++) h = use(h, g_files[i].data, g_files[i].length, &seed, &c);
  printf("images: %u files, %u known, %u decoded, hash %016llx\n", c.files, c.known, c.decoded, (unsigned long long)h);
  CHECK(c.known == g_count);
  uint32_t reduced = 0, jpegs = 0;
  h = 1;
  for (uint32_t i = 0; i < g_count; i++) h = in_writer(h, &g_files[i], &reduced, &jpegs);
  printf("images: %u files with clefw_image_decode and clefw_image_pixels, %u times made smaller, %u times as JPEG, the same as in steps, hash %016llx\n", g_count,
         reduced, jpegs, (unsigned long long)h);
  add_files();
  c = (counts){0};
  h = fuzz((uint32_t)atoi(argv[1]), strtoull(argv[2], NULL, 10), &c);
  printf("images: %u damaged, %u known, %u decoded, %u too large for this test, hash %016llx\n", c.files, c.known, c.decoded, c.large,
         (unsigned long long)h);
  pthread_t threads[12];
  uint64_t results[12], expected;
  worker(&expected);
  for (int i = 0; i < 12; i++) CHECK(!pthread_create(&threads[i], NULL, worker, &results[i]));
  for (int i = 0; i < 12; i++) CHECK(!pthread_join(threads[i], NULL) && results[i] == expected);
  clefi_trim();
  printf("images: 12 threads at once give the same, hash %016llx\n", (unsigned long long)expected);
  for (uint32_t i = 0; i < g_count; i++) free(g_files[i].data);
  return 0;
}
