# Changelog

All notable changes to UsdWasmSharp are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Changed

- **Repository layout: the pxr oracle scripts moved to a top-level
  `oracle/` directory.** `tests/Suite/oracle.py`,
  `tests/Suite/asset_oracle.py`, and `tests/Imaging/make_instancing.py`
  now live in `oracle/` (the same layout as MtlxWasmSharp), and the
  test scripts invoke them from there. Their behavior is unchanged.

- `scripts/check-version-stamps.sh` is now the file-based C# program
  `scripts/check-version-stamps.cs` (run with `dotnet run`); the checks
  and output are unchanged, and Brotli sizes come from the BCL encoder
  instead of a brotli CLI / python3-brotli fallback.
- **Test helpers are file-based C# programs.** The Suite helpers
  `coverage.py` and `fetch_assets.py` were ported to
  .NET 10 file-based C# programs (`coverage.cs`, `fetch_assets.cs`;
  BCL only, no project file) with identical inputs and
  outputs, and `run_tests.sh` now invokes them via `dotnet run --file`.
  The pxr oracle scripts (`oracle.py`, `asset_oracle.py`) remain Python.
- **Tests run on xUnit v3.** The Suite, Verification, Imaging, and
  NugetConsumer test programs were ported from self-contained console
  runners to xUnit v3 test projects (`dotnet test`); check contents
  and counts are unchanged (Suite: 369 direct checks plus the pxr
  differential — 1,427 leaf comparisons in the reference run;
  Verification: 29 checks; Imaging: 88 checks; consumer proof:
  5 checks). The Suite's differential comparison, formerly the
  `compare.cs` helper, now runs in-process in the tests
  (`DifferentialCompare.cs`), with pxr's verify of the C#-authored
  exports as a second test project (`AuthoredVerify.csproj`); the
  oracle data generation itself stays outside the tests, in the pxr
  Python scripts. The Verification program's `--bench` mode is now
  the separate console project `tests/Verification.Bench`, and
  `tests/StageCachePerf` likewise remains a console program — both
  are measurement tools, not test suites.

## [0.3.1] - 2026-12-25

### Added

- **First release on NuGet.** The `UsdWasmSharp` and `UsdWasmSharp.Imaging`
  packages are published on nuget.org starting with this version. Each
  package bundles its WASM module in Brotli form; the first `Initialize()`
  extracts it and verifies its SHA-256, so a plain
  `dotnet add package UsdWasmSharp` is all it takes. The GitHub Release
  assets remain available as before, and the packages are pushed from the
  release workflow via NuGet Trusted Publishing.
- This changelog.

### Fixed

- **Lazy-mirror payload trap.** When a mirror manifest gated the initial
  mirror, payload dependencies below the first level could silently stay
  unresolved while `IsLoaded()` still reported success. Manifest use is now
  an explicit opt-in (`UsdOptions.UseDataDirectoryMirrorManifest`; the
  default remains a full mirror), the initial mirror reports whether a
  manifest was applied and how many files it mirrored
  (`InitialMirrorManifestApplied`, `InitialMirrorFileCount`), and the new
  `SyncDependencies(root)` (on `UsdRuntime`, `Usd`, and runtime leases)
  mirrors a file's full dependency closure on demand.

### Changed

- The WASM modules are unchanged from 0.3.0 (same OpenUSD 26.11.1 build).
- The README was rewritten in a shorter, English-only form.

## [0.3.0] - 2026-12-22

### Added

- `UsdOptions.HostFileAccess` (opt-in): a WASMFS HostFs backend binds the
  guest `/data` directory directly to host files, eliminating the data
  mirror. On the full Moana island scene this cuts peak RSS from about
  3.7 GiB to about 0.71 GiB (−81%), with checksums identical to native pxr.

### Changed

- The WASM linear-memory ceiling was raised from 2 GiB to 4 GiB. The full
  Moana island scene (3,277,024,210 bytes of USD files, 135,034 prims) now
  opens and traverses, with checksums identical to native pxr.

### Fixed

- Guest addresses at or above 2 GiB were sign-extended by the host's span
  accessor; all call sites now go through a single zero-extending accessor.

## [0.2.0] - 2026-12-21

### Added

- MaterialX support in both modules: the full MaterialX 1.39.5 standard
  library is embedded, so MaterialX-authored materials resolve in the core
  and imaging modules alike.
- `UsdOptions.MaterialXLibraryPaths`, a typed option for custom MaterialX
  libraries (which also work via `PXR_MTLX_PLUGIN_SEARCH_PATHS` or
  `xi:include`).

### Changed

- The fetch scripts now verify downloads against the `.sha256` asset
  published with each Release (previously against the copy committed under
  `native/`).

## [0.1.0] - 2026-12-21

### Added

- Initial public release. The real OpenUSD 26.11.1 compiled to a
  single-threaded WASI WebAssembly module, hosted in-process from C#/.NET
  via Wasmtime 51.0.2 — no Python required.
- Generated typed C# bindings: 181 classes, 8,850 of 9,335 methods
  (94.8%), 26 enums; verified against Pixar's pxr in a differential test
  suite (1,654 leaf comparisons, all matched).
- Optional imaging module (package `UsdWasmSharp.Imaging`) that extracts
  scene data for host-side rendering.
- `UsdRuntimePool` for multi-instance parallelism, lazy mirroring, a stage
  cache, codeless custom schemas, and a Godot C# sample.
- Distribution via GitHub Releases: brotli-compressed modules with
  `.sha256` assets and fetch scripts that verify downloads before
  installing.

[0.3.1]: https://github.com/apras/UsdWasmSharp/releases/tag/v0.3.1
[0.3.0]: https://github.com/apras/UsdWasmSharp/releases/tag/v0.3.0
[0.2.0]: https://github.com/apras/UsdWasmSharp/releases/tag/v0.2.0
[0.1.0]: https://github.com/apras/UsdWasmSharp/releases/tag/v0.1.0
