// The C ABI of native/include/clef_writer.h on top of the native Stave engine's cwe_* exports (docs/ABI.md, "Engine exports").
// Everything in native/src is compiled for plain x86_64, so clefw_init can refuse an old CPU before engine or HarfBuzz code runs.
#include "clef_host.h"
#include "clef_table.h"
#include "clef_font_internal.h"
#include "clef_imaging.h"
#include "clef_pool.h"
#include "clef_share.h"

#include <stdlib.h>
#include <string.h>

// ---- Calls into the engine -----------------------------------------------------------------------------------------------
// Each writer or worker handle wraps a clef_session with its own 1-based Stave session id and reference-counted clef_account.

static void release(clef_session* w) {
  if (w->slot) table_leave(w->slot);
}

static void set_msg(clef_session* w, const char* text, size_t len) {
  clef_session_message(w->message, &w->message_len, text, len);
}

static void memory_message(clef_session* w) {
  const char* text = clef_account_refused(w->acct) == CLEF_REFUSED_OS
                         ? "the operating system refused memory for the document"
                         : "the document needs more than its limit of 2 GiB of memory";
  set_msg(w, text, strlen(text));
}

static int32_t leave(clef_session* w, int32_t status) {
  if (status == CLEFW_ERR_MEMORY || status == CLEFW_ERR_LIMIT || status == CLEFW_ERR_TRAP) w->poisoned = 1;
  if (status != CLEFW_OK) clef_fail_bytes(status, w->message, w->message_len);
  release(w);
  return status;
}

static int32_t start(clef_session* w) {
  if (w->poisoned) return leave(w, CLEFW_ERR_POISONED);
  return CLEFW_OK;
}

static int32_t enter_any(clefw_handle writer, clef_session** w) {
  int32_t status;
  *w = table_enter(KIND_WRITER, writer, &status);
  return *w ? start(*w) : status;
}

static int32_t enter(clefw_handle writer, clef_session** w) {
  int32_t status = enter_any(writer, w);
  if (status != CLEFW_OK || !(*w)->referred) return status;
  release(*w);
  return clef_fail(CLEFW_ERR_STATE, "an image file was not copied, so clefw_output must be called next");
}

static int32_t refuse(clef_session* w, int32_t status, const char* text) {
  set_msg(w, text, strlen(text));
  return leave(w, status);
}

static int32_t bad_argument(clef_session* w, const char* text) { return refuse(w, CLEFW_ERR_ARGUMENT, text); }

static int32_t finish_panic(clef_session* w, const clef_call_frame* frame) {
  int32_t status;
  if (clef_host_panic_is_oom() || clef_account_refused(w->acct) != CLEF_GROWN) {
    memory_message(w);
    status = CLEFW_ERR_MEMORY;
  } else {
    uint32_t len = 0;
    const char* msg = clef_host_panic_msg(&len);
    set_msg(w, msg, len);
    status = CLEFW_ERR_TRAP;
  }
  clef_host_leave(frame);
  return leave(w, status);
}

static int32_t finish_oom(clef_session* w, const clef_call_frame* frame) {
  memory_message(w);
  clef_host_leave(frame);
  return leave(w, CLEFW_ERR_MEMORY);
}

static int32_t finish(clef_session* w, const clef_call_frame* frame, uint32_t status) {
  if (clef_host_panicked()) return finish_panic(w, frame);
  w->message_len = 0;
  if (status == CLEFW_ERR_MEMORY) {
    if (clef_account_refused(w->acct) != CLEF_GROWN) {
      memory_message(w);
    } else {
      uint32_t len = cwe_error_len(w->id);
      if (clef_host_panicked()) return finish_panic(w, frame);
      const uint8_t* ptr = len ? cwe_error_ptr(w->id) : NULL;
      if (clef_host_panicked()) return finish_panic(w, frame);
      if (ptr && len) set_msg(w, (const char*)ptr, len);
      else memory_message(w);
    }
  } else if (status != CLEFW_OK) {
    uint32_t len = cwe_error_len(w->id);
    if (clef_host_panicked()) return finish_panic(w, frame);
    const uint8_t* ptr = len ? cwe_error_ptr(w->id) : NULL;
    if (clef_host_panicked()) return finish_panic(w, frame);
    if (ptr && len) set_msg(w, (const char*)ptr, len);
    else set_msg(w, "the call failed", 15);
  }
  clef_host_leave(frame);
  return leave(w, (int32_t)status);
}

static int32_t finish_os_oom(clef_session* w, const clef_call_frame* frame) {
  const char* text = "the operating system refused memory for the document";
  set_msg(w, text, strlen(text));
  clef_host_leave(frame);
  return leave(w, CLEFW_ERR_MEMORY);
}

// ---- Library -------------------------------------------------------------------------------------------------------------

CLEFW_API int32_t clefw_init(uint32_t abi_version) {
  if (abi_version != CLEFW_ABI_VERSION && abi_version != 2) return clef_fail(CLEFW_ERR_VERSION, "this clef_writer library has the ABI versions 1 and 2 only");
  if (!clef_host_init()) return clef_fail(CLEFW_ERR_CPU, "clef_writer needs a CPU with SSE4.2 and POPCNT");
  return CLEFW_OK;
}

CLEFW_API const char* clefw_build_info(void) { return "engine=" CLEF_ENGINE_SHA256 " rid=" CLEF_RID; }

// ---- Writer --------------------------------------------------------------------------------------------------------------

// A face that a writer is a user of until it has embedded the glyphs.
typedef struct kept_face {
  struct kept_face* next;
  clef_face* face;
  uint32_t font;
} kept_face;

static void leave_faces(clef_session* w) {
  for (kept_face* k; (k = w->faces);) {
    w->faces = k->next;
    table_leave(k->face->slot);
    free(k);
  }
}

static void destroy_session(clef_session* w) {
  if (!w) return;
  // Never call cwe_close on a poisoned session (its internal state may be inconsistent).
  if (!w->poisoned && w->id) {
    clef_call_frame frame;
    // Close with NULL account so global handle-table work is never charged to a closing session.
    // free_hook reads hdr->owner, so session bytes are still subtracted from w->acct.
    clef_host_enter(NULL, &frame);
    (void)cwe_close(w->id);
    clef_host_leave(&frame);
  }
  clef_account_release(w->acct);
  free(w);
}

static void end_writer(void* object) {
  clef_session* w = object;
  leave_faces(w);
  hb_blob_destroy(w->subset);
  share_release(w->share);
  destroy_session(w);
}

CLEFW_API int32_t clefw_create(const clefw_options* options, clefw_handle* writer) {
  if (!writer) return clef_fail(CLEFW_ERR_ARGUMENT, "the result pointer is null");
  *writer = 0;
  if (!clef_ready()) return clef_fail(CLEFW_ERR_STATE, "clefw_init must succeed before clefw_create");
  uint32_t flags = options && options->size >= sizeof(clefw_options) ? options->flags : 0;
  clef_session* w = calloc(1, sizeof *w);
  if (!w) return clef_fail(CLEFW_ERR_MEMORY, "the operating system refused memory for a new document");
  w->acct = clef_account_create(CLEF_SESSION_LIMIT);
  if (!w->acct) {
    free(w);
    return clef_fail(CLEFW_ERR_MEMORY, "the operating system refused memory for a new document");
  }
  static atomic_uint tokens;
  w->token = atomic_fetch_add_explicit(&tokens, 1, memory_order_relaxed) + 1;
  w->flags = flags;
  clef_call_frame frame;
  // Open with NULL account so global TABLE growth is never charged to an arbitrary session.
  clef_host_enter(NULL, &frame);
  uint32_t s = cwe_open(flags, w->token, &w->id);
  int panicked = clef_host_panicked();
  if (panicked || s != CLEFW_OK) {
    int32_t status;
    if (panicked) {
      if (clef_host_panic_is_oom() || clef_account_refused(w->acct) != CLEF_GROWN) {
        memory_message(w);
        status = CLEFW_ERR_MEMORY;
      } else {
        uint32_t len = 0;
        const char* msg = clef_host_panic_msg(&len);
        set_msg(w, msg, len);
        status = CLEFW_ERR_TRAP;
      }
      w->poisoned = 1;
    } else if (s == CLEFW_ERR_UNSUPPORTED) {
      set_msg(w, "unknown writer flags", 20);
      status = CLEFW_ERR_UNSUPPORTED;
    } else {
      set_msg(w, "the engine did not start", 24);
      status = (int32_t)s;
    }
    clef_host_leave(&frame);
    clef_fail_bytes(status, w->message, w->message_len);
    destroy_session(w);
    return status;
  }
  clef_host_leave(&frame);
  return table_add(KIND_WRITER, w, end_writer, &w->slot, writer);
}

CLEFW_API int32_t clefw_info(clefw_handle writer, uint32_t key, const uint8_t* utf8, uint32_t length) {
  clef_session* w;
  int32_t status = enter(writer, &w);
  if (status != CLEFW_OK) return status;
  if (!utf8 && length) return bad_argument(w, "the text pointer is null");
  clef_call_frame frame;
  clef_host_enter(w->acct, &frame);
  uint32_t s = cwe_info(w->id, key, utf8, length);
  return finish(w, &frame, s);
}

CLEFW_API int32_t clefw_bookmark(clefw_handle writer, const uint8_t* title, uint32_t title_length, const uint8_t* name, uint32_t name_length,
                                 uint32_t level) {
  clef_session* w;
  int32_t status = enter(writer, &w);
  if (status != CLEFW_OK) return status;
  if ((!title && title_length) || (!name && name_length)) return bad_argument(w, "a text pointer is null");
  if (title_length > INT32_MAX || name_length > INT32_MAX) return bad_argument(w, "a text is too long");
  clef_call_frame frame;
  clef_host_enter(w->acct, &frame);
  uint32_t s = cwe_bookmark(w->id, title, title_length, name, name_length, level);
  return finish(w, &frame, s);
}

// ---- What workers may know ----------------------------------------------------------------------------------------------

// Returns 0 on success, 1 on OS OOM, or engine status/panic.
static int publish_font(clef_session* w, uint32_t font, uint32_t* out_status) {
  const uint8_t* ptr = NULL;
  uint32_t len = 0;
  uint32_t s = cwe_font_face(w->id, font, &ptr, &len);
  *out_status = s;
  if (clef_host_panicked() || s != CLEFW_OK) return 0;
  if (!share_add_font(w->share, ptr, len)) return 1;
  return 0;
}

static int publish_images(clef_session* w) {
  if (!w->share) return 0;
  uint32_t templates = 0;
  uint32_t skip = share_images(w->share, &templates);
  const uint8_t* ptr = NULL;
  uint32_t len = 0, new_templates = 0;
  uint32_t s = cwe_image_facts(w->id, skip, &ptr, &len, &new_templates);
  if (clef_host_panicked() || s != CLEFW_OK) return 0;
  if (!share_add_images(w->share, ptr, len)) return 1;
  share_set_templates(w->share, new_templates);
  return 0;
}

// ---- Resources -----------------------------------------------------------------------------------------------------------

static int add_font(clef_session* w, const uint8_t* data, uint32_t length, uint32_t flags, uint32_t* font, uint32_t* out_status) {
  uint32_t id = 0;
  uint32_t s = cwe_font_add(w->id, data, length, flags, &id);
  *out_status = s;
  if (clef_host_panicked() || s != CLEFW_OK) return 0;
  if (w->share) {
    uint32_t ps = 0;
    if (publish_font(w, id, &ps)) return 1;
    *out_status = ps;
    if (clef_host_panicked() || ps != CLEFW_OK) return 0;
  }
  *font = id;
  return 0;
}

CLEFW_API int32_t clefw_font_add(clefw_handle writer, const uint8_t* data, uint32_t length, uint32_t flags, uint32_t* font) {
  if (font) *font = 0;
  clef_session* w;
  int32_t status = enter(writer, &w);
  if (status != CLEFW_OK) return status;
  if (!font || (!data && length)) return bad_argument(w, "a pointer is null");
  clef_call_frame frame;
  clef_host_enter(w->acct, &frame);
  uint32_t s = 0;
  if (add_font(w, data, length, flags, font, &s)) return finish_os_oom(w, &frame);
  return finish(w, &frame, s);
}

// Gives the engine w->subset, or the file of the face when there is none or when the engine refuses the subset.
// Returns 1 on session-quota/alloc OOM, 2 on OS OOM (share_add_font), 0 otherwise with engine status in *out_status.
static int put_font(clef_session* w, const clef_face* face, int for_pages, uint32_t flags, uint32_t* font, uint32_t* out_status) {
  uint32_t s = 0;
  int is_subset;
  do {
    is_subset = w->subset != NULL;
    if (is_subset) {
      uint32_t length = 0;
      const char* data = hb_blob_get_data(w->subset, &length);
      if (*font) s = cwe_font_data(w->id, *font, (const uint8_t*)data, length, 0);
      else if (add_font(w, (const uint8_t*)data, length, flags, font, &s)) {
        hb_blob_destroy(w->subset);
        w->subset = NULL;
        return 2;
      }
      hb_blob_destroy(w->subset);
      w->subset = NULL;
    } else {
      uint32_t length = clef_sfnt_copy(face->file, face->sfnt.directory, for_pages, NULL);
      uint8_t* tmp = clef_account_alloc(w->acct, length);
      if (!tmp) return 1;
      clef_sfnt_copy(face->file, face->sfnt.directory, for_pages, tmp);
      int oom = 0;
      if (*font) s = cwe_font_data(w->id, *font, tmp, length, 0);
      else oom = add_font(w, tmp, length, flags, font, &s);
      clef_account_free(w->acct, tmp, length);
      if (oom) return 2;
    }
    if (clef_host_panicked()) {
      *out_status = CLEFW_ERR_TRAP;
      return 0;
    }
  } while (is_subset && s == CLEFW_ERR_FORMAT);
  *out_status = s;
  return 0;
}

CLEFW_API int32_t clefw_font_face(clefw_handle writer, clefw_handle face, uint32_t flags, const uint32_t* glyphs, uint32_t count, uint32_t* font) {
  if (font) *font = 0;
  clef_session* w;
  int32_t status = enter(writer, &w);
  if (status != CLEFW_OK) return status;
  if (!font || (!glyphs && count)) return bad_argument(w, "a pointer is null");
  if (flags & ~(uint32_t)CLEFW_FONT_COLOR) return refuse(w, CLEFW_ERR_UNSUPPORTED, "unknown font flags");
  clef_face* f = table_enter(KIND_FACE, face, &status);
  if (f && count) status = clef_face_cut(f, glyphs, count, &w->subset);
  if (status != CLEFW_OK && status != CLEFW_ERR_FORMAT) {
    if (f) table_leave(f->slot);
    release(w);
    return status;
  }
  clef_call_frame frame;
  clef_host_enter(w->acct, &frame);
  int late = !count && !(w->flags & CLEFW_FLAG_RASTER);
  uint32_t s = 0;
  int oom = put_font(w, f, late, late ? flags | CLEFW_FONT_LATE : flags, font, &s);
  if (oom || clef_host_panicked()) {
    table_leave(f->slot);
    *font = 0;
    if (oom == 2) return finish_os_oom(w, &frame);
    return oom ? finish_oom(w, &frame) : finish_panic(w, &frame);
  }
  if (s == CLEFW_OK && late) {
    kept_face* kept = malloc(sizeof *kept);
    if (!kept) {
      table_leave(f->slot);
      *font = 0;
      return finish_os_oom(w, &frame);
    }
    *kept = (kept_face){w->faces, f, *font};
    w->faces = kept;
  } else {
    table_leave(f->slot);
  }
  return finish(w, &frame, s);
}

CLEFW_API int32_t clefw_face_check(clefw_handle face) {
  clefw_handle writer;
  uint32_t font;
  int32_t status = clefw_create(NULL, &writer);
  if (status != CLEFW_OK) return status;
  status = clefw_font_face(writer, face, CLEFW_FONT_COLOR, NULL, 0, &font);
  clefw_close(writer);
  return status;
}

CLEFW_API int32_t clefw_font_glyphs(clefw_handle writer, uint32_t font, const uint32_t** glyphs, uint32_t* count) {
  if (glyphs) *glyphs = NULL;
  if (count) *count = 0;
  clef_session* w;
  int32_t status = enter(writer, &w);
  if (status != CLEFW_OK) return status;
  if (!glyphs || !count) return bad_argument(w, "a pointer is null");
  clef_call_frame frame;
  clef_host_enter(w->acct, &frame);
  const uint32_t* ptr = NULL;
  uint32_t n = 0;
  uint32_t s = cwe_font_glyphs(w->id, font, &ptr, &n);
  if (!clef_host_panicked() && s == CLEFW_OK) {
    *glyphs = n ? ptr : NULL;
    *count = n;
  }
  return finish(w, &frame, s);
}

CLEFW_API int32_t clefw_font_data(clefw_handle writer, uint32_t font, const uint8_t* data, uint32_t length, uint32_t flags) {
  clef_session* w;
  int32_t status = enter(writer, &w);
  if (status != CLEFW_OK) return status;
  if (!data && length) return bad_argument(w, "a pointer is null");
  clef_call_frame frame;
  clef_host_enter(w->acct, &frame);
  uint32_t s = cwe_font_data(w->id, font, data, length, flags);
  return finish(w, &frame, s);
}

static int32_t image_begin(clefw_handle writer, clef_session** w, const clefw_image_options* options, uint32_t known, clefw_image_options* o,
                           clefw_image_info* info) {
  int sized = info && info->size >= sizeof *info;
  if (sized) *info = (clefw_image_info){.size = info->size};
  int32_t status = enter(writer, w);
  if (status != CLEFW_OK) return status;
  if (!sized) return bad_argument(*w, "the pointer for the result is null, or its size is not set");
  *o = (clefw_image_options){0};
  if (options) memcpy(o, options, options->size < sizeof *o ? options->size : sizeof *o);
  if (o->jpeg_quality > 100) return bad_argument(*w, "the JPEG quality is above 100");
  return o->flags & ~known ? refuse(*w, CLEFW_ERR_UNSUPPORTED, "an unknown flag for an image") : CLEFW_OK;
}

static int image_done(clef_session* w, const uint32_t r[5], clefw_image_info* info) {
  if (publish_images(w)) return 1;
  if (clef_host_panicked()) return 0;
  *info = (clefw_image_info){info->size, r[0], r[1], r[2], r[3], r[4]};
  return 0;
}

CLEFW_API int32_t clefw_image_add(clefw_handle writer, const uint8_t* data, uint32_t length, const clefw_image_options* options, clefw_image_info* info) {
  clef_session* w;
  clefw_image_options o;
  int32_t status = image_begin(writer, &w, options, CLEFW_IMAGE_REPEAT | CLEFW_IMAGE_REENCODE | CLEFW_IMAGE_REFER, &o, info);
  if (status != CLEFW_OK) return status;
  if (!data && length) return bad_argument(w, "a pointer is null");
  clef_call_frame frame;
  clef_host_enter(w->acct, &frame);
  uint32_t size = 0, s = 0, r[5] = {0};
  do {
    size = o.flags & CLEFW_IMAGE_REFER ? clef_window(data, length, size) : length;
    s = cwe_image_add(w->id, data, size, length, o.max_pixels, o.jpeg_quality, o.flags, r);
    if (clef_host_panicked()) return finish_panic(w, &frame);
  } while (s == CLEFW_OK && !r[1]);
  if (s == CLEFW_OK) {
    w->referred = r[0] & CLEFW_IMAGE_REFERRED;
    if (w->referred && (w->flags & CLEFW_FLAG_PDFA) && length) {
      (void)cwe_image_outside(w->id, data, length);
      if (clef_host_panicked()) return finish_panic(w, &frame);
    }
    if (image_done(w, r, info)) return finish_os_oom(w, &frame);
  }
  return finish(w, &frame, s);
}

static int32_t check_pixels(clef_session* w, const uint8_t* rgba, uint32_t width, uint32_t height, uint32_t stride) {
  if (width == 0 || height == 0) return bad_argument(w, "an image side is 0");
  if (!rgba) return bad_argument(w, "a pointer is null");
  if (stride < (uint64_t)width * 4) return bad_argument(w, "the stride is smaller than a row");
  return CLEFW_OK;
}

// Copies RGB planes and, unless opaque, alpha plane into a quota-checked temporary buffer.
static uint8_t* copy_pixels(clef_session* w, const uint8_t* rgba, uint32_t width, uint32_t height, uint32_t stride, int opaque, size_t* out_size) {
  size_t count = (size_t)width * (size_t)height;
  size_t bpp = opaque ? 3 : 4;
  if (height && count > SIZE_MAX / bpp) {
    *out_size = SIZE_MAX;
    return NULL;
  }
  size_t total = count * bpp;
  *out_size = total;
  uint8_t* buf = clef_account_alloc(w->acct, total);
  if (!buf) return NULL;
  uint8_t* color = buf;
  uint8_t* alpha = buf + 3 * count;
  for (uint32_t y = 0; y < height; y++) {
    const uint8_t* from = rgba + (uint64_t)stride * y;
    for (uint32_t x = 0; x < width; x++, color += 3) {
      color[0] = from[4 * x];
      color[1] = from[4 * x + 1];
      color[2] = from[4 * x + 2];
    }
    for (uint32_t x = 0; x < width && !opaque; x++) *alpha++ = from[4 * x + 3];
  }
  return buf;
}

static int is_opaque(const uint8_t* rgba, uint32_t width, uint32_t height, uint32_t stride) {
  uint32_t y = 0;
  while (y < height && clefi_is_opaque(rgba + (uint64_t)stride * y, width)) y++;
  return y == height;
}

#define MAX_PIXELS ((uint32_t)1 << 28)
#define MAX_JPEG_SIDE 65500

CLEFW_API int32_t clefw_image_pixels(clefw_handle writer, const uint8_t* rgba, uint32_t width, uint32_t height, uint32_t stride, const clefw_image_options* options,
                                     clefw_image_info* info) {
  clef_session* w;
  clefw_image_options o;
  int32_t status = image_begin(writer, &w, options, CLEFW_IMAGE_REPEAT | CLEFW_IMAGE_REENCODE, &o, info);
  if (status == CLEFW_OK) status = check_pixels(w, rgba, width, height, stride);
  if (status != CLEFW_OK) return status;
  if (width > MAX_PIXELS / height) return refuse(w, CLEFW_ERR_FORMAT, "the image has more than 2^28 pixels");
  clef_call_frame frame;
  clef_host_enter(w->acct, &frame);
  uint32_t new_width = 0, new_height = 0;
  uint32_t s = cwe_image_fit(w->id, width, height, o.max_pixels, &new_width, &new_height);
  if (clef_host_panicked()) return finish_panic(w, &frame);
  if (s != CLEFW_OK) return finish(w, &frame, s);

  uint8_t* small = NULL;
  size_t small_size = 0;
  clefw_handle jpeg = 0;
  const uint8_t* file = NULL;
  uint32_t length = 0;
  if (new_width != width || new_height != height) {
    size_t px = (size_t)new_width * (size_t)new_height;
    if (new_height && px > SIZE_MAX / 4) return finish_oom(w, &frame);
    small_size = px * 4;
    small = clef_account_alloc(w->acct, small_size);
    if (!small) return finish_oom(w, &frame);
    status = clef_resize(rgba, width, height, stride, CLEFI_CUBIC, small, new_width, new_height);
    rgba = small;
    width = new_width;
    height = new_height;
    stride = 4 * width;
  }
  int opaque = status == CLEFW_OK && is_opaque(rgba, width, height, stride);
  if (opaque && o.jpeg_quality && !(w->flags & CLEFW_FLAG_RASTER) && width <= MAX_JPEG_SIDE && height <= MAX_JPEG_SIDE) {
    status = clefi_make_jpeg(rgba, width, height, stride, o.jpeg_quality, &jpeg, &file, &length);
  }
  if (status != CLEFW_OK) {
    if (small) clef_account_free(w->acct, small, small_size);
    if (jpeg) clefw_close(jpeg);
    clef_host_leave(&frame);
    release(w);
    return status;
  }
  uint32_t r[5] = {0};
  if (file) {
    s = cwe_image_add(w->id, file, length, length, 0, 0, o.flags, r);
  } else {
    size_t tmp_size = 0;
    uint8_t* tmp = copy_pixels(w, rgba, width, height, stride, opaque, &tmp_size);
    if (!tmp) {
      if (small) clef_account_free(w->acct, small, small_size);
      if (jpeg) clefw_close(jpeg);
      return finish_oom(w, &frame);
    }
    s = cwe_image_pixels(w->id, tmp, width, height, (uint32_t)opaque, o.flags, r);
    clef_account_free(w->acct, tmp, tmp_size);
  }
  if (small) clef_account_free(w->acct, small, small_size);
  if (jpeg) clefw_close(jpeg);
  if (clef_host_panicked()) return finish_panic(w, &frame);
  if (s == CLEFW_OK && image_done(w, r, info)) return finish_os_oom(w, &frame);
  return finish(w, &frame, s);
}

CLEFW_API int32_t clefw_form_pdf(clefw_handle writer, const uint8_t* pdf, uint32_t length, uint32_t page,
                                 uint32_t* image, float* width, float* height) {
  if (image) *image = 0;
  if (width) *width = 0;
  if (height) *height = 0;
  clef_session* w;
  int32_t status = enter(writer, &w);
  if (status != CLEFW_OK) return status;
  if (!image || !width || !height || (!pdf && length)) return bad_argument(w, "a pointer is null");
  clef_call_frame frame;
  clef_host_enter(w->acct, &frame);
  uint32_t r[3] = {0};
  uint32_t s = cwe_form_pdf(w->id, pdf, length, page, r);
  if (!clef_host_panicked() && s == CLEFW_OK) {
    if (publish_images(w)) return finish_os_oom(w, &frame);
    if (!clef_host_panicked()) {
      *image = r[0];
      memcpy(width, &r[1], 4);
      memcpy(height, &r[2], 4);
    }
  }
  return finish(w, &frame, s);
}

// ---- Templates -----------------------------------------------------------------------------------------------------------

CLEFW_API int32_t clefw_template_reserve(clefw_handle writer, uint32_t* id) {
  if (id) *id = 0;
  clef_session* w;
  int32_t status = enter(writer, &w);
  if (status != CLEFW_OK) return status;
  if (!id) return bad_argument(w, "a pointer is null");
  clef_call_frame frame;
  clef_host_enter(w->acct, &frame);
  uint32_t n = 0;
  uint32_t s = cwe_template_reserve(w->id, &n);
  if (!clef_host_panicked() && s == CLEFW_OK) {
    if (publish_images(w)) return finish_os_oom(w, &frame);
    if (!clef_host_panicked()) *id = n;
  }
  return finish(w, &frame, s);
}

CLEFW_API int32_t clefw_template_fill(clefw_handle writer, uint32_t id, const uint8_t* commands, uint32_t length) {
  clef_session* w;
  int32_t status = enter(writer, &w);
  if (status != CLEFW_OK) return status;
  if (!commands && length) return bad_argument(w, "the page stream pointer is null");
  clef_call_frame frame;
  clef_host_enter(w->acct, &frame);
  uint32_t s = cwe_template_fill(w->id, id, commands, length);
  return finish(w, &frame, s);
}

// ---- Pages and output ----------------------------------------------------------------------------------------------------

CLEFW_API int32_t clefw_page(clefw_handle writer, float width, float height, const uint8_t* commands, uint32_t length) {
  clef_session* w;
  int32_t status = enter(writer, &w);
  if (status != CLEFW_OK) return status;
  if (!commands && length) return bad_argument(w, "the page stream pointer is null");
  clef_call_frame frame;
  clef_host_enter(w->acct, &frame);
  uint32_t s = cwe_page(w->id, width, height, commands, length);
  return finish(w, &frame, s);
}

static int embed_faces(clef_session* w, uint32_t* out_status) {
  uint32_t s = CLEFW_OK;
  for (kept_face* k = w->faces; k && s == CLEFW_OK; k = k->next) {
    const uint32_t* glyphs = NULL;
    uint32_t count = 0;
    s = cwe_font_glyphs(w->id, k->font, &glyphs, &count);
    if (clef_host_panicked() || s != CLEFW_OK || !count) continue;
    if (clef_face_cut(k->face, glyphs, count, &w->subset) == CLEFW_ERR_MEMORY) return 2;
    int oom = put_font(w, k->face, 0, 0, &k->font, &s);
    if (oom) return oom;
    if (clef_host_panicked()) return 0;
  }
  *out_status = s;
  return 0;
}

typedef struct {
  clefw_handle face, buffer;
} subset_state;

static void subset_end(subset_state* s) {
  if (s->face) clefw_close(s->face);
  if (s->buffer) clefw_close(s->buffer);
  s->face = s->buffer = 0;
}

static int subset_fonts(clef_session* w, subset_state* s) {
  for (uint32_t font = 1;; font++) {
    uint32_t exists = 0, length = 0;
    const uint8_t* font_ptr = NULL;
    if (cwe_font_whole(w->id, font, &exists, &font_ptr, &length) != CLEFW_OK || clef_host_panicked() || !exists) return 0;
    if (!length) continue;
    int32_t status = clefw_face_open(font_ptr, length, 0, 0, &s->face);
    if (status == CLEFW_OK) status = clefw_buffer_create(&s->buffer);
    const uint8_t* data = NULL;
    const uint32_t* glyphs = NULL;
    uint32_t gcount = 0;
    if (status == CLEFW_OK && cwe_font_glyphs(w->id, font, &glyphs, &gcount) == CLEFW_OK && !clef_host_panicked()) {
      status = clefw_face_subset(s->face, s->buffer, glyphs, gcount, 0, &data, &length);
    }
    if (status == CLEFW_ERR_MEMORY) {
      subset_end(s);
      return 1;
    }
    if (clef_host_panicked()) {
      subset_end(s);
      return 0;
    }
    if (status == CLEFW_OK && data) {
      (void)cwe_font_data(w->id, font, data, length, 0);
      if (clef_host_panicked()) {
        subset_end(s);
        return 0;
      }
    }
    subset_end(s);
  }
}

CLEFW_API int32_t clefw_finish(clefw_handle writer) {
  clef_session* w;
  int32_t status = enter(writer, &w);
  if (status != CLEFW_OK) return status;
  clef_call_frame frame;
  clef_host_enter(w->acct, &frame);
  uint32_t s = 0;
  int embed_oom = embed_faces(w, &s);
  if (embed_oom == 2) return finish_os_oom(w, &frame);
  if (embed_oom) return finish_oom(w, &frame);
  if (clef_host_panicked()) return finish_panic(w, &frame);
  if (s == CLEFW_OK) {
    s = cwe_check_finish(w->id);
    if (clef_host_panicked()) return finish_panic(w, &frame);
  }
  if (s != CLEFW_OK) return finish(w, &frame, s);
  subset_state subset = {0, 0};
  if (subset_fonts(w, &subset)) return finish_os_oom(w, &frame);
  if (clef_host_panicked()) return finish_panic(w, &frame);
  s = cwe_finish(w->id);
  if (!clef_host_panicked()) {
    w->finished = s == CLEFW_OK;
    if (w->finished) leave_faces(w);
  }
  return finish(w, &frame, s);
}

CLEFW_API int32_t clefw_output(clefw_handle writer, const uint8_t** data, uint32_t* length) {
  if (data) *data = NULL;
  if (length) *length = 0;
  clef_session* w;
  int32_t status = enter_any(writer, &w);
  if (status != CLEFW_OK) return status;
  if (!data || !length) return bad_argument(w, "a pointer is null");
  clef_call_frame frame;
  clef_host_enter(w->acct, &frame);
  const uint8_t* ptr = NULL;
  uint32_t n = 0;
  uint32_t s = cwe_output(w->id, &ptr, &n);
  w->referred = 0;
  if (!clef_host_panicked() && s == CLEFW_OK) {
    *data = n ? ptr : NULL;
    *length = n;
  }
  return finish(w, &frame, s);
}

CLEFW_API int32_t clefw_render(clefw_handle writer, uint32_t page, uint32_t width, uint32_t height, float scale,
                               uint32_t background, const uint8_t** pixels, uint32_t* length) {
  if (pixels) *pixels = NULL;
  if (length) *length = 0;
  clef_session* w;
  int32_t status = enter(writer, &w);
  if (status != CLEFW_OK) return status;
  if (!pixels || !length) return bad_argument(w, "a pointer is null");
  clef_call_frame frame;
  clef_host_enter(w->acct, &frame);
  const uint8_t* ptr = NULL;
  uint32_t n = 0;
  uint32_t s = cwe_render(w->id, page, width, height, scale, background, &ptr, &n);
  if (!clef_host_panicked() && s == CLEFW_OK) {
    *pixels = n ? ptr : NULL;
    *length = n;
  }
  return finish(w, &frame, s);
}

CLEFW_API int32_t clefw_render_into(clefw_handle writer, uint32_t page, uint32_t width, uint32_t height, float scale,
                                    uint32_t background, uint8_t* pixels, uint64_t capacity, uint32_t stride) {
  clef_session* w;
  int32_t status = enter(writer, &w);
  if (status != CLEFW_OK) return status;
  uint64_t row = (uint64_t)width * 4;
  if (!pixels) return bad_argument(w, "a pointer is null");
  if (stride < row) return bad_argument(w, "the stride is smaller than a row");
  if (height && (uint64_t)stride * (height - 1) + row > capacity) return bad_argument(w, "the buffer is too small");
  clef_call_frame frame;
  clef_host_enter(w->acct, &frame);
  const uint8_t* from = NULL;
  uint32_t n = 0;
  uint32_t s = cwe_render(w->id, page, width, height, scale, background, &from, &n);
  if (!clef_host_panicked() && s == CLEFW_OK) {
    if (stride == row) memcpy(pixels, from, row * height);
    else for (uint32_t y = 0; y < height; y++) memcpy(pixels + (uint64_t)stride * y, from + row * y, row);
  }
  return finish(w, &frame, s);
}

CLEFW_API int32_t clefw_render_png(clefw_handle writer, uint32_t page, uint32_t width, uint32_t height, float scale,
                                   uint32_t background, const uint8_t** png, uint32_t* length) {
  if (png) *png = NULL;
  if (length) *length = 0;
  clef_session* w;
  int32_t status = enter(writer, &w);
  if (status != CLEFW_OK) return status;
  if (!png || !length) return bad_argument(w, "a pointer is null");
  clef_call_frame frame;
  clef_host_enter(w->acct, &frame);
  const uint8_t* ptr = NULL;
  uint32_t n = 0;
  uint32_t s = cwe_render_png(w->id, page, width, height, scale, background, &ptr, &n);
  if (!clef_host_panicked() && s == CLEFW_OK) {
    *png = n ? ptr : NULL;
    *length = n;
  }
  return finish(w, &frame, s);
}

// ---- Workers -------------------------------------------------------------------------------------------------------------

typedef struct {
  clef_session* engine;
  clef_share* share;
  uint32_t images_length, templates;
  uint32_t font_capacity;
  uint8_t* fonts;
} clef_worker;

static void end_worker(void* object) {
  clef_worker* k = object;
  if (k->engine) {
    clef_session* w = k->engine;
    if (!w->poisoned && w->id) {
      clef_call_frame frame;
      // Close with NULL account so global handle-table work is never charged to a closing session.
      clef_host_enter(NULL, &frame);
      (void)cwe_worker_close(w->id);
      clef_host_leave(&frame);
    }
    clef_account_release(w->acct);
    free(w);
  }
  share_release(k->share);
  free(k->fonts);
  free(k);
}

static int32_t worker_open(clef_share* share, clefw_handle* worker) {
  clef_worker* k = calloc(1, sizeof *k);
  if (!k) return CLEFW_ERR_MEMORY;
  k->share = share;
  share_keep(share);
  clef_session* w = calloc(1, sizeof *w);
  if (!w) {
    end_worker(k);
    return CLEFW_ERR_MEMORY;
  }
  w->acct = clef_account_create(CLEF_SESSION_LIMIT);
  if (!w->acct) {
    free(w);
    end_worker(k);
    return CLEFW_ERR_MEMORY;
  }
  k->engine = w;
  clef_call_frame frame;
  // Open with NULL account so global TABLE growth is never charged to an arbitrary session.
  clef_host_enter(NULL, &frame);
  uint32_t s = cwe_worker_open(share_flags(share), share_token(share), &w->id);
  int panicked = clef_host_panicked();
  int oom = panicked && (clef_host_panic_is_oom() || clef_account_refused(w->acct) != CLEF_GROWN);
  if (panicked && !oom) {
    uint32_t len = 0;
    const char* msg = clef_host_panic_msg(&len);
    set_msg(w, msg, len);
  }
  clef_host_leave(&frame);
  if (panicked || s != CLEFW_OK) {
    int32_t status = panicked ? (oom ? CLEFW_ERR_MEMORY : CLEFW_ERR_TRAP) : (int32_t)s;
    if (panicked) {
      w->poisoned = 1;
      if (!oom && w->message_len) clef_fail_bytes(status, w->message, w->message_len);
    }
    end_worker(k);
    return status;
  }
  return table_add(KIND_WORKER, k, end_worker, &k->engine->slot, worker);
}

CLEFW_API int32_t clefw_worker_create(clefw_handle writer, clefw_handle* worker) {
  if (worker) *worker = 0;
  clef_session* w;
  int32_t status = enter(writer, &w);
  if (status != CLEFW_OK) return status;
  if (!worker) return bad_argument(w, "a pointer is null");
  if (w->finished) {
    release(w);
    return clef_fail(CLEFW_ERR_STATE, "the document is already finished");
  }
  clef_call_frame frame;
  clef_host_enter(w->acct, &frame);
  if (!w->share) {
    w->share = share_create(w->flags, w->token);
    if (!w->share) return finish_os_oom(w, &frame);
    uint32_t s = 0;
    for (uint32_t font = 1;; font++) {
      if (publish_font(w, font, &s)) {
        share_release(w->share);
        w->share = NULL;
        return finish_os_oom(w, &frame);
      }
      if (clef_host_panicked()) {
        share_release(w->share);
        w->share = NULL;
        return finish_panic(w, &frame);
      }
      if (s != CLEFW_OK) break;
    }
    if (s != CLEFW_ERR_ARGUMENT) {
      share_release(w->share);
      w->share = NULL;
      return finish(w, &frame, s);
    }
    if (publish_images(w)) {
      share_release(w->share);
      w->share = NULL;
      return finish_os_oom(w, &frame);
    }
    if (clef_host_panicked()) {
      share_release(w->share);
      w->share = NULL;
      return finish_panic(w, &frame);
    }
  }
  clef_host_leave(&frame);
  status = worker_open(w->share, worker);
  release(w);
  if (status == CLEFW_OK) return CLEFW_OK;
  if (status == CLEFW_ERR_TRAP) return status;
  return clef_fail(status, status == CLEFW_ERR_MEMORY ? "the operating system refused memory for a worker" : "the engine of the worker did not start");
}

CLEFW_API uint64_t clefw_memory_size(clefw_handle writer) {
  int32_t status;
  uint32_t kind = writer >> 56 == KIND_WORKER ? KIND_WORKER : KIND_WRITER;
  void* object = table_enter(kind, writer, &status);
  if (!object) return 0;
  clef_session* w = kind == KIND_WORKER ? ((clef_worker*)object)->engine : object;
  uint64_t size = clef_account_live(w->acct);
  table_leave(w->slot);
  return size;
}

static int load_font(clef_worker* k, uint32_t id) {
  clef_session* w = k->engine;
  uint32_t length = 0;
  if (id < k->font_capacity && k->fonts[id]) return 0;
  const uint8_t* face = share_font(k->share, id, &length);
  if (!face) return 0;
  if (id >= k->font_capacity) {
    uint32_t capacity = id * 2 + 8;
    uint8_t* fonts = realloc(k->fonts, capacity);
    if (!fonts) return 1;
    memset(fonts + k->font_capacity, 0, capacity - k->font_capacity);
    k->fonts = fonts;
    k->font_capacity = capacity;
  }
  uint32_t s = cwe_worker_font(w->id, id, face, length);
  if (clef_host_panicked() || s != CLEFW_OK) return 0;
  k->fonts[id] = 1;
  return 0;
}

static uint32_t read_u32(const uint8_t* p) {
  uint32_t v;
  memcpy(&v, p, 4);
  return v;
}

static int catch_up(clef_worker* k, const uint8_t* commands, uint32_t length, uint32_t* out_status) {
  clef_session* w = k->engine;
  *out_status = CLEFW_OK;
  uint32_t templates = 0;
  uint32_t images_length = share_images(k->share, &templates);
  if (images_length != k->images_length || templates != k->templates) {
    uint32_t more = images_length - k->images_length;
    uint8_t* tmp = more ? clef_account_alloc(w->acct, more) : NULL;
    if (more && !tmp) return 1;
    if (more) share_copy_images(k->share, k->images_length, more, tmp);
    uint32_t s = cwe_worker_images(w->id, tmp, more, templates);
    if (tmp) clef_account_free(w->acct, tmp, more);
    if (clef_host_panicked()) return 0;
    if (s != CLEFW_OK) {
      *out_status = s;
      return 0;
    }
    k->images_length = images_length;
    k->templates = templates;
  }
  for (uint64_t at = 0; at + 8 <= length;) {
    uint32_t op = read_u32(commands + at), size = read_u32(commands + at + 4);
    at += 8;
    if (size > length - at) return 0;
    if (op == CLEFW_OP_GLYPHS && size >= 4) {
      if (load_font(k, read_u32(commands + at))) return 2;
      if (clef_host_panicked()) return 0;
    }
    if (op == CLEFW_OP_TEXT && size >= 32) {
      if (load_font(k, read_u32(commands + at + 28))) return 2;
      if (clef_host_panicked()) return 0;
    }
    at += size;
  }
  return 0;
}

static int32_t worker_make(clefw_handle worker, uint32_t template_id, float width, float height, const uint8_t* commands, uint32_t length,
                           const uint8_t** part, uint32_t* part_length) {
  if (part) *part = NULL;
  if (part_length) *part_length = 0;
  int32_t status;
  clef_worker* k = table_enter(KIND_WORKER, worker, &status);
  if (!k) return status;
  clef_session* w = k->engine;
  if ((status = start(w)) != CLEFW_OK) return status;
  if (!part || !part_length) return bad_argument(w, "a pointer is null");
  if (!commands && length) return bad_argument(w, "the page stream pointer is null");
  clef_call_frame frame;
  clef_host_enter(w->acct, &frame);
  uint32_t catch_status = CLEFW_OK;
  int catch_oom = catch_up(k, commands, length, &catch_status);
  if (catch_oom == 2) return finish_os_oom(w, &frame);
  if (catch_oom) return finish_oom(w, &frame);
  if (clef_host_panicked()) return finish_panic(w, &frame);
  if (catch_status != CLEFW_OK) return finish(w, &frame, catch_status);
  const uint8_t* ptr = NULL;
  uint32_t n = 0;
  uint32_t s = cwe_worker_make(w->id, template_id, width, height, commands, length, &ptr, &n);
  if (!clef_host_panicked() && s == CLEFW_OK) {
    *part = n ? ptr : NULL;
    *part_length = n;
  }
  return finish(w, &frame, s);
}

CLEFW_API int32_t clefw_worker_page(clefw_handle worker, float width, float height, const uint8_t* commands, uint32_t length,
                                    const uint8_t** part, uint32_t* part_length) {
  return worker_make(worker, 0, width, height, commands, length, part, part_length);
}

CLEFW_API int32_t clefw_worker_template(clefw_handle worker, uint32_t id, const uint8_t* commands, uint32_t length,
                                        const uint8_t** part, uint32_t* part_length) {
  return worker_make(worker, id ? id : UINT32_MAX, 0, 0, commands, length, part, part_length);
}

CLEFW_API int32_t clefw_part_add(clefw_handle writer, const uint8_t* part, uint32_t length) {
  clef_session* w;
  int32_t status = enter(writer, &w);
  if (status != CLEFW_OK) return status;
  if (!part && length) return bad_argument(w, "a pointer is null");
  clef_call_frame frame;
  clef_host_enter(w->acct, &frame);
  uint32_t s = cwe_part_add(w->id, part, length);
  return finish(w, &frame, s);
}

// ---- Old names -----------------------------------------------------------------------------------------------------------

CLEFW_API int32_t clefw_destroy(clefw_handle writer) { return writer ? clefw_close(writer) : CLEFW_OK; }
CLEFW_API int32_t clefw_worker_destroy(clefw_handle worker) { return clefw_destroy(worker); }

CLEFW_API uint32_t clefw_error(clefw_handle writer, uint8_t* utf8, uint32_t capacity) {
  (void)writer;
  return clefw_last_error(utf8, capacity);
}
CLEFW_API uint32_t clefw_worker_error(clefw_handle worker, uint8_t* utf8, uint32_t capacity) { return clefw_error(worker, utf8, capacity); }

CLEFW_API uint64_t clefw_worker_memory_size(clefw_handle worker) { return clefw_memory_size(worker); }

CLEFW_API int32_t clefw_image_file(clefw_handle writer, const uint8_t* data, uint32_t length, uint32_t flags,
                                   uint32_t* image, uint32_t* width, uint32_t* height) {
  if (image) *image = 0;
  if (width) *width = 0;
  if (height) *height = 0;
  clef_session* w;
  int32_t status = enter(writer, &w);
  if (status != CLEFW_OK) return status;
  if (!image || !width || !height || (!data && length)) return bad_argument(w, "a pointer is null");
  clef_call_frame frame;
  clef_host_enter(w->acct, &frame);
  uint32_t r[3] = {0};
  uint32_t s = cwe_image_file(w->id, data, length, flags, r);
  if (!clef_host_panicked() && s == CLEFW_OK) {
    if (publish_images(w)) return finish_os_oom(w, &frame);
    if (!clef_host_panicked()) {
      *image = r[0];
      *width = r[1];
      *height = r[2];
    }
  }
  return finish(w, &frame, s);
}

CLEFW_API int32_t clefw_image_decode(clefw_handle writer, const uint8_t* data, uint32_t length, const clefw_image_options* options,
                                     uint32_t* image, uint32_t* width, uint32_t* height, uint32_t* orientation) {
  if (image) *image = 0;
  if (width) *width = 0;
  if (height) *height = 0;
  if (orientation) *orientation = 0;
  clef_session* w;
  int32_t status = enter(writer, &w);
  if (status != CLEFW_OK) return status;
  if (!image || !width || !height || !orientation || (!data && length)) return bad_argument(w, "a pointer is null");
  clefw_image_options o = {0};
  if (options) memcpy(&o, options, options->size < sizeof o ? options->size : sizeof o);
  clef_call_frame frame;
  clef_host_enter(w->acct, &frame);
  uint32_t r[4] = {0};
  uint32_t s = cwe_image_decode(w->id, data, length, o.max_pixels, o.jpeg_quality, o.flags, r);
  if (!clef_host_panicked() && s == CLEFW_OK) {
    if (publish_images(w)) return finish_os_oom(w, &frame);
    if (!clef_host_panicked()) {
      *image = r[0];
      *width = r[1];
      *height = r[2];
      *orientation = r[3];
    }
  }
  return finish(w, &frame, s);
}

CLEFW_API int32_t clefw_image_rgba(clefw_handle writer, const uint8_t* pixels, uint32_t width, uint32_t height,
                                   uint32_t stride, uint32_t flags, uint32_t* image) {
  if (image) *image = 0;
  clef_session* w;
  int32_t status = enter(writer, &w);
  if (status != CLEFW_OK) return status;
  if (!image) return bad_argument(w, "a pointer is null");
  if ((status = check_pixels(w, pixels, width, height, stride)) != CLEFW_OK) return status;
  clef_call_frame frame;
  clef_host_enter(w->acct, &frame);
  uint64_t row = (uint64_t)width * 4;
  if (height && row > SIZE_MAX / height) return finish_oom(w, &frame);
  size_t total = (size_t)(row * height);
  // Copy into a temporary buffer so the caller's `const uint8_t* pixels` is never mutated.
  uint8_t* tmp = clef_account_alloc(w->acct, total);
  if (!tmp) return finish_oom(w, &frame);
  for (uint32_t y = 0; y < height; y++) memcpy(tmp + row * y, pixels + (uint64_t)stride * y, (size_t)row);
  uint32_t id = 0;
  uint32_t s = cwe_image_rgba(w->id, tmp, width, height, flags, &id);
  clef_account_free(w->acct, tmp, total);
  if (!clef_host_panicked() && s == CLEFW_OK) {
    if (publish_images(w)) return finish_os_oom(w, &frame);
    if (!clef_host_panicked()) *image = id;
  }
  return finish(w, &frame, s);
}
