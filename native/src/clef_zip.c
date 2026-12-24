// The calls of native/include/clef_zip.h on top of the native cwz_* exports of engine/src/zip.stv.
#include "clef_host.h"
#include "clef_table.h"
#include "clef_zip.h"

#include <stdlib.h>
#include <string.h>

// Chunk size passed to cwz_crc so the caller's const buffer is never mutated.
#define WINDOW ((uint64_t)256 << 10)

static int32_t leave(clef_zip_session* z, int32_t status, const char* text) {
  if (text) clef_session_message(z->message, &z->message_len, text, strlen(text));
  if (status == CLEFW_ERR_MEMORY || status == CLEFW_ERR_TRAP) z->poisoned = 1;
  if (status != CLEFW_OK) {
    if (z->message_len) clef_fail_bytes(status, z->message, z->message_len);
    else clef_fail(status, NULL);
  }
  table_leave(z->slot);
  return status;
}

static int32_t enter(clefw_handle zip, int for_output, clef_zip_session** z) {
  int32_t status;
  *z = table_enter(KIND_ZIP, zip, &status);
  if (!*z) return status;
  if ((*z)->poisoned) return leave(*z, CLEFW_ERR_POISONED, NULL);
  if (!for_output && ((*z)->referred || (*z)->finished)) {
    return leave(*z, CLEFW_ERR_STATE, (*z)->referred ? "a part was not copied, so clefw_zip_output must be called next" : "the zip file is finished");
  }
  (*z)->message_len = 0;
  return CLEFW_OK;
}

static int32_t finish_panic(clef_zip_session* z, const clef_call_frame* frame) {
  int oom = clef_host_panic_is_oom() || clef_account_refused(z->acct) != CLEF_GROWN;
  uint32_t len = 0;
  const char* msg = clef_host_panic_msg(&len);
  if (!oom) clef_session_message(z->message, &z->message_len, msg, len);
  clef_host_leave(frame);
  return leave(z, oom ? CLEFW_ERR_MEMORY : CLEFW_ERR_TRAP, oom ? "there is not enough memory for the zip file" : NULL);
}

static void end_zip(void* object) {
  clef_zip_session* z = object;
  if (!z->poisoned && z->id) {
    clef_call_frame frame;
    // Use NULL account so global handle-table work is never charged to a closing session.
    // free_hook reads hdr->owner, so session bytes are still subtracted from z->acct.
    clef_host_enter(NULL, &frame);
    (void)cwz_close(z->id);
    clef_host_leave(&frame);
  }
  clef_account_release(z->acct);
  free(z);
}

CLEFW_API int32_t clefw_zip_create(clefw_handle* zip) {
  if (!zip) return clef_fail(CLEFW_ERR_ARGUMENT, NULL);
  *zip = 0;
  if (!clef_ready()) return clef_fail(CLEFW_ERR_STATE, NULL);
  clef_zip_session* z = calloc(1, sizeof *z);
  if (!z) return clef_fail(CLEFW_ERR_MEMORY, NULL);
  z->acct = clef_account_create(CLEF_SESSION_LIMIT);
  if (!z->acct) {
    free(z);
    return clef_fail(CLEFW_ERR_MEMORY, NULL);
  }
  clef_call_frame frame;
  // Open with NULL account so global TABLE growth is never charged to an arbitrary session.
  clef_host_enter(NULL, &frame);
  uint32_t s = cwz_open(&z->id);
  int panicked = clef_host_panicked();
  int oom = panicked && (clef_host_panic_is_oom() || clef_account_refused(z->acct) != CLEF_GROWN);
  if (panicked && !oom) {
    uint32_t len = 0;
    const char* msg = clef_host_panic_msg(&len);
    clef_session_message(z->message, &z->message_len, msg, len);
  }
  clef_host_leave(&frame);
  if (panicked || s != CLEFW_OK) {
    int32_t status = panicked ? (oom ? CLEFW_ERR_MEMORY : CLEFW_ERR_TRAP) : (int32_t)s;
    if (panicked) z->poisoned = 1;
    if (z->message_len) clef_fail_bytes(status, z->message, z->message_len);
    else clef_fail(status, NULL);
    end_zip(z);
    return status;
  }
  return table_add(KIND_ZIP, z, end_zip, &z->slot, zip);
}

CLEFW_API int32_t clefw_zip_add(clefw_handle zip, const uint8_t* name, uint32_t name_length, const void* data, uint32_t length, uint32_t flags) {
  clef_zip_session* z;
  int32_t status = enter(zip, 0, &z);
  if (status != CLEFW_OK) return status;
  int is_utf16 = flags & CLEFW_ZIP_UTF16, refer = flags & CLEFW_ZIP_REFER;
  if (flags & ~(uint32_t)(CLEFW_ZIP_STORED | CLEFW_ZIP_UTF16 | CLEFW_ZIP_REFER)) return leave(z, CLEFW_ERR_UNSUPPORTED, "a flag is unknown");
  if (!name || !name_length || name_length > UINT16_MAX) return leave(z, CLEFW_ERR_ARGUMENT, "the name of a part has 1 to 65535 bytes");
  if ((!data && length) || (is_utf16 && refer)) return leave(z, CLEFW_ERR_ARGUMENT, "the data is null, or is UTF-16 and cannot stay as it is");
  if (length == UINT32_MAX) return leave(z, CLEFW_ERR_LIMIT, "a part has at most 4 GiB - 2 bytes");
  if (!refer && (is_utf16 ? (size_t)length > CLEF_SESSION_LIMIT / 2 : (size_t)length > CLEF_SESSION_LIMIT)) {
    return leave(z, CLEFW_ERR_MEMORY, "there is not enough memory for the zip file");
  }
  clef_call_frame frame;
  clef_host_enter(z->acct, &frame);
  if (refer && length) {
    uint64_t size = length;
    uint64_t window = size > WINDOW ? WINDOW : size;
    size_t scratch_size = (size_t)window;
    uint8_t* scratch = clef_account_alloc(z->acct, scratch_size);
    if (!scratch) {
      int os_oom = clef_account_refused(z->acct) == CLEF_REFUSED_OS;
      clef_host_leave(&frame);
      return leave(z, CLEFW_ERR_MEMORY, os_oom ? "the operating system refused memory for the zip file" : "there is not enough memory for the zip file");
    }
    for (uint64_t at = 0; at < size; at += window) {
      uint32_t n = (uint32_t)(size - at < window ? size - at : window);
      memcpy(scratch, (const uint8_t*)data + at, n);
      (void)cwz_crc(z->id, scratch, n);
      if (clef_host_panicked()) {
        clef_account_free(z->acct, scratch, scratch_size);
        return finish_panic(z, &frame);
      }
    }
    clef_account_free(z->acct, scratch, scratch_size);
  }
  uint32_t s = cwz_add(z->id, name, name_length, refer ? NULL : (const uint8_t*)data, length, flags);
  if (clef_host_panicked()) return finish_panic(z, &frame);
  clef_host_leave(&frame);
  if (s == CLEFW_OK) z->referred = refer;
  return leave(z, (int32_t)s, NULL);
}

CLEFW_API int32_t clefw_zip_finish(clefw_handle zip) {
  clef_zip_session* z;
  int32_t status = enter(zip, 0, &z);
  if (status != CLEFW_OK) return status;
  clef_call_frame frame;
  clef_host_enter(z->acct, &frame);
  uint32_t s = cwz_finish(z->id);
  if (clef_host_panicked()) return finish_panic(z, &frame);
  clef_host_leave(&frame);
  if (s == CLEFW_OK) z->finished = 1;
  return leave(z, (int32_t)s, NULL);
}

CLEFW_API int32_t clefw_zip_output(clefw_handle zip, const uint8_t** data, uint32_t* length) {
  if (data) *data = NULL;
  if (length) *length = 0;
  clef_zip_session* z;
  int32_t status = enter(zip, 1, &z);
  if (status != CLEFW_OK) return status;
  if (!data || !length) return leave(z, CLEFW_ERR_ARGUMENT, "a pointer is null");
  clef_call_frame frame;
  clef_host_enter(z->acct, &frame);
  const uint8_t* ptr = NULL;
  uint32_t n = 0;
  uint32_t s = cwz_output(z->id, &ptr, &n);
  if (clef_host_panicked()) return finish_panic(z, &frame);
  clef_host_leave(&frame);
  z->referred = 0;
  if (s == CLEFW_OK) {
    *data = n ? ptr : NULL;
    *length = n;
  }
  return leave(z, (int32_t)s, NULL);
}
