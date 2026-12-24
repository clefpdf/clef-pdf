# Native libraries

`clef_writer` is the PDF writer that the package ships: `engine/` and `imaging/` (Stave) compiled directly as a relocatable native object
(`kind = "lib"`, `host = "hooks"`, `panic = "return"`, `stack = "1MiB"`) for `x86_64-linux-v2`, and linked with `native/src/clef_host.c`,
the C ABI wrappers, and HarfBuzz 7.3.0 into `libclef_writer.so` using Zig. No JIT, no WebAssembly runtime, no process-wide signal handlers.

The public interface is [`include/clef_writer.h`](include/clef_writer.h) with `clef_font.h`, `clef_imaging.h`, and `clef_zip.h`;
the rules are in [docs/ABI.md](../docs/ABI.md).

## Supported targets

- **Live now:** `linux-x64` (`x86_64-linux-gnu.2.17`) and `linux-musl-x64` (`x86_64-linux-musl`).
- **Planned:** `osx-arm64`, `osx-x64`, `linux-arm64`, `linux-musl-arm64`, `win-x64`, and `win-arm64` once Stave adds native `kind = "lib"` targets for them.

## Building

```sh
scripts/native/fetch-tools.sh              # pinned zig 0.17.1 -> .tools/
engine/build.sh x86_64-linux-v2            # Stave -> .tmp/native/clef_writer-x86_64-linux-v2.o (direct on Linux x64/arm64, or Lima on macOS)
scripts/native/build.sh [rid ...]          # -> native/bin/<rid>/libclef_writer.so (fails if build paths leak)
```

`build.sh` checks the source digest and object sha256 recorded in `.tmp/native/clef_writer-x86_64-linux-v2.o.sources` and rebuilds the object
when `engine/`, `imaging/`, or `packages/` changed. `clefw_build_info()` reports the object sha256 and RID.

All ELF libraries are linked with `-Wl,-z,noexecstack -Wl,-z,nodelete -Wl,--version-script=native/src/clef_writer.vers` so only `clefw_*`
and `clefi_*` are exported dynamically; Stave's five `stave_*` library symbols remain local inside `libclef_writer.so`.

## Tests

```sh
scripts/native/check-x64.sh [rid ...]      # 0 post-SSE2 instructions outside engine/HarfBuzz; 0 leaked stave_* dynamic symbols
scripts/native/test-linux.sh [rid ...]     # runs table_test, writer_test -, imaging_test, zip_test, font_test, and Clef.Pdf.Tests in Lima
```

`writer_test` supports standalone mode (`writer_test - <fuzz iterations> <seed>`), synthesizing multi-page documents and testing arguments,
the 2 GiB per-session quota hook, concurrency, drawings, templates, workers, and long-document memory stability.

## Design choices

- **Direct Stave `kind = "lib"` with `host = "hooks"`:** All engine allocations go through `clef_host.c`'s `alloc`/`free` hooks with a reference-counted
  2 GiB per-session quota (`clef_account`). Context stacks are mapped via `mmap(..., MAP_NORESERVE)` below `2^47` with `MADV_NOHUGEPAGE`.
- **Panics:** `panic = "return"` invokes the thread-local panic hook without aborting the host process. Poisoned sessions are marked dead and
  never passed back into `cwe_close`/`cwz_close`.
- **Multi-session Take-and-Put:** Session tables in `engine/src/lib.stv` and `engine/src/zip.stv` (and encoded buffer slots in `imaging/src/abi.stv`)
  hold the table mutex only to swap an entry out/in, so concurrent sessions run in parallel and panics leave the table unlocked.
- **CPU check first:** All C files in `native/src/` and `imaging/native/` compile for plain `x86_64`, so `clefw_init` verifies SSE4.2 and POPCNT
  via CPUID before invoking any engine or HarfBuzz code.
- **`-ffp-contract=off`:** Keeps floating-point rounding deterministic across targets.
