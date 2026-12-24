// Test of the clef_writer library, no .NET needed.
// usage: writer_test <calls directory or -> <fuzz iterations> <seed> [big]
// Pass `-` for standalone mode (synthesizes multi-page documents and runs all ABI/quota/concurrency/fuzz checks).
// `big` adds the cases that need several GB of memory traffic. FUZZ_PDF=file keeps a fuzzed PDF.
#include "clef_writer.h"
#include "clef_font.h"
#include "clef_imaging.h"

#include <math.h>
#include <pthread.h>
#include <sched.h>
#ifdef _WIN32
#include <windows.h>
#endif
#include <stdatomic.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#ifdef __linux__
#include <sys/resource.h>
#include <sys/wait.h>
#include <unistd.h>
#endif

#define FAIL(...) do { fprintf(stderr, "FAILED writer_test.c:%d: ", __LINE__); fprintf(stderr, __VA_ARGS__); fputc('\n', stderr); exit(1); } while (0)

static const char* text_of(clefw_handle w) {
  static _Thread_local char t[1025];
  uint32_t n = clefw_error(w, (uint8_t*)t, 1024);
  t[n < 1024 ? n : 1024] = 0;
  return t;
}
static void want(clefw_handle w, int32_t expected, int32_t got, const char* what) {
  if (got != expected) FAIL("%s: status %d (%s), expected %d", what, got, text_of(w), expected);
}
#define WANT(w, expected, call) want(w, expected, call, #call)
static void want_text(clefw_handle w, const char* part) {
  if (!strstr(text_of(w), part)) FAIL("error text \"%s\" does not contain \"%s\"", text_of(w), part);
}

static uint64_t fnv(uint64_t h, const uint8_t* p, uint32_t n) {
  for (uint32_t i = 0; i < n; i++) h = (h ^ p[i]) * 0x100000001b3u;
  return h;
}
#define FNV0 0xcbf29ce484222325u
static double now(void) {
  struct timespec t;
  clock_gettime(CLOCK_MONOTONIC, &t);
  return t.tv_sec + t.tv_nsec / 1e9;
}
static float as_float(uint32_t bits) { float f; memcpy(&f, &bits, 4); return f; }
static clefw_handle create_with(uint32_t flags) {
  clefw_handle w;
  clefw_options o = {sizeof o, flags};
  WANT(0, 0, clefw_create(&o, &w));
  return w;
}
static clefw_handle create(void) { return create_with(0); }

// ---- Recorded calls ------------------------------------------------------------------------------------------------------

typedef struct { uint32_t kind, a[5], length, status, r[3]; } call_t;
enum { INFO = 1, FONT, IMAGE_FILE, RGBA, PAGE, FINISH, RENDER, OUTPUT, FORM, OPEN, FONT_FLAGS, GLYPHS, FONT_DATA, RESERVE, FILL, DECODE, PNG, BOOKMARK, ADD };
typedef struct { uint8_t* data; size_t size; } file_t;

static file_t load(const char* dir, const char* name) {
  char path[4096];
  snprintf(path, sizeof path, "%s/%s", dir, name);
  FILE* f = fopen(path, "rb");
  if (!f) FAIL("cannot open %s", path);
  fseek(f, 0, SEEK_END);
  file_t r = {NULL, (size_t)ftell(f)};
  rewind(f);
  r.data = malloc(r.size);
  if (fread(r.data, 1, r.size, f) != r.size) FAIL("cannot read %s", path);
  fclose(f);
  return r;
}
static const uint8_t* next_call(const file_t* f, size_t* at, call_t* c) {
  if (*at >= f->size) return NULL;
  memcpy(c, f->data + *at, sizeof *c);
  const uint8_t* input = f->data + *at + sizeof *c;
  *at += sizeof *c + ((c->length + 3u) & ~3u);
  return input;
}

static void want_worker(clefw_handle k, int32_t expected, int32_t got, const char* what) {
  if (got == expected) return;
  char t[1025];
  t[clefw_worker_error(k, (uint8_t*)t, 1024)] = 0;
  FAIL("%s: status %d (%s), expected %d", what, got, t, expected);
}
#define WANT_WORKER(k, expected, call) want_worker(k, expected, call, #call)

// clefw_page, or clefw_template_fill when id is not 0, with a worker. A part goes through a block of its own size.
static int32_t by_worker(clefw_handle w, clefw_handle k, uint32_t id, float width, float height, const uint8_t* b, uint32_t n) {
  const uint8_t* part;
  uint32_t length;
  int32_t s = id ? clefw_worker_template(k, id, b, n, &part, &length) : clefw_worker_page(k, width, height, b, n, &part, &length);
  if (s) {
    if (part || length) FAIL("out parameter is not 0");
    return s;
  }
  uint8_t* exact = malloc(length);
  memcpy(exact, part, length);
  s = clefw_part_add(w, exact, length);
  free(exact);
  return s;
}

// `workers`: pages and templates are made by two workers in turn. The results must be the same.
static int replay(const file_t* f, int workers) {
  // The calls were recorded from the engine alone, which cannot use HarfBuzz and embeds CFF fonts whole.
  clefw_handle w = create_with(CLEFW_FLAG_WHOLE_CFF);
  clefw_handle k[2] = {0, 0};
  call_t c;
  int calls = 0;
  size_t at = 0;
  for (const uint8_t* in; (in = next_call(f, &at, &c)); calls++) {
    clefw_handle by = 0;
    if (workers && (c.kind == PAGE || c.kind == FILL)) {
      if (!k[calls & 1]) WANT(w, 0, clefw_worker_create(w, &k[calls & 1]));
      by = k[calls & 1];
    }
    uint32_t r[3] = {0};
    int32_t s = -1;
    float fw, fh;
    const uint8_t* view = NULL;
    switch (c.kind) {
      case INFO: s = clefw_info(w, c.a[0], in, c.length); break;
      case FONT: s = clefw_font_add(w, in, c.length, 0, &r[0]); break;
      case IMAGE_FILE: s = clefw_image_file(w, in, c.length, c.a[0], &r[0], &r[1], &r[2]); break;
      case RGBA: s = clefw_image_rgba(w, in, c.a[0], c.a[1], c.a[0] * 4, c.a[2], &r[0]); break;
      case PAGE:
        s = by ? by_worker(w, by, 0, as_float(c.a[0]), as_float(c.a[1]), in, c.length)
               : clefw_page(w, as_float(c.a[0]), as_float(c.a[1]), in, c.length);
        break;
      case BOOKMARK: s = clefw_bookmark(w, in, c.a[0], in + c.a[0], c.length - c.a[0], c.a[1]); break;
      case RESERVE: s = clefw_template_reserve(w, &r[0]); break;
      case FILL: s = by ? by_worker(w, by, c.a[0], 0, 0, in, c.length) : clefw_template_fill(w, c.a[0], in, c.length); break;
      case DECODE: {
        clefw_image_options o = {sizeof o, c.a[2], c.a[0], c.a[1]};
        uint32_t orientation;
        s = clefw_image_decode(w, in, c.length, &o, &r[0], &r[1], &r[2], &orientation);
        r[0] |= orientation << 24;
        break;
      }
      case ADD: {
        clefw_image_options o = {sizeof o, c.a[2], c.a[0], c.a[1]};
        clefw_image_info i = {sizeof i};
        s = clefw_image_add(w, in, c.length, &o, &i);
        r[0] = i.image | i.orientation << 24 | i.flags << 31;
        r[1] = i.width;
        r[2] = i.height;
        break;
      }
      case PNG: s = clefw_render_png(w, c.a[0], c.a[1], c.a[2], as_float(c.a[3]), c.a[4], &view, &r[0]); break;
      case FORM: s = clefw_form_pdf(w, in, c.length, c.a[0], &r[0], &fw, &fh); memcpy(&r[1], &fw, 4); memcpy(&r[2], &fh, 4); break;
      case OPEN: {  // the first call, so the writer without flags goes away
        clefw_options o = {sizeof o, c.a[0] | CLEFW_FLAG_WHOLE_CFF};
        WANT(w, 0, clefw_destroy(w));
        s = clefw_create(&o, &w);
        break;
      }
      case FONT_FLAGS: s = clefw_font_add(w, in, c.length, c.a[0], &r[0]); break;
      case FONT_DATA: s = clefw_font_data(w, c.a[0], in, c.length, c.a[1]); break;
      case GLYPHS: {
        const uint32_t* ids;
        s = clefw_font_glyphs(w, c.a[0], &ids, &r[0]);
        if (s) break;
        uint64_t h = fnv(FNV0, (const uint8_t*)ids, r[0] * 4);
        r[1] = (uint32_t)h;
        r[2] = (uint32_t)(h >> 32);
        break;
      }
      case FINISH: s = clefw_finish(w); break;
      case RENDER: s = clefw_render(w, c.a[0], c.a[1], c.a[2], as_float(c.a[3]), c.a[4], &view, &r[0]); break;
      case OUTPUT: s = clefw_output(w, &view, &r[0]); break;
    }
    if ((c.kind == RENDER || c.kind == OUTPUT || c.kind == PNG) && s == 0) {
      uint64_t h = fnv(FNV0, view, r[0]);
      r[1] = (uint32_t)h;
      r[2] = (uint32_t)(h >> 32);
    }
    if (s != (int32_t)c.status) FAIL("call %d (kind %u): status %d (%s), wasm gave %u", calls, c.kind, s, text_of(w), c.status);
    uint8_t any;
    if (s && !*text_of(w) && !(by && clefw_worker_error(by, &any, 1))) FAIL("call %d: no error text", calls);
    if (memcmp(r, c.r, sizeof r)) FAIL("call %d (kind %u): results differ from the wasm%s", calls, c.kind, workers ? ", with workers" : "");
  }
  for (int i = 0; i < 2; i++) WANT_WORKER(k[i], 0, clefw_worker_destroy(k[i]));
  WANT(w, 0, clefw_destroy(w));
  return calls;
}

// ---- Fixed cases ---------------------------------------------------------------------------------------------------------

static void before_init(void) {
  clefw_handle w = 1;
  WANT(0, CLEFW_ERR_STATE, clefw_create(NULL, &w));
  if (w) FAIL("writer is not null");
  want_text(0, "clefw_init");
  WANT(0, CLEFW_ERR_VERSION, clefw_init(3));
  want_text(0, "version");
  WANT(0, CLEFW_ERR_STATE, clefw_create(NULL, &w));
  WANT(0, 0, clefw_init(CLEFW_ABI_VERSION));
  WANT(0, 0, clefw_init(2));
  printf("%s\n", clefw_build_info());
}

static void arguments(void) {
  clefw_handle w = 0;
  WANT(0, CLEFW_ERR_ARGUMENT, clefw_create(NULL, NULL));
  clefw_options o = {sizeof o, 8};
  WANT(0, CLEFW_ERR_UNSUPPORTED, clefw_create(&o, &w));
  want_text(0, "flags");
  o.size = 4;  // the flags are not covered by the size, so they are not read
  WANT(0, 0, clefw_create(&o, &w));
  uint32_t a = 9, b = 9, c = 9;
  float x, y;
  const uint8_t* p;
  uint8_t px[2 * 12] = {1, 2, 3, 255, 4, 5, 6, 255, 9, 9, 9, 9, 1, 2, 3, 255, 4, 5, 6, 255, 9, 9, 9, 9};
  WANT(0, 0, clefw_destroy(0));
  WANT(0, CLEFW_ERR_HANDLE, clefw_close(0));
  WANT(0, CLEFW_ERR_HANDLE, clefw_finish(0));
  want_text(0, "closed");
  if (clefw_memory_size(0) || clefw_memory_size(w) == 0) FAIL("memory size");
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_info(w, 0, NULL, 1));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_bookmark(w, NULL, 1, NULL, 0, 0));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_bookmark(w, NULL, 0, NULL, 1, 0));
  WANT(w, 0, clefw_info(w, 0, NULL, 0));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_font_add(w, NULL, 1, 0, &a));
  if (a) FAIL("out parameter is not 0");
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_font_add(w, px, 4, 0, NULL));
  WANT(w, CLEFW_ERR_UNSUPPORTED, clefw_font_add(w, px, 4, 4, &a));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_font_data(w, 1, NULL, 1, 0));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_font_data(w, 1, px, 4, 0));
  WANT(w, CLEFW_ERR_UNSUPPORTED, clefw_font_data(w, 1, px, 4, 1));
  {
    const uint32_t* ids = &a;
    WANT(w, CLEFW_ERR_ARGUMENT, clefw_font_glyphs(w, 1, NULL, &a));
    WANT(w, CLEFW_ERR_ARGUMENT, clefw_font_glyphs(w, 1, &ids, &a));
    if (ids || a) FAIL("out parameter is not 0");
  }
  WANT(w, CLEFW_ERR_FORMAT, clefw_font_add(w, NULL, 0, 0, &a));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_image_file(w, px, 4, 0, &a, NULL, &c));
  WANT(w, CLEFW_ERR_FORMAT, clefw_image_file(w, NULL, 0, 0, &a, &b, &c));
  WANT(w, CLEFW_ERR_UNSUPPORTED, clefw_image_file(w, px, 4, 2, &a, &b, &c));
  WANT(w, CLEFW_ERR_UNSUPPORTED, clefw_image_rgba(w, px, 2, 2, 8, 2, &a));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_image_rgba(w, NULL, 2, 2, 8, 0, &a));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_image_rgba(w, px, 2, 2, 7, 0, &a));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_image_rgba(w, px, 0, 2, 8, 0, &a));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_image_rgba(w, px, 0x40000001, 1, 4, 0, &a));  // 4 * width wraps in 32 bits
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_form_pdf(w, NULL, 0, 0, NULL, &x, &y));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_form_pdf(w, NULL, 1, 0, &a, &x, &y));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_form_pdf(w, NULL, 0, 0, &a, &x, &y));
  WANT(w, CLEFW_ERR_FORMAT, clefw_form_pdf(w, px, 4, 0, &a, &x, &y));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_page(w, 10, 10, NULL, 4));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_output(w, NULL, &a));
  WANT(w, CLEFW_ERR_STATE, clefw_render(w, 0, 1, 1, 1, 0, &p, &a));
  // The stride is removed: a second writer with packed rows gives the same file.
  WANT(w, 0, clefw_image_rgba(w, px, 2, 2, 12, 0, &a));
  WANT(w, 0, clefw_info(w, 0, NULL, 0));
  clefw_handle v = create();
  uint8_t packed[16];
  memcpy(packed, px, 8);
  memcpy(packed + 8, px + 12, 8);
  WANT(v, 0, clefw_image_rgba(v, packed, 2, 2, 8, 0, &a));
  uint32_t n1, n2;
  const uint8_t *p1, *p2;
  WANT(w, 0, clefw_output(w, &p1, &n1));
  WANT(v, 0, clefw_output(v, &p2, &n2));
  if (n1 != n2 || memcmp(p1, p2, n1)) FAIL("stride");
  WANT(w, 0, clefw_output(w, &p1, &n1));
  if (n1 || p1) FAIL("empty output");
  WANT(v, 0, clefw_destroy(v));
  WANT(w, 0, clefw_close(w));
  WANT(w, CLEFW_ERR_HANDLE, clefw_close(w));
  WANT(w, CLEFW_ERR_HANDLE, clefw_page(w, 10, 10, NULL, 0));
  if (clefw_memory_size(w)) FAIL("memory of a closed writer");
}

static void out_of_memory(void) {
  // Refused before the pixels are read.
  uint8_t px[4] = {0};
  uint32_t id;
  static const uint32_t sizes[][2] = {{30000, 30000}, {23200, 23200}};  // more than 32 bits; more than 2 GiB
  for (int i = 0; i < 2; i++) {
    clefw_handle w = create();
    WANT(w, CLEFW_ERR_MEMORY, clefw_image_rgba(w, px, sizes[i][0], sizes[i][1], sizes[i][0] * 4, 0, &id));
    want_text(w, "2 GiB");
    WANT(w, CLEFW_ERR_POISONED, clefw_finish(w));
    want_text(w, "2 GiB");
    WANT(w, 0, clefw_destroy(w));
  }
  clefw_handle w = create();
  const uint8_t* p;
  WANT(w, 0, clefw_page(w, 10, 10, NULL, 0));
  WANT(w, 0, clefw_finish(w));
  WANT(w, CLEFW_ERR_MEMORY, clefw_render(w, 0, 100000, 100000, 1, 0, &p, &id));
  WANT(w, 0, clefw_destroy(w));
#ifdef __linux__
  // The system refuses: limits on writable memory (growing) and on address space (creating), in a child process. They leave
  // room for other needs than ours, because Rosetta allocates in the same process.
  fflush(stdout);
  pid_t child = fork();
  if (child == 0) {
    clefw_handle u = create(), v = create(), k;
    unsigned long long total, skip, writable;
    FILE* f = fopen("/proc/self/statm", "r");
    if (!f || fscanf(f, "%llu %llu %llu %llu %llu %llu", &total, &skip, &skip, &skip, &skip, &writable) != 6) FAIL("statm");
    fclose(f);
    rlim_t page_size = (rlim_t)sysconf(_SC_PAGESIZE), room = 200 << 20;  // the image needs 400 MB, a writer reserves 2 GiB
    struct rlimit data = {writable * page_size + room, writable * page_size + room};
    setrlimit(RLIMIT_DATA, &data);
    int32_t s = clefw_image_rgba(u, px, 10000, 10000, 40000, 0, &id);
    want(u, CLEFW_ERR_MEMORY, s, "image with too little writable memory");
    want_text(u, "operating system");
    struct rlimit space = {total * page_size + room, total * page_size + room};
    setrlimit(RLIMIT_AS, &space);
    // Direct native Stave does not reserve 2 GiB of address space per writer or worker upfront;
    // instead, large allocations hit RLIMIT_AS and fail with CLEFW_ERR_MEMORY ("operating system").
    WANT(0, CLEFW_OK, clefw_create(NULL, &u));
    WANT(u, CLEFW_ERR_MEMORY, clefw_image_rgba(u, px, 10000, 10000, 40000, 0, &id));
    want_text(u, "operating system");
    WANT(v, CLEFW_OK, clefw_worker_create(v, &k));
    WANT(v, CLEFW_ERR_MEMORY, clefw_image_rgba(v, px, 10000, 10000, 40000, 0, &id));
    want_text(v, "operating system");
    // v is poisoned after OOM; create a fresh writer to verify small documents still finish cleanly.
    WANT(0, CLEFW_OK, clefw_create(NULL, &v));
    WANT(v, 0, clefw_page(v, 10, 10, NULL, 0));
    WANT(v, 0, clefw_finish(v));
    fflush(stdout);
    _exit(0);
  }
  int st = 0;
  waitpid(child, &st, 0);
  if (!WIFEXITED(st) || WEXITSTATUS(st)) FAIL("child for refused memory ended with %x", st);
#endif
}

// ---- Threads -------------------------------------------------------------------------------------------------------------

static const file_t* g_replay;
static const uint8_t EXAMPLE[256];
static uint8_t* g_synth_pages[4];
static uint32_t g_synth_lens[4];
static uint64_t g_synth_hash;

static uint32_t synth_page(uint8_t* b, uint32_t seed) {
  uint32_t n = 0;
  for (uint32_t i = 0; i < 6; i++) {
    uint32_t op = CLEFW_OP_RECT, body = 20;
    float x = (float)(10 + i * 25 + (seed % 7)), y = (float)(10 + i * 15), w = 20.0f, h = 12.0f;
    uint32_t color = 0xff000000u | ((seed * 37u + i * 41u) & 0xffffffu);
    memcpy(b + n, &op, 4); memcpy(b + n + 4, &body, 4);
    memcpy(b + n + 8, &x, 4); memcpy(b + n + 12, &y, 4);
    memcpy(b + n + 16, &w, 4); memcpy(b + n + 20, &h, 4);
    memcpy(b + n + 24, &color, 4);
    n += 28;
  }
  memcpy(b + n, EXAMPLE, sizeof EXAMPLE);
  n += sizeof EXAMPLE;
  return n;
}

static uint64_t run_synth(void) {
  clefw_handle w = create();
  for (uint32_t i = 0; i < 4; i++) WANT(w, 0, clefw_page(w, 300, 200, g_synth_pages[i], g_synth_lens[i]));
  WANT(w, 0, clefw_finish(w));
  const uint8_t* p;
  uint32_t n;
  WANT(w, 0, clefw_output(w, &p, &n));
  uint64_t h = fnv(FNV0, p, n);
  WANT(w, 0, clefw_destroy(w));
  return h;
}

static void* replay_thread(void* arg) {
  (void)arg;
  if (g_replay) {
    for (int i = 0; i < 2; i++) replay(g_replay, i);
  } else {
    for (int i = 0; i < 8; i++) {
      if (run_synth() != g_synth_hash) FAIL("synthetic document differs across threads");
    }
  }
  return NULL;
}

typedef struct { clefw_handle w; int ok, busy; } shared_t;
static void* share(void* arg) {
  shared_t* s = arg;
  uint8_t title[1000];
  memset(title, 'x', sizeof title);
  for (int i = 0; i < 3000; i++) {
    int32_t st = i & 1 ? clefw_info(s->w, 0, title, sizeof title) : clefw_page(s->w, 10, 10, NULL, 0);
    if (st == CLEFW_OK) s->ok++;
    else if (st == CLEFW_ERR_BUSY) s->busy++;
    else FAIL("shared writer: status %d", st);
  }
  return NULL;
}
static atomic_int g_drawing;
static void* draw_long(void* arg) {
  clefw_handle w = (uintptr_t)arg;
  const uint8_t* p;
  uint32_t n;
  atomic_store(&g_drawing, 1);
  int32_t s;
  do s = clefw_render(w, 0, 6000, 6000, 1, 0x80ffffff, &p, &n); while (s == CLEFW_ERR_BUSY);  // the other thread was inside
  want(w, 0, s, "clefw_render");  // also when the writer was closed meanwhile
  atomic_store(&g_drawing, 2);
  return NULL;
}
static void* small_stack(void* arg) {
  char used[232 * 1024];  // leaves less than 36 KiB on a 256 KiB host thread stack
  __asm__ volatile("" : : "r"(used) : "memory");
  clefw_handle w = (uintptr_t)arg;
  // Direct native Stave library runs on its own context stack, so a small host thread stack succeeds.
  int32_t s = clefw_finish(w);
  __asm__ volatile("" : : "r"(used) : "memory");
  WANT(w, CLEFW_OK, s);
  return NULL;
}
#ifdef _WIN32
static DWORD WINAPI small_stack_win(void* arg) { small_stack(arg); return 0; }
#endif
static void threads(void) {
  pthread_t t[8];
  for (int i = 0; i < 4; i++) pthread_create(&t[i], NULL, replay_thread, NULL);
  for (int i = 0; i < 4; i++) pthread_join(t[i], NULL);

  clefw_handle w = create();
  shared_t s[4] = {{0}};
  for (int i = 0; i < 4; i++) { s[i].w = w; pthread_create(&t[i], NULL, share, &s[i]); }
  int ok = 0, busy = 0;
  for (int i = 0; i < 4; i++) { pthread_join(t[i], NULL); ok += s[i].ok; busy += s[i].busy; }
  WANT(w, 0, clefw_finish(w));
  int refused = 0;
  pthread_create(&t[0], NULL, draw_long, (void*)(uintptr_t)w);
  while (atomic_load(&g_drawing) == 0) {}
  while (atomic_load(&g_drawing) == 1) {
    (void)clefw_memory_size(w);
    int32_t st = clefw_info(w, 0, NULL, 0);
    if (st == CLEFW_ERR_BUSY) {
      // The first refusal means that the drawing, which takes far longer than this, has just started. Its thread frees the writer.
      want_text(w, "another thread");
      if (refused++) FAIL("the writer is not closed");
      WANT(w, 0, clefw_destroy(w));
    } else if (st != (refused ? CLEFW_ERR_HANDLE : CLEFW_ERR_STATE)) FAIL("status %d while drawing", st);
  }
  pthread_join(t[0], NULL);
  WANT(w, CLEFW_ERR_HANDLE, clefw_destroy(w));
  if (!refused) FAIL("no call was refused while another thread was drawing");

  w = create();
  WANT(w, 0, clefw_page(w, 10, 10, NULL, 0));
#ifdef _WIN32
  // pthread_attr_setstacksize sets only the committed part here; the thread would get the default size of the program.
  HANDLE h = CreateThread(NULL, 256 * 1024, small_stack_win, (void*)(uintptr_t)w, STACK_SIZE_PARAM_IS_A_RESERVATION, NULL);
  if (!h) FAIL("CreateThread");
  WaitForSingleObject(h, INFINITE);
  CloseHandle(h);
#else
  pthread_attr_t a;
  pthread_attr_init(&a);
  pthread_attr_setstacksize(&a, 256 * 1024);
  pthread_create(&t[0], &a, small_stack, (void*)(uintptr_t)w);
  pthread_join(t[0], NULL);
#endif
  WANT(w, 0, clefw_destroy(w));
  printf("threads: same results on 4 threads; one writer shared by 4: %d calls done, %d busy; small host stack ok\n", ok, busy);
}

// ---- Fuzzing -------------------------------------------------------------------------------------------------------------

static uint64_t g_rng;
static uint32_t rnd(void) {  // xorshift64*
  g_rng ^= g_rng >> 12;
  g_rng ^= g_rng << 25;
  g_rng ^= g_rng >> 27;
  return (uint32_t)((g_rng * 0x2545F4914F6CDD1Du) >> 32);
}
static uint32_t below(uint32_t n) { return n ? rnd() % n : 0; }

typedef struct { const uint8_t* p; uint32_t n; } blob_t;
static blob_t g_fonts[8], g_images[16], g_pages[16], g_forms[8];
static int g_nfonts, g_nimages, g_npages, g_nforms;

static void collect(const file_t* f) {
  call_t c;
  size_t at = 0;
  for (const uint8_t* in; (in = next_call(f, &at, &c));) {
    blob_t b = {in, c.length};
    if (c.status) continue;
    if (c.kind == FONT && c.length < 1000000 && g_nfonts < 8) g_fonts[g_nfonts++] = b;
    if (c.kind == IMAGE_FILE && g_nimages < 16) g_images[g_nimages++] = b;
    if (c.kind == PAGE && c.length && g_npages < 16) g_pages[g_npages++] = b;
    if (c.kind == FORM && g_nforms < 8) g_forms[g_nforms++] = b;
  }
}

static uint32_t mutate(uint8_t* b, uint32_t n, uint32_t cap, int max) {
  static const uint32_t odd[] = {0, 1, 2, 7, 8, 0xff, 0xffff, 0x10000, 0x7fffffff, 0x80000000, 0xffffffff, 0xfffffffc,
                                 0x7f800000, 0xff800000, 0x7fc00000, 0x7f7fffff, 0x00000001, 0x3f800000, 0x10000001};
  for (int k = 1 + (int)below(max); k > 0 && n; k--) {
    uint32_t i = below(n);
    switch (below(8)) {
      case 0: b[i] ^= 1u << below(8); break;
      case 1: b[i] = (uint8_t)rnd(); break;
      case 2: case 3: case 4:
        i &= ~3u;
        if (i + 4 <= n) { uint32_t v = below(4) ? odd[below(sizeof odd / 4)] : rnd(); memcpy(b + i, &v, 4); }
        break;
      case 5: n = i; break;
      case 6: {  // delete a piece
        uint32_t m = below(n - i < 64 ? n - i : 64) & ~3u;
        memmove(b + i, b + i + m, n - i - m);
        n -= m;
        break;
      }
      case 7: {  // repeat a piece
        uint32_t m = below(n - i < 64 ? n - i : 64) & ~3u;
        if (n + m <= cap) { memmove(b + i + m, b + i, n - i); n += m; }
        break;
      }
    }
  }
  return n;
}

static void put(uint8_t* b, uint32_t* n, uint32_t v) { memcpy(b + *n, &v, 4); *n += 4; }
static void putf(uint8_t* b, uint32_t* n) {
  uint32_t v;
  float f;
  switch (below(4)) {
    case 0: do v = rnd(); while ((v & 0x7f800000) == 0x7f800000); break;  // any finite number
    case 1: v = 0; break;
    default: f = (float)((int32_t)below(20000) - 5000) / 16.0f; memcpy(&v, &f, 4);
  }
  put(b, n, v);
}
// The bits of the lower of two limits, for floats that must not be negative.
static void put_size(uint8_t* b, uint32_t* n) { uint32_t u = *n; putf(b, n); b[u + 3] &= 0x7f; }
static void put_ratio(uint8_t* b, uint32_t* n, float low, float high) {
  float f = low + (high - low) * (float)below(1025) / 1024;
  memcpy(b + *n, &f, 4);
  *n += 4;
}
static void put_paint(uint8_t* b, uint32_t* n, uint32_t gradients) {
  put(b, n, rnd());
  put(b, n, below(2) ? below(gradients + 1) : 0);
  put(b, n, below(2) ? below(16) : 0);
}
static uint32_t path_numbers(const uint8_t* verbs, uint32_t count) {
  uint32_t n = 0;
  for (uint32_t i = 0; i < count; i++) n += verbs[i] == CLEFW_VERB_CUBIC ? 6 : verbs[i] == CLEFW_VERB_CLOSE ? 0 : 2;
  return n;
}
static uint32_t make_verbs(uint8_t* verbs) {
  uint32_t count = below(12);
  for (uint32_t i = 0; i < count; i++) verbs[i] = i == 0 || verbs[i - 1] == CLEFW_VERB_CLOSE ? CLEFW_VERB_MOVE : (uint8_t)below(4);
  return count;
}
static void put_path(uint8_t* b, uint32_t* n, const uint8_t* verbs, uint32_t count) {
  memcpy(b + *n, verbs, count);
  *n += count;
  while (*n & 3) b[(*n)++] = 0;
  for (uint32_t i = path_numbers(verbs, count); i > 0; i--) putf(b, n);
}
static void put_glyphs(uint8_t* b, uint32_t* n, uint32_t count, uint32_t units, uint32_t glyphs) {
  uint32_t i, cluster = 0;
  for (i = 0; i < count; i++) {
    put(b, n, below(glyphs)); putf(b, n); putf(b, n);
    if (units) cluster += below(units - cluster);
    put(b, n, cluster);
  }
  for (i = 0; i < units; i++) { uint16_t c = below(3) ? (uint16_t)(65 + below(60)) : (uint16_t)(0xd700 + below(0x900)); memcpy(b + *n, &c, 2); *n += 2; }
  if (units & 1) { b[(*n)++] = 0; b[(*n)++] = 0; }
}
static void put_font_size(uint8_t* b, uint32_t* n) {
  for (;;) { uint32_t u = *n; float size; putf(b, &u); memcpy(&size, b + *n, 4); if (size > 0) { *n = u; return; } }
}
static float float_at(const uint8_t* b, uint32_t at) { float f; memcpy(&f, b + at, 4); return f; }

// Records 8 to 18. `open` is what is open: 's' for SAVE, 'l' for a layer's content, 'm' for its mask.
static uint32_t generate_drawing(uint8_t* b, uint32_t* n, char* open, uint32_t* depth, uint32_t* gradients, uint32_t fonts,
                                 const uint32_t* glyphs, uint32_t images, uint32_t templates) {
  uint8_t verbs[12];
  uint32_t i, count, layers = 0;
  char top = *depth ? open[*depth - 1] : 0;
  for (i = 0; i < *depth; i++) layers += open[i] != 's';
  switch (below(templates ? 13 : 12)) {
    case 12: put(b, n, 1 + below(templates)); putf(b, n); putf(b, n); return CLEFW_OP_TEMPLATE;
    case 0: if (*depth >= CLEFW_MAX_NESTING) return 0; open[(*depth)++] = 's'; return CLEFW_OP_SAVE;
    case 1: if (top != 's') return 0; --*depth; return CLEFW_OP_RESTORE;
    case 2: case 3:
      count = make_verbs(verbs);
      put(b, n, below(2)); put(b, n, count); put(b, n, path_numbers(verbs, count));
      put_path(b, n, verbs, count);
      return CLEFW_OP_CLIP;
    case 4: case 5: {
      uint32_t dashes = below(3) ? 0 : 2 * (1 + below(3));
      count = make_verbs(verbs);
      put_paint(b, n, *gradients);
      put(b, n, (1 + below(3)) | (below(2) ? 4 : 0));
      put_size(b, n);
      put_ratio(b, n, 1, below(2) ? 10 : 1e6f);
      put(b, n, below(3)); put(b, n, below(3)); put_size(b, n);
      put(b, n, dashes); put(b, n, count); put(b, n, path_numbers(verbs, count));
      for (i = 0; i < dashes; i++) { if (i) put_size(b, n); else put_ratio(b, n, 0.001f, 50); }
      put_path(b, n, verbs, count);
      return CLEFW_OP_PATH;
    }
    case 6: {
      uint32_t kind = 1 + below(3), stops = 2 + below(6), at;
      float last = 0;
      put(b, n, kind); put(b, n, below(4));
      at = *n;
      do { *n = at; for (i = 0; i < 6; i++) putf(b, n); }
      while ((double)float_at(b, at) * float_at(b, at + 12) == (double)float_at(b, at + 4) * float_at(b, at + 8));
      if (kind == 3) {
        putf(b, n); putf(b, n); put_ratio(b, n, 0, 180); put_ratio(b, n, 181, 360); put(b, n, 0); put(b, n, 0);
      } else {
        for (i = 0; i < 6; i++) {
          if (kind == 1 && i > 3) put(b, n, 0);
          else if (kind == 2 && i % 3 == 2) put_size(b, n);
          else putf(b, n);
        }
      }
      put(b, n, stops);
      for (i = 0; i < stops; i++) {
        float t = i == 0 ? 0 : i + 1 == stops ? 1 : below(4) ? last + (1 - last) * (float)below(100) / 99 : last;
        if (t > 1) t = 1;  // rounding
        last = t;
        memcpy(b + *n, &t, 4); *n += 4; put(b, n, rnd());
      }
      ++*gradients;
      return CLEFW_OP_GRADIENT;
    }
    case 7: {
      uint32_t f = below(fonts), flags = 1 + below(3), units = below(12);
      count = below(6);
      put_paint(b, n, *gradients); put(b, n, flags); put_size(b, n); put_ratio(b, n, 1, 20); put(b, n, below(3));
      put(b, n, f + 1); put_font_size(b, n); putf(b, n); putf(b, n);
      put_ratio(b, n, below(2) ? -2.0f : 0.5f, below(2) ? -0.1f : 3.0f);
      if (float_at(b, *n - 4) == 0) { *n -= 4; put(b, n, 0x3f800000); }
      putf(b, n);
      if (flags & 1) put_size(b, n); else put(b, n, 0);
      put(b, n, count); put(b, n, units);
      put_glyphs(b, n, count, units, glyphs[f]);
      return CLEFW_OP_TEXT;
    }
    case 8:
      put(b, n, 1 + below(images)); for (i = 0; i < 4; i++) putf(b, n);
      put(b, n, below(256)); put(b, n, below(16));
      return CLEFW_OP_IMAGE_BLEND;
    case 9:
      if (*depth >= CLEFW_MAX_NESTING || layers >= CLEFW_MAX_RASTER_LAYERS) return 0;
      for (i = 0; i < 4; i++) putf(b, n);
      put(b, n, below(256)); put(b, n, below(16)); put(b, n, below(4));
      open[(*depth)++] = 'l';
      return CLEFW_OP_LAYER;
    case 10: if (top != 'l') return 0; open[*depth - 1] = 'm'; put(b, n, below(2)); return CLEFW_OP_LAYER_MASK;
    default: if (top != 'l' && top != 'm') return 0; --*depth; return CLEFW_OP_LAYER_END;
  }
}

// How much a record opens (1) or closes (-1).
static int nesting(uint32_t op) {
  return op == CLEFW_OP_SAVE || op == CLEFW_OP_LAYER ? 1 : op == CLEFW_OP_RESTORE || op == CLEFW_OP_LAYER_END ? -1 : 0;
}

// A stream that must be accepted, unless templates and layers get too deep. It may show the templates 1 to `templates`. `in_template`: it is
// for a template, so it has no links.
static uint32_t generate_with(uint8_t* b, uint32_t fonts, const uint32_t* glyphs, uint32_t images, uint32_t templates, int in_template) {
  uint32_t n = 0, depth = 0, gradients = 0;
  char open[CLEFW_MAX_NESTING];
  for (uint32_t k = below(30); k > 0; k--) {
    uint32_t op = 1 + below(14), len = 0, i;
    if (in_template && op > 4) op = 8;
    if (op > 7) {
      uint32_t head = n;
      n += 8;
      op = generate_drawing(b, &n, open, &depth, &gradients, fonts, glyphs, images, templates);
      if (!op) { n = head; continue; }
      len = n - head - 8;
      memcpy(b + head, &op, 4);
      memcpy(b + head + 4, &len, 4);
      continue;
    }
    put(b, &n, op);
    uint32_t at = n;
    n += 4;
    switch (op) {
      case 1: for (i = 0; i < 6; i++) putf(b, &n); break;
      case 2: for (i = 0; i < 4; i++) putf(b, &n); put(b, &n, rnd()); break;
      case 3: {
        uint32_t f = below(fonts), count = below(12), units = below(12);
        put(b, &n, f + 1);
        put_font_size(b, &n);
        putf(b, &n); putf(b, &n); put(b, &n, rnd()); putf(b, &n); put_size(b, &n);
        put(b, &n, count); put(b, &n, units);
        put_glyphs(b, &n, count, units, glyphs[f]);
        break;
      }
      case 4: put(b, &n, 1 + below(images)); for (i = 0; i < 4; i++) putf(b, &n); break;
      default:
        for (i = 0; i < (op == 7 ? 2u : 4u); i++) putf(b, &n);
        len = 1 + below(20);
        put(b, &n, len);
        for (i = 0; i < len; i++) b[n++] = (uint8_t)below(128);
        while (n & 3) b[n++] = 0;
    }
    uint32_t body = n - at - 4;
    memcpy(b + at, &body, 4);
  }
  while (depth) { put(b, &n, open[--depth] == 's' ? CLEFW_OP_RESTORE : CLEFW_OP_LAYER_END); put(b, &n, 0); }
  return n;
}

static uint32_t generate(uint8_t* b, uint32_t fonts, const uint32_t* glyphs, uint32_t images) {
  return generate_with(b, fonts, glyphs, images, 0, 0);
}

static uint32_t glyph_count(blob_t f) {  // from maxp
  for (uint32_t i = 0, n = f.p[4] * 256u + f.p[5]; i < n; i++) {
    const uint8_t* r = f.p + 12 + i * 16;
    if (!memcmp(r, "maxp", 4)) { const uint8_t* t = f.p + (r[8] << 24 | r[9] << 16 | r[10] << 8 | r[11]); return t[4] * 256u + t[5]; }
  }
  FAIL("font without maxp");
}

// Ends a document, draws up to `draws` pages and returns a hash of everything. Traps are counted, since the pages may ask
// for impossible things, and drawing may need too much memory; other failures are errors.
// `twin` may be a document that must have become the same file.
static uint64_t close_twins(clefw_handle w, clefw_handle twin, uint64_t h, uint32_t pages, int draws, int* traps, int keep) {
  const uint8_t* p;
  uint32_t n;
  int32_t s = clefw_finish(w);
  if (pages == 0) WANT(w, CLEFW_ERR_STATE, s);
  else if (s == CLEFW_ERR_TRAP || s == CLEFW_ERR_MEMORY) { ++*traps; draws = 0; printf("  finish: %s\n", text_of(w)); }
  else WANT(w, 0, s);
  for (int i = 0; s == 0 && i < draws; i++) {
    s = clefw_render(w, below(pages), 1 + below(150), 1 + below(150), 0.25f + (float)below(8) / 4, rnd(), &p, &n);
    if (s == 0) h = fnv(h, p, n);
    else if (s == CLEFW_ERR_TRAP) { ++*traps; printf("  render: %s\n", text_of(w)); }
    else if (s == CLEFW_ERR_MEMORY) printf("  render: %s\n", text_of(w));  // a stroke may become 200,000 points, and a page has many
    else FAIL("render: status %d (%s)", s, text_of(w));
  }
  if (s == 0) {
    WANT(w, 0, clefw_output(w, &p, &n));
    h = fnv(h, p, n);
    if (twin) {
      const uint8_t* q;
      uint32_t m;
      WANT(twin, 0, clefw_finish(twin));
      WANT(twin, 0, clefw_output(twin, &q, &m));
      if (n != m || memcmp(p, q, n)) FAIL("the file is another one with a worker: %u and %u bytes", n, m);
    }
    const char* path = getenv("FUZZ_PDF");
    if (keep && path) { FILE* f = fopen(path, "wb"); fwrite(p, 1, n, f); fclose(f); }
  }
  WANT(w, 0, clefw_destroy(w));
  WANT(0, 0, clefw_destroy(twin));
  return h;
}
static uint64_t close_document(clefw_handle w, uint64_t h, uint32_t pages, int draws, int* traps, int keep) {
  return close_twins(w, 0, h, pages, draws, traps, keep);
}

// Every input is copied to a block of exactly its size, so that tools such as ASan see reads past the end.
static int32_t page(clefw_handle w, const uint8_t* b, uint32_t n) {
  uint8_t* exact = malloc(n ? n : 1);
  memcpy(exact, b, n);
  int32_t s = clefw_page(w, 1 + (float)below(1000), 1 + (float)below(1000), exact, n);
  free(exact);
  return s;
}
// The same in two documents, in one of them by a worker. For a template when id is not 0.
static int32_t page_twice(clefw_handle w, clefw_handle twin, clefw_handle k, uint32_t id, const uint8_t* b, uint32_t n) {
  float width = 1 + (float)below(1000), height = 1 + (float)below(1000);
  uint8_t* exact = malloc(n ? n : 1);
  memcpy(exact, b, n);
  int32_t s = id ? clefw_template_fill(w, id, exact, n) : clefw_page(w, width, height, exact, n);
  int32_t t = by_worker(twin, k, id, width, height, exact, n);
  if (s != t) FAIL("status %d (%s), but %d with a worker", s, text_of(w), t);
  free(exact);
  return s;
}
static void add_resources(clefw_handle w) {
  uint32_t id, x, y;
  for (int k = 0; k < g_nfonts; k++) WANT(w, 0, clefw_font_add(w, g_fonts[k].p, g_fonts[k].n, 0, &id));
  for (int k = 0; k < g_nimages; k++) WANT(w, 0, clefw_image_file(w, g_images[k].p, g_images[k].n, 0, &id, &x, &y));
}

// Parts for fuzz_parts, with the kind of document they are for.
typedef struct { uint8_t* p; uint32_t n; uint32_t flags; } part_t;
static part_t g_parts[64];
static uint32_t g_nparts;
enum { TEMPLATES = 12 };

static void fuzz_streams(int iterations) {
  enum { CAP = 1 << 18 };
  uint8_t* b = malloc(CAP);
  uint64_t h = FNV0;
  int accepted = 0, refused = 0, generated = 0, traps = 0, docs = 0, filled = 0, deep = 0;
  uint32_t glyphs[8];
  clefw_handle w = 0, twin = 0, worker = 0;
  uint32_t pages = 0, empty = 0;  // the templates that are not filled yet, as bits
  for (int i = 0; i < g_nfonts; i++) glyphs[i] = glyph_count(g_fonts[i]);
  for (int i = 0; i < iterations; i++) {
    static const uint32_t kinds[] = {0, CLEFW_FLAG_RASTER, CLEFW_FLAG_PDFA, CLEFW_FLAG_RASTER | CLEFW_FLAG_PDFA};
    if (!w) {
      uint32_t id;
      w = create_with(kinds[docs % 4]);
      twin = create_with(kinds[docs % 4]);
      if (docs & 1) WANT(twin, 0, clefw_worker_create(twin, &worker));  // before or after the fonts and images
      add_resources(w);
      add_resources(twin);
      if (!(docs & 1)) WANT(twin, 0, clefw_worker_create(twin, &worker));
      for (int k = 0; k < TEMPLATES; k++) { WANT(w, 0, clefw_template_reserve(w, &id)); WANT(twin, 0, clefw_template_reserve(twin, &id)); }
      pages = 0;
      empty = (1u << TEMPLATES) - 1;
    }
    uint32_t n, id = 0;
    int must = 0;
    if (below(20) == 0) {
      id = 1 + below(TEMPLATES);
      if (!(empty >> (id - 1) & 1)) id = 0;
    }
    switch (id ? 1 : below(8)) {
      case 0:
        n = below(400);
        for (uint32_t k = 0; k < n; k++) b[k] = (uint8_t)rnd();
        if (below(2) && n >= 8) { uint32_t head[2] = {1 + below(18), (n - 8) & ~3u}; memcpy(b, head, 8); }
        break;
      case 1: case 2: case 3:
        n = generate_with(b, (uint32_t)g_nfonts, glyphs, (uint32_t)g_nimages, id ? id - 1 : TEMPLATES, id != 0);
        must = 1;
        break;
      case 4:
        n = generate_with(b, (uint32_t)g_nfonts, glyphs, (uint32_t)g_nimages, TEMPLATES, 0);
        n = mutate(b, n, CAP, 3);
        break;
      default: {
        blob_t c = g_pages[below((uint32_t)g_npages)];
        memcpy(b, c.p, c.n);
        n = mutate(b, c.n, CAP, 6);
      }
    }
    int32_t s = page_twice(w, twin, worker, id, b, n);
    if (s == 0 && id) { filled++; empty &= ~(1u << (id - 1)); }
    else if (s == 0) { accepted++; pages++; }
    else if (s == CLEFW_ERR_ARGUMENT && !must) refused++;
    else if (s == CLEFW_ERR_ARGUMENT && strstr(text_of(w), "inside each other")) deep++;
    else FAIL("stream %d of seed: status %d (%s)", i, s, text_of(w));
    generated += must;
    h = fnv(h, (const uint8_t*)&s, 4);
    // A document that is only drawn keeps lines as outlines, uncompressed, so 500 pages of wild dashes can need gigabytes.
    // A few wild strokes can fill a document, and drawing them takes several times as much: too much for a small test computer.
    int full = clefw_memory_size(w) > 1u << 27;
    if (i % 500 == 499 || i == iterations - 1 || full) {
      for (id = 1; id <= TEMPLATES; id++) if (empty >> (id - 1) & 1) want(w, 0, page_twice(w, twin, worker, id, NULL, 0), "an empty template");
      WANT_WORKER(worker, 0, clefw_worker_destroy(worker));
      h = close_twins(w, twin, h, pages, full ? 0 : 6, &traps, docs == 0);
      docs++;
      w = 0;
    } else if (s == 0 && !id && below(8) == 0) {
      // A page or template that every other document of its kind could have too.
      part_t* x = &g_parts[g_nparts++ % 64];
      const uint8_t* part;
      if (below(4)) s = clefw_worker_page(worker, 200, 200, b, n, &part, &n);
      else {
        n = generate_with(b, (uint32_t)g_nfonts, glyphs, (uint32_t)g_nimages, 0, 1);
        s = clefw_worker_template(worker, 1 + below(TEMPLATES), b, n, &part, &n);
      }
      want_worker(worker, 0, s, "a part to keep");
      free(x->p);
      *x = (part_t){malloc(n), n, kinds[docs % 4]};
      memcpy(x->p, part, n);
    }
  }
  // Every prefix of a valid stream: accepted only at the end of a record, with nothing open.
  int prefixes = 0;
  w = create();
  add_resources(w);
  for (int k = 0; k < 50; k++) {
    uint32_t n = generate(b, (uint32_t)g_nfonts, glyphs, (uint32_t)g_nimages), record = 0;
    int depth = 0;
    for (uint32_t m = 0; m <= n; m++, prefixes++) {
      int32_t s = page(w, b, m), expected = m == record && depth == 0 ? CLEFW_OK : CLEFW_ERR_ARGUMENT;
      if (s != expected) FAIL("prefix of %u of %u bytes: status %d, expected %d", m, n, s, expected);
      if (m == record && m < n) { uint32_t head[2]; memcpy(head, b + m, 8); record = m + 8 + head[1]; depth += nesting(head[0]); }
    }
  }
  clefw_destroy(w);
  printf("fuzz, page streams: %d (%d valid by construction): %d accepted, %d refused, 0 traps; %d prefixes\n", iterations,
         generated, accepted, refused, prefixes);
  printf("  %d templates filled, %d streams refused because templates or layers were too deep; the same files with workers\n", filled, deep);
  printf("  %d documents finished and drawn: %d traps, hash %016llx\n", docs, traps, (unsigned long long)h);
  free(b);
  if (traps) FAIL("a valid page made the engine trap");
}

static void fuzz_files(int iterations) {
  uint64_t h = FNV0;
  int count[2][12] = {{0}}, traps = 0;
  for (int i = 0; i < iterations; i++) {
    int font = i & 1;
    blob_t src = font ? g_fonts[below((uint32_t)g_nfonts)] : g_images[below((uint32_t)g_nimages)];
    uint32_t cap = src.n + 1024, id, x, y, turn;
    uint8_t* b = malloc(cap);
    memcpy(b, src.p, src.n);
    // For fonts, half of the changes go to the table directory, where they matter most.
    uint32_t n = font && below(2) ? (mutate(b, 300, 300, 3), src.n) : mutate(b, src.n, cap, 4);
    b = realloc(b, n ? n : 1);
    clefw_handle w = create();
    int decoded = !font && below(2);
    clefw_image_options o = {sizeof o, 0, below(2) ? 1 + below(5000) : 0, below(3) ? 0 : 1 + below(100)};
    int32_t s = font ? clefw_font_add(w, b, n, 0, &id) : decoded ? clefw_image_decode(w, b, n, &o, &id, &x, &y, &turn) : clefw_image_file(w, b, n, 0, &id, &x, &y);
    if (s == 0 && decoded && o.max_pixels && x * y > o.max_pixels) FAIL("%u x %u is more than %u pixels", x, y, o.max_pixels);
    count[font][s]++;
    if (s != 0 && s != CLEFW_ERR_FORMAT && s != CLEFW_ERR_TRAP && s != CLEFW_ERR_MEMORY)
      FAIL("damaged file %d: status %d (%s)", i, s, text_of(w));
    if (s == CLEFW_ERR_TRAP) printf("  %s: %s\n", font ? "font" : "image", text_of(w));
    h = fnv(h, (const uint8_t*)&s, 4);
    if (s == 0) {
      uint8_t cmd[256];
      uint32_t c = 0;
      float box[4] = {5, 40, 60, 60}, size = 30, zero = 0, dx;
      uint32_t bits[4], one, sizebits;
      memcpy(bits, box, 16);
      memcpy(&sizebits, &size, 4);
      memcpy(&one, &zero, 4);
      if (font) {
        uint32_t glyphs = 5, fields[] = {CLEFW_OP_GLYPHS, 36 + 16 * 5, id, sizebits, bits[0], bits[1], 0xff000000, 0, 0, glyphs, 0};
        for (uint32_t k = 0; k < 11; k++) put(cmd, &c, fields[k]);
        for (uint32_t k = 0; k < glyphs; k++) { dx = 15.0f * k; put(cmd, &c, k ? 30 + below(60) : 0); memcpy(cmd + c, &dx, 4); c += 4; put(cmd, &c, 0); put(cmd, &c, 0); }
      } else {
        uint32_t fields[] = {CLEFW_OP_IMAGE, 20, id, bits[0], bits[1], bits[2], bits[3]};
        for (uint32_t k = 0; k < 7; k++) put(cmd, &c, fields[k]);
      }
      s = clefw_page(w, 100, 110, cmd, c);
      if (s == 0) { h = close_document(w, h, 1, 1, &traps, 0); w = 0; }
      else if (s != CLEFW_ERR_ARGUMENT) FAIL("page with a damaged file: status %d (%s)", s, text_of(w));
    }
    if (w) WANT(w, 0, clefw_destroy(w));
    free(b);
  }
  for (int f = 0; f < 2; f++)
    printf("fuzz, %s: %d accepted, %d FORMAT, %d TRAP, %d MEMORY\n", f ? "fonts" : "images", count[f][0], count[f][7], count[f][1], count[f][5]);
  printf("  %d traps while finishing or drawing, hash %016llx\n", traps, (unsigned long long)h);
}

// Damaged PDFs: a refused one must leave the writer as it was, an accepted one must give a file that can be drawn.
static void fuzz_forms(int iterations) {
  uint64_t h = FNV0;
  int count[12] = {0}, traps = 0;
  for (int i = 0; i < iterations; i++) {
    clefw_handle w = create();
    uint32_t used = 0;
    for (int k = 0; k < 4; k++) {
      blob_t src = g_forms[below((uint32_t)g_nforms)];
      if (src.n > 20000 && below(20)) src = g_forms[0];  // the small ones are nearly all structure
      uint32_t id = 0, cap = src.n + 1024;
      float x, y;
      uint8_t* b = malloc(cap);
      memcpy(b, src.p, src.n);
      uint32_t n = mutate(b, src.n, cap, 3);
      b = realloc(b, n ? n : 1);
      int32_t s = clefw_form_pdf(w, b, n, below(2), &id, &x, &y);
      free(b);
      count[s]++;
      h = fnv(h, (const uint8_t*)&s, 4);
      if (s == 0) used = id;
      else if (s == CLEFW_ERR_TRAP || s == CLEFW_ERR_MEMORY) { printf("  form: %s\n", text_of(w)); break; }
      else if (s != CLEFW_ERR_FORMAT && s != CLEFW_ERR_ARGUMENT) FAIL("damaged PDF %d: status %d (%s)", i, s, text_of(w));
    }
    if (used) {
      uint8_t cmd[64];
      uint32_t c = 0;
      float box[4] = {5, 5, 90, 90};
      put(cmd, &c, CLEFW_OP_IMAGE); put(cmd, &c, 20); put(cmd, &c, used); memcpy(cmd + c, box, 16); c += 16;
      if (page(w, cmd, c) == 0) { h = close_document(w, h, 1, 1, &traps, 0); continue; }
    }
    WANT(w, 0, clefw_destroy(w));
  }
  printf("fuzz, PDF pages: %d accepted, %d FORMAT, %d ARGUMENT, %d TRAP, %d MEMORY\n", count[0], count[7], count[4], count[1], count[5]);
  printf("  %d traps while finishing or drawing, hash %016llx\n", traps, (unsigned long long)h);
}

// ---- Records 8 to 18 -----------------------------------------------------------------------------------------------------

// SAVE; CLIP to 50 x 50; a linear GRADIENT from red to blue; PATH with it over (10, 10) to (40, 40); RESTORE. The example of docs/ABI.md.
static const uint8_t EXAMPLE[256] = {
  0x08, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x0a, 0x00, 0x00, 0x00, 0x34, 0x00, 0x00, 0x00,
  0x00, 0x00, 0x00, 0x00, 0x05, 0x00, 0x00, 0x00, 0x08, 0x00, 0x00, 0x00, 0x00, 0x01, 0x01, 0x01,
  0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x48, 0x42,
  0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x48, 0x42, 0x00, 0x00, 0x48, 0x42, 0x00, 0x00, 0x00, 0x00,
  0x00, 0x00, 0x48, 0x42, 0x0c, 0x00, 0x00, 0x00, 0x4c, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00,
  0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x80, 0x3f, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
  0x00, 0x00, 0x80, 0x3f, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
  0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x48, 0x42, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
  0x00, 0x00, 0x00, 0x00, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xff, 0x00, 0x00, 0xff,
  0x00, 0x00, 0x80, 0x3f, 0x00, 0x00, 0xff, 0xff, 0x0b, 0x00, 0x00, 0x00, 0x58, 0x00, 0x00, 0x00,
  0x00, 0x00, 0x00, 0xff, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00,
  0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x80, 0x40, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
  0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x05, 0x00, 0x00, 0x00, 0x08, 0x00, 0x00, 0x00,
  0x00, 0x01, 0x01, 0x01, 0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x20, 0x41, 0x00, 0x00, 0x20, 0x41,
  0x00, 0x00, 0x20, 0x42, 0x00, 0x00, 0x20, 0x41, 0x00, 0x00, 0x20, 0x42, 0x00, 0x00, 0x20, 0x42,
  0x00, 0x00, 0x20, 0x41, 0x00, 0x00, 0x20, 0x42, 0x09, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
};

static int32_t page_of(clefw_handle w, const uint8_t* b, uint32_t n) { return clefw_page(w, 50, 50, b, n); }
static uint32_t pixel(clefw_handle w, uint32_t x, uint32_t y) {
  const uint8_t* p;
  uint32_t n, v;
  WANT(w, 0, clefw_render(w, 0, 50, 50, 1, 0xffffffff, &p, &n));
  memcpy(&v, p + (y * 50 + x) * 4, 4);
  return v;
}
static uint32_t head(uint8_t* b, uint32_t n, uint32_t op, uint32_t body) {
  uint32_t h[2] = {op, body};
  memcpy(b + n, h, 8);
  return n + 8;
}
static uint32_t layer(uint8_t* b, uint32_t n) {
  clefw_op_layer l = {0};
  l.alpha = 255;
  n = head(b, n, CLEFW_OP_LAYER, sizeof l);
  memcpy(b + n, &l, sizeof l);
  return n + sizeof l;
}

static void drawings(void) {
  static const uint32_t kinds[] = {0, CLEFW_FLAG_RASTER, CLEFW_FLAG_PDFA};
  for (int i = 0; i < 3; i++) {
    clefw_handle w = create_with(kinds[i]);
    WANT(w, 0, page_of(w, EXAMPLE, sizeof EXAMPLE));
    WANT(w, 0, clefw_finish(w));
    uint32_t left = pixel(w, 12, 25), right = pixel(w, 37, 25);
    if ((left & 0xff) < 170 || (left >> 16 & 0xff) > 85 || (right & 0xff) > 85 || (right >> 16 & 0xff) < 170 || pixel(w, 5, 25) != 0xffffffff)
      FAIL("the gradient of the example: %08x %08x", left, right);
    WANT(w, 0, clefw_destroy(w));
  }
  // One changed field each: offset in the stream and new value. Nothing may be added to the document.
  static const struct { uint32_t at, value; const char* what; } bad[] = {
    {4, 4, "SAVE with a body"}, {8, 9, "RESTORE for CLIP"}, {12, 48, "short CLIP"}, {16, 2, "fill rule"}, {20, 0xffffffff, "verb count"}, {24, 7, "number count"},
    {28, 0x01010101, "path without MOVE"}, {32, 0x00000009, "unknown verb"}, {32, 0x00000103, "padding"}, {36, 0x7fc00000, "NaN"}, {76, 4, "gradient kind"}, {80, 4, "extend"},
    {84, 0, "singular matrix"}, {132, 1, "number of stops"}, {132, 0x20000001, "wrapping number of stops"}, {136, 0x3f000000, "first stop"}, {144, 0x3f000000, "last stop"},
    {164, 2, "gradient id"}, {168, 16, "blend mode"}, {172, 0, "nothing to draw"}, {172, 8, "path flags"}, {176, 0xbf800000, "negative width"}, {180, 0, "miter"}, {184, 3, "cap"},
    {188, 3, "join"}, {196, 0xffffffff, "dash count"}, {200, 4, "verb count"}, {248, 16, "RESTORE for LAYER_MASK"}, {248, 17, "RESTORE for LAYER_END"}, {248, 8, "SAVE left open"},
  };
  clefw_handle w = create();
  for (size_t i = 0; i < sizeof bad / sizeof *bad; i++) {
    uint8_t b[256];
    memcpy(b, EXAMPLE, 256);
    memcpy(b + bad[i].at, &bad[i].value, 4);
    want(w, CLEFW_ERR_ARGUMENT, page_of(w, b, 256), bad[i].what);
    want_text(w, "page stream, byte ");
  }
  WANT(w, CLEFW_ERR_STATE, clefw_finish(w));  // no page
  WANT(w, 0, clefw_destroy(w));

  uint8_t b[CLEFW_MAX_NESTING * 48 + 96];
  for (int raster = 0; raster < 2; raster++) {
    w = create_with(raster ? CLEFW_FLAG_RASTER : 0);
    for (uint32_t depth = CLEFW_MAX_NESTING; depth <= CLEFW_MAX_NESTING + 1; depth++) {
      uint32_t n = 0;
      for (uint32_t i = 0; i < depth; i++) n = head(b, n, CLEFW_OP_SAVE, 0);
      for (uint32_t i = 0; i < depth; i++) n = head(b, n, CLEFW_OP_RESTORE, 0);
      want(w, depth > CLEFW_MAX_NESTING ? CLEFW_ERR_ARGUMENT : 0, page_of(w, b, n), "nested SAVE");
    }
    uint32_t most = raster ? CLEFW_MAX_RASTER_LAYERS : CLEFW_MAX_NESTING;
    for (uint32_t depth = most; depth <= most + 1; depth++) {
      uint32_t n = 0;
      for (uint32_t i = 0; i < depth; i++) n = layer(b, n);
      for (uint32_t i = 0; i < depth; i++) n = head(b, n, CLEFW_OP_LAYER_END, 0);
      want(w, depth > most ? CLEFW_ERR_ARGUMENT : 0, page_of(w, b, n), "nested LAYER");
    }
    WANT(w, 0, clefw_finish(w));
    WANT(w, 0, clefw_destroy(w));
  }
  printf("records: example drawn in 3 kinds of documents, %d damaged copies refused, nesting limits\n", (int)(sizeof bad / sizeof *bad));
}

// A document with one line of text in the font. With `late`, the glyphs of that line, the font's data comes after the page.
static uint32_t font_document(uint32_t flags, const uint32_t* late, blob_t font, uint8_t** file, uint64_t* picture) {
  clefw_handle w = create_with(flags);
  uint8_t b[256];
  uint32_t n = 0, id, count;
  float at[3] = {20, 5, 30};
  WANT(w, 0, clefw_font_add(w, font.p, font.n, late ? CLEFW_FONT_LATE : 0, &id));
  put(b, &n, CLEFW_OP_GLYPHS); put(b, &n, 36 + 16 * 5); put(b, &n, id); memcpy(b + n, at, 12); n += 12;
  put(b, &n, 0xff000000); put(b, &n, 0); put(b, &n, 0); put(b, &n, 5); put(b, &n, 0);
  for (uint32_t k = 0; k < 5; k++) { float x = 14.0f * k; put(b, &n, 40 + 3 * k); memcpy(b + n, &x, 4); n += 4; put(b, &n, 0); put(b, &n, 0); }
  WANT(w, 0, clefw_page(w, 100, 50, b, n));
  if (late) {
    const uint32_t* ids;
    WANT(w, CLEFW_ERR_STATE, clefw_finish(w));  // the font is still missing
    WANT(w, 0, clefw_font_glyphs(w, id, &ids, &count));
    if (count < 5 || memcmp(ids + (count - 5), late, 20)) FAIL("glyphs of a late font");
    const uint8_t* data = font.p;
    uint32_t length = font.n;
    clefw_handle face, buffer;
    WANT(w, 0, clefw_face_open(font.p, font.n, 0, 0, &face));
    WANT(w, 0, clefw_buffer_create(&buffer));
    WANT(w, 0, clefw_face_subset(face, buffer, ids, count, 0, &data, &length));
    if (length > font.n / 4) FAIL("a subset of %u bytes from a font of %u", length, font.n);
    WANT(w, 0, clefw_font_data(w, id, data, length, 0));
    clefw_buffer_destroy(buffer);
    clefw_face_close(face);
  }
  WANT(w, 0, clefw_finish(w));
  const uint8_t* p;
  WANT(w, 0, clefw_render(w, 0, 200, 100, 2, 0xffffffff, &p, &count));
  *picture = fnv(FNV0, p, count);
  WANT(w, 0, clefw_output(w, &p, &count));
  *file = malloc(count);
  memcpy(*file, p, count);
  WANT(w, 0, clefw_destroy(w));
  return count;
}
static void font_files(void) {
  static const uint32_t used[] = {40, 43, 46, 49, 52};
  int cff = 0;
  for (int i = 0; i < g_nfonts; i++) {
    uint8_t *a, *b, *c;
    uint64_t pa, pb, pc;
    uint32_t whole = font_document(CLEFW_FLAG_WHOLE_CFF, NULL, g_fonts[i], &a, &pa);
    uint32_t small = font_document(0, NULL, g_fonts[i], &b, &pb), late = font_document(0, used, g_fonts[i], &c, &pc);
    if (pa != pb || pa != pc) FAIL("font %d: the picture depends on how the font is embedded", i);
    if (late > small + small / 4) FAIL("font %d: %u bytes, but %u when a subset comes late", i, small, late);
    if (!memcmp(g_fonts[i].p, "OTTO", 4)) {
      cff++;
      if (small > whole / 4) FAIL("CFF font %d: %u bytes whole, %u as a subset", i, whole, small);
    } else if (small != whole || memcmp(a, b, small)) FAIL("font %d: the flag for CFF fonts changes a TrueType font", i);
    free(a); free(b); free(c);
  }
  if (!cff) FAIL("no CFF font among the recorded calls");
  printf("fonts: %d, of which %d CFF: subsets, same picture as with the whole font, also when their data comes at the end\n", g_nfonts, cff);
}

// ---- Templates, workers and parts ----------------------------------------------------------------------------------------

static uint32_t show(uint8_t* b, uint32_t n, uint32_t id, float x, float y) {
  clefw_op_template t = {id, x, y};
  n = head(b, n, CLEFW_OP_TEMPLATE, sizeof t);
  memcpy(b + n, &t, sizeof t);
  return n + sizeof t;
}
static uint32_t glyph(uint8_t* b, uint32_t n, uint32_t font, uint32_t id, float x, float y) {
  clefw_op_glyphs run = {.font = font, .size = 40, .x = x, .y = y, .color = 0xff000000, .glyph_count = 1};
  clefw_glyph one = {.id = id};
  n = head(b, n, CLEFW_OP_GLYPHS, sizeof run + sizeof one);
  memcpy(b + n, &run, sizeof run);
  memcpy(b + n + sizeof run, &one, sizeof one);
  return n + sizeof run + sizeof one;
}
static uint32_t rect(uint8_t* b, uint32_t n, float x, float y, float w, float h, uint32_t color) {
  clefw_op_rect r = {x, y, w, h, color};
  n = head(b, n, CLEFW_OP_RECT, sizeof r);
  memcpy(b + n, &r, sizeof r);
  return n + sizeof r;
}
static uint32_t layers(uint8_t* b, uint32_t n, uint32_t id, uint32_t count) {
  for (uint32_t i = 0; i < count; i++) n = layer(b, n);
  n = show(b, n, id, 0, 0);
  for (uint32_t i = 0; i < count; i++) n = head(b, n, CLEFW_OP_LAYER_END, 0);
  return n;
}

// Fills templates 1 to `count`, each showing the one before in `around` layers, in the given order; -1 is a page that shows the last.
// Returns the status of the first call that is refused.
static int32_t chain(uint32_t flags, const int* order, int count, uint32_t around, uint32_t page_layers) {
  clefw_handle w = create_with(flags);
  uint8_t b[1024];
  uint32_t id;
  int32_t s = 0;
  for (int i = 0; i < count; i++) WANT(w, 0, clefw_template_reserve(w, &id));
  for (int i = 0; i <= count && s == 0; i++) {
    if (order[i] < 0) s = page_of(w, b, layers(b, 0, (uint32_t)count, page_layers));
    else if (order[i] == 1) s = clefw_template_fill(w, 1, b, rect(b, 0, 0, 0, 50, 50, 0xff0000ff));
    else s = clefw_template_fill(w, (uint32_t)order[i], b, layers(b, 0, (uint32_t)order[i] - 1, around));
  }
  if (s) {
    WANT(w, CLEFW_ERR_ARGUMENT, s);
    want_text(w, "inside each other");
  } else {
    WANT(w, 0, clefw_finish(w));
    if (pixel(w, 25, 25) != 0xff0000ff) FAIL("%d templates in %u layers: %08x", count, around, pixel(w, 25, 25));
  }
  WANT(w, 0, clefw_destroy(w));
  return s;
}

static void templates(void) {
  // Every order of filling finds the same limit.
  static const int orders[][10] = {{1, 2, 3, 4, 5, 6, 7, 8, -1}, {-1, 8, 7, 6, 5, 4, 3, 2, 1}, {8, 1, -1, 7, 2, 6, 3, 5, 4}, {4, 5, 1, 2, -1, 8, 7, 3, 6}};
  static const int longer[][10] = {{1, 2, 3, 4, 5, 6, 7, 8, 9, -1}, {-1, 9, 8, 7, 6, 5, 4, 3, 2, 1}, {9, 1, -1, 8, 2, 7, 3, 6, 4, 5}, {4, 5, 1, 2, -1, 9, 8, 7, 3, 6}};
  static const int three[][10] = {{1, 2, 3, -1}, {-1, 3, 2, 1}, {2, -1, 1, 3}, {3, 1, 2, -1}};
  for (int i = 0; i < 4; i++) {
    for (uint32_t flags = 0; flags < 2; flags++) {
      if (chain(flags, orders[i], CLEFW_MAX_TEMPLATES, 0, 0)) FAIL("order %d: 8 templates are refused", i);
      if (!chain(flags, longer[i], CLEFW_MAX_TEMPLATES + 1, 0, 0)) FAIL("order %d: 9 templates are accepted", i);
      if (chain(flags, three[i], 3, 2, 2)) FAIL("order %d: 6 layers around templates are refused", i);
      if (!chain(flags, three[i], 3, 2, 3) != !flags) FAIL("order %d: 7 layers around templates", i);
    }
  }

  clefw_handle w = create();
  uint8_t b[512];
  uint32_t a = 9, id, other;
  WANT(0, CLEFW_ERR_HANDLE, clefw_template_reserve(0, &a));
  if (a) FAIL("out parameter is not 0");
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_template_reserve(w, NULL));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_template_fill(w, 1, NULL, 0));
  WANT(w, 0, clefw_template_reserve(w, &a));
  WANT(w, 0, clefw_template_reserve(w, &id));
  WANT(w, 0, clefw_template_reserve(w, &other));
  if (a != 1 || id != 2) FAIL("template ids %u, %u", a, id);
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_template_fill(w, 0, NULL, 0));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_template_fill(w, 4, NULL, 0));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_template_fill(w, id, NULL, 4));
  WANT(w, CLEFW_ERR_ARGUMENT, page_of(w, b, show(b, 0, 0, 0, 0)));
  WANT(w, CLEFW_ERR_ARGUMENT, page_of(w, b, show(b, 0, 4, 0, 0)));
  want_text(w, "unknown template");
  WANT(w, CLEFW_ERR_ARGUMENT, page_of(w, b, show(b, 0, 1, INFINITY, 0)));
  WANT(w, CLEFW_ERR_ARGUMENT, page_of(w, b, show(b, 0, 1, 0, NAN)));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_template_fill(w, id, b, show(b, 0, id, 0, 0)));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_template_fill(w, id, b, show(b, 0, other, 0, 0)));
  want_text(w, "before");
  for (uint32_t op = CLEFW_OP_LINK_URI; op <= CLEFW_OP_DEST; op++) {
    uint32_t n = 0;
    put(b, &n, op); put(b, &n, op == CLEFW_OP_DEST ? 16 : 24);
    for (int i = 0; i < (op == CLEFW_OP_DEST ? 2 : 4); i++) put(b, &n, 0x41200000);
    put(b, &n, 1); put(b, &n, 'x');
    WANT(w, 0, page_of(w, b, n));
    WANT(w, CLEFW_ERR_ARGUMENT, clefw_template_fill(w, id, b, n));
    want_text(w, "links or destinations");
  }
  // Nothing refused so far has filled or shown one.
  WANT(w, 0, clefw_template_fill(w, id, b, show(b, 0, a, 10, 10)));
  WANT(w, CLEFW_ERR_STATE, clefw_finish(w));
  want_text(w, "template 1 ");
  WANT(w, CLEFW_ERR_STATE, clefw_template_fill(w, id, NULL, 0));
  want_text(w, "before");
  WANT(w, 0, clefw_template_fill(w, a, b, rect(b, 0, 0, 0, 5, 5, 0xffff0000)));
  WANT(w, 0, clefw_finish(w));
  WANT(w, CLEFW_ERR_STATE, clefw_template_reserve(w, &a));
  WANT(w, CLEFW_ERR_STATE, clefw_template_fill(w, other, NULL, 0));
  WANT(w, 0, clefw_destroy(w));

  // A CFF font gets its subset only when the document is ready: what a template adds after a refused clefw_finish is there too.
  for (int i = 0; i < g_nfonts; i++) {
    if (memcmp(g_fonts[i].p, "OTTO", 4)) continue;
    uint32_t dark[2];
    for (int late = 0; late < 2; late++) {
      w = create();
      WANT(w, 0, clefw_font_add(w, g_fonts[i].p, g_fonts[i].n, 0, &id));
      WANT(w, 0, clefw_template_reserve(w, &a));
      uint8_t t[128];
      uint32_t n = glyph(t, 0, id, 52, 5, 40);
      WANT(w, 0, page_of(w, b, show(b, 0, a, 0, 0)));
      if (late) WANT(w, CLEFW_ERR_STATE, clefw_finish(w));
      WANT(w, 0, clefw_template_fill(w, a, t, n));
      WANT(w, 0, clefw_finish(w));
      const uint8_t* p;
      dark[late] = 0;
      WANT(w, 0, clefw_render(w, 0, 50, 50, 1, 0xffffffff, &p, &n));
      for (uint32_t k = 0; k < n; k += 4) dark[late] += p[k] < 128;
      WANT(w, 0, clefw_destroy(w));
    }
    if (!dark[0] || dark[0] != dark[1]) FAIL("glyph of a template: %u dark pixels, %u after a refused clefw_finish", dark[0], dark[1]);
  }
  printf("templates: limits of nesting in 4 orders of filling, misuse\n");
}

// A document with two glyphs of every font: one on the page, one in a template, which is filled last. With `refused`, clefw_finish is called before that too.
static blob_t faces_document(uint32_t flags, const clefw_handle* faces, int refused, int worker) {
  clefw_handle w = create_with(flags), k = 0;
  uint8_t page[2048], shown[2048];
  uint32_t n = 0, m = 0, t;
  if (worker) WANT(w, 0, clefw_worker_create(w, &k));
  WANT(w, 0, clefw_template_reserve(w, &t));
  for (int i = 0; i < g_nfonts; i++) {
    clefw_handle own;
    uint32_t font;
    WANT(w, 0, clefw_face_sibling(faces[i], 0, 0, &own));
    WANT(w, 0, clefw_font_face(w, own, CLEFW_FONT_COLOR, NULL, 0, &font));
    WANT(w, 0, clefw_close(own));
    n = glyph(page, n, font, 40, 5, 40);
    m = glyph(shown, m, font, 52, 5, 40);
  }
  n = show(page, n, t, 0, 0);
  WANT(w, 0, worker ? by_worker(w, k, 0, 50, 50, page, n) : page_of(w, page, n));
  if (refused) {
    WANT(w, CLEFW_ERR_STATE, clefw_finish(w));
    want_text(w, "template 1 ");
  }
  WANT(w, 0, worker ? by_worker(w, k, t, 0, 0, shown, m) : clefw_template_fill(w, t, shown, m));
  WANT(w, 0, clefw_finish(w));
  blob_t file = {0};
  const uint8_t* p;
  WANT(w, 0, clefw_output(w, &p, &n));
  file.n = n;
  file.p = memcpy(malloc(n), p, n);
  if (worker) WANT(w, 0, clefw_close(k));
  WANT(w, 0, clefw_close(w));
  return file;
}

static clefw_handle g_faces[sizeof g_fonts / sizeof *g_fonts];
static blob_t g_faces_file;
static void* faces_thread(void* arg) {
  (void)arg;
  for (int i = 0; i < 5; i++) {
    blob_t file = faces_document(0, g_faces, i & 1, i & 2);
    if (file.n != g_faces_file.n || memcmp(file.p, g_faces_file.p, file.n)) FAIL("a document with faces that other threads use too");
    free((void*)file.p);
  }
  return NULL;
}

#ifndef _WIN32
typedef struct { clefw_handle w; uint32_t used; int32_t status[3]; } faces_trap_t;
static void* small_stack_faces(void* arg) {
  faces_trap_t* t = arg;
  volatile uint8_t* used = __builtin_alloca(t->used);
  used[0] = 1;
  uint32_t id;
  uint8_t b[128];
  t->status[0] = clefw_font_face(t->w, g_faces[0], 0, NULL, 0, &id);
  t->status[1] = page_of(t->w, b, glyph(b, 0, id, 40, 5, 40));
  t->status[2] = clefw_finish(t->w);
  used[t->used - 1] = 1;
  return NULL;
}
#endif

static void faces(void) {
  clefw_handle w = create(), face;
  uint32_t id = 9, ids[2] = {40, 0x10000};
  uint8_t px[4] = {0};
  WANT(0, 0, clefw_face_open(g_fonts[0].p, g_fonts[0].n, 0, 0, &face));
  WANT(0, CLEFW_ERR_HANDLE, clefw_font_face(0, face, 0, NULL, 0, &id));
  if (id) FAIL("out parameter is not 0");
  WANT(w, CLEFW_ERR_HANDLE, clefw_font_face(w, 0, 0, NULL, 0, &id));
  WANT(w, CLEFW_ERR_HANDLE, clefw_font_face(w, w, 0, NULL, 0, &id));
  WANT(w, CLEFW_ERR_HANDLE, clefw_font_face(face, face, 0, NULL, 0, &id));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_font_face(w, face, 0, NULL, 0, NULL));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_font_face(w, face, 0, NULL, 1, &id));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_font_face(w, face, 0, ids, 2, &id));
  WANT(w, CLEFW_ERR_UNSUPPORTED, clefw_font_face(w, face, CLEFW_FONT_LATE, NULL, 0, &id));
  WANT(w, CLEFW_ERR_HANDLE, clefw_face_check(0));
  WANT(w, CLEFW_ERR_HANDLE, clefw_face_check(w));
  WANT(w, 0, clefw_face_check(face));
  // Nothing refused so far has harmed the writer, and a font that no page uses does not hinder it.
  WANT(w, 0, clefw_font_face(w, face, 0, NULL, 0, &id));
  if (id != 1) FAIL("font id %u", id);
  WANT(w, CLEFW_ERR_STATE, clefw_finish(w));  // no page
  WANT(w, 0, clefw_page(w, 10, 10, NULL, 0));
  WANT(w, 0, clefw_finish(w));
  WANT(w, CLEFW_ERR_STATE, clefw_font_face(w, face, 0, NULL, 0, &id));
  WANT(w, 0, clefw_close(w));
  // A writer that goes away before clefw_finish.
  w = create();
  WANT(w, 0, clefw_font_face(w, face, 0, NULL, 0, &id));
  WANT(w, 0, clefw_close(face));
  WANT(w, CLEFW_ERR_HANDLE, clefw_font_face(w, face, 0, NULL, 0, &id));
  WANT(w, CLEFW_ERR_FORMAT, clefw_font_add(w, px, 4, 0, &id));
  WANT(w, 0, clefw_close(w));

  for (int i = 0; i < g_nfonts; i++) WANT(0, 0, clefw_face_open(g_fonts[i].p, g_fonts[i].n, 0, 0, &g_faces[i]));
  static const uint32_t kinds[] = {CLEFW_FLAG_RASTER, CLEFW_FLAG_PDFA, 0};
  for (int i = 0; i < 3; i++) {
    free((void*)g_faces_file.p);
    g_faces_file = faces_document(kinds[i], g_faces, 0, 0);
    for (int k = 1; k < 4; k++) {
      blob_t other = faces_document(kinds[i], g_faces, k & 1, k & 2);
      if (other.n != g_faces_file.n || memcmp(other.p, g_faces_file.p, other.n)) FAIL("%s: another file", k & 1 ? "after a refused clefw_finish" : "with a worker");
      free((void*)other.p);
    }
  }
  pthread_t t[4];
  for (int i = 0; i < 4; i++) pthread_create(&t[i], NULL, faces_thread, NULL);
  for (int i = 0; i < 4; i++) pthread_join(t[i], NULL);
  int traps[3] = {0};
#ifndef _WIN32
  // The engine stops where the stack ends, while the writer is a user of the face.
  for (uint32_t left = 36 * 1024; left < 88 * 1024; left += 128) {
    faces_trap_t s = {create(), 268 * 1024 - left, {0}};
    pthread_attr_t a;
    pthread_attr_init(&a);
    pthread_attr_setstacksize(&a, 256 * 1024);  // 268 KB on macOS
    pthread_create(&t[0], &a, small_stack_faces, &s);
    pthread_join(t[0], NULL);
    pthread_attr_destroy(&a);
    WANT(s.w, 0, clefw_close(s.w));
    for (int i = 0, before = CLEFW_OK; i < 3; before = s.status[i++]) {
      if (before ? s.status[i] != CLEFW_ERR_POISONED : s.status[i] && s.status[i] != CLEFW_ERR_TRAP) FAIL("call %d: status %d with %u bytes of stack", i, s.status[i], left);
      traps[i] += s.status[i] == CLEFW_ERR_TRAP;
    }
  }
  if (!traps[0]) FAIL("clefw_font_face always had enough stack");
#endif
  for (int i = 0; i < g_nfonts; i++) WANT(0, 0, clefw_close(g_faces[i]));
  printf("faces: %d fonts in one document, %u bytes, the same after a refused clefw_finish, with a worker and on 4 threads; misuse; %d + %d + %d traps on small stacks\n",
         g_nfonts, g_faces_file.n, traps[0], traps[1], traps[2]);
  free((void*)g_faces_file.p);
}

static void* share_worker(void* arg) {
  shared_t* s = arg;
  const uint8_t* p;
  uint32_t n;
  for (int i = 0; i < 1000; i++) {
    int32_t status = clefw_worker_page(s->w, 100, 100, EXAMPLE, sizeof EXAMPLE, &p, &n);
    if (status == 0) s->ok++;
    else if (status == CLEFW_ERR_BUSY) s->busy++;
    else FAIL("a worker used by 4 threads: status %d", status);
  }
  return NULL;
}
static void* small_stack_worker(void* arg) {
  char used[232 * 1024];  // as in small_stack
  __asm__ volatile("" : : "r"(used) : "memory");
  const uint8_t* p;
  uint32_t n;
  clefw_handle k = (uintptr_t)arg;
  int32_t s = clefw_worker_page(k, 100, 100, EXAMPLE, sizeof EXAMPLE, &p, &n);
  __asm__ volatile("" : : "r"(used) : "memory");
  // A worker runs on its own Stave context stack, so a small host stack succeeds.
  WANT_WORKER(k, CLEFW_OK, s);
  return NULL;
}

static void put_at(uint8_t* b, uint32_t at, uint32_t v) { memcpy(b + at, &v, 4); }
static uint32_t get_at(const uint8_t* b, uint32_t at) { uint32_t v; memcpy(&v, b + at, 4); return v; }
// The checksum of docs/ABI.md, "Parts".
static void seal(uint8_t* b, uint32_t n) {
  uint64_t h = 0xcbf29ce484222325u;
  uint32_t at = 20;
  put_at(b, 8, n);
  for (; at + 8 <= n; at += 8) { h = (h ^ (get_at(b, at) | (uint64_t)get_at(b, at + 4) << 32)) * 0x9E3779B97F4A7C15u; h ^= h >> 32; }
  if (at + 4 <= n) { h = (h ^ get_at(b, at)) * 0x9E3779B97F4A7C15u; h ^= h >> 32; }
  put_at(b, 12, (uint32_t)h);
  put_at(b, 16, (uint32_t)(h >> 32));
}

static void workers(void) {
  clefw_handle w = create(), v = create(), k = 0, second, third;
  uint8_t b[512];
  const uint8_t* part;
  uint32_t n, id, m;
  WANT(0, CLEFW_ERR_HANDLE, clefw_worker_create(0, &k));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_worker_create(w, NULL));
  WANT(0, 0, clefw_worker_destroy(0));
  WANT(0, CLEFW_ERR_HANDLE, clefw_worker_page(0, 9, 9, NULL, 0, &part, &n));
  WANT(0, CLEFW_ERR_HANDLE, clefw_worker_page(w, 9, 9, NULL, 0, &part, &n));  // a writer is no worker
  if (clefw_worker_memory_size(0)) FAIL("memory of no worker");
  WANT(w, 0, clefw_worker_create(w, &k));
  WANT(w, 0, clefw_worker_create(w, &second));
  WANT(v, 0, clefw_worker_create(v, &third));
  if (!clefw_worker_memory_size(k)) FAIL("memory of a worker");
  WANT_WORKER(k, CLEFW_ERR_ARGUMENT, clefw_worker_page(k, 9, 9, NULL, 0, NULL, &n));
  WANT_WORKER(k, CLEFW_ERR_ARGUMENT, clefw_worker_page(k, 9, 9, NULL, 0, &part, NULL));
  WANT_WORKER(k, CLEFW_ERR_ARGUMENT, clefw_worker_page(k, 9, 9, NULL, 4, &part, &n));
  WANT_WORKER(k, CLEFW_ERR_ARGUMENT, clefw_worker_page(k, 0, 9, NULL, 0, &part, &n));
  WANT_WORKER(k, CLEFW_ERR_ARGUMENT, clefw_worker_page(k, NAN, 9, NULL, 0, &part, &n));
  WANT_WORKER(k, CLEFW_ERR_ARGUMENT, clefw_worker_template(k, 0, NULL, 0, &part, &n));
  WANT_WORKER(k, CLEFW_ERR_ARGUMENT, clefw_worker_template(k, 1, NULL, 0, &part, &n));
  // Ids are known to a worker as soon as the writer has given them out.
  WANT_WORKER(k, CLEFW_ERR_ARGUMENT, clefw_worker_page(k, 50, 50, b, show(b, 0, 1, 0, 0), &part, &n));
  WANT(w, 0, clefw_template_reserve(w, &id));
  uint8_t px[4] = {9, 9, 9, 255};
  uint32_t image;
  WANT_WORKER(k, 0, clefw_worker_page(k, 50, 50, b, show(b, 0, 1, 0, 0), &part, &n));
  uint8_t* page_part = malloc(n);
  uint32_t page_length = n;
  memcpy(page_part, part, n);
  uint32_t fields[] = {CLEFW_OP_IMAGE, 20, 1, 0, 0, 0x42480000, 0x42480000};
  WANT_WORKER(second, CLEFW_ERR_ARGUMENT, clefw_worker_page(second, 50, 50, (uint8_t*)fields, sizeof fields, &part, &n));
  WANT(w, 0, clefw_image_rgba(w, px, 1, 1, 4, 0, &image));
  WANT_WORKER(second, 0, clefw_worker_page(second, 50, 50, (uint8_t*)fields, sizeof fields, &part, &n));
  // A page of another document, and damaged ones: nothing happens.
  WANT(v, CLEFW_ERR_ARGUMENT, clefw_part_add(v, page_part, page_length));
  want_text(v, "another document");
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_part_add(w, NULL, 4));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_part_add(w, NULL, 0));
  WANT(0, CLEFW_ERR_HANDLE, clefw_part_add(0, page_part, page_length));
  for (uint32_t i = 0; i < page_length; i++) {
    page_part[i] ^= 0x10;
    want(w, CLEFW_ERR_ARGUMENT, clefw_part_add(w, page_part, page_length), "a damaged part");
    page_part[i] ^= 0x10;
    want(w, CLEFW_ERR_ARGUMENT, clefw_part_add(w, page_part, i), "a cut part");
  }
  WANT(w, CLEFW_ERR_STATE, clefw_finish(w));  // still without pages
  WANT(w, 0, clefw_part_add(w, page_part, page_length));
  // The template by a worker, twice.
  WANT_WORKER(k, 0, clefw_worker_template(k, id, b, rect(b, 0, 0, 0, 50, 50, 0xff00ff00), &part, &n));
  WANT(w, 0, clefw_part_add(w, part, n));
  WANT(w, CLEFW_ERR_STATE, clefw_part_add(w, part, n));
  want_text(w, "before");
  // One worker is not for several threads, but nothing breaks. When it fails, the writer goes on.
  pthread_t t[4];
  shared_t users[4] = {{0}};
  int ok = 0, busy = 0;
  for (int i = 0; i < 4; i++) { users[i].w = second; pthread_create(&t[i], NULL, share_worker, &users[i]); }
  for (int i = 0; i < 4; i++) { pthread_join(t[i], NULL); ok += users[i].ok; busy += users[i].busy; }
  if (!ok) FAIL("a worker used by 4 threads never worked");
#ifndef _WIN32
  pthread_attr_t small;
  pthread_attr_init(&small);
  pthread_attr_setstacksize(&small, 256 * 1024);
  clefw_handle broken;
  WANT(w, 0, clefw_worker_create(w, &broken));
  pthread_create(&t[0], &small, small_stack_worker, (void*)(uintptr_t)broken);
  pthread_join(t[0], NULL);
  WANT_WORKER(broken, 0, clefw_worker_destroy(broken));
#endif
  // Workers go on after their writer.
  WANT(v, 0, clefw_destroy(v));
  WANT_WORKER(third, 0, clefw_worker_page(third, 50, 50, NULL, 0, &part, &m));
  WANT_WORKER(third, 0, clefw_worker_destroy(third));
  WANT_WORKER(second, 0, clefw_worker_destroy(second));
  WANT(w, 0, clefw_finish(w));
  if (pixel(w, 25, 25) != 0xff00ff00) FAIL("a page and a template of a worker");
  WANT(w, CLEFW_ERR_STATE, clefw_part_add(w, page_part, page_length));
  WANT(w, CLEFW_ERR_STATE, clefw_worker_create(w, &second));
  if (second) FAIL("out parameter is not null");
  WANT(w, 0, clefw_destroy(w));
  WANT_WORKER(k, 0, clefw_worker_destroy(k));
  free(page_part);
  printf("workers: life of workers, %u damaged copies of a part refused; one worker shared by 4: %d calls done, %d busy\n", page_length * 2, ok, busy);
}

// Parts with any content behind a right checksum: an error or a page, never a trap. What is drawn of it does not matter.
static void fuzz_parts(int iterations) {
  static const uint32_t EDGES[] = {0, 1, 2, 3, 0xFFFF, 0x10000, 0x15555556, 0x1FFFFFFF, 0x20000000, 0x20000001, 0x3FFFFFFF, 0x40000000, 0x40000001,
                                   0x7FFFFFFF, 0x80000000, 0x80000001, 0xC0000000, 0xC0000001, 0xFFFFFFF8, 0xFFFFFFFC, 0xFFFFFFFD, 0xFFFFFFFE, 0xFFFFFFFF};
  uint64_t h = FNV0;
  int count[12] = {0}, drawn[12] = {0}, docs = 0;
  uint32_t have = g_nparts < 64 ? g_nparts : 64, fields = 0;
  if (!have) FAIL("no parts to damage");
  // Small parts, with every field and every edge.
  for (uint32_t flags = 0; flags < 2; flags++) {
    clefw_handle w = create_with(flags);
    clefw_handle k;
    const uint8_t* p;
    uint32_t id, n, parts = 0;
    add_resources(w);
    for (int t = 0; t < TEMPLATES; t++) WANT(w, 0, clefw_template_reserve(w, &id));
    WANT(w, 0, clefw_worker_create(w, &k));
    WANT_WORKER(k, 0, clefw_worker_page(k, 9, 9, NULL, 0, &p, &n));
    uint32_t token = get_at(p, 20);
    WANT_WORKER(k, 0, clefw_worker_destroy(k));
    for (uint32_t i = 0; i < have && parts < 12; i++) {
      part_t x = g_parts[i];
      if (x.flags != flags || x.n > 6000) continue;
      parts++;
      put_at(x.p, 20, token);
      for (uint32_t at = 24; at < x.n; at += 4) {
        uint32_t before = get_at(x.p, at);
        for (uint32_t e = 0; e < sizeof EDGES / 4; e++, fields++) {
          put_at(x.p, at, EDGES[e]);
          seal(x.p, x.n);
          int32_t s = clefw_part_add(w, x.p, x.n);
          if (s != CLEFW_OK && s != CLEFW_ERR_ARGUMENT && s != CLEFW_ERR_STATE) FAIL("a part with %08x at %u: status %d (%s)", EDGES[e], at, s, text_of(w));
        }
        put_at(x.p, at, before);
      }
    }
    WANT(w, 0, clefw_destroy(w));
  }
  for (int i = 0; i < iterations; docs++) {
    static const uint32_t kinds[] = {0, CLEFW_FLAG_RASTER, CLEFW_FLAG_PDFA, CLEFW_FLAG_RASTER | CLEFW_FLAG_PDFA};
    uint32_t flags = kinds[docs % 4], id, token, n, pages = 0;
    const uint8_t* p;
    clefw_handle w = create_with(flags);
    clefw_handle k;
    add_resources(w);
    for (int t = 0; t < TEMPLATES; t++) WANT(w, 0, clefw_template_reserve(w, &id));
    WANT(w, 0, clefw_worker_create(w, &k));
    WANT_WORKER(k, 0, clefw_worker_page(k, 9, 9, NULL, 0, &p, &n));
    token = get_at(p, 20);
    WANT_WORKER(k, 0, clefw_worker_destroy(k));
    for (int j = 0; j < 50 && i < iterations; j++) {
      part_t x = g_parts[below(have)];
      if (x.flags != flags && below(10)) continue;
      i++;
      uint32_t cap = x.n + 1024, body = 24;
      uint8_t* b = malloc(cap);
      memcpy(b, x.p, x.n);
      if (j & 1) n = body + (mutate(b + body, x.n - body, cap - body, 1 + (int)below(6)) & ~3u);
      else {
        // One field at a time, with a number that does not fit or overflows when it is multiplied.
        n = x.n;
        put_at(b, body + 4 * below((n - body) / 4), EDGES[below(sizeof EDGES / 4)]);
      }
      put_at(b, 20, token);
      seal(b, n);
      b = realloc(b, n);
      id = n > 24 ? get_at(b, 24) : 0;
      int32_t s = clefw_part_add(w, b, n);
      free(b);
      if (s != CLEFW_OK && s != CLEFW_ERR_ARGUMENT && s != CLEFW_ERR_STATE) FAIL("damaged part %d: status %d (%s)", i, s, text_of(w));
      count[s]++;
      pages += s == 0 && !id;
      h = fnv(h, (const uint8_t*)&s, 4);
    }
    for (id = 1; id <= TEMPLATES; id++) {
      int32_t s = clefw_template_fill(w, id, NULL, 0);
      if (s != 0 && s != CLEFW_ERR_STATE) FAIL("template %u: status %d (%s)", id, s, text_of(w));
    }
    WANT(w, 0, page(w, NULL, 0));
    WANT(w, 0, clefw_finish(w));
    for (int j = 0; j < 4; j++) {
      int32_t s = clefw_render(w, below(pages + 1), 100, 100, 1, 0, &p, &n);
      if (s == CLEFW_ERR_TRAP || s == CLEFW_ERR_MEMORY) { drawn[s]++; break; }
      WANT(w, 0, s);
      drawn[0]++;
    }
    WANT(w, 0, clefw_destroy(w));
  }
  printf("fuzz, parts: %u with one wrong field and a right checksum, 0 traps\n", fields);
  printf("fuzz, parts with a right checksum: %d accepted, %d ARGUMENT, %d STATE, 0 traps; %d documents finished; %d pages drawn, %d TRAP, %d MEMORY, hash %016llx\n",
         count[0], count[4], count[8], docs, drawn[0], drawn[1], drawn[5], (unsigned long long)h);
}

// ---- Many workers ----

enum { STRESS_PAGES = 400 };
typedef struct {
  clefw_handle w;
  clefw_handle k;
  int first, step;
  uint8_t* parts[STRESS_PAGES];
  uint32_t lengths[STRESS_PAGES];
  atomic_int ready[STRESS_PAGES];
  atomic_int* known;  // fonts and images that the writer has given out so far
} stress_t;
static stress_t g_stress[8];

static uint32_t stress_page(uint8_t* b, int i, uint32_t resource) {
  uint32_t n = 0;
  uint64_t seed = g_rng;
  g_rng = 0x9E3779B97F4A7C15u * (uint64_t)(i + 1);
  uint32_t glyphs = glyph_count(g_fonts[resource % (uint32_t)g_nfonts]);
  for (uint32_t line = 0; line < 20; line++) {
    float size = 11, x = 40, y = 40 + 16.0f * line;
    put(b, &n, CLEFW_OP_GLYPHS); put(b, &n, 36 + 16 * 30 + 60);
    put(b, &n, resource + 1); memcpy(b + n, &size, 4); memcpy(b + n + 4, &x, 4); memcpy(b + n + 8, &y, 4); n += 12;
    put(b, &n, 0xff000000); put(b, &n, 0); put(b, &n, 0); put(b, &n, 30); put(b, &n, 30);
    for (uint32_t c = 0; c < 30; c++) { float gx = 6.1f * c; put(b, &n, below(glyphs)); memcpy(b + n, &gx, 4); n += 4; put(b, &n, 0); put(b, &n, c); }
    for (uint32_t c = 0; c < 30; c++) { b[n++] = (uint8_t)(65 + below(26)); b[n++] = 0; }
  }
  uint32_t fields[] = {CLEFW_OP_IMAGE, 20, resource + 1, 0, 0, 0x42480000, 0x42480000};
  memcpy(b + n, fields, sizeof fields);
  g_rng = seed;
  return show(b, n + sizeof fields, 1 + (uint32_t)i % 3, 20, 20);
}
enum { STRESS_RESOURCES = 40 };
// Which font and image page i uses: more of them exist when later pages are made.
static uint32_t stress_resource(int i) { return (uint32_t)(i * STRESS_RESOURCES / STRESS_PAGES); }

// The seed of rnd belongs to the main thread, so the pages are made before.
static uint8_t* g_stress_pages[STRESS_PAGES];
static uint32_t g_stress_lengths[STRESS_PAGES];

static void* stress(void* arg) {
  stress_t* x = arg;
  for (int i = x->first; i < STRESS_PAGES; i += x->step) {
    while (atomic_load(x->known) <= (int)stress_resource(i)) sched_yield();
    const uint8_t* part;
    uint32_t n;
    WANT_WORKER(x->k, 0, clefw_worker_page(x->k, 595, 842, g_stress_pages[i], g_stress_lengths[i], &part, &n));
    x->parts[i] = malloc(n);
    memcpy(x->parts[i], part, n);
    x->lengths[i] = n;
    atomic_store(&x->ready[i], 1);
  }
  return NULL;
}
static uint64_t stress_document(int threads, double* seconds) {
  clefw_handle w = create();
  uint32_t id;
  atomic_int known = 0;
  pthread_t t[8];
  for (int i = 0; i < 3; i++) WANT(w, 0, clefw_template_reserve(w, &id));
  for (int i = 0; i < threads; i++) {
    g_stress[i] = (stress_t){.w = w, .first = i, .step = threads, .known = &known};
    WANT(w, 0, clefw_worker_create(w, &g_stress[i].k));
  }
  for (int i = 0; i < threads; i++) pthread_create(&t[i], NULL, stress, &g_stress[i]);
  double start = now();
  for (int i = 0, resource = -1; i < STRESS_PAGES; i++) {
    while (resource < (int)stress_resource(i)) {
      resource++;
      blob_t f = g_fonts[resource % g_nfonts];
      uint8_t px[4] = {(uint8_t)(resource * 5), 9, 9, 255};
      WANT(w, 0, clefw_font_add(w, f.p, f.n, 0, &id));
      WANT(w, 0, clefw_image_rgba(w, px, 1, 1, 4, 0, &id));
      atomic_store(&known, resource + 1);
    }
    if (threads) {
      stress_t* x = &g_stress[i % threads];
      while (!atomic_load(&x->ready[i])) sched_yield();
      WANT(w, 0, clefw_part_add(w, x->parts[i], x->lengths[i]));
      free(x->parts[i]);
    } else WANT(w, 0, clefw_page(w, 595, 842, g_stress_pages[i], g_stress_lengths[i]));
  }
  *seconds = now() - start;
  for (int i = 0; i < threads; i++) { pthread_join(t[i], NULL); WANT_WORKER(g_stress[i].k, 0, clefw_worker_destroy(g_stress[i].k)); }
  for (uint32_t i = 1; i <= 3; i++) { uint8_t b[64]; WANT(w, 0, clefw_template_fill(w, i, b, rect(b, 0, 0, 0, 9, 9, i))); }
  WANT(w, 0, clefw_finish(w));
  const uint8_t* p;
  WANT(w, 0, clefw_output(w, &p, &id));
  uint64_t h = fnv(FNV0, p, id);
  WANT(w, 0, clefw_destroy(w));
  return h;
}
static void many_workers(void) {
  for (int i = 0; i < STRESS_PAGES; i++) {
    g_stress_pages[i] = malloc(1 << 16);
    g_stress_lengths[i] = stress_page(g_stress_pages[i], i, stress_resource(i));
  }
  double one, all;
  uint64_t h = stress_document(0, &one);
  for (int threads = 1; threads <= 8; threads *= 2)
    if (stress_document(threads, &all) != h) FAIL("%d workers give another file", threads);
  for (int i = 0; i < STRESS_PAGES; i++) free(g_stress_pages[i]);
  printf("%d pages, with fonts and images added meanwhile: the same file without workers and with 1, 2, 4 and 8; %.2f s and %.2f s\n", STRESS_PAGES, one, all);
}

// ---- Pictures and decoded images -----------------------------------------------------------------------------------------

static void pictures(void) {
  clefw_handle w = create();
  const uint8_t* p;
  uint8_t* q;
  uint32_t n, m;
  static uint8_t b[4 * 60 * 50];
  WANT(w, CLEFW_ERR_STATE, clefw_render_png(w, 0, 9, 9, 1, 0, &p, &n));
  WANT(w, CLEFW_ERR_STATE, clefw_render_into(w, 0, 9, 9, 1, 0, b, sizeof b, 36));
  WANT(w, 0, page_of(w, EXAMPLE, sizeof EXAMPLE));
  WANT(w, 0, clefw_finish(w));
  for (int solid = 0; solid < 2; solid++) {
    uint32_t background = solid ? 0xffffffff : 0x40102030;
    WANT(w, 0, clefw_render(w, 0, 50, 50, 1, background, &p, &n));
    uint8_t want_pixels[10000];
    memcpy(want_pixels, p, n);
    for (uint32_t stride = 200; stride <= 240; stride += 40) {
      uint64_t need = (uint64_t)stride * 49 + 200;
      memset(b, 0xcd, sizeof b);
      WANT(w, 0, clefw_render_into(w, 0, 50, 50, 1, background, b, need, stride));
      for (uint32_t i = 0; i < sizeof b; i++) {
        uint8_t v = i / stride < 50 && i % stride < 200 ? want_pixels[i / stride * 200 + i % stride] : 0xcd;
        if (b[i] != v) FAIL("clefw_render_into, stride %u, byte %u", stride, i);
      }
      memset(b, 0xcd, sizeof b);
      WANT(w, CLEFW_ERR_ARGUMENT, clefw_render_into(w, 0, 50, 50, 1, background, b, need - 1, stride));
      WANT(w, CLEFW_ERR_ARGUMENT, clefw_render_into(w, 0, 50, 50, 1, background, b, need, 196));
      WANT(w, CLEFW_ERR_ARGUMENT, clefw_render_into(w, 1, 50, 50, 1, background, b, need, stride));
      WANT(w, CLEFW_ERR_ARGUMENT, clefw_render_into(w, 0, 50, 0, 1, background, b, need, stride));
      WANT(w, CLEFW_ERR_ARGUMENT, clefw_render_into(w, 0, 0x40000001, 1, 1, background, b, need, 4));  // 4 * width wraps in 32 bits
      WANT(w, CLEFW_ERR_ARGUMENT, clefw_render_into(w, 0, 50, 50, 1, background, NULL, need, stride));
      for (uint32_t i = 0; i < sizeof b; i++) if (b[i] != 0xcd) FAIL("a failed clefw_render_into wrote to the buffer");
    }
    // The file has these pixels, and is the one that clefi_encode_png makes of them.
    WANT(w, 0, clefw_render_png(w, 0, 50, 50, 1, background, &p, &n));
    if (clefi_encode_png(want_pixels, 50, 50, 200, &q, &m)) FAIL("clefi_encode_png");
    if (n != m || memcmp(p, q, n)) FAIL("clefw_render_png");
    clefi_free(q);
  }
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_render_png(w, 0, 50, 50, 1, 0, NULL, &n));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_render_png(w, 0, 50, 50, 0, 0, &p, &n));
  if (p || n) FAIL("out parameter is not 0");
  WANT(w, 0, clefw_destroy(w));

  w = create();
  uint32_t id = 9, x = 9, y = 9, turn = 9;
  blob_t f = g_images[0];
  clefw_image_options o = {sizeof o, 0, 0, 0};
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_image_decode(w, f.p, f.n, &o, &id, &x, &y, NULL));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_image_decode(w, NULL, 1, &o, &id, &x, &y, &turn));
  if (id || x || y || turn) FAIL("out parameter is not 0");
  WANT(w, CLEFW_ERR_FORMAT, clefw_image_decode(w, NULL, 0, NULL, &id, &x, &y, &turn));
  o.flags = 2;
  WANT(w, CLEFW_ERR_UNSUPPORTED, clefw_image_decode(w, f.p, f.n, &o, &id, &x, &y, &turn));
  o.size = 4;  // covers nothing else
  WANT(w, 0, clefw_image_decode(w, f.p, f.n, &o, &id, &x, &y, &turn));
  if (id != 1 || !turn) FAIL("image %u, orientation %u", id, turn);
  o = (clefw_image_options){sizeof o, 0, 0, 101};
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_image_decode(w, f.p, f.n, &o, &id, &x, &y, &turn));
  o.size = 12;  // the quality is not covered
  WANT(w, 0, clefw_image_decode(w, f.p, f.n, &o, &id, &x, &y, &turn));
  WANT(w, 0, clefw_destroy(w));
  printf("pictures: into a buffer and as PNG; options of decoded images\n");
}

// ---- Images without copies ------------------------------------------------------------------------------------------------

static uint8_t* fake_jpeg(uint32_t n) {
  static const uint8_t head[] = {0xff, 0xd8, 0xff, 0xc0, 0, 17, 8, 0, 100, 0, 100, 3, 1, 0x11, 0, 2, 0x11, 0, 3, 0x11, 0,
                                 0xff, 0xda, 0, 12, 3, 1, 0, 2, 0, 3, 0, 0, 63, 0};
  uint8_t* b = calloc(n, 1);
  memcpy(b, head, sizeof head);
  return b;
}
static uint64_t take(clefw_handle w) {
  const uint8_t* p;
  uint32_t n;
  WANT(w, 0, clefw_output(w, &p, &n));
  return n;
}

// After a file that was not copied, every call but clefw_output, clefw_memory_size and clefw_close is refused and changes nothing.
static uint32_t only_output(clefw_handle w, clefw_handle worker, const uint8_t* jpeg, uint32_t length) {
  clefw_image_options o = {sizeof o, CLEFW_IMAGE_REFER, 0, 0};
  clefw_image_info info = {sizeof info};
  WANT(w, 0, clefw_image_add(w, jpeg, length, &o, &info));
  if (info.flags != CLEFW_IMAGE_REFERRED || !info.image || info.width != 100 || info.height != 100 || info.orientation != 1) FAIL("a file that is not copied");
  uint32_t id = info.image, a = 9, b = 9, c = 9;
  uint8_t px[4] = {0};
  float x, y;
  const uint8_t* p;
  const uint32_t* ids;
  clefw_handle k;
  WANT(w, CLEFW_ERR_STATE, clefw_image_add(w, jpeg, length, &o, &info));
  want_text(w, "clefw_output");
  if (info.size != sizeof info || info.flags || info.image || info.width || info.height || info.orientation) FAIL("the result of a refused call is not 0");
  WANT(w, CLEFW_ERR_STATE, clefw_image_pixels(w, px, 1, 1, 4, NULL, &info));
  WANT(w, CLEFW_ERR_STATE, clefw_image_file(w, jpeg, length, 0, &a, &b, &c));
  WANT(w, CLEFW_ERR_STATE, clefw_image_rgba(w, px, 1, 1, 4, 0, &a));
  WANT(w, CLEFW_ERR_STATE, clefw_image_decode(w, jpeg, length, NULL, &a, &b, &c, &a));
  WANT(w, CLEFW_ERR_STATE, clefw_form_pdf(w, px, 4, 0, &a, &x, &y));
  WANT(w, CLEFW_ERR_STATE, clefw_info(w, 0, NULL, 0));
  WANT(w, CLEFW_ERR_STATE, clefw_bookmark(w, NULL, 0, NULL, 0, 0));
  WANT(w, CLEFW_ERR_STATE, clefw_font_add(w, g_fonts[0].p, g_fonts[0].n, 0, &a));
  WANT(w, CLEFW_ERR_STATE, clefw_font_face(w, 0, 0, NULL, 0, &a));
  WANT(w, CLEFW_ERR_STATE, clefw_font_glyphs(w, 1, &ids, &a));
  WANT(w, CLEFW_ERR_STATE, clefw_font_data(w, 1, px, 4, 0));
  WANT(w, CLEFW_ERR_STATE, clefw_page(w, 10, 10, NULL, 0));
  WANT(w, CLEFW_ERR_STATE, clefw_template_reserve(w, &a));
  WANT(w, CLEFW_ERR_STATE, clefw_template_fill(w, 1, NULL, 0));
  WANT(w, CLEFW_ERR_STATE, clefw_part_add(w, px, 4));
  WANT(w, CLEFW_ERR_STATE, clefw_worker_create(w, &k));
  WANT(w, CLEFW_ERR_STATE, clefw_finish(w));
  WANT(w, CLEFW_ERR_STATE, clefw_render(w, 0, 1, 1, 1, 0, &p, &a));
  if (!clefw_memory_size(w)) FAIL("memory size");
  WANT_WORKER(worker, 0, clefw_worker_page(worker, 10, 10, NULL, 0, &p, &a));  // of its own memory
  return id;
}

#ifndef _WIN32
typedef struct { clefw_handle w; uint32_t used, quality; int32_t status; } trap_t;
static void* small_stack_pixels(void* arg) {
  trap_t* t = arg;
  static uint8_t px[4 * 64 * 64];
  volatile uint8_t* used = __builtin_alloca(t->used);
  used[0] = 1;
  clefw_image_options o = {sizeof o, 0, 100, t->quality};
  clefw_image_info info = {sizeof info};
  t->status = clefw_image_pixels(t->w, px, 64, 64, 256, &o, &info);
  used[t->used - 1] = 1;
  return NULL;
}
#endif

static void images(void) {
  clefw_handle w = create(), k;
  uint8_t px[2 * 12] = {1, 2, 3, 255, 4, 5, 6, 255, 9, 9, 9, 9, 1, 2, 3, 255, 4, 5, 6, 255, 9, 9, 9, 9};
  clefw_image_options o = {sizeof o, 8, 0, 0};
  clefw_image_info info = {sizeof info, 9, 9, 9, 9, 9};
  WANT(w, CLEFW_ERR_UNSUPPORTED, clefw_image_add(w, px, 4, &o, &info));
  if (info.size != sizeof info || info.flags || info.image || info.width || info.height || info.orientation) FAIL("the result is not 0");
  WANT(w, CLEFW_ERR_FORMAT, clefw_image_add(w, px, 4, NULL, &info));
  WANT(w, CLEFW_ERR_FORMAT, clefw_image_add(w, NULL, 0, NULL, &info));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_image_add(w, NULL, 1, NULL, &info));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_image_add(w, px, 4, NULL, NULL));
  o.flags = CLEFW_IMAGE_REFER;
  WANT(w, CLEFW_ERR_FORMAT, clefw_image_add(w, px, 4, &o, &info));
  WANT(w, CLEFW_ERR_UNSUPPORTED, clefw_image_pixels(w, px, 2, 2, 12, &o, &info));
  o = (clefw_image_options){sizeof o, 0, 0, 101};
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_image_add(w, px, 4, &o, &info));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_image_pixels(w, px, 2, 2, 12, &o, &info));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_image_pixels(w, NULL, 2, 2, 12, NULL, &info));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_image_pixels(w, px, 2, 2, 7, NULL, &info));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_image_pixels(w, px, 0, 2, 12, NULL, &info));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_image_pixels(w, px, 0x40000001, 1, 4, NULL, &info));  // 4 * width wraps in 32 bits
  WANT(w, CLEFW_ERR_FORMAT, clefw_image_pixels(w, px, 1 << 15, (1 << 13) + 1, 1 << 17, NULL, &info));
  info.size = 20;
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_image_pixels(w, px, 2, 2, 12, NULL, &info));
  WANT(w, CLEFW_ERR_ARGUMENT, clefw_image_add(w, g_images[0].p, g_images[0].n, NULL, &info));
  info.size = sizeof info;
  WANT(w, 0, clefw_image_pixels(w, px, 2, 2, 12, NULL, &info));
  if (info.flags || info.image != 1 || info.width != 2 || info.height != 2 || info.orientation != 1) FAIL("the result for pixels");
  WANT(w, 0, clefw_close(w));

  // The memory of a writer does not see files that are not copied.
  uint32_t n = 12000000;
  uint8_t* jpeg = fake_jpeg(n);
  jpeg[n - 2] = 0xff;
  jpeg[n - 1] = 0xd9;
  for (uint32_t flags = 0; flags <= CLEFW_FLAG_PDFA; flags += CLEFW_FLAG_PDFA) {
    w = create_with(flags);
    WANT(w, 0, clefw_worker_create(w, &k));
    uint64_t empty = clefw_memory_size(w), bytes = 0;
    double t = now();
    for (uint32_t i = 1; i <= 20; i++) {
      if (only_output(w, k, jpeg, n) != i) FAIL("a refused call has added an image");
      bytes += take(w) + n;
    }
    t = now() - t;
    if (clefw_memory_size(w) != empty) FAIL("20 files of 12 MB: memory %llu, empty %llu", (unsigned long long)clefw_memory_size(w), (unsigned long long)empty);
    WANT(w, 0, clefw_page(w, 10, 10, NULL, 0));
    WANT(w, 0, clefw_finish(w));
    bytes += take(w);
    // The writer may also go away before the output is taken.
    clefw_handle v = create_with(flags);
    o = (clefw_image_options){sizeof o, CLEFW_IMAGE_REFER, 0, 0};
    WANT(v, 0, clefw_image_add(v, jpeg, n, &o, &info));
    WANT(v, 0, clefw_close(v));
    printf("20 JPEG files of 12 MB that are not copied%s: %.1f ms, %.1f MB, memory %llu KiB as before\n", flags ? ", PDF/A" : "", t * 1e3, bytes / 1e6,
           (unsigned long long)empty >> 10);
    WANT_WORKER(k, 0, clefw_close(k));
    WANT(w, 0, clefw_close(w));
  }
  free(jpeg);

#ifndef _WIN32
  // clefw_image_pixels works in other instances of the engine, and then again in the writer. There is a size of the stack with which the writer is the first that
  // does not have enough: its trap must find the writer, and not the other instance or none. A trap of the other one does not harm the writer.
  int nested = 0, other = 0;
  for (uint32_t quality = 0; quality <= 80; quality += 80) {
    int was_other = 0;
    for (uint32_t left = 36 * 1024; left < 88 * 1024; left += 128) {
      trap_t t = {create(), 268 * 1024 - left, quality, -1};
      pthread_t thread;
      pthread_attr_t a;
      pthread_attr_init(&a);
      pthread_attr_setstacksize(&a, 256 * 1024);  // 268 KB on macOS
      pthread_create(&thread, &a, small_stack_pixels, &t);
      pthread_join(thread, NULL);
      pthread_attr_destroy(&a);
      int32_t after = clefw_info(t.w, 0, NULL, 0);
      if (t.status != CLEFW_OK && t.status != CLEFW_ERR_TRAP) FAIL("status %d with %u bytes of stack", t.status, left);
      if (after != CLEFW_OK && (after != CLEFW_ERR_POISONED || t.status != CLEFW_ERR_TRAP)) FAIL("status %d after %d", after, t.status);
      if (t.status == CLEFW_ERR_TRAP && after == CLEFW_OK) was_other = 1, other++;
      if (after == CLEFW_ERR_POISONED && was_other) nested++;
      WANT(t.w, 0, clefw_close(t.w));
    }
  }
  if (!nested) FAIL("the writer was never the first without enough stack");
  printf("clefw_image_pixels on small stacks: %d traps of another instance, %d of the writer afterwards\n", other, nested);
#endif
}

// ---- Memory and limits ---------------------------------------------------------------------------------------------------

static void many_pages(int count) {
  clefw_handle w = create();
  uint32_t id = 0;
  if (g_nfonts > 0) WANT(w, 0, clefw_font_add(w, g_fonts[0].p, g_fonts[0].n, 0, &id));
  // The first recorded page uses all fonts; a page of text with the first font alone is made here (or rects in standalone mode).
  static uint8_t b[1 << 17];
  uint64_t start = 0, bytes = 0;
  double t = now();
  for (int i = 0; i < count; i++) {
    uint32_t n = 0;
    if (g_nfonts > 0) {
      for (uint32_t line = 0; line < 45; line++) {
        float size = 11, x = 40, y = 40 + 16.0f * line;
        put(b, &n, CLEFW_OP_GLYPHS); put(b, &n, 36 + 16 * 60 + 120);
        put(b, &n, id); memcpy(b + n, &size, 4); memcpy(b + n + 4, &x, 4); memcpy(b + n + 8, &y, 4); n += 12;
        put(b, &n, 0xff000000); put(b, &n, 0); put(b, &n, 0); put(b, &n, 60); put(b, &n, 60);
        for (uint32_t k = 0; k < 60; k++) { float gx = 6.1f * k; put(b, &n, 1 + below(200)); memcpy(b + n, &gx, 4); n += 4; put(b, &n, 0); put(b, &n, k); }
        for (uint32_t k = 0; k < 60; k++) { b[n++] = (uint8_t)(65 + k); b[n++] = 0; }
      }
    } else {
      for (uint32_t k = 0; k < 20; k++) n = rect(b, n, 10.0f + k * 12.0f, 10.0f + (float)(i % 10) * 5.0f, 10.0f, 10.0f, 0xff000000u | (uint32_t)(k * 11));
    }
    WANT(w, 0, clefw_page(w, 595, 842, b, n));
    bytes += take(w);
    if (i == 99) start = clefw_memory_size(w);
  }
  uint64_t end = clefw_memory_size(w);
  WANT(w, 0, clefw_finish(w));
  bytes += take(w);
  printf("%d text pages: %.1f s, %.1f MB file; memory %llu KiB after 100 pages, %llu KiB at the end, %llu KiB finished\n",
         count, now() - t, bytes / 1e6, (unsigned long long)start >> 10, (unsigned long long)end >> 10,
         (unsigned long long)clefw_memory_size(w) >> 10);
  if (end - start > (count - 100) * UINT64_C(1024)) FAIL("memory grows by more than 1 KiB per page");
  WANT(w, 0, clefw_destroy(w));
}
static void big(void) {
  uint32_t n = 100000000, id, x, y;
  uint8_t* jpeg = fake_jpeg(n);
  clefw_handle w = create();
  uint64_t bytes = 0, first = 0;
  double t = now();
  for (int i = 0; i < 30; i++) {
    WANT(w, 0, clefw_image_file(w, jpeg, n, 0, &id, &x, &y));
    if (i == 0) first = clefw_memory_size(w);
    bytes += take(w);
  }
  printf("30 images of 100 MB: %.1f s, memory %llu MB after the first, %llu MB after all\n", now() - t,
         (unsigned long long)first / 1000000, (unsigned long long)clefw_memory_size(w) / 1000000);
  // Goes on until the file would pass 4 GiB.
  int32_t s;
  while ((s = clefw_image_file(w, jpeg, n, 0, &id, &x, &y)) == 0) bytes += take(w);
  WANT(w, CLEFW_ERR_LIMIT, s);
  want_text(w, "4 GiB");
  WANT(w, CLEFW_ERR_POISONED, clefw_finish(w));
  printf("LIMIT after %.2f GB of output\n", bytes / 1e9);
  WANT(w, 0, clefw_destroy(w));
  // Output is never taken: the engine runs out of its 2 GiB.
  w = create();
  int count = 0;
  while ((s = clefw_image_file(w, jpeg, n, 0, &id, &x, &y)) == 0) count++;
  WANT(w, CLEFW_ERR_MEMORY, s);
  want_text(w, "2 GiB");
  printf("MEMORY after %d images of 100 MB whose output was not taken: %s\n", count, text_of(w));
  WANT(w, 0, clefw_destroy(w));
  free(jpeg);
  for (uint32_t mb = 600; mb <= 1100; mb += 100) {
    jpeg = fake_jpeg(mb * 1000000);
    w = create();
    s = clefw_image_file(w, jpeg, mb * 1000000, 0, &id, &x, &y);
    printf("JPEG of %u MB: status %d, memory %llu MB\n", mb, s, (unsigned long long)clefw_memory_size(w) / 1000000);
    // The input fits at 1100 MB, its copy in the file does not: this is a panic inside the engine.
    want(w, mb > 1000 ? CLEFW_ERR_MEMORY : 0, s, "large JPEG");
    WANT(w, 0, clefw_destroy(w));
    free(jpeg);
  }
}

int main(int argc, char** argv) {
  setvbuf(stdout, NULL, _IOLBF, 0);
  if (argc < 4) { fprintf(stderr, "usage: writer_test <calls directory or -> <fuzz iterations> <seed> [big]\n"); return 2; }
  int standalone = strcmp(argv[1], "-") == 0;
  int iterations = atoi(argv[2]);
  g_rng = strtoull(argv[3], NULL, 10) * 0x9E3779B97F4A7C15u + 1;
  before_init();
  if (standalone) {
    for (uint32_t i = 0; i < 4; i++) {
      g_synth_pages[i] = malloc(1024);
      g_synth_lens[i] = synth_page(g_synth_pages[i], i + 1);
    }
    g_synth_hash = run_synth();
    g_replay = NULL;
    arguments();
    out_of_memory();
    threads();
    drawings();
    templates();
    workers();
    many_pages(argc > 4 ? 50000 : 10000);
    if (argc > 4) big();
    for (uint32_t i = 0; i < 4; i++) free(g_synth_pages[i]);
    printf("OK\n");
    return 0;
  }
  file_t whole = load(argv[1], "whole.calls"), forms = load(argv[1], "forms.calls"), records = load(argv[1], "records.calls");
  static const char* const more[] = {"pieces.calls", "raster.calls", "raster-bold.calls", "transparent-bold.calls", "records-raster.calls",
                                     "pdfa.calls", "late.calls", "images.calls", "images-raster.calls",
                                     "templates.calls", "templates-raster.calls", "templates-pdfa.calls", "deep.calls", "deep-raster.calls", "decoded.calls", "referred.calls", "referred-pdfa.calls", "outline.calls",
                                     "actual.calls"};
  double t = now();
  int a = replay(&whole, 0), b = replay(&forms, 0) + replay(&records, 0), c = replay(&whole, 1) + replay(&forms, 1) + replay(&records, 1);
  for (size_t i = 0; i < sizeof more / sizeof *more; i++) { file_t f = load(argv[1], more[i]); b += replay(&f, 0); c += replay(&f, 1); free(f.data); }
  printf("replay: %d + %d calls, all results as in V8; %d calls again with pages made by workers; %.2f s\n", a, b, c, now() - t);
  arguments();
  out_of_memory();
  g_replay = &whole;
  threads();
  collect(&whole);
  collect(&forms);
  collect(&records);
  drawings();
  font_files();
  templates();
  faces();
  workers();
  many_workers();
  pictures();
  images();
  fuzz_streams(iterations);
  fuzz_parts(iterations / 2);
  fuzz_files(iterations / 10);
  fuzz_forms(iterations / 10);
  many_pages(argc > 4 ? 50000 : 10000);  // memory starts at 16 MiB, so growth shows only in many pages
  if (argc > 4) big();
  printf("OK\n");
  return 0;
}
