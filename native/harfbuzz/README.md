# Fonts in clef_writer

HarfBuzz 7.3.0 and our own font code, as a part of `clef_writer`. The interface is [`clef_font.h`](../include/clef_font.h): it has the
rules for ownership, threads, damaged files and running out of memory.

| File | Content |
|---|---|
| `clef_harfbuzz.cc` | HarfBuzz's settings, then `harfbuzz-subset.cc`, which contains the shaper too |
| `clef_font.c` | faces, shaping, joining the runs of a text that `engine/src/text.stv` has split, subsets for PDF, scans, and the allocator that HarfBuzz uses |
| `clef_sfnt.c` | tables, collections, WOFF 1, names, style, metrics |
| `clef_paint.c` | outlines, and color glyphs (COLR 0 and 1, sbix, CBDT) as a piece of a page stream |
| `clef_xps.c` | subsets for XPS |
| `COPYING` | HarfBuzz's license; the packages contain it from `native/licenses/` |
| `test/` | C test, text corpus, comparison with HarfBuzzSharp, SkiaSharp and the former C# code |

```sh
scripts/harfbuzz/fetch.sh            # source, pinned by sha256 -> .tools/harfbuzz-7.3.0
scripts/native/build.sh [rid..]      # the whole library (currently linux-x64, linux-musl-x64); calls scripts/harfbuzz/build.sh
compare() { dotnet run -c Release --project native/harfbuzz/test/Compare -- native/bin/osx-arm64/libclef_writer.dylib "$@"; }
compare native/harfbuzz/test/corpus.txt 100 <fonts or directories>...    # shaping and metrics against HarfBuzzSharp
compare managed <damaged files per font> <seed> <fonts or directories>... # everything else against the former C# code
compare pictures <directory or -> <fonts>...                             # outlines and color glyphs against SkiaSharp
```

The sha256 in `fetch.sh` is that of `harfbuzz-7.3.0.tar.xz`, downloaded on 2026-12-22 from the GitHub release. GitHub publishes no digest for that file
and the release has no checksum file, so there is nothing to compare the hash with. The `src` files
shared with the archive of git tag 7.3.0 are identical, except for `#line` numbers in one generated file.

To shape as `HarfBuzzShaper.cs` did: `scale` 512, `direction` 0, 1 or 2, everything else 0.

`clefw_face_instance` makes a font without variations from a variable one, for the weights of installed fonts.

Not offered: WOFF 2 (it needs a brotli decoder), Type 1 and dfont files, SVG glyphs, vertical text.

## Choices

- **Compiler:** the pinned zig for all rids, also macOS, where `scripts/native/build.sh` compiles the rest with Apple clang.
- **`-Os`** for HarfBuzz: a third smaller than `-O2` and equally fast in the tests above.
- **No C++ runtime:** no exceptions, RTTI or guarded statics; pthread or Windows locks in place of `std::mutex`.
- **x64:** HarfBuzz is compiled for `x86_64_v2`, our files for plain `x86_64`. They return `CLEFW_ERR_STATE` until `clefw_init` has checked the
  CPU (`clef_ready` in `native/src/clef_host.c`). There are no static constructors.
- **No environment variables, files or `atexit`.** The default language does not depend on the process locale; neither does that of HarfBuzzSharp's
  macOS and Linux builds, which do not import `setlocale`.
- **WOFF:** a file that unpacks to more than 256 MiB is refused.
- **Alpha of COLR glyphs:** HarfBuzz 7.3.0 converts a product of alphas outside of 0 to 1 to an integer, which C++ does not define. `clef_harfbuzz.cc` limits it first.
- **Out of memory:** HarfBuzz hides most failed allocations, and can remember a table as missing. `clef_font.c` supplies its allocator, so a failure is seen, and
  the face it hit reports `CLEFW_ERR_MEMORY` from then on.
- **The same result everywhere:** sine and cosine for color glyphs are our own, because each C library rounds them differently. Local variables of HarfBuzz
  start at zero, because it reads one that it has not set when a font has a clip box of unknown format.

## Results (historical pre-pivot baseline)

2026-12-22, engine `c34c5002f741`. Current direct Stave native builds ship `linux-x64` and `linux-musl-x64` only; macOS/Windows/ARM64 rows below are from the earlier multi-target run before switching to Stave `kind = "lib"`.

**Shaping and metrics compared with HarfBuzzSharp 7.3.0 (macOS arm64): no difference.** 806 faces in 388 files (the library's Lato, the test fonts, and all
fonts installed on one Mac), each at scale 512 and at its own units per em: 286,936 texts with 6,274,174 glyphs, 317 million character lookups,
4,902,494 advances. 27% of the glyphs were missing-glyph boxes, because every face gets every line of `test/corpus.txt`. One installed bitmap font has no
outlines and is refused, as the C# code did.

**Everything else compared with the former C# code** (`test/Compare/Managed`): faces, names, style, metrics, widths, XPS subsets byte by byte, scans, and the texts of
errors. 2,235 installed and test files without damage: no difference. 200,060 damaged files (seed 77): no difference, apart from three that the test counts on their own:

- A WOFF file that is damaged and also contains a font of an unknown type is refused for the second reason instead of the first (2,182 files).
- The C# code wrote wrong offsets into an XPS subset when the outlines no longer fitted into a short `loca`. We return the whole font then (6 subsets).
- .NET refuses a WOFF table with damage right behind its last byte. We do not read that far and open the font, with the same bytes (1 file).

**Outlines and color glyphs compared with SkiaSharp 2.88.7 on macOS**, as average difference of the pixels from 0 to 1. Outlines of 32 fonts: at most 0.0015. The test
font for COLR 1 (159 glyphs), COLR 0, sbix and the 3,600 pictures of Apple Color Emoji: at most 0.021. Four glyphs differ more: macOS has
no CBDT and draws the outline (1), it draws nothing for a picture of glyph 0 (2), and it draws only the outline of one glyph of `bad_colrv1.ttf`, a font with deliberate errors (1). The COLR
glyphs were also looked at in PDF files (mutool) and in pictures of `clefw_render`.

| Test | Result |
|---|---|
| Shaping, metrics, outlines, color glyphs, names and subsets of 26 fonts on 5 rids | the same output everywhere |
| 13,000 damaged files on 5 rids | no crash; the same hash of all results everywhere |
| 16 threads opening tables of one new face at once, 10 rounds, 26 fonts, 5 rids | same results as one thread |
| 8,100 damaged files with AddressSanitizer and UBSan, macOS | no report |
| ThreadSanitizer, 8 threads, 27 fonts, macOS | no report |
| Every single allocation failing in turn, 3 fonts, with AddressSanitizer | `CLEFW_ERR_MEMORY` or the right result |

**Not tested:** Windows and osx-x64 were only linked, never run. x64 ran through Rosetta, not on real hardware. HarfBuzzSharp and SkiaSharp were compared on macOS arm64 only.
