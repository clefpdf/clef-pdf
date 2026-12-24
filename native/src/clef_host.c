// Host runtime bridge for the native Stave `kind = "lib"` (`host = "hooks"`, `panic = "return"`, `stack = "1MiB"`) object.
// Compiled for plain x86_64 on x64 targets so clef_host_init can verify SSE4.2+POPCNT before calling any engine or HarfBuzz code.
#ifndef _GNU_SOURCE
#define _GNU_SOURCE
#endif
#include "clef_host.h"

#include <errno.h>
#include <limits.h>
#include <stdlib.h>
#include <string.h>

#ifdef _WIN32
#include <windows.h>
#else
#include <pthread.h>
#include <sys/mman.h>
#include <time.h>
#include <unistd.h>
#endif
#ifdef __linux__
#include <linux/futex.h>
#include <sys/syscall.h>
#endif
#ifdef __x86_64__
#include <cpuid.h>
#endif

// ---- Per-session memory accounting --------------------------------------------------------------------------------------

struct clef_account {
  atomic_size_t refs;
  atomic_size_t live_bytes;
  size_t limit;
  atomic_int refused;
};

typedef struct block_hdr {
  clef_account* owner;
  void* raw;
  size_t charged;
} block_hdr;

clef_account* clef_account_create(size_t limit) {
  clef_account* acct = malloc(sizeof *acct);
  if (!acct) return NULL;
  atomic_init(&acct->refs, 1);
  atomic_init(&acct->live_bytes, sizeof *acct);
  acct->limit = limit;
  atomic_init(&acct->refused, CLEF_GROWN);
  return acct;
}

void clef_account_release(clef_account* acct) {
  if (!acct) return;
  if (atomic_fetch_sub_explicit(&acct->refs, 1, memory_order_acq_rel) == 1) free(acct);
}

size_t clef_account_live(const clef_account* acct) {
  return acct ? atomic_load_explicit(&acct->live_bytes, memory_order_relaxed) : 0;
}

int clef_account_refused(const clef_account* acct) {
  return acct ? atomic_load_explicit(&acct->refused, memory_order_relaxed) : CLEF_GROWN;
}

static int charge_account(clef_account* acct, size_t size) {
  if (!acct) return 1;
  size_t cur = atomic_load_explicit(&acct->live_bytes, memory_order_relaxed);
  for (;;) {
    if (size > acct->limit || cur > acct->limit - size) {
      atomic_store_explicit(&acct->refused, CLEF_REFUSED_LIMIT, memory_order_relaxed);
      return 0;
    }
    if (atomic_compare_exchange_weak_explicit(&acct->live_bytes, &cur, cur + size, memory_order_relaxed, memory_order_relaxed)) {
      return 1;
    }
  }
}

void* clef_account_alloc(clef_account* acct, size_t size) {
  if (!charge_account(acct, size)) return NULL;
  void* p = malloc(size ? size : 1);
  if (!p) {
    if (acct) {
      atomic_fetch_sub_explicit(&acct->live_bytes, size, memory_order_relaxed);
      atomic_store_explicit(&acct->refused, CLEF_REFUSED_OS, memory_order_relaxed);
    }
    return NULL;
  }
  return p;
}

void clef_account_free(clef_account* acct, void* ptr, size_t size) {
  if (!ptr) return;
  free(ptr);
  if (acct) atomic_fetch_sub_explicit(&acct->live_bytes, size, memory_order_relaxed);
}

// ---- Thread-local call state --------------------------------------------------------------------------------------------

static _Thread_local clef_account* t_account;
static _Thread_local int t_panicked;
static _Thread_local uint32_t t_panic_kind;
static _Thread_local uint32_t t_panic_len;
static _Thread_local char t_panic_msg[CLEF_MESSAGE_CAP];

void clef_host_enter(clef_account* acct, clef_call_frame* frame) {
  frame->prev_account = t_account;
  frame->prev_panicked = t_panicked;
  frame->prev_kind = t_panic_kind;
  frame->prev_len = t_panic_len;
  if (t_panicked && t_panic_len) memcpy(frame->prev_msg, t_panic_msg, t_panic_len);
  t_account = acct;
  t_panicked = 0;
  t_panic_kind = 0;
  t_panic_len = 0;
  if (acct) atomic_store_explicit(&acct->refused, CLEF_GROWN, memory_order_relaxed);
}

void clef_host_leave(const clef_call_frame* frame) {
  t_account = frame->prev_account;
  t_panicked = frame->prev_panicked;
  t_panic_kind = frame->prev_kind;
  t_panic_len = frame->prev_len;
  if (frame->prev_panicked && frame->prev_len) memcpy(t_panic_msg, frame->prev_msg, frame->prev_len);
}

int clef_host_panicked(void) { return t_panicked; }

const char* clef_host_panic_msg(uint32_t* out_len) {
  if (out_len) *out_len = t_panic_len;
  return t_panic_msg;
}

int clef_host_panic_is_oom(void) {
  static const char oom[] = "panic: OutOfMemory";
  if (!t_panicked) return 0;
  if (t_panic_kind == STAVE_PANIC_OOM) return 1;
  return t_panic_len >= sizeof oom - 1 && memcmp(t_panic_msg, oom, sizeof oom - 1) == 0;
}

void clef_session_message(char* dst, uint32_t* dst_len, const char* text, size_t len) {
  if (len > CLEF_MESSAGE_CAP) len = CLEF_MESSAGE_CAP;
  if (len) memcpy(dst, text, len);
  *dst_len = (uint32_t)len;
}

// ---- Stave hooks --------------------------------------------------------------------------------------------------------

static void* alloc_hook(void* ctx, size_t size, size_t align) {
  (void)ctx;
  if (align < sizeof(void*)) align = sizeof(void*);
  if ((align & (align - 1)) != 0) return NULL;
  clef_account* acct = t_account;
  size_t pad = sizeof(block_hdr) + (align - 1);
  if (size > SIZE_MAX - pad) {
    if (acct) atomic_store_explicit(&acct->refused, size > acct->limit ? CLEF_REFUSED_LIMIT : CLEF_REFUSED_OS, memory_order_relaxed);
    return NULL;
  }
  size_t total = size + pad;
  if (!charge_account(acct, total)) return NULL;
  void* raw = malloc(total);
  if (!raw) {
    if (acct) {
      atomic_fetch_sub_explicit(&acct->live_bytes, total, memory_order_relaxed);
      atomic_store_explicit(&acct->refused, CLEF_REFUSED_OS, memory_order_relaxed);
    }
    return NULL;
  }
  if (acct) atomic_fetch_add_explicit(&acct->refs, 1, memory_order_relaxed);
  uintptr_t base = (uintptr_t)raw + sizeof(block_hdr);
  uintptr_t aligned = (base + (align - 1)) & ~(uintptr_t)(align - 1);
  block_hdr* hdr = (block_hdr*)(aligned - sizeof(block_hdr));
  hdr->owner = acct;
  hdr->raw = raw;
  hdr->charged = acct ? total : 0;
  return (void*)aligned;
}

static void free_hook(void* ctx, void* p, size_t size, size_t align) {
  (void)ctx;
  (void)size;
  (void)align;
  if (!p) return;
  block_hdr* hdr = (block_hdr*)((uintptr_t)p - sizeof(block_hdr));
  void* raw = hdr->raw;
  clef_account* owner = hdr->owner;
  size_t charged = hdr->charged;
  if (owner) {
    atomic_fetch_sub_explicit(&owner->live_bytes, charged, memory_order_relaxed);
    clef_account_release(owner);
  }
  free(raw);
}

// Stave's runtime/lib/lib.stv calls hooks.map only for pooled call-context stack regions that are
// reused across sessions (bounded by peak concurrent calls), so they are mapped with MAP_NORESERVE
// and intentionally not charged to any single session's clef_account.
static void* map_hook(void* ctx, size_t size, size_t align) {
  (void)ctx;
  if (size == 0 || size > SIZE_MAX / 2) return NULL;
#ifdef _WIN32
  (void)align;
  return NULL;
#else
  if (align == 0 || (align & (align - 1)) != 0) return NULL;
  long page_long = sysconf(_SC_PAGESIZE);
  size_t page = page_long > 0 ? (size_t)page_long : 4096;
  if (align < page) align = page;
  if (size > SIZE_MAX - page + 1) return NULL;
  size_t mapped_size = (size + page - 1) & ~(page - 1);
  if (mapped_size > SIZE_MAX - align) return NULL;
  size_t total = mapped_size + align;
  int flags = MAP_PRIVATE | MAP_ANONYMOUS;
#ifdef MAP_NORESERVE
  flags |= MAP_NORESERVE;
#endif
  void* raw = mmap(NULL, total, PROT_READ | PROT_WRITE, flags, -1, 0);
  if (raw == MAP_FAILED) return NULL;
  uintptr_t start = (uintptr_t)raw;
  uintptr_t aligned = (start + (align - 1)) & ~(uintptr_t)(align - 1);
#if UINTPTR_MAX > 0xFFFFFFFFULL
  const uintptr_t limit = (uintptr_t)1 << 47;
  if (mapped_size > limit || aligned > limit - mapped_size) {
    munmap(raw, total);
    return NULL;
  }
#endif
  if (aligned > start) munmap(raw, aligned - start);
  uintptr_t tail_start = aligned + mapped_size;
  uintptr_t raw_end = start + total;
  if (raw_end > tail_start) munmap((void*)tail_start, raw_end - tail_start);
#ifdef MADV_NOHUGEPAGE
  (void)madvise((void*)aligned, mapped_size, MADV_NOHUGEPAGE);
#endif
  return (void*)aligned;
#endif
}

static void unmap_hook(void* ctx, void* p, size_t size) {
  (void)ctx;
#ifdef _WIN32
  (void)p;
  (void)size;
#else
  if (!p || size == 0) return;
  long page_long = sysconf(_SC_PAGESIZE);
  size_t page = page_long > 0 ? (size_t)page_long : 4096;
  if (size > SIZE_MAX - page + 1) return;
  size_t mapped_size = (size + page - 1) & ~(page - 1);
  (void)munmap(p, mapped_size);
#endif
}

static void panic_hook(void* ctx, const uint8_t* msg, size_t len, uint32_t kind) {
  (void)ctx;
  while (len && msg && msg[len - 1] == '\n') len--;
  if (len > CLEF_MESSAGE_CAP) len = CLEF_MESSAGE_CAP;
  if (len && msg) memcpy(t_panic_msg, msg, len);
  t_panic_len = (uint32_t)len;
  t_panic_kind = kind;
  t_panicked = 1;
}

static int32_t wait_hook(void* ctx, uint32_t* addr, uint32_t expected, uint64_t timeout_ns) {
  (void)ctx;
#ifdef __linux__
  struct timespec ts;
  const struct timespec* tsp = NULL;
  if (timeout_ns > 0) {
    uint64_t max_sec = (uint64_t)(((time_t)1 << (sizeof(time_t) * 8 - 2)) - 1);
    uint64_t sec = timeout_ns / UINT64_C(1000000000);
    uint64_t nsec = timeout_ns % UINT64_C(1000000000);
    if (sec > max_sec) {
      sec = max_sec;
      nsec = 999999999;
    }
    ts.tv_sec = (time_t)sec;
    ts.tv_nsec = (long)nsec;
    tsp = &ts;
  }
  long r = syscall(SYS_futex, addr, FUTEX_WAIT_PRIVATE, expected, tsp, NULL, 0);
  if (r == 0) return 0;
  return -errno;
#else
  (void)addr;
  (void)expected;
  (void)timeout_ns;
  return 0;
#endif
}

static void wake_hook(void* ctx, uint32_t* addr, uint32_t n) {
  (void)ctx;
#ifdef __linux__
  int count = n > (uint32_t)INT32_MAX ? INT32_MAX : (int)n;
  (void)syscall(SYS_futex, addr, FUTEX_WAKE_PRIVATE, count, NULL, NULL, 0);
#else
  (void)addr;
  (void)n;
#endif
}

// ---- One-time initialization --------------------------------------------------------------------------------------------

static atomic_int g_cpu_checked;
static atomic_int g_hooks_ready;

int clef_ready(void) { return atomic_load_explicit(&g_cpu_checked, memory_order_acquire); }

static int cpu_supported(void) {
#if defined(__x86_64__) && CLEF_NEEDS_SSE42
  unsigned a, b, c, d;
  const unsigned need = bit_SSSE3 | bit_SSE4_1 | bit_SSE4_2 | bit_POPCNT;
  return __get_cpuid(1, &a, &b, &c, &d) && (c & need) == need;
#else
  return 1;
#endif
}

static void do_init(void) {
  if (!cpu_supported()) return;
  stave_hooks hooks;
  memset(&hooks, 0, sizeof hooks);
  hooks.size = sizeof hooks;
  hooks.version = 1;
  hooks.ctx = NULL;
  hooks.alloc = alloc_hook;
  hooks.free = free_hook;
  hooks.realloc = NULL;
  hooks.map = map_hook;
  hooks.unmap = unmap_hook;
  hooks.panic = panic_hook;
  hooks.abort = NULL;
  hooks.wait = wait_hook;
  hooks.wake = wake_hook;
  uint32_t rc = stave_set_hooks(&hooks);
  if (rc != 0 && rc != 1) return;
  atomic_store_explicit(&g_cpu_checked, 1, memory_order_release);
  atomic_store_explicit(&g_hooks_ready, 1, memory_order_release);
}

#ifdef _WIN32
static INIT_ONCE g_init_once = INIT_ONCE_STATIC_INIT;
static BOOL CALLBACK win_init_cb(PINIT_ONCE once, PVOID param, PVOID* ctx) {
  (void)once;
  (void)param;
  (void)ctx;
  do_init();
  return TRUE;
}
int clef_host_init(void) {
  InitOnceExecuteOnce(&g_init_once, win_init_cb, NULL, NULL);
  return atomic_load_explicit(&g_hooks_ready, memory_order_acquire);
}
#else
static pthread_once_t g_init_once = PTHREAD_ONCE_INIT;
int clef_host_init(void) {
  pthread_once(&g_init_once, do_init);
  return atomic_load_explicit(&g_hooks_ready, memory_order_acquire);
}
#endif
