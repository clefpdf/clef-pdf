// What the workers of a writer need of it (clefw_worker_create): measures of the fonts, facts about the images, the number of templates.
// It only grows, never changes, and is shared by threads. The writer and each worker hold a reference.
#ifndef CLEF_SHARE_H
#define CLEF_SHARE_H

#include <stdint.h>

typedef struct clef_share clef_share;

// NULL: no memory. The caller holds the first reference.
clef_share* share_create(uint32_t flags, uint32_t token);
void share_keep(clef_share* share);
void share_release(clef_share* share);

uint32_t share_flags(const clef_share* share);
uint32_t share_token(const clef_share* share);

// By the writer, in the order of the ids. 0: no memory.
int share_add_font(clef_share* share, const uint8_t* face, uint32_t length);
int share_add_images(clef_share* share, const uint8_t* facts, uint32_t length);
void share_set_templates(clef_share* share, uint32_t count);

// NULL: no such font. Valid as long as the reference.
const uint8_t* share_font(clef_share* share, uint32_t id, uint32_t* length);
// Bytes of the facts about all images so far.
uint32_t share_images(clef_share* share, uint32_t* templates);
void share_copy_images(clef_share* share, uint32_t from, uint32_t length, uint8_t* out);

#endif
