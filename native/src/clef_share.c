#include "clef_share.h"

#include <stdatomic.h>
#include <stdlib.h>
#include <string.h>

#ifdef _WIN32
#include <windows.h>
typedef SRWLOCK share_lock;
#define LOCK_INIT(l) InitializeSRWLock(l)
#define LOCK(l) AcquireSRWLockExclusive(l)
#define UNLOCK(l) ReleaseSRWLockExclusive(l)
#define LOCK_END(l) ((void)(l))
#else
#include <pthread.h>
typedef pthread_mutex_t share_lock;
#define LOCK_INIT(l) pthread_mutex_init(l, NULL)
#define LOCK(l) pthread_mutex_lock(l)
#define UNLOCK(l) pthread_mutex_unlock(l)
#define LOCK_END(l) pthread_mutex_destroy(l)
#endif

typedef struct {
  uint8_t* data;
  uint32_t length;
} blob;

struct clef_share {
  atomic_uint references;
  uint32_t flags, token;
  share_lock lock;  // for everything below; the blocks behind `fonts` never change
  blob* fonts;
  uint32_t font_count, font_capacity;
  uint8_t* images;
  uint32_t images_length, images_capacity;
  uint32_t templates;
};

clef_share* share_create(uint32_t flags, uint32_t token) {
  clef_share* s = calloc(1, sizeof *s);
  if (!s) return NULL;
  atomic_init(&s->references, 1);
  s->flags = flags;
  s->token = token;
  LOCK_INIT(&s->lock);
  return s;
}

void share_keep(clef_share* s) { atomic_fetch_add_explicit(&s->references, 1, memory_order_relaxed); }

void share_release(clef_share* s) {
  if (!s || atomic_fetch_sub_explicit(&s->references, 1, memory_order_acq_rel) != 1) return;
  for (uint32_t i = 0; i < s->font_count; i++) free(s->fonts[i].data);
  free(s->fonts);
  free(s->images);
  LOCK_END(&s->lock);
  free(s);
}

uint32_t share_flags(const clef_share* s) { return s->flags; }
uint32_t share_token(const clef_share* s) { return s->token; }

int share_add_font(clef_share* s, const uint8_t* face, uint32_t length) {
  uint8_t* data = malloc(length ? length : 1);
  if (!data) return 0;
  if (length) memcpy(data, face, length);
  LOCK(&s->lock);
  int ok = s->font_count < s->font_capacity;
  if (!ok) {
    uint32_t capacity = s->font_capacity ? s->font_capacity * 2 : 8;
    blob* fonts = realloc(s->fonts, capacity * sizeof *fonts);
    if (fonts) {
      s->fonts = fonts;
      s->font_capacity = capacity;
      ok = 1;
    }
  }
  if (ok) s->fonts[s->font_count++] = (blob){data, length};
  UNLOCK(&s->lock);
  if (!ok) free(data);
  return ok;
}

int share_add_images(clef_share* s, const uint8_t* facts, uint32_t length) {
  if (!length) return 1;
  LOCK(&s->lock);
  uint64_t need = (uint64_t)s->images_length + length;
  int ok = need <= s->images_capacity;
  if (!ok && need * 2 <= UINT32_MAX) {
    uint8_t* images = realloc(s->images, need * 2);
    if (images) {
      s->images = images;
      s->images_capacity = (uint32_t)(need * 2);
      ok = 1;
    }
  }
  if (ok) {
    memcpy(s->images + s->images_length, facts, length);
    s->images_length = (uint32_t)need;
  }
  UNLOCK(&s->lock);
  return ok;
}

void share_set_templates(clef_share* s, uint32_t count) {
  LOCK(&s->lock);
  s->templates = count;
  UNLOCK(&s->lock);
}

const uint8_t* share_font(clef_share* s, uint32_t id, uint32_t* length) {
  const uint8_t* data = NULL;
  LOCK(&s->lock);
  if (id != 0 && id <= s->font_count) {
    data = s->fonts[id - 1].data;
    *length = s->fonts[id - 1].length;
  }
  UNLOCK(&s->lock);
  return data;
}

uint32_t share_images(clef_share* s, uint32_t* templates) {
  LOCK(&s->lock);
  uint32_t length = s->images_length;
  *templates = s->templates;
  UNLOCK(&s->lock);
  return length;
}

void share_copy_images(clef_share* s, uint32_t from, uint32_t length, uint8_t* out) {
  LOCK(&s->lock);
  if (length) memcpy(out, s->images + from, length);
  UNLOCK(&s->lock);
}
