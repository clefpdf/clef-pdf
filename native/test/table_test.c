// Test of native/src/clef_table.c alone: numbers that were never given out, objects that several threads use and close, and slots at the end of their generations.
// usage: table_test [seconds]   scripts/harfbuzz/test-sanitizers.sh builds it, also with FIRST_GENERATION near the end.
#include "clef_table.h"

#include <pthread.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

#define CHECK(x) do { if (!(x)) { printf("FAILED table_test.c:%d: %s\n", __LINE__, #x); exit(1); } } while (0)

#define KINDS 7
#define HELD 4
typedef struct {
  clef_slot* slot;
  _Atomic uint32_t kind;  // 0 after the end
  _Atomic int inside;
  clef_slot* held[HELD];  // a buffer is a user of faces, which it entered on any thread
  uint32_t next;
} thing;

static _Atomic uint64_t g_made, g_ended;

static int is_shared(uint32_t kind) { return kind == KIND_FACE || kind == KIND_SCAN; }

static void end(void* object) {
  thing* t = object;
  uint32_t kind = atomic_exchange(&t->kind, 0);
  CHECK(kind && !atomic_load(&t->inside));
  for (int i = 0; i < HELD; i++) {
    if (!t->held[i]) continue;
    CHECK(atomic_load(&((thing*)t->held[i]->object)->kind) == KIND_FACE);
    table_leave(t->held[i]);
  }
  atomic_fetch_add(&g_ended, 1);
  free(t);
}

static clefw_handle make(uint32_t kind) {
  thing* t = calloc(1, sizeof *t);
  clefw_handle number = 0;
  CHECK(t);
  atomic_store(&t->kind, kind);
  CHECK(table_add(kind, t, end, &t->slot, &number) == CLEFW_OK && number >> 56 == kind);
  atomic_fetch_add(&g_made, 1);
  return number;
}

static int32_t status_of(uint32_t kind, clefw_handle number) {
  int32_t status = -1;
  thing* t = table_enter(kind, number, &status);
  CHECK(!t == (status != CLEFW_OK));
  if (t) table_leave(t->slot);
  return status;
}

static void refused(clefw_handle number) {
  for (uint32_t kind = 0; kind < 256; kind++) CHECK(status_of(kind, number) == CLEFW_ERR_HANDLE);
  CHECK(clefw_close(number) == CLEFW_ERR_HANDLE);
}

// ---- One thread ----------------------------------------------------------------------------------------------------------

static void numbers(void) {
  for (uint64_t n = 0; n < 300; n++) refused(n);
  refused(UINT64_MAX);
  // Before and after a slot is used for the first time, with every kind and the generation that comes first.
  for (uint64_t kind = 0; kind < 256; kind++) refused(kind << 56 | (uint64_t)1 << 24), refused(kind << 56 | (uint64_t)1 << 24 | 63);
  for (uint32_t kind = 1; kind <= KINDS; kind++) {
    clefw_handle number = make(kind);
    clef_slot* slot = table_slot(number);
    uint64_t made = atomic_load(&g_made), ended = atomic_load(&g_ended);
    for (int bit = 0; bit < 64; bit++) refused(number ^ (uint64_t)1 << bit);
    for (uint64_t other = 0; other < 256; other++) if (other != kind) refused((number & 0xFFFFFFFFFFFFFF) | other << 56);
    CHECK(atomic_load(&slot->state) == table_state(number) && table_is_open(slot, number));

    int32_t status;
    thing* t = table_enter(kind, number, &status);
    CHECK(t && t->slot == slot && status_of(kind, number) == (is_shared(kind) ? CLEFW_OK : CLEFW_ERR_BUSY));
    CHECK(clefw_close(number) == CLEFW_OK && !table_is_open(slot, number) && atomic_load(&g_ended) == ended);
    refused(number);
    table_leave(slot);
    CHECK(atomic_load(&g_ended) == ended + 1 && atomic_load(&g_made) == made);
    refused(number);
  }
}

// A slot is used again, but never with an old number, and not at all after its last generation.
static void generations(void) {
  clefw_handle before = make(KIND_FACE);
  uint32_t moved = 0;
  for (int i = 0; i < 100000; i++) {
    CHECK(clefw_close(before) == CLEFW_OK);
    clefw_handle number = make(KIND_FACE);
    if ((uint32_t)(number & 0xFFFFFF) == (uint32_t)(before & 0xFFFFFF)) CHECK(number > before);
    else CHECK((before >> 24 & UINT32_MAX) == UINT32_MAX && ++moved);
    CHECK(status_of(KIND_FACE, before) == CLEFW_ERR_HANDLE && status_of(KIND_FACE, number) == CLEFW_OK);
    before = number;
  }
  CHECK(clefw_close(before) == CLEFW_OK);
#ifdef FIRST_GENERATION
  CHECK(moved);
#else
  CHECK(!moved);
#endif
}

static void texts(void) {
  char text[2000], seen[13][200];
  for (int32_t status = 1; status <= CLEFW_ERR_HANDLE; status++) {
    CHECK(clef_fail(status, NULL) == status);
    uint32_t length = clefw_last_error((uint8_t*)seen[status], 200);
    CHECK(length && length < 200);
    seen[status][length] = 0;
  }
  CHECK(strcmp(seen[CLEFW_ERR_HANDLE], seen[CLEFW_ERR_BUSY]) && strcmp(seen[CLEFW_ERR_MEMORY], seen[CLEFW_ERR_ARGUMENT]));
  memset(text, 'x', sizeof text);
  CHECK(clef_fail_bytes(CLEFW_ERR_TRAP, text, sizeof text) == CLEFW_ERR_TRAP && clefw_last_error(NULL, 0) == 1024);
  CHECK(clefw_last_error((uint8_t*)text, 3) == 1024 && clefw_close(5) == CLEFW_ERR_HANDLE);
  CHECK(clefw_last_error((uint8_t*)text, sizeof text) == strlen(seen[CLEFW_ERR_HANDLE]) && !memcmp(text, seen[CLEFW_ERR_HANDLE], strlen(seen[CLEFW_ERR_HANDLE])));
}

// ---- Many threads ----------------------------------------------------------------------------------------------------------

#define THREADS 12
#define PLACES 64
static _Atomic clefw_handle g_place[PLACES];  // of kind 1 + place % KINDS
static _Atomic uint64_t g_entered, g_refused, g_busy, g_kept;
static _Atomic int g_stop;

static uint32_t next_random(uint64_t* s) {
  *s ^= *s << 13;
  *s ^= *s >> 7;
  *s ^= *s << 17;
  return (uint32_t)(*s >> 20);
}

// As a call with a buffer does: looks among the faces that it holds, else takes one more.
static void use_face(thing* buffer, clefw_handle number) {
  int32_t status;
  for (int i = 0; i < HELD; i++) {
    clef_slot* s = buffer->held[i];
    if (!s) continue;
    CHECK(atomic_load(&((thing*)s->object)->kind) == KIND_FACE);
    if (table_is_open(s, number)) return;
  }
  thing* face = table_enter(KIND_FACE, number, &status);
  if (!face) return;
  clef_slot** place = &buffer->held[buffer->next++ % HELD];
  if (*place) table_leave(*place);
  *place = face->slot;
  atomic_fetch_add_explicit(&g_kept, 1, memory_order_relaxed);
}

static void* run(void* argument) {
  uint64_t seed = ((uint64_t)(uintptr_t)argument + 1) * 0x9E3779B97F4A7C15u;
  clefw_handle old[256] = {0};
  while (!atomic_load_explicit(&g_stop, memory_order_relaxed)) {
    uint32_t r = next_random(&seed), place = r % PLACES, kind = 1 + place % KINDS, choice = r >> 12 & 15;
    if (!(r >> 8 & 7)) {
      clefw_handle before = atomic_exchange(&g_place[place], make(kind));
      CHECK(clefw_close(before) == CLEFW_OK && clefw_close(before) == CLEFW_ERR_HANDLE);
      old[r >> 16 & 255] = before;
      continue;
    }
    clefw_handle number = atomic_load(&g_place[place]);
    if (choice == 0) number = old[r >> 16 & 255];
    if (choice == 1) number = (uint64_t)next_random(&seed) << 32 | next_random(&seed);
    if (choice == 2) number = (atomic_load(&g_place[next_random(&seed) % PLACES]) & 0xFFFFFFFFFFFFFF) | (uint64_t)kind << 56;  // mostly of another kind
    if (choice == 3) CHECK(clefw_close(next_random(&seed) % 70000) == CLEFW_ERR_HANDLE);
    int32_t status;
    thing* t = table_enter(kind, number, &status);
    if (!t) {
      CHECK(status == CLEFW_ERR_HANDLE || (status == CLEFW_ERR_BUSY && !is_shared(kind)));
      atomic_fetch_add_explicit(status == CLEFW_ERR_BUSY ? &g_busy : &g_refused, 1, memory_order_relaxed);
      continue;
    }
    CHECK(atomic_load(&t->kind) == kind);
    CHECK(!atomic_fetch_add(&t->inside, 1) || is_shared(kind));
    if (kind == KIND_BUFFER) use_face(t, atomic_load(&g_place[KIND_FACE - 1 + (r >> 16) % 8 * KINDS]));
    atomic_fetch_sub(&t->inside, 1);
    table_leave(t->slot);
    atomic_fetch_add_explicit(&g_entered, 1, memory_order_relaxed);
  }
  return NULL;
}

int main(int argc, char** argv) {
  numbers();
  generations();
  texts();
  for (uint32_t i = 0; i < PLACES; i++) atomic_store(&g_place[i], make(1 + i % KINDS));
  pthread_t threads[THREADS];
  for (int i = 0; i < THREADS; i++) CHECK(!pthread_create(&threads[i], NULL, run, (void*)(uintptr_t)i));
  struct timespec wait = {argc > 1 ? atoi(argv[1]) : 3, 0};
  nanosleep(&wait, NULL);
  atomic_store(&g_stop, 1);
  for (int i = 0; i < THREADS; i++) CHECK(!pthread_join(threads[i], NULL));
  for (int i = 0; i < PLACES; i++) CHECK(clefw_close(atomic_load(&g_place[i])) == CLEFW_OK);
  uint32_t slots = 0;
  for (clef_slot* s; (s = table_slot(slots)); slots++) CHECK((atomic_load(&s->state) & (CLEF_CLOSED | CLEF_USERS)) == CLEF_CLOSED);
  CHECK(atomic_load(&g_made) == atomic_load(&g_ended));
  printf("table: ok\n");
  fprintf(stderr, "%llu objects in %u slots, entered %llu times, %llu wrong numbers, %llu busy, %llu faces kept by buffers\n", (unsigned long long)g_made, slots,
          (unsigned long long)g_entered, (unsigned long long)g_refused, (unsigned long long)g_busy, (unsigned long long)g_kept);
  return 0;
}
