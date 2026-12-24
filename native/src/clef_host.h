// Host runtime bridge for the native Stave `kind = "lib"` (`host = "hooks"`, `panic = "return"`, `stack = "1MiB"`) object.
// Shared by native/src/clef_writer.c, native/src/clef_zip.c, and imaging/native/clef_imaging.c.
#ifndef CLEF_HOST_H
#define CLEF_HOST_H

#include <stdatomic.h>
#include <stddef.h>
#include <stdint.h>

#ifdef _WIN32
#define RT_EXPORT __declspec(dllexport)
#else
#define RT_EXPORT __attribute__((visibility("default")))
#endif

#define CLEF_MESSAGE_CAP 1024
#define CLEF_SESSION_LIMIT ((size_t)2 << 30)

// Panic kind used to detect out-of-memory traps from Stave's native library contract.
enum {
  STAVE_PANIC_OOM = 4
};

// Why a session memory request was refused.
enum {
  CLEF_GROWN = 0,
  CLEF_REFUSED_LIMIT = 1,
  CLEF_REFUSED_OS = 2
};

typedef struct stave_hooks {
  uint32_t size;       /* sizeof(stave_hooks) */
  uint32_t version;    /* 1 */
  void* ctx;           /* first argument of every hook */
  void* (*alloc)(void* ctx, size_t size, size_t align);
  void (*free)(void* ctx, void* p, size_t size, size_t align);
  void* (*realloc)(void* ctx, void* p, size_t old_size, size_t align, size_t new_size);
  void* (*map)(void* ctx, size_t size, size_t align);
  void (*unmap)(void* ctx, void* p, size_t size);
  void (*panic)(void* ctx, const uint8_t* msg, size_t len, uint32_t kind);
  void (*abort)(void* ctx);
  int32_t (*wait)(void* ctx, uint32_t* addr, uint32_t expected, uint64_t timeout_ns);
  void (*wake)(void* ctx, uint32_t* addr, uint32_t n);
} stave_hooks;

_Static_assert(sizeof(stave_hooks) == 88, "stave_hooks must be 88 bytes");

// Stave hook registration export (all stave_* symbols are kept local by clef_writer.vers).
uint32_t stave_set_hooks(const stave_hooks* hooks);

// Reference-counted per-session memory accounting.
typedef struct clef_account clef_account;

clef_account* clef_account_create(size_t limit);
void clef_account_release(clef_account* acct);
size_t clef_account_live(const clef_account* acct);
int clef_account_refused(const clef_account* acct);
// Temporary C-side allocation accounted against `acct` (may be NULL).
void* clef_account_alloc(clef_account* acct, size_t size);
void clef_account_free(clef_account* acct, void* ptr, size_t size);

// One-time thread-safe initialization: checks SSE4.2+POPCNT on x86-64 and registers Stave hooks.
// Returns 1 when ready, 0 when the CPU lacks required features or hook registration failed.
int clef_host_init(void);
// 1 after clef_host_init has succeeded in this process. Used by native/harfbuzz/*.c.
int clef_ready(void);

// Thread-local call scope: binds `acct` (may be NULL) and clears panic flag.
typedef struct {
  clef_account* prev_account;
  int prev_panicked;
  uint32_t prev_kind;
  uint32_t prev_len;
  char prev_msg[CLEF_MESSAGE_CAP];
} clef_call_frame;

void clef_host_enter(clef_account* acct, clef_call_frame* frame);
void clef_host_leave(const clef_call_frame* frame);
int clef_host_panicked(void);
const char* clef_host_panic_msg(uint32_t* out_len);
// Returns 1 if the panic indicates out of memory.
int clef_host_panic_is_oom(void);

// Session object backing a writer or worker handle.
typedef struct clef_session {
  clef_account* acct;
  uint32_t id;       // 1-based Stave handle in engine/src/lib.stv
  int poisoned;      // never call or close a poisoned session again
  uint32_t token;    // writer token for worker parts
  uint32_t flags;
  int32_t finished;
  int32_t referred;  // an uncopied file must be followed by clefw_output
  void* share;       // clef_share* once the writer has a worker
  struct clef_slot* slot;
  struct kept_face* faces;
  struct hb_blob_t* subset;
  uint32_t message_len;
  char message[CLEF_MESSAGE_CAP];
} clef_session;

// Session object backing a zip handle.
typedef struct clef_zip_session {
  clef_account* acct;
  uint32_t id;       // 1-based Stave handle in engine/src/zip.stv
  int poisoned;
  int32_t finished;
  int32_t referred;
  struct clef_slot* slot;
  uint32_t message_len;
  char message[CLEF_MESSAGE_CAP];
} clef_zip_session;

void clef_session_message(char* dst, uint32_t* dst_len, const char* text, size_t len);

// ---- Stave engine/src/lib.stv exports ----
uint32_t cwe_open(uint32_t flags, uint32_t token, uint32_t* out_id);
uint32_t cwe_close(uint32_t id);
uint32_t cwe_worker_open(uint32_t flags, uint32_t token, uint32_t* out_id);
uint32_t cwe_worker_close(uint32_t id);
const uint8_t* cwe_error_ptr(uint32_t id);
uint32_t cwe_error_len(uint32_t id);
uint32_t cwe_info(uint32_t id, uint32_t key, const uint8_t* ptr, uint32_t len);
uint32_t cwe_bookmark(uint32_t id, const uint8_t* title, uint32_t title_len, const uint8_t* dest, uint32_t dest_len, uint32_t level);
uint32_t cwe_font_add(uint32_t id, const uint8_t* ptr, uint32_t len, uint32_t flags, uint32_t* out_font);
uint32_t cwe_font_glyphs(uint32_t id, uint32_t font, const uint32_t** out_ptr, uint32_t* out_len);
uint32_t cwe_font_data(uint32_t id, uint32_t font, const uint8_t* ptr, uint32_t len, uint32_t flags);
uint32_t cwe_font_whole(uint32_t id, uint32_t font, uint32_t* out_exists, const uint8_t** out_ptr, uint32_t* out_len);
uint32_t cwe_image_add(uint32_t id, const uint8_t* ptr, uint32_t len, uint32_t length, uint32_t max_pixels, uint32_t quality, uint32_t flags, uint32_t* out);
uint32_t cwe_image_outside(uint32_t id, const uint8_t* ptr, uint32_t len);
uint32_t cwe_image_pixels(uint32_t id, uint8_t* ptr, uint32_t width, uint32_t height, uint32_t opaque, uint32_t flags, uint32_t* out);
uint32_t cwe_image_fit(uint32_t id, uint32_t width, uint32_t height, uint32_t max_pixels, uint32_t* out_w, uint32_t* out_h);
uint32_t cwe_image_file(uint32_t id, const uint8_t* ptr, uint32_t len, uint32_t flags, uint32_t* out);
uint32_t cwe_image_rgba(uint32_t id, uint8_t* ptr, uint32_t width, uint32_t height, uint32_t flags, uint32_t* out_image);
uint32_t cwe_form_pdf(uint32_t id, const uint8_t* ptr, uint32_t len, uint32_t page, uint32_t* out);
uint32_t cwe_image_decode(uint32_t id, const uint8_t* ptr, uint32_t len, uint32_t max_pixels, uint32_t quality, uint32_t flags, uint32_t* out);
uint32_t cwe_template_reserve(uint32_t id, uint32_t* out_template);
uint32_t cwe_template_fill(uint32_t id, uint32_t template_id, const uint8_t* ptr, uint32_t len);
uint32_t cwe_page(uint32_t id, float width, float height, const uint8_t* ptr, uint32_t len);
uint32_t cwe_font_face(uint32_t id, uint32_t font, const uint8_t** out_ptr, uint32_t* out_len);
uint32_t cwe_image_facts(uint32_t id, uint32_t skip, const uint8_t** out_ptr, uint32_t* out_len, uint32_t* out_templates);
uint32_t cwe_part_add(uint32_t id, const uint8_t* ptr, uint32_t len);
uint32_t cwe_worker_font(uint32_t id, uint32_t font, const uint8_t* ptr, uint32_t len);
uint32_t cwe_worker_images(uint32_t id, const uint8_t* ptr, uint32_t len, uint32_t templates);
uint32_t cwe_worker_make(uint32_t id, uint32_t template_id, float width, float height, const uint8_t* ptr, uint32_t len, const uint8_t** out_ptr, uint32_t* out_len);
uint32_t cwe_check_finish(uint32_t id);
uint32_t cwe_finish(uint32_t id);
uint32_t cwe_output(uint32_t id, const uint8_t** out_ptr, uint32_t* out_len);
uint32_t cwe_render(uint32_t id, uint32_t page, uint32_t width, uint32_t height, float scale, uint32_t background, const uint8_t** out_ptr, uint32_t* out_len);
uint32_t cwe_render_png(uint32_t id, uint32_t page, uint32_t width, uint32_t height, float scale, uint32_t background, const uint8_t** out_ptr, uint32_t* out_len);

// ---- Stave engine/src/zip.stv exports ----
uint32_t cwz_open(uint32_t* out_id);
uint32_t cwz_close(uint32_t id);
uint32_t cwz_crc(uint32_t id, uint8_t* ptr, uint32_t len);
uint32_t cwz_add(uint32_t id, const uint8_t* name, uint32_t name_len, const uint8_t* ptr, uint32_t len, uint32_t flags);
uint32_t cwz_finish(uint32_t id);
uint32_t cwz_output(uint32_t id, const uint8_t** out_ptr, uint32_t* out_len);

// ---- Stave imaging/src/abi.stv exports ----
uint32_t cwi_buf_free(uint32_t id);
uint32_t cwi_info(const uint8_t* ptr, uint32_t len, uint32_t length, uint32_t* out);
uint32_t cwi_decode(const uint8_t* ptr, uint32_t len, uint32_t as_stored, uint8_t* rgba_out, uint64_t cap, uint32_t* out_w, uint32_t* out_h);
uint32_t cwi_encode_jpeg(const uint8_t* ptr, uint32_t width, uint32_t height, uint32_t quality, uint32_t* out_id, const uint8_t** out_ptr, uint32_t* out_len);
uint32_t cwi_encode_png(uint8_t* ptr, uint32_t width, uint32_t height, uint32_t* out_id, const uint8_t** out_ptr, uint32_t* out_len);
uint32_t cwi_inflate(const uint8_t* ptr, uint32_t len, uint8_t* to, uint32_t to_len);
uint32_t cwi_resize(const uint8_t* ptr, uint32_t width, uint32_t first, uint32_t count, uint32_t height, uint32_t new_width, uint32_t new_height, uint32_t begin, uint32_t end, uint32_t filter, uint8_t* out);
uint32_t cwi_clean(const uint8_t* ptr, uint32_t len, uint32_t* out_id, const uint8_t** out_ptr, uint32_t* out_len);
uint32_t cwi_gradient(uint32_t kind, uint32_t mode, const double* numbers, const double* stops, uint32_t count, uint32_t width, uint32_t top, uint32_t rows, uint8_t* out);
uint32_t cwi_keep_changes(const uint8_t* before, uint8_t* after, uint32_t count, uint32_t background);
uint32_t cwi_light_to_alpha(uint8_t* ptr, uint32_t count);
uint32_t cwi_blur(uint8_t* ptr, uint32_t width, uint32_t height, double sigma_x, double sigma_y);
uint32_t cwi_shadow(uint8_t* ptr, uint32_t width, uint32_t height, double sigma_x, double sigma_y, uint32_t style, uint32_t color);
uint32_t cwi_convert(uint8_t* ptr, uint32_t width, uint32_t height, uint32_t kind, uint32_t wanted, uint32_t fill);
uint32_t cwi_cover(uint8_t* ptr, uint32_t count, uint32_t pixel, const uint8_t* mask);

// ---- Stave engine/src/text.stv export ----
uint32_t cwt_split(const uint16_t* ptr, uint32_t len, uint32_t direction, uint32_t by_script, uint32_t* out);

#endif
