// Test of clef_zip.h. Links to the library. usage: zip_test <directory> [big]
// Writes some.zip and many.zip, each twice in different steps, which must give the same bytes, and tests errors. Next to them some.raw and many.raw have the contents
// of all parts in order, so other programs can check the files: scripts/hosttest/make.sh does that with `unzip` and Python.
// big: also big.zip, 4.5 GB of which nearly all are holes on most file systems.
#include "clef_zip.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define CHECK(x) do { if (!(x)) { printf("FAILED %s:%d: %s\n", __FILE_NAME__, __LINE__, #x); exit(1); } } while (0)

typedef struct {
  uint8_t* data;
  size_t length, capacity;
} bytes;

static bytes g_file, g_raw;
static clefw_handle g_zip;
static int g_each;  // the output is taken after each part, and not only at the end

static void put(bytes* b, const void* data, size_t length) {
  if (b->length + length > b->capacity) {
    b->capacity = 2 * (b->length + length);
    CHECK((b->data = realloc(b->data, b->capacity)));
  }
  if (length) memcpy(b->data + b->length, data, length);
  b->length += length;
}

static void take(void) {
  const uint8_t* data;
  uint32_t length;
  CHECK(clefw_zip_output(g_zip, &data, &length) == CLEFW_OK && !data == !length);
  put(&g_file, data, length);
  CHECK(clefw_zip_output(g_zip, &data, &length) == CLEFW_OK && !data && !length);
}

static void add(const char* name, const void* data, uint32_t length, uint32_t flags) {
  size_t before = g_file.length;
  CHECK(clefw_zip_add(g_zip, (const uint8_t*)name, (uint32_t)strlen(name), data, length, flags) == CLEFW_OK);
  if (flags & CLEFW_ZIP_REFER) {
    const uint8_t* nothing;
    uint32_t none;
    CHECK(clefw_zip_add(g_zip, (const uint8_t*)"x", 1, "x", 1, 0) == CLEFW_ERR_STATE && clefw_zip_finish(g_zip) == CLEFW_ERR_STATE);
    CHECK(clefw_zip_output(g_zip, NULL, &none) == CLEFW_ERR_ARGUMENT && clefw_zip_output(g_zip, &nothing, NULL) == CLEFW_ERR_ARGUMENT);
  }
  if (g_each || flags & CLEFW_ZIP_REFER) take();
  if (flags & CLEFW_ZIP_REFER) put(&g_file, data, length);
  if (g_each) CHECK(g_file.length - before <= 30 + strlen(name) + (flags & CLEFW_ZIP_UTF16 ? 3 : 1) * (size_t)length);  // never larger than stored
  if (!(flags & CLEFW_ZIP_UTF16)) put(&g_raw, data, length);
}

static void add_text(const char* name, const uint16_t* text, uint32_t length, const char* utf8, uint32_t flags) {
  add(name, text, length, flags | CLEFW_ZIP_UTF16);
  put(&g_raw, utf8, strlen(utf8));
}

static uint8_t g_noise[600000], g_words[1000000];
static uint16_t g_long[100000];
static char g_long_utf8[100001];

static void add_some(void) {
  static const uint16_t text[] = {'<', 'a', '>', 0x7F, 0x80, 0x7FF, 0x800, 0xD7FF, 0xE000, 0xFFFF, 0xD83D, 0xDE00, 0xD800, 0xDC00, 0xDBFF, 0xDFFF, 0xDC00, 0xD800, 'x', 0xD83D};
  static const char utf8[] = "<a>\x7F\xC2\x80\xDF\xBF\xE0\xA0\x80\xED\x9F\xBF\xEE\x80\x80\xEF\xBF\xBF\xF0\x9F\x98\x80\xF0\x90\x80\x80\xF4\x8F\xBF\xBF\xEF\xBF\xBD\xEF\xBF\xBDx\xEF\xBF\xBD";
  static const uint32_t sizes[] = {0, 1, 3, 4, 5, 11, 262143, 262144, 262145, 262147, 262148, 600000};
  char name[32];
  add("words.txt", g_words, sizeof g_words, 0);
  add("noise", g_noise, sizeof g_noise, 0);
  add_text("[Content_Types].xml", text, 20, utf8, 0);
  add_text("Stra\xC3\x9F" "e/\xF0\x9F\x98\x80.txt", text, 20, utf8, CLEFW_ZIP_STORED);
  add_text("long.xml", g_long, 100000, g_long_utf8, 0);
  add("empty", NULL, 0, 0);
  add("empty stored", NULL, 0, CLEFW_ZIP_STORED);
  add_text("empty text", NULL, 0, "", 0);
  add("words stored", g_words, 1000, CLEFW_ZIP_STORED);
  for (int i = 0; i < 12; i++) {
    snprintf(name, sizeof name, "referred/%u", sizes[i]);
    add(name, i % 2 ? g_noise : g_words, sizes[i], CLEFW_ZIP_REFER | (i % 3 ? 0 : CLEFW_ZIP_STORED));
  }
  add("last", g_words, 5000, 0);
}

static void add_many(void) {
  char name[32], text[64];
  for (uint32_t i = 0; i < 70000; i++) {
    snprintf(name, sizeof name, "%u/part %u", i % 100, i);
    add(name, text, (uint32_t)snprintf(text, sizeof text, "%u aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", i), 0);
  }
}

static void save(const char* directory, const char* name, bytes b) {
  char path[1000];
  snprintf(path, sizeof path, "%s/%s", directory, name);
  FILE* f = fopen(path, "wb");
  CHECK(f && fwrite(b.data, 1, b.length, f) == b.length && !fclose(f));
}

static void make(const char* directory, const char* zip, const char* raw, void (*fill)(void)) {
  bytes first = {0};
  for (g_each = 0; g_each < 2; g_each++) {
    g_file.length = g_raw.length = 0;
    CHECK(clefw_zip_create(&g_zip) == CLEFW_OK && g_zip);
    fill();
    CHECK(clefw_zip_finish(g_zip) == CLEFW_OK && clefw_zip_finish(g_zip) == CLEFW_ERR_STATE);
    take();
    CHECK(clefw_zip_add(g_zip, (const uint8_t*)"x", 1, "x", 1, 0) == CLEFW_ERR_STATE);
    CHECK(clefw_close(g_zip) == CLEFW_OK && clefw_close(g_zip) == CLEFW_ERR_HANDLE);
    if (!g_each) put(&first, g_file.data, g_file.length);
  }
  CHECK(first.length == g_file.length && !memcmp(first.data, g_file.data, first.length));
  save(directory, zip, g_file);
  save(directory, raw, g_raw);
  uint64_t h = 14695981039346656037u;
  for (size_t i = 0; i < g_file.length; i++) h = (h ^ g_file.data[i]) * 0x100000001B3u;
  printf("zip: %s, %zu bytes for %zu, hash %016llx\n", zip, g_file.length, g_raw.length, (unsigned long long)h);
  free(first.data);
}

static void errors(void) {
  const uint8_t* data;
  const uint8_t name[] = "name";
  uint32_t length;
  uint8_t text[200] = {0};
  clefw_handle writer;
  CHECK(clefw_zip_create(NULL) == CLEFW_ERR_ARGUMENT && clefw_create(NULL, &writer) == CLEFW_OK && clefw_zip_create(&g_zip) == CLEFW_OK);
  CHECK(clefw_zip_add(0, name, 4, name, 4, 0) == CLEFW_ERR_HANDLE && clefw_zip_add(writer, name, 4, name, 4, 0) == CLEFW_ERR_HANDLE);
  CHECK(clefw_zip_finish(0) == CLEFW_ERR_HANDLE && clefw_zip_output(writer, &data, &length) == CLEFW_ERR_HANDLE && clefw_finish(g_zip) == CLEFW_ERR_HANDLE);
  CHECK(clefw_zip_add(g_zip, NULL, 4, name, 4, 0) == CLEFW_ERR_ARGUMENT && clefw_zip_add(g_zip, name, 0, name, 4, 0) == CLEFW_ERR_ARGUMENT);
  CHECK(clefw_zip_add(g_zip, name, 65536, name, 4, 0) == CLEFW_ERR_ARGUMENT && clefw_zip_add(g_zip, name, 4, NULL, 4, 0) == CLEFW_ERR_ARGUMENT);
  CHECK(clefw_zip_add(g_zip, name, 4, name, 2, CLEFW_ZIP_UTF16 | CLEFW_ZIP_REFER) == CLEFW_ERR_ARGUMENT && clefw_zip_add(g_zip, name, 4, name, 4, 8) == CLEFW_ERR_UNSUPPORTED);
  CHECK(clefw_zip_add(g_zip, name, 4, name, UINT32_MAX, CLEFW_ZIP_REFER) == CLEFW_ERR_LIMIT && clefw_last_error(text, sizeof text) && strstr((char*)text, "4 GiB"));
  CHECK(clefw_zip_output(g_zip, &data, &length) == CLEFW_OK && !length);
  CHECK(clefw_zip_finish(g_zip) == CLEFW_OK && clefw_zip_output(g_zip, &data, &length) == CLEFW_OK && length == 22 && !memcmp(data, "PK\5\6", 4));  // an empty zip
  CHECK(clefw_close(g_zip) == CLEFW_OK && clefw_close(writer) == CLEFW_OK);
  // More than the engine can have. It is refused before anything is read.
  CHECK(clefw_zip_create(&g_zip) == CLEFW_OK && clefw_zip_add(g_zip, name, 4, name, 3000000000u, 0) == CLEFW_ERR_MEMORY);
  CHECK(clefw_zip_output(g_zip, &data, &length) == CLEFW_ERR_POISONED && clefw_last_error(text, sizeof text) && strstr((char*)text, "memory"));
  CHECK(clefw_close(g_zip) == CLEFW_OK);
}

static void big(const char* directory) {
  uint32_t length, size = 900000000;
  const uint8_t* data;
  uint8_t* zeros = calloc(1, size);
  char path[1000], name[] = "0";
  snprintf(path, sizeof path, "%s/big.zip", directory);
  FILE* f = fopen(path, "wb");
  CHECK(zeros && f && clefw_zip_create(&g_zip) == CLEFW_OK);
  for (int i = 0; i < 7; i++) {
    name[0] = (char)('0' + i);
    uint32_t n = i < 5 ? size : 5;  // the last two begin after 4 GiB
    CHECK(clefw_zip_add(g_zip, (const uint8_t*)name, 1, zeros, n, CLEFW_ZIP_REFER) == CLEFW_OK && clefw_zip_output(g_zip, &data, &length) == CLEFW_OK);
    CHECK(fwrite(data, 1, length, f) == length && (n == 5 ? fwrite(zeros, 1, 5, f) == 5 : !fseek(f, n, SEEK_CUR)));
  }
  CHECK(clefw_zip_finish(g_zip) == CLEFW_OK && clefw_zip_output(g_zip, &data, &length) == CLEFW_OK && fwrite(data, 1, length, f) == length && !fclose(f));
  CHECK(clefw_close(g_zip) == CLEFW_OK);
  free(zeros);
  puts("zip: big.zip");
}

int main(int argc, char** argv) {
  CHECK(argc == 2 || (argc == 3 && !strcmp(argv[2], "big")));
  CHECK(clefw_zip_create(&g_zip) == CLEFW_ERR_STATE && !g_zip && clefw_init(CLEFW_ABI_VERSION) == CLEFW_OK);
  uint32_t random = 1;
  for (uint32_t i = 0; i < sizeof g_noise; i++) g_noise[i] = (uint8_t)((random = random * 1664525 + 1013904223) >> 24);
  for (uint32_t i = 0; i < sizeof g_words; i++) g_words[i] = (uint8_t)"the page and the part of it"[(i + i / 27 % 5) % 27];
  for (uint32_t i = 0; i < 100000; i++) g_long[i] = (uint8_t)(g_long_utf8[i] = (char)g_words[i]);
  errors();
  make(argv[1], "some.zip", "some.raw", add_some);
  make(argv[1], "many.zip", "many.raw", add_many);
  if (argc == 3) big(argv[1]);
  return 0;
}
