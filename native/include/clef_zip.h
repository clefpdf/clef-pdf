// Writes zip files, for packages such as XPS and Office documents. In the same library as clef_writer.h, whose header has the status codes and the rules for the
// numbers of objects and for errors.
#ifndef CLEF_ZIP_H
#define CLEF_ZIP_H

#include "clef_writer.h"

#ifdef __cplusplus
extern "C" {
#endif

// A new file, which clefw_close ends. One thread at a time uses it; another gets CLEFW_ERR_BUSY meanwhile. After CLEFW_ERR_MEMORY and CLEFW_ERR_TRAP it has failed,
// and gives CLEFW_ERR_POISONED.
CLEFW_API int32_t clefw_zip_create(clefw_handle* zip);

enum {
  CLEFW_ZIP_STORED = 1,  // not compressed
  CLEFW_ZIP_UTF16 = 2,   // data is `length` UTF-16 units, aligned to 2, and becomes UTF-8; an unpaired surrogate becomes U+FFFD
  // Stored and not copied. The next call must be clefw_zip_output, any other than clefw_close gives CLEFW_ERR_STATE. The caller writes its bytes, then `data`, and goes
  // on as usual. Not with UTF16.
  CLEFW_ZIP_REFER = 4
};
// Adds a part. It is compressed unless that makes it larger. name: UTF-8 without a slash at the start, 1 to 65535 bytes. Each name once, which is not checked. The same
// parts always give the same file; all have the date 1980-01-01. CLEFW_ERR_LIMIT: `length` is UINT32_MAX.
CLEFW_API int32_t clefw_zip_add(clefw_handle zip, const uint8_t* name, uint32_t name_length, const void* data, uint32_t length, uint32_t flags);

// The directory. Without it the file is not a zip. Afterwards only clefw_zip_output and clefw_close are allowed.
CLEFW_API int32_t clefw_zip_finish(clefw_handle zip);

// The bytes produced and not yet returned, as in clefw_output. The view is valid until the next call on this zip.
CLEFW_API int32_t clefw_zip_output(clefw_handle zip, const uint8_t** data, uint32_t* length);

#ifdef __cplusplus
}
#endif

#endif
