# Security Policy

## Support status

`clef-pdf`, `clef_writer`, and the `Clef.Pdf` NuGet package are **early-stage / experimental (0.x)** software. There is no long-term support branch, backport guarantee, or response-time SLA. Fixes are provided on a best-effort basis, and all components are distributed **"AS IS"**, without warranty of any kind, under the [MIT License](LICENSE).

## Experimental Stave compiler & engine risk notice

The PDF parser, renderer, writer, and image/font codecs in this repository are written in and compiled with **[Stave](https://github.com/stave-lang/stave)**, an **early-stage, pre-alpha** systems programming language and self-hosted compiler under active development.

Because of this stage of development, the following risks are realistic and should be factored into any threat model:

- **Compiler and borrow-checker soundness bugs:** Stave's borrow checker, code generator, and optimizer are young; memory safety is an engineering goal rather than a proven guarantee, and soundness bugs in compiler-generated code are possible.
- **Unchecked runtime and native boundaries:** Low-level `unsafe` code in the Stave standard library/runtime and C host code (`native/src/clef_host.c`) are reviewed manually rather than continuously verified under a dynamic memory/borrow checker. Third-party native code compiled into `clef_writer` (such as HarfBuzz 7.3.0) carries its own native-memory vulnerability surface.
- **PDF, font, and image parsing bugs:** Complex binary formats (PDF 1.7, compressed streams, fonts, JPEG, PNG, WebP, GIF, BMP, JBIG2, JPEG 2000, CCITT Fax) are historically frequent targets for parser bugs, integer/logic flaws, and resource-exhaustion attacks.
- **Out-of-memory and resource limits:** Handling of memory exhaustion and pathological inputs (such as decompression bombs, deeply nested PDF object graphs, or huge glyph/image dimensions) has practical limits and can terminate the process or exhaust host memory.

## What in-process guards do — and do not — protect against

The native library `clef_writer` is compiled directly as a Stave `kind = "lib"` object with `host = "hooks"`, `panic = "return"`, and `stack = "1MiB"`. It uses explicit bounds checks, panic-return boundaries, and runtime stack-depth exhaustion guards instead of guard-page signal handlers.

- **What these guards help with:** They catch many out-of-bounds accesses, checked panics, and deep call/recursion exhaustion inside `clef_writer`, converting them into error returns (and managed exceptions in `Clef.Pdf`) to reduce accidental crashes in the calling process.
- **What these guards do NOT protect against:** They are **not** a security sandbox. They do **not** guarantee containment of malicious inputs, memory corruption from pre-alpha compiler/borrow-checker soundness bugs, defects in `unsafe` runtime code or C/native dependencies (including HarfBuzz 7.3.0 and `clef_host.c`), CPU/memory denial-of-service, or unintended process termination.

## Hardening checklist for untrusted inputs

When processing untrusted PDFs, fonts, or images (for example on a server or CI worker):

- [ ] **Isolate execution out-of-process:** Do not invoke `clef_writer` or `Clef.Pdf` directly inside a privileged service, database host, or multi-tenant web process. Spawn a dedicated, short-lived worker process or container per job or tenant.
- [ ] **Enforce strict resource limits:** Cap virtual/resident memory (cgroups/`RLIMIT_AS`), CPU time, wall-clock execution timeout, output file size, and input byte/page/pixel limits (for example `PdfImageOptions.MaxPixels`).
- [ ] **Drop privileges and restrict access:** Run workers as an unprivileged user with no outbound network access, a minimal read-only root filesystem, and a private scratch directory (or no filesystem access at all). Use OS isolation primitives such as seccomp, namespaces, or microVMs where available.
- [ ] **Validate callers' inputs and outputs:** Reject oversized or unexpected input types before passing them to the engine, and treat generated PDFs/PNGs and embedded links as untrusted output when displaying them in downstream apps or browsers.
- [ ] **Keep builds current:** Rebuild regularly as both `clef-pdf` and [Stave](https://github.com/stave-lang/stave) fix compiler, soundness, and parser bugs.

## Reporting a vulnerability

Please do **not** open public GitHub issues, pull requests, or discussions for suspected security vulnerabilities.

- **Vulnerabilities in `clef-pdf`, `clef_writer`, or `Clef.Pdf`:** Report privately via GitHub Private Vulnerability Reporting at `https://github.com/clefpdf/clef-pdf/security/advisories/new`.
- **Vulnerabilities in the Stave compiler, standard library, or runtime itself:** Report privately to the Stave project at `https://github.com/stave-lang/stave` following its security reporting guidance.

Helpful details for a report include:

- Affected component (`clef_writer`, `Clef.Pdf`, or a specific codec package), commit hash or package version, and target platform (`linux-x64` or `linux-musl-x64`).
- Minimal reproducing input or code snippet (attached via the private advisory only).
- Observed behavior (panic/trap, crash, memory safety violation, hang, unexpected output) and impact assessment.

Response times and fixes are best-effort for this experimental project; please allow reasonable time for triage before any public disclosure.

## Warranty disclaimer

All software in this repository is provided **"AS IS"**, without warranty of any kind, express or implied, as stated in [LICENSE](LICENSE).
