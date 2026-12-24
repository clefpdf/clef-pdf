# clef-pdf

A PDF 1.7 engine and codec suite written in [Stave](https://github.com/stave-lang/stave), packaged as:

- **`clef_writer`** — a direct-Stave native library (`kind = "lib"`, `host = "hooks"`, `panic = "return"`, `stack = "1MiB"`) with a C host bridge and C ABI.
- **`Clef.Pdf`** — a low-allocation .NET writer library (`netstandard2.0`, `net8.0`, and `net10.0`).

Powers [clefpdf.org](https://clefpdf.org).

**Status: early-stage / experimental (0.x).**

> [!CAUTION]
> **Experimental Stave Compiler & Security Notice**
>
> The PDF engine, writer, and codecs in this repository are written in and compiled with **[Stave](https://github.com/stave-lang/stave)**, an **early-stage, pre-alpha** systems programming language and self-hosted compiler under active development (not designated for production use by its own project status).
>
> - **Compiler and engine risks:** Compiler, code-generation, borrow-checker/memory-safety soundness, and security bugs may be present in both the Stave compiler and the PDF/codec engine. Memory safety in Stave is an active engineering goal, not yet a formal proof or guarantee. Parsing, font, image, and PDF processing code can also contain vulnerabilities when given crafted inputs.
> - **Sandboxing required for untrusted inputs:** **Do not process untrusted PDFs, fonts, or images inside a privileged host process or multi-tenant server without OS or container isolation.** Run untrusted workloads in a dedicated sandboxed worker process or container with strict memory, CPU, filesystem, network, and wall-clock timeout limits.
> - **Guards are defense-in-depth only:** In-process panic-return boundaries, bounds checks, and stack exhaustion guards help reduce accidental crashes, but they are **not** a security sandbox against malicious inputs, resource-exhaustion attacks, C/native library bugs, or compiler soundness bugs.
> - **No warranty:** This software is provided **"AS IS"**, without warranty of any kind, under the [MIT License](LICENSE). See [SECURITY.md](SECURITY.md) for scope, hardening guidance, and private vulnerability reporting.

## Components

- **`packages/`, `cli/`**: Stave PDF 1.7 parser, renderer, crypto, fonts, and image codecs (`flate`, `fax`, `mq`, `jbig2`, `jpx`, `jpeg`, `png`, `font`, `crypto`, `pdf`) and CLI tools. Build and run natively on both `x86_64-linux` and `aarch64-linux` (Stave `0.1.0-alpha.2`).
- **`engine/`, `imaging/`**: Stave PDF writer and image-processing libraries compiled directly as a native Stave `kind = "lib"` object (`host = "hooks"`, `panic = "return"`, `stack = "1MiB"`) targeting `x86_64-linux-v2`.
- **`native/`**: `clef_writer` C host bridge (`native/src/clef_host.c`), C ABI wrappers, and HarfBuzz 7.3.0 integration linked with Zig for `linux-x64` and `linux-musl-x64`.
- **`src/Clef.Pdf/`, `samples/`, `tests/Clef.Pdf.Tests/`**: Managed .NET writer library (`netstandard2.0`, `net8.0`, and `net10.0`, with trimming, single-file, and Native AOT analyzers enabled on `net8.0` and `net10.0`) with minimal managed allocations per draw call.

## Supported platforms

| Target | Artifact / Runtime | Status |
|---|---|---|
| `linux-x64` | Native `libclef_writer.so` + `Clef.Pdf` (glibc, x86-64 with SSE4.2 + POPCNT, `x86_64-linux-v2`) | Available |
| `linux-musl-x64` | Native `libclef_writer.so` + `Clef.Pdf` (musl, x86-64 with SSE4.2 + POPCNT, `x86_64-linux-v2`) | Available |
| `linux-arm64`, `linux-musl-arm64` | Direct-Stave native library + `Clef.Pdf` (Stave `packages/` and `cli/` already run and pass tests natively on `aarch64-linux`) | Planned (once Stave adds `kind = "lib"` support) |
| `osx-arm64`, `osx-x64` | Direct-Stave native library + `Clef.Pdf` | Planned (once Stave adds support) |
| `win-x64`, `win-arm64` | Direct-Stave native library + `Clef.Pdf` | Planned (pending Stave support) |

CPUs running the current native Linux x64 builds must support **SSE4.2** and **POPCNT** (`x86_64-linux-v2`).

`.NET` target frameworks for `Clef.Pdf`: `net8.0` and `net10.0` (trimming and Native AOT compatible) and `netstandard2.0`.

## Building and testing

```sh
# Build the native Stave object and link libclef_writer.so (requires the pinned Stave compiler)
engine/build.sh x86_64-linux-v2
scripts/native/build.sh linux-x64 linux-musl-x64
scripts/native/check-x64.sh linux-x64 linux-musl-x64
scripts/native/test-linux.sh linux-x64 linux-musl-x64
packaging/test.sh

# Run Stave formatting, type checks, duplicate-code check, CLI smoke run, and unit tests
scripts/test-stave.sh
```

`engine/stave.lock` pins Stave `0.1.0-alpha.2` for both `x86_64-linux` and `aarch64-linux`. The build and test scripts automatically download and SHA-256-verify the matching compiler archive, running directly on Linux (`x86_64` or `aarch64`) and natively inside an ARM64 (or x86-64) Lima VM on macOS to cross-compile the deterministic `x86_64-linux-v2` engine object.

See [docs/ABI.md](docs/ABI.md), [docs/CORE-API.md](docs/CORE-API.md), and [native/README.md](native/README.md) for architecture and ABI details.

## Security

Please read [SECURITY.md](SECURITY.md) before processing untrusted documents, fonts, or images, and report suspected vulnerabilities privately via GitHub Private Vulnerability Reporting at `https://github.com/clefpdf/clef-pdf/security/advisories/new`.

## License

MIT — provided **"AS IS"**, without warranty of any kind. See [LICENSE](LICENSE) and [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for the license text and third-party notices (including the [Stave](https://github.com/stave-lang/stave) standard library and runtime, used under MIT, HarfBuzz 7.3.0, Unicode data, Liberation Fonts, and Zig runtime components).
