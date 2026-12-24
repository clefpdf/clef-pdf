# imaging

Image files to pixels, pixels to JPEG and PNG, and work on pixels (sizes, blur, shadows, conversion), as a part of the native library
`clef_writer`. The C functions, with their rules for memory and threads, are in `native/include/clef_imaging.h`.

| Format | Read |
|---|---|
| PNG | all color types and bit depths, tRNS, interlaced; 16 bits become 8 |
| JPEG | baseline, extended, progressive, with Huffman or arithmetic coding; gray, YCbCr, RGB, CMYK, YCCK; any sampling |
| GIF | the first frame on its canvas |
| BMP | 1 to 32 bits, bit fields, runs, all header sizes |
| ICO, CUR | the largest image, BMP or PNG inside |
| WebP | lossy, lossless, alpha; the first frame of an animation |
| WBMP | type 0 |

SkiaSharp 2.88.7 is the reference: the same files count as images, and the pixels are the same bit by bit, lossy formats included.
`encode_jpeg` writes the same bytes as Skia's encoder with 4:2:0 sampling.

PNG files are written with the `png` package of clef-pdf. `src/pixels.stv` matches the pixel conversion semantics of the C# implementation.

Imaging runs directly inside the compiled native Stave library (`engine/stave.toml` depends on this package); encoded output buffers are held in buffer slots until `cwi_buf_free` (`clefi_trim` is a no-op for ABI v1).

PNG and JPEG decoding will move to clef-pdf. Then only `src/image.stv` and `src/read/` change; the C functions stay.

## Differences from Skia

- A file that is cut or damaged gives at least the pixels that Skia gives, in some formats more (unfinished last rows, scans of a
  JPEG that Skia waits for). Exception: a lossy WebP with damaged alpha gives no image.
- Skia smooths the blocks of a progressive JPEG while bits are missing; this package does not.
- Images above 2^28 pixels are refused, and progressive JPEG files stop after 100 scans.

Color profiles and gamma of RGB and gray images are ignored, as Skia does for a target without a color space. The profile of a CMYK JPEG is used (`src/read/icc.stv`), as Skia does too. The EXIF orientation of JPEG and WebP is
applied; the one in a PNG is ignored, as in Skia.

## Build and test

`engine/stave.toml` depends on this package and `scripts/native/build.sh` compiles `native/clef_imaging.c`.

    scripts/native/test-linux.sh           # tests/Imaging/imaging_test.c on linux-x64 and linux-musl-x64: same pixels, damaged files, threads

Third-party tables: `NOTICE.md`.
