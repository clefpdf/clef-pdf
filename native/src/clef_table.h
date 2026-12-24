// The numbers that stand for the objects of the library, and the text of the last failure. Used by native/src, native/harfbuzz and imaging/native.
// A number is kind << 56 | generation << 24 | slot. 0 is never one, and none comes twice in a process.
#ifndef CLEF_TABLE_H
#define CLEF_TABLE_H

#ifdef _WIN32
#define CLEFW_API __declspec(dllexport)
#else
#define CLEFW_API __attribute__((visibility("default")))
#endif
#include "clef_writer.h"

#include <stdatomic.h>
#include <stddef.h>
#include <stdint.h>

// ---- Errors ------------------------------------------------------------------------------------------------------------

// Keeps the text for clefw_last_error and returns the status. Null: a general text for this status.
int32_t clef_fail(int32_t status, const char* text);
int32_t clef_fail_bytes(int32_t status, const char* text, size_t length);

// ---- Objects -----------------------------------------------------------------------------------------------------------

// Faces and scans never change, so any number of threads may be inside of one. The others let in one thread at a time.
enum { KIND_WRITER = 1, KIND_WORKER = 2, KIND_FACE = 3, KIND_SCAN = 4, KIND_BUFFER = 5, KIND_RESULT = 6, KIND_ZIP = 7 };

// 128 bytes: a cache line of Apple's processors, and two of x64, which it loads together.
typedef struct clef_slot {
  _Alignas(128) _Atomic uint64_t state;  // generation << 32 | kind << 24 | CLEF_CLOSED | number of users
  void* object;
  void (*destroy)(void* object);
  uint32_t index;
  _Atomic uint32_t next;  // in the list of free slots: index + 1, or 0
} clef_slot;
#define CLEF_CLOSED ((uint64_t)1 << 23)
#define CLEF_USERS (CLEF_CLOSED - 1)

// Gives an object its number, and tells it its slot before anybody else can use it. CLEFW_ERR_MEMORY: the object was destroyed.
int32_t table_add(uint32_t kind, void* object, void (*destroy)(void* object), clef_slot** slot, clefw_handle* number);

// The object, with the caller as one more user of it until table_leave, on any thread. Null: *status is CLEFW_ERR_HANDLE or CLEFW_ERR_BUSY.
void* table_enter(uint32_t kind, clefw_handle number, int32_t* status);
// The last user of a closed object destroys it.
void table_leave(clef_slot* slot);

// The state of an open object without users.
static inline uint64_t table_state(clefw_handle number) { return number >> 24 << 32 | number >> 56 << 24; }
// Whether an object that the caller is a user of is still open. One load, of a line that nobody writes while threads only use the object this way.
static inline int table_is_open(clef_slot* slot, clefw_handle number) {
  return (atomic_load_explicit(&slot->state, memory_order_relaxed) & ~CLEF_USERS) == table_state(number);
}

// The slot of any number, or null if there has never been one. For this file and tests.
clef_slot* table_slot(clefw_handle number);

#endif
