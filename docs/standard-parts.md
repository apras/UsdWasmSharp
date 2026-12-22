# How UsdWasmSharp is built: the standard-parts map

Design principle: **this project is assembled from standard, documented
mechanisms wherever one exists.** Project-specific code is kept to an
explicit, enumerated minimum, and every remaining special part is listed
below with the reason it exists and the condition under which it can be
retired. If you find a special part that is not in this document, that
is a bug in this document.

## The pipeline, in standard parts

| Stage | Mechanism used | What kind of standard it is |
|---|---|---|
| OpenUSD build | `build_usd.py --build-target wasm --build-monolithic` | OpenUSD's official WASM build target (upstream since v26.03) |
| C++ exception model | `-fwasm-exceptions -sWASM_LEGACY_EXCEPTIONS=0 -sSUPPORT_LONGJMP=wasm` | The standardized WebAssembly exception-handling proposal, via Emscripten's standard option for it |
| SIMD | `-msimd128` | The standardized WebAssembly SIMD feature; Wasmtime enables it by default |
| Header parsing (generator) | ClangSharp / libclang AST (pinned 23.1.5), JSON model, unchanged Python emitters | The mainstream libclang-based binding-generation approach (CppSharp / CsWin32 lineage) |
| Trait verification | `tools/oracle_check.py`: generator traits compared against a g++ `std::is_*` oracle, plus an oracle-substituted regeneration that must be byte-identical | The C++ language standard itself, checked by a conforming compiler |
| Target class discovery | Importing the official `pxr` Python modules and enumerating the exposed classes | OpenUSD's own Python surface (the same enumeration upstream tooling uses) |
| Thread limit | `tbb::global_control(max_allowed_parallelism, 1)` and `PXR_WORK_THREAD_LIMIT=1` | oneTBB's official control API; OpenUSD's official `TfEnvSetting` |
| Crate file reads | `USDC_USE_PREAD=1`, set in the shim's init | Upstream OpenUSD's own `TfGetenvBool` switch in `CrateFile::Open` — not a fork |
| Plugin / schema registration | `PlugRegistry` API; user codeless schemas via `PXR_PLUGINPATH_NAME` passed through the WASI environment | OpenUSD's official plugin mechanism; Wasmtime's official `WithEnvironmentVariable` host API |
| File access | WASI preview 1 preopens; WASMFS inside the guest; the shim's mirror/open paths call WASI syscalls directly (special part 10) | The standard WASI filesystem surface; Emscripten's standard filesystem |
| Static registration | `-Wl,--whole-archive` on the monolithic archive | Standard linker practice for archives whose registrars (TfType / PlugRegistry) must not be dropped |
| Host runtime | Wasmtime official NuGet package, its serialized-module (precompile) cache | The runtime vendor's supported .NET API |
| Guest/host value passing | Project wire format — see the Canonical ABI mapping below | Design mirrors the WebAssembly Component Model's Canonical ABI |

## The wire format vs. the Canonical ABI

The one designed-from-scratch piece is the tagged value encoding
between the generated shim and the C# runtime. It is not the Component
Model ABI (the guest is an Emscripten core module, not a component),
but its design deliberately mirrors the Canonical ABI's conventions, so
the concepts transfer one-to-one:

| This project | Canonical ABI equivalent |
|---|---|
| 1-byte tag per value | `variant` discriminant |
| Handle = int32 id into a kind-tagged table, monotonic, never reused | `resource` handle into the component's handle table |
| Length-prefixed UTF-8 | `string` (pointer + length, UTF-8) |
| Typed arrays copied in bulk | `list<T>` flat layout |
| Enum values passed as int32 | Enum discriminant |

Differences: values are streamed (a call's arguments and results are a
sequence of tagged values rather than a per-signature flattened
layout), and there are no `async` / `stream` / `future` types. If the
Component Model hosting surface for .NET matures, this mapping is the
migration path; until then the format stays, documented here as an
inherent special part.

## Remaining special parts (enumerated, with reasons)

### Patches to upstream sources (`patches/`)

1. **WASM flags** (`openusd-v26.11.1-wasm.patch`, build_usd.py +
   ProjectDefaults.cmake): drops `-pthread` and switches the exception
   model. Upstream hard-codes browser-oriented flags with no override
   knob — verified against upstream `dev` on 2026-12-20: still
   hard-coded. Needed so the module has no JS `env.*` imports and can
   be hosted by Wasmtime/WASI at all.
2. **`pxr/base/trace/event.h`: add `<type_traits>`** — a missing
   include (IWYU) exposed by the newer libc++; `std::aligned_storage`
   is used without it. Still absent in upstream `dev` (2026-12-20).
3. **oneTBB `concurrent_queue.h`: add `<algorithm>`** — same class of
   missing include; build_usd.py pins oneTBB 2021.12.0 for this
   OpenUSD version. Applied from the shipped patch file
   (`patches/onetbb-2021.12.0-concurrent-queue.patch`); build-module.sh
   used to insert the same line with an inline sed — the two were
   verified byte-identical and the sed was retired so the patch file
   is the single source of truth.
4. **OpenSubdiv `bfr/tessellation.cpp`: add `<cstdlib>`** (imaging
   only) — missing include for `std::abs`. Upstream OpenSubdiv 3.8.0
   carries an explicit `<cstdlib>` include for this, so this patch
   dies with an OpenSubdiv bump to ≥ 3.8.0.
5. **`pxr/imaging/hgi/hgi.cpp`: no `#error` on unknown platform**
   (imaging only) — upstream has no Emscripten platform branch; with
   every GPU backend disabled there is no platform Hgi to return.

### Build shape

6. **Imaging module builds via direct CMake** (`scripts/build-imaging-module.sh`):
   build_usd.py refuses the imaging build for the WASM target
   upstream, so the imaging module drives the same CMake build
   directly. Inherent until upstream allows it.
7. **Embedded plugInfo/schema resources as generated C arrays**
   (`tools/gen_resources.py`): `--embed-file` relies on JS glue that a
   standalone WASM module does not have; baking the resources in as
   arrays keeps the module's imports WASI-only and self-contained.

### Guest runtime (shim)

8. **/data mirror + `usd_sync_data`** — WASMFS cannot import WASI
   preopens into its namespace (an upstream WASMFS design property,
   verified on emsdk 7.0.5), so the shim mirrors the preopened
   directory into WASMFS at init and writes changes back. Retiring
   this needs a custom WASMFS WASI backend (studied as "Route C" in
   the project records); it is a proposal, not current work.
   The mirror also has a lazy form (same mechanism, not a separate
   part): the init copy can be gated to a manifest
   (`_mirror_init.txt` in the preopen root — honored only when
   `UsdOptions.UseDataDirectoryMirrorManifest` opts in, since an
   automatically applied manifest silently under-resolved
   payload trees; without the opt-in the C# side composes the
   full file list into the env var instead, which the shim
   prioritizes over the file — or the
   `USD_WASM_SHARP_MIRROR_INIT` guest env var composed from
   `UsdOptions.InitialMirrorFiles`), and files can be copied in
   mid-session through the `usd_mirror_file` / `usd_mirror_dir`
   exports, which reuse the init mirror's copy path (including
   ftruncate pre-sizing and manifest registration, so write-back
   covers copied-in files too). The dependency-closure walk
   behind `UsdRuntime.SyncDependencies` is likewise composed
   from standard parts: `SyncFile` plus the generated
   `SdfLayer.GetExternalReferences`, orchestrated host-side.
9. **Virtual-memory reserve cap via `-Wl,--wrap,mmap/munmap/mprotect`**
   — `--wrap` is a standard GNU ld feature; the *policy* is
   project-specific: SdfPath node pools reserve hundreds of MiB of
   virtual memory that Emscripten's allocator materializes, and no
   standard Emscripten/WASMFS setting caps it. Without the wrap the
   module's RSS returns to ~710 MiB (measured). Host-side control:
   `UsdRuntime.SetVirtualMemoryReserveCap` / `usd_mem_set_reserve_cap`.

10. **Direct raw WASI calls in the shim** (`RAW_WASI` declarations in
    `native/shim/shim_runtime.cpp`): the /data mirror and
    `usd_stage_open_wasi` talk to the preopen (fd 3) through
    hand-declared `wasi_snapshot_preview1` imports (`path_open`,
    `fd_read`, `fd_readdir`, `fd_filestat_get`, ...) instead of the
    libc/WASMFS path -- the mirror has to read the host directory
    before WASMFS contains anything, and OpenWasi reads a file without
    copying it into WASMFS first. The calls use the standard WASI ABI
    types from `<wasi/api.h>`; what is project-specific is declaring
    and calling the syscalls directly rather than through a libc
    surface.
11. **In-guest stubs for two Emscripten runtime functions**
    (`emscripten_notify_memory_growth` and `emscripten_force_exit`,
    defined in both shims): parts of the monolithic archive reference
    these `env.*` functions; defining them inside the guest (a no-op,
    and a trap / `_Exit` respectively -- both are reached only on
    memory-growth notification and fatal-error paths) keeps the
    module's imports WASI-only, the same goal as item 7's embedded
    resources.
12. **Stage-cache open exports** (`usd_stage_cache_open` /
    `usd_stage_cache_open_wasi` / `usd_stage_cache_open_buffer` in
    `native/shim/shim_runtime.cpp`): the cache itself is the
    generated `UsdStageCache` binding -- a standard generated part.
    What cannot be generated is binding it to an open:
    `UsdStageCacheContext` is a scoped, non-copyable RAII object, so
    the generator (which binds copyable/storable types) has no
    binding for it, and a generated cache could never be populated
    by an open. The three hand-written exports hold a context bound
    to the caller's cache for the duration of one `UsdStage::Open`
    call and otherwise reuse the standard open paths (the /data
    mirror of item 8, the raw-WASI read of item 10, the
    content-addressed /tmp staging of `usd_stage_open_buffer`).
    Retiring this needs the generator to grow a scoped-RAII binding
    form, or upstream to offer a cache parameter on
    `UsdStage::Open` itself.

### Generator

13. **Storage-policy derivation by header scan**
    (`determine_storage()` in `tools/gen_fullapi.py`): whether a class
    is stored as itself, `XxxHandle`, or `XxxRefPtr` is decided by
    scanning the headers for the `SDF_DECLARE_HANDLES` /
    `TF_DECLARE_REF_PTRS` macro declarations and related typedefs.
    The macros *are* the declarations — the scan reads the same source
    of truth the compiler does — but it is text-based because the
    ClangSharp model currently carries class records only, not the
    alias records the macros expand to. Proposal: extend the
    extractor to emit alias/typedef records and derive storage from
    the model. Trigger: the next generator rework or OpenUSD-version
    regeneration.
14. **Legacy cindex front-end** (`GEN_FRONTEND=cindex`): retained
    only as a rollback path. It is the last home of the generator's
    heuristic parts — the recursive `class_traits()` judgement, the
    non-copyable member token list, and the text-based
    default-argument check. The default ClangSharp front-end uses
    first-class AST facts (`IsAbstract`, `IsDeleted`,
    `ParmVarDecl.HasDefaultArg`) and its traits are gated by the g++
    oracle. Proposal: retire the cindex path (and the heuristics with
    it). Trigger: the ClangSharp path proven over one release cycle,
    including a first green CI run.
15. **`finalize_traits()`**: aligns stored traits with `std::is_*`
    semantics (an abstract class is neither copy- nor
    default-constructible). A language rule, not a heuristic;
    oracle-verified output-neutral. Listed for completeness.

### Host runtime

16. **`malloc_trim` after initialization** (Linux/glibc only, no-op
    elsewhere): returns the host allocator's arena slack to the OS
    after the first compile. A measured memory optimization in the
    host, not part of the module pipeline; kept because it is
    contained, guarded, and documented at the call site.

## Proposals (not done; each has a trigger)

| Proposal | Trigger |
|---|---|
| Retire the cindex front-end and its heuristics | ClangSharp path proven over one release cycle + first green CI |
| Drop the OpenSubdiv `<cstdlib>` patch | OpenSubdiv bump to ≥ 3.8.0 in the imaging build |
| Drop the `<type_traits>` / `<algorithm>` include patches | An OpenUSD bump whose tree builds without them — test at every version bump (build with the patch removed; the build scripts already fail loudly if a version's patch file is missing) |
| Drop the WASM flags patch | Upstream build_usd.py / ProjectDefaults gains a knob for the exception model and threading, or accepts a PR adding one |
| Derive storage policy from the ClangSharp model | Extractor extended to emit alias/typedef records |
| Remove the /data mirror | The beyond-2GiB work is reopened and the custom WASMFS backend (Route C) is built |
| Rename the legacy `(usd-wasm-spike)` comment tags inside the core patch | First green CI run (as noted in the patch file itself) |
