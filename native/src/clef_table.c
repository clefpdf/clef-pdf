#include "clef_table.h"

#include <stdlib.h>
#include <string.h>

// ---- Errors ------------------------------------------------------------------------------------------------------------

static _Thread_local struct {
  uint32_t length;
  char text[1024];
} t_error;

static const char* general_text(int32_t status) {
  switch (status) {
    case CLEFW_ERR_BUSY: return "another thread is using this object";
    case CLEFW_ERR_ARGUMENT: return "an argument is not valid";
    case CLEFW_ERR_MEMORY: return "the operating system refused memory";
    case CLEFW_ERR_STATE: return "clefw_init must succeed first";
    case CLEFW_ERR_UNSUPPORTED: return "a flag is unknown";
    case CLEFW_ERR_HANDLE: return "the object is closed, or this is not the number of such an object";
    default: return "the call failed";
  }
}

int32_t clef_fail_bytes(int32_t status, const char* text, size_t length) {
  if (length > sizeof t_error.text) length = sizeof t_error.text;
  if (length) memcpy(t_error.text, text, length);
  t_error.length = (uint32_t)length;
  return status;
}

int32_t clef_fail(int32_t status, const char* text) {
  if (!text) text = general_text(status);
  return clef_fail_bytes(status, text, strlen(text));
}

CLEFW_API uint32_t clefw_last_error(uint8_t* utf8, uint32_t capacity) {
  uint32_t n = t_error.length < capacity ? t_error.length : capacity;
  if (utf8 && n) memcpy(utf8, t_error.text, n);
  return t_error.length;
}

// ---- Objects -----------------------------------------------------------------------------------------------------------

#ifndef FIRST_GENERATION
#define FIRST_GENERATION 1u  // table_test.c starts near the end
#endif

// Chunks of 64, 128, 256 .. slots that never move and are never freed. So a slot may be read for any number, also a wrong one.
#define FIRST_CHUNK 64u
#define CHUNKS 18
#define SLOTS (FIRST_CHUNK * ((1u << CHUNKS) - 1))  // 16.7 million
static _Atomic(clef_slot*) g_chunks[CHUNKS];
static _Atomic uint32_t g_used;  // slots that have been taken once
static _Atomic uint64_t g_free;  // the list of free slots: count of removals << 32 | index + 1, or 0 when it is empty

static uint32_t chunk_of(uint32_t index) { return 31u - (uint32_t)__builtin_clz(index / FIRST_CHUNK + 1); }
static uint32_t chunk_start(uint32_t chunk) { return FIRST_CHUNK * ((1u << chunk) - 1); }

clef_slot* table_slot(clefw_handle number) {
  uint32_t index = (uint32_t)number & 0xFFFFFF;
  if (index >= SLOTS) return NULL;
  uint32_t chunk = chunk_of(index);
  clef_slot* slots = atomic_load_explicit(&g_chunks[chunk], memory_order_acquire);
  return slots ? &slots[index - chunk_start(chunk)] : NULL;
}

static clef_slot* new_slot(void) {
  uint32_t index = atomic_fetch_add_explicit(&g_used, 1, memory_order_relaxed);
  if (index >= SLOTS) {
    atomic_fetch_sub_explicit(&g_used, 1, memory_order_relaxed);
    return NULL;
  }
  uint32_t chunk = chunk_of(index), count = FIRST_CHUNK << chunk;
  if (!atomic_load_explicit(&g_chunks[chunk], memory_order_acquire)) {
    // Aligned here, because Windows has functions of its own for that.
    char* memory = calloc((size_t)count + 1, sizeof(clef_slot));
    if (!memory) return NULL;  // the index is lost, which does not matter
    clef_slot *made = (clef_slot*)(((uintptr_t)memory + sizeof(clef_slot) - 1) & ~(uintptr_t)(sizeof(clef_slot) - 1)), *before = NULL;
    for (uint32_t i = 0; i < count; i++) {
      atomic_init(&made[i].state, (uint64_t)FIRST_GENERATION << 32 | CLEF_CLOSED);
      made[i].index = chunk_start(chunk) + i;
    }
    if (!atomic_compare_exchange_strong(&g_chunks[chunk], &before, made)) free(memory);  // another thread was faster
  }
  return table_slot(index);
}

static clef_slot* take_slot(void) {
  uint64_t head = atomic_load_explicit(&g_free, memory_order_acquire);
  while ((uint32_t)head) {
    clef_slot* s = table_slot((uint32_t)head - 1);
    uint64_t next = ((head >> 32) + 1) << 32 | atomic_load_explicit(&s->next, memory_order_relaxed);
    if (atomic_compare_exchange_weak_explicit(&g_free, &head, next, memory_order_acquire, memory_order_acquire)) return s;
  }
  return new_slot();
}

int32_t table_add(uint32_t kind, void* object, void (*destroy)(void* object), clef_slot** slot, clefw_handle* number) {
  clef_slot* s = take_slot();
  if (!s) {
    destroy(object);
    return clef_fail(CLEFW_ERR_MEMORY, NULL);
  }
  s->object = object;
  s->destroy = destroy;
  *slot = s;
  *number = (uint64_t)kind << 56 | atomic_load_explicit(&s->state, memory_order_relaxed) >> 32 << 24 | s->index;
  atomic_store_explicit(&s->state, table_state(*number), memory_order_release);
  return CLEFW_OK;
}

// Closed and without users, which happens once in each generation. From here on nobody else changes the slot.
static void finish(clef_slot* s) {
  uint64_t generation = (atomic_load_explicit(&s->state, memory_order_relaxed) >> 32) + 1;
  s->destroy(s->object);
  if (generation > UINT32_MAX) return;  // used up: the slot stays closed
  atomic_store_explicit(&s->state, generation << 32 | CLEF_CLOSED, memory_order_release);
  uint64_t head = atomic_load_explicit(&g_free, memory_order_relaxed);
  do atomic_store_explicit(&s->next, (uint32_t)head, memory_order_relaxed);
  while (!atomic_compare_exchange_weak_explicit(&g_free, &head, head >> 32 << 32 | (s->index + 1), memory_order_release, memory_order_relaxed));
}

void* table_enter(uint32_t kind, clefw_handle number, int32_t* status) {
  clef_slot* s = number >> 56 == kind ? table_slot(number) : NULL;
  uint64_t open = table_state(number), v = s ? atomic_load_explicit(&s->state, memory_order_relaxed) : CLEF_CLOSED;
  int shared = kind == KIND_FACE || kind == KIND_SCAN;
  // Everything is compared before anything is counted: somebody may have made the number up.
  do {
    if ((v & ~CLEF_USERS) != open) return *status = clef_fail(CLEFW_ERR_HANDLE, NULL), NULL;
    if (v != open && !shared) return *status = clef_fail(CLEFW_ERR_BUSY, NULL), NULL;
  } while (!atomic_compare_exchange_weak_explicit(&s->state, &v, v + 1, memory_order_acquire, memory_order_relaxed));
  *status = CLEFW_OK;
  return s->object;
}

void table_leave(clef_slot* s) {
  uint64_t v = atomic_fetch_sub_explicit(&s->state, 1, memory_order_acq_rel) - 1;
  if ((v & (CLEF_CLOSED | CLEF_USERS)) == CLEF_CLOSED) finish(s);
}

CLEFW_API int32_t clefw_close(clefw_handle object) {
  clef_slot* s = table_slot(object);
  uint64_t v = s ? atomic_load_explicit(&s->state, memory_order_relaxed) : CLEF_CLOSED;
  do {
    if ((v & ~CLEF_USERS) != table_state(object)) return clef_fail(CLEFW_ERR_HANDLE, NULL);
  } while (!atomic_compare_exchange_weak_explicit(&s->state, &v, v | CLEF_CLOSED, memory_order_acq_rel, memory_order_relaxed));
  if (!(v & CLEF_USERS)) finish(s);
  return CLEFW_OK;
}
