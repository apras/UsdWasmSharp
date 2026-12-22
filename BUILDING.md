# Building UsdWasmSharp from source

> Status: the steps
> below describe exactly what `scripts/build-module.sh` and
> `scripts/verify.sh` do, which in turn mirror the sequence that
> produced the baseline module. The scripts themselves have **not yet
> been run end-to-end from a clean checkout**, and the GitHub Actions
> workflow has never run (it only becomes real once pushed). Treat
> first-run failures as expected and file them as bugs against the
> scripts, not as "your machine is wrong".

UsdWasmSharp is a typed C# layer over a single WebAssembly module
containing OpenUSD v26.11.1, hosted via Wasmtime 51.0.2 on .NET 8.
There are two independent halves:

1. **The WASM module** (`native/usd_fullapi.wasm`, ~18.3 MB;
   ~2.43 MB brotli-compressed for distribution) — built on Linux
   with Emscripten. The result is platform-independent.
2. **The C# library + verification program** — builds and runs anywhere
   .NET 8 + Wasmtime run (Linux/Windows/macOS; only Linux x64 has
   actually been exercised so far — the CI matrix exists to change
   that, and until it is green, do not claim cross-platform support).

Most users never need half 1: obtain a released module (fetch it
with `scripts/fetch-module.sh`, which verifies it against the
`.sha256` asset published with the same release) and go straight
to "Verify". The committed `native/usd_fullapi.wasm.sha256` is the
local-build reference; release assets are rebuilt in CI from the
tagged tree and a rebuild may differ by a few KB, so do not expect
the released module to match the committed hash.

Design principle: the pipeline is assembled from standard, documented
mechanisms wherever one exists, and every remaining project-specific
part is enumerated with its reason. The full map — including the
proposals for retiring the special parts that are left — is in
[docs/standard-parts.md](docs/standard-parts.md).

## Version pins

| Component | Version | Notes |
|---|---|---|
| OpenUSD | v26.11.1 (git tag) | patched, see `patches/` |
| Emscripten | 7.0.5 | baseline was built with `latest`, which was 7.0.5; now pinned — do not float |
| Wasmtime (.NET) | 51.0.2 | `src/UsdWasmSharp/UsdWasmSharp.csproj` PackageReference |
| .NET | 8.0 | SDK to build, runtime to run |
| oneTBB | 2021.12.0 | downloaded by `build_usd.py`; one-line patch, see below |

Baseline module for comparison: **15,841,297 bytes**
(OpenUSD lib -O3 + shim -Oz relink; brotli-11: 2,169,369 bytes),
sha256 `306528add40eaabdcf3780134e5157b3d121f60c7be318c718bbb8da6a9b7386`,
12,868 generated exports (12,900 total incl. hand-written runtime/
batch/fast exports), WASI-only imports.
Size alternatives (measured): OpenUSD lib -Os + shim -Oz = 13.1 MB,
cold compile 14.9 s, attribute Get +11%; lib -Oz + shim -Oz =
11.5 MB, attribute Get +27%. Cold compile floors at ~15-16 s
regardless of module size, so first-run cache generation is the
mitigation either way. The default above keeps steady-state speed.

SIMD (current build, since 2026-12-20): the module is built with
`-msimd128` (OpenUSD libs via the patch's `compileFlags`, the shim at
link time). Current module: **15,900,369 bytes** (brotli-11:
2,175,025 bytes), sha256
`570b6a168f661ecf998a05e94131e3f7289806dd7bd4d6b2d2360f0ebf64c3b7`,
12,869 generated exports. The module now **requires a SIMD-capable
runtime**; Wasmtime enables WASM SIMD by default, so no host change
is needed. Measured effect vs the identical non-SIMD build
(interleaved A/B, median of 10 rounds, same machine): mesh-points
processing on the chess set -10%, authoring and museum
open+traverse -3%, bulk/traverse -1%, scalar micro-Get +2%, most
other workloads within noise. Correctness re-verified in full
(verification demo, 8 samples, full test suite incl. the 1,654-leaf
pxr differential -- all passing).

MaterialX (current build, since 2026-12-21): the module is built
with MaterialX support (`PXR_ENABLE_MATERIALX_SUPPORT=ON`, full
standard library embedded; see the patch notes in step 2/3 above).
Current module: **18,351,529 bytes** (brotli-11: 2,429,250 bytes),
sha256
`0551e6b13af0f189145d95794524710ce4cf5199abc68b00cfbc54aaaf9be9ea`
(relinked 2026-12-22 with the HostFs WASMFS backend for the
Route C experiment — see the HostFs section of docs/features.md;
the imaging module is unchanged).
The growth over the MaterialX-less module is about +2.43 MB raw
(+15.3%) and +0.25 MB brotli (+11.5%) by A/B measurement the
same day, about three quarters of it embedded standard-library
data, not code. `.mtlx` files now open through
usdMtlx; the generated C# surface is unchanged (no UsdMtlx
classes — the bindings are generated from the same headers as
before).

A rebuild is **not** guaranteed byte-identical (embedded paths and
similar may differ); equivalence is judged by size/export count and,
above all, the verification demo passing.

## Prerequisites

For the module build (Linux x64):

- git, Python 3, CMake, a C++ toolchain, curl — whatever
  `build_usd.py` needs on your distro. (Baseline machine: CMake
  4.5.2, Python 3.14.4. GitHub `ubuntu-24.04` runners are
  the intended CI environment but are unproven until CI runs.)
- ~3 GB free disk for emsdk (~1.7 GB) + OpenUSD checkout (~0.4 GB) +
  install prefix (~0.4 GB) + module/cache.
- Network access: emsdk, OpenUSD, and the dependencies `build_usd.py`
  downloads (oneTBB etc.) all come from the internet on a cold build.

For the C# side (any OS): .NET 8 SDK. Nothing else — no Python, no
Emscripten, no native OpenUSD. (`PYTHONHOME` and friends are a
pythonnet-facade concern and are irrelevant here; there is no Python
in the runtime path at all.)

## Build the module

```sh
bash scripts/build-module.sh
```

That single command, in order:

1. Clones emsdk into `.deps/emsdk` if needed, installs and activates
   Emscripten **7.0.5**, and refuses to continue if `emcc` reports a
   different version.
2. Clones OpenUSD **v26.11.1** (shallow) into `.deps/OpenUSD` if
   needed and applies `patches/openusd-v26.11.1-wasm.patch`
   idempotently (already-applied is fine; any other state is a hard
   error). The patch drops `-pthread` (single-threaded module: no
   shared memory, no JS `env.*` imports, hostable by Wasmtime/WASI),
   switches to native Wasm exceptions
   (`-fwasm-exceptions -sWASM_LEGACY_EXCEPTIONS=0 -sSUPPORT_LONGJMP=wasm`),
   adds a missing `<type_traits>` include, and enables MaterialX
   for the wasm target (upstream hard-blocks it; the patch builds
   MaterialX static with its render stack off — usdMtlx needs
   MaterialXCore + MaterialXFormat only).
3. Builds OpenUSD into `.deps/openusd-install` via
   `build_usd.py --build-target wasm --build-monolithic --materialx
   --no-examples --no-imaging --no-python --no-tools --no-tutorials`.
   **Skipped if `lib/libusd_m.a` already exists** in the install
   prefix (this is what makes CI caching work; see "Caching" below).
   oneTBB 2021.12.0 needs a one-line `<algorithm>` include fix in the
   sources `build_usd.py` downloads
   (`patches/onetbb-2021.12.0-concurrent-queue.patch`); the script
   applies it before the build if the file already exists, otherwise
   after a failed first attempt, then retries the build once.
   MaterialX 1.39.5 (downloaded by `build_usd.py`) needs the same
   treatment for its installed CMake package config, which requires
   X11 on UNIX even with the render stack off
   (`patches/materialx-1.39.5-config-x11-guard.patch`); the script
   patches both the extracted template and the installed config
   through the same apply/retry path.
4. Generates `native/shim/embedded_resources.h` from the install prefix's
   `lib/usd` + `plugin` trees (plugInfo/schema resources baked in as C
   arrays and written to WASMFS by `usd_init`; `--embed-file` would
   pull in a JS import). A generated copy is checked in so the shim
   can be inspected/linked against a prebuilt install prefix; the
   build script regenerates and overwrites it.
5. Links `native/shim/shim_runtime.cpp` + `native/shim_generated.cpp`
   against the whole-archive `libusd_m.a`, `libtbb.a`, and the
   MaterialX static libraries (`libMaterialX*.a` in a link group;
   the usdMtlx objects inside `libusd_m.a` reference them) with
   `-Oz -msimd128 -fwasm-exceptions -sWASM_LEGACY_EXCEPTIONS=0
   -sSUPPORT_LONGJMP=wasm --use-port=zlib -sSTANDALONE_WASM=1
   -sWASMFS=1 --no-entry -sALLOW_MEMORY_GROWTH=1
   -sMAXIMUM_MEMORY=4294967296 -sSTACK_SIZE=8388608`, the
   hand-written export list, and
   `-Wl,--wrap,mmap -Wl,--wrap,munmap -Wl,--wrap,mprotect`.
   The wrap flags are **required**: they interpose the large
   `PROT_NONE` virtual-memory reservations of the SdfPath node pools
   (256 MiB + 320 MiB) onto capped backing (default 32 MiB per
   reservation, `UsdRuntime.SetVirtualMemoryReserveCap`). Without
   them the module still runs, but the reservations become fully
   resident and RSS returns to ~710 MB instead of ~118 MiB
   (open_big). The generated exports
   ~12.9k generated `usdgen_*` exports are kept via
   `EMSCRIPTEN_KEEPALIVE`).
   At init, the shim also sets two upstream runtime switches:
   PXR_WORK_THREAD_LIMIT=1 (single-threaded TBB) and
   USDC_USE_PREAD=1 (crate files are read with pread instead of
   mmap -- WASMFS emulates mmap as a full copy into linear memory,
   which would waste one file-size of the 4 GiB address space per
   opened crate). The imaging shim hdx_init sets the same two
   switches.
6. Prints the module size, its sha256 (also written to
   `<out>.sha256`), and the generated-export count.

Expected times: OpenUSD build ~6.5 min on the development machine, roughly
**20–40 min on a 4-core CI runner** (estimate, not yet measured);
final link ~72 s (peak ~2.9 GB RAM); everything else is seconds. A warm rebuild (install
prefix cached) is just steps 4–6, ~1.5 min.

Useful overrides (environment variables): `EMSDK_DIR`, `OPENUSD_DIR`,
`INSTALL_DIR`, `OUT`, `JOBS`, `FORCE_OPENUSD_BUILD=1`. See the header
comment in the script for the full list. Changing
`EMSDK_VERSION`/`OPENUSD_VERSION` is a deliberate act: a new OpenUSD
version also needs a reviewed `patches/openusd-<version>-wasm.patch`
(the script errors out without one) and regenerated bindings.

### Checked-in generated sources (important design choice)

`src/UsdWasmSharp/Generated/Generated.cs`,
`native/shim_generated.cpp`, and `native/umbrella.h` are **checked
into the repo and used as-is**.
Regenerating them (`scripts/generate-bindings.sh`, or
`REGENERATE=1 bash scripts/build-module.sh`) is maintainer-only: the
generator discovers the target class set by importing native `pxr`
Python modules and parses headers with libclang, assuming Linux
libstdc++ paths. Requiring that for every module rebuild would make
the build depend on a full native OpenUSD Python install for no
benefit — the generated sources only change when OpenUSD or the
generator changes, and then they change as a reviewed diff.
`generate-bindings.sh` documents its exact prerequisites
(`GEN_PYTHON` with `clang` + `pxr`, `USD_INC`/`TBB_INC`, `CLANG_INC`).

## Verify

```sh
bash scripts/verify.sh
```

Builds `tests/Verification/Verification.csproj` (which references the
C# library) and runs the verification program twice against
`native/usd_fullapi.wasm` + `tests/Verification/data/`:
first cold (Wasmtime compiles the module, ~16.5 s, and writes a
serialized-module cache), then again from that cache (~0.1 s load)
with benchmarks. The program checks, through the generated API only:
reading `test.usdc` (traverse, `UsdGeomCube` size 2,
`UsdGeomSphere` radius 1, Sdf layer APIs), an in-memory write
round-trip with USDA export, the `big_test.usdc` checksum
(2002 prims, 2000 cubes, size/score/points sums), and zero live
handles after disposal. Any `FAIL` line means a non-zero exit.

Overrides: `WASM`, `DATA_DIR`, `CACHE_FILE`, `CONFIG`, and
`VERIFY_MODE=cached-only` (single run reusing `$CACHE_FILE`; CI uses
this with `actions/cache`). The `.cwasm` cache is ~61 MB and is
Wasmtime-version- and CPU-dependent — never share it across machines
or OSes; a stale/foreign cache falls back to a cold compile.

Beyond this smoke check, `tests/Suite/run_tests.sh` runs the full
suite (differential vs Python pxr, error paths, fuzz-lite, OSS
assets; needs `pip install usd-core`), and
`samples/run_samples.sh` runs the self-checking samples. Even so,
this is **not** an exhaustive test of the 8,850 generated methods
(static method-pair coverage estimate 2.19%). Say so wherever
coverage is mentioned.

## Imaging module (optional)

`scripts/build-imaging-module.sh` builds the separate imaging module
`native/usd_imaging.wasm` (16,762,832 bytes; brotli-11: 2,614,059 bytes). The core module and its
build are untouched. Differences from the core build:

- `build_usd.py` refuses imaging for the wasm target, so the script
  configures OpenUSD directly with CMake: imaging ON, GL/Metal/Vulkan
  OFF, tools/examples/tutorials/tests OFF, monolithic. It uses a
  separate checkout/install tree (`.deps/OpenUSD-imaging`,
  `.deps/openusd-imaging-install`) so the core tree is never mutated.
- MaterialX is ON (`-DPXR_ENABLE_MATERIALX_SUPPORT=ON`, since
  2026-12-21): the monolith gains usdMtlx + hdMtlx and the link
  adds `libMaterialXCore.a` / `libMaterialXFormat.a` from the
  core install prefix. hdSt is not built (GPU support OFF), so
  no MaterialX shader-generation stack is included.
- Extra patches: `patches/openusd-v26.11.1-wasm-imaging.patch`
  (hgi: no platform GL context — return nullptr instead of `#error`)
  and `patches/opensubdiv-3.6.1-wasm.patch` (missing `<cstdlib>`).
  OpenSubdiv 3.6.1 is downloaded and built by the script.
- The native side is `native/imaging/hdx_shim.cpp` (UsdImagingDelegate
  + HdRenderIndex + a hand-written capture delegate) plus generated
  resources from `tools/gen_resources.py` (usd + usdImaging +
  usdShaders + sdr trees; `libusdShaders.a` and `libsdrGlslfx.a` are
  whole-archived so material networks populate).
- The module imports **WASI only**. Two `env.*` imports the spike had
  to stub on the host (`emscripten_force_exit`,
  `emscripten_notify_memory_growth`) are now defined inside the guest
  at the bottom of `hdx_shim.cpp` — see the comment there for why
  both definitions are semantically safe.
- Distribution mirrors the core: the binary is not in git;
  `native/usd_imaging.wasm.sha256` is (as the local-build
  reference), and `scripts/fetch-imaging-module.sh` / `.ps1`
  fetch the release asset and verify it against the `.sha256`
  asset published with the same release.
- Tests: `tests/Imaging/run_imaging_tests.sh` (extraction vs pxr
  ground truth: scene suite, Teapot, an instancing fixture, explicit
  unsupported reporting, error path). Sample:
  `samples/run_imaging_sample.sh` (RenderPreview: extract + CPU
  rasterize to PNG on the host).

The imaging module has **not** been built from a clean checkout
either; the script mirrors the verified spike sequence.

## Generator Python quality gates

The generator toolchain (`tools/*.py`) is held to a checked-in quality
bar: Google-style docstrings and full type annotations on every
function, enforced by ruff and mypy, plus complexity ratchets (xenon
for cyclomatic complexity, complexipy for cognitive complexity) whose
thresholds live in `tools/pyproject.toml` and `tools/run_quality.sh`.
The thresholds are the worst values measured after the 2026-12-20
cleanup -- a ratchet: no function may become more complex than the
current worst without a deliberate threshold change. Run everything
with:

    tools/run_quality.sh

Unit tests for the generator's pure logic (model transforms, traits
finalization, emitter fragments, oracle comparison helpers) live in
`tools/tests/`; they need the `clang`/`libclang` Python packages but
no OpenUSD build, and they also run as the `python-quality` CI job.

## CI

`.github/workflows/ci.yml` (untested until pushed):

- **build-module** (ubuntu-24.04): runs `scripts/build-module.sh`
  with exact-match `actions/cache` entries for the emsdk tree and the
  OpenUSD install-prefix subset, keyed on the pinned versions and the
  hash of `patches/**`. Uploads `usd_fullapi.wasm` + `.sha256` as an
  artifact. `workflow_dispatch` accepts a `bust_cache` string to
  force a cold rebuild.
- **verify** (ubuntu-24.04 / windows-2022 / macos-14): downloads that
  artifact, sets up .NET 8, restores a per-OS `.cwasm` cache keyed on
  the module hash + Wasmtime version, and runs
  `VERIFY_MODE=cached-only bash scripts/verify.sh`.

## Troubleshooting

- **`emcc is not 7.0.5`** — an existing `.deps/emsdk` has a different
  version activated. The script installs/activates the pin itself, so
  this means something overrode it; delete `.deps/emsdk` or fix
  `EMSDK_VERSION` deliberately.
- **Patch neither applies nor is already applied** — the OpenUSD
  checkout is dirty or the wrong version. Delete `.deps/OpenUSD` and
  rerun; don't hand-edit around it.
- **Module didn't change after a patch/version change** — the install
  prefix cache: `build-module.sh` skips the OpenUSD build when
  `libusd_m.a` exists and cannot tell what it was built from. Locally,
  delete `.deps/openusd-install` or set `FORCE_OPENUSD_BUILD=1`. In
  CI, the cache key includes `hashFiles('patches/**')` and both
  pinned versions, so a patch/version change misses automatically;
  use the `bust_cache` dispatch input for anything else (e.g. a
  runner-image change you suspect). There are deliberately no
  `restore-keys` fallbacks — a partial/stale prefix is worse than a
  slow build.
- **oneTBB compile error mentioning `std::equal` / `<algorithm>`** —
  the downloaded oneTBB sources weren't patched. The script retries
  once automatically; if you still see it, check
  `.deps/openusd-install/src/oneTBB-*/include/oneapi/tbb/concurrent_queue.h`
  and compare with `patches/onetbb-2021.12.0-concurrent-queue.patch`.
- **OpenUSD configure error mentioning X11 /
  `MaterialXConfig.cmake`** — the downloaded MaterialX sources or
  the installed package config weren't patched. The script retries
  once automatically; if you still see it, check
  `.deps/openusd-install/src/MaterialX-*/cmake/modules/MaterialXConfig.cmake.in`
  and `.deps/openusd-install/lib/cmake/MaterialX/MaterialXConfig.cmake`
  against `patches/materialx-1.39.5-config-x11-guard.patch`.
- **Cold start takes ~16 s every run** — the `.cwasm` cache isn't
  being reused (different path, read-only location, or Wasmtime
  version changed). That's expected behaviour after a Wasmtime bump;
  the first run repopulates it.
- **Windows/macOS verify failures** — currently uncharted territory:
  this code has only ever run on Linux x64. Likely suspects are
  Wasmtime native assets per RID, path separators in `DATA_DIR`, and
  Git Bash vs. native paths in `verify.sh`. Capture the full log in
  the issue.

## What is / isn't verified

Verified (baseline, Linux x64): the exact flag/patch sequence above
produces a working 18.3 MB module; the demo passes cold and cached;
coverage 181 classes, 8,850/9,335 methods (94.8%), 12,868 generated
exports.

Not verified: these scripts end-to-end from a clean checkout; the CI
workflow at all; Windows/macOS execution; byte-identical rebuilds;
any OpenUSD/Emscripten/Wasmtime version other than the pins above;
behaviour under concurrent use (all calls are serialized through one
gate — single-threaded by design).
