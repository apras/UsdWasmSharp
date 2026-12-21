# Releasing UsdWasmSharp

Distribution form (decided 2026-12-19): **GitHub public repo for
sources + GitHub Releases for the module binary**. The `.wasm` is
never committed to git history (`.gitignore` excludes
`native/usd_fullapi.wasm`); each release attaches the
brotli-compressed module with its sha256. NuGet packaging is
deferred until after initial feedback. The first-run compile +
per-user cache is the confirmed default (see README).

## Repository description and topics (set at creation)

When creating the GitHub repository, set:

- **Description:** OpenUSD for C# / .NET, powered by WebAssembly — generated typed bindings (94.8% API coverage), no Python required
- **Topics:** `csharp`, `dotnet`, `openusd`, `usd`, `webassembly`, `wasmtime`, `3d`, `scene-description`

## Version correspondence

| UsdWasmSharp | OpenUSD | Wasmtime (.NET) | Emscripten | .NET |
|---|---|---|---|---|
| 0.1.0 | 26.11.1 | 51.0.2 | 7.0.5 | 8.0 / 10.0 |

A new OpenUSD version means a new minor version here, regenerated
bindings (`scripts/generate-bindings.sh`), a reviewed patch under
`patches/`, and an updated row above and in README.

## Version stamp set

Version and size figures are recorded in more places than the
version table. This is the complete set: when any source of truth
changes (a version bump, a module rebuild), **every** row below
must be updated, and `bash scripts/check-version-stamps.sh` must
pass. (Added after a 2026-12-20 audit found the set itself had
never been enumerated, and several stamps had silently gone stale.)

Sources of truth:

- **Wasmtime version** — `src/UsdWasmSharp/UsdWasmSharp.csproj`
  (Wasmtime `PackageReference`)
- **Library version / target frameworks** — same csproj
  (`<Version>`, `<TargetFrameworks>`)
- **Module sizes and hashes** — the module files themselves
  (`native/usd_fullapi.wasm`, `native/usd_imaging.wasm`) and the
  committed `native/*.wasm.sha256` files

| # | Location | Stamp |
|---|---|---|
| 1 | `src/UsdWasmSharp/UsdWasmSharp.csproj` | Wasmtime pin (source of truth), `<Version>`, `<TargetFrameworks>` |
| 2 | `src/UsdWasmSharp.Imaging/UsdWasmSharp.Imaging.csproj` | Wasmtime pin (must equal #1) |
| 3 | `.github/workflows/ci.yml` | `WASMTIME_VERSION` env + header comment |
| 4 | `README.md` | バージョン対応 table (Wasmtime, .NET); 基準モジュール size; Imaging section size + brotli; brotli approximations (約2.17MB / ~2.17 MB) |
| 5 | `BUILDING.md` | Intro line + pinned-versions table (Wasmtime); Imaging module section (size + brotli); intro brotli approximation |
| 6 | `docs/RELEASING.md` | Version correspondence table (all five columns) |
| 7 | `docs/third-party-inventory.md` | Wasmtime mentions (3 places, incl. the csproj path reference) |
| 8 | `NOTICE` | Wasmtime version, runtime-dependency section |
| 9 | `scripts/fetch-module.sh` / `.ps1`, `scripts/fetch-imaging-module.sh` / `.ps1` | Default release version (`v<Version>`) |
| 10 | `native/usd_fullapi.wasm.sha256`, `native/usd_imaging.wasm.sha256` | Recorded module hashes (written by the build scripts) |
| 11 | `samples-godot/README.md` | Wasmtime version required for the Android path (functional requirement, not just a pin) |

Not stamps — do **not** "fix" these when versions move:

- Dated build records in `BUILDING.md` (the baseline and SIMD
  build entries, with their own sizes and hashes): history.
- The 0.1.0 example figures in the release steps above: history.
- `samples-godot/README.md`'s note that the previous Wasmtime
  release aborted during initialization on Android: a fact
  about that version.
- The Wasmtime **CLI** version in `docs/third-party-inventory.md`:
  a separate spike tool, not the NuGet pin.

## Public API baseline

The public API surface of both library projects is recorded in
`PublicAPI.Shipped.txt` / `PublicAPI.Unshipped.txt` next to each
csproj and enforced at build time by
Microsoft.CodeAnalysis.PublicApiAnalyzers: an API addition or
removal that is not reflected in those files fails the build
(RS0016/RS0017 are errors via `<WarningsAsErrors>` in the csproj
files). This is the mechanical half of the API promises in
README's Development section — the promise list says what we
intend to keep stable; the baseline makes an accidental break
loud instead of silent.

Nothing has been released yet, so the entire current surface
(core: 13,605 entries; Imaging: 192) sits in
`PublicAPI.Unshipped.txt` and the Shipped files are empty.
**At the first release**, move each Unshipped file's contents
into its Shipped file (keep the `#nullable enable` first line);
from then on, new APIs go to Unshipped and are promoted at each
release. Intentional API changes update the baseline files in
the same commit as the code change — that diff *is* the API
review.

## Cutting a release

1. **Build the module** from a clean checkout:
   `bash scripts/build-module.sh`
   (OpenUSD lib -O3 + shim -Oz; see BUILDING.md. A rebuild is not
   guaranteed byte-identical to the previous release module — that
   is expected; record the new hash.)
2. **Verify**: `bash scripts/verify.sh` (first run with no cache + later cached runs),
   `bash samples/run_samples.sh`, and the test suite
   (`bash tests/Suite/run_tests.sh`, needs a Python with pxr;
   `SKIP_ASSETS=1` skips the OSS-asset downloads). All checks
   must PASS, live handles 0.
3. **Update the recorded hash**: `scripts/build-module.sh` writes
   `native/usd_fullapi.wasm.sha256` next to the module; make sure the
   committed copy matches the module being released, and update
   every size/hash stamp in the "Version stamp set" below, then
   run `bash scripts/check-version-stamps.sh` (must pass).
4. **Compress**: brotli quality 11.
   - `brotli -q 11 -o usd_fullapi.wasm.br native/usd_fullapi.wasm`, or
   - `python3 -c "import brotli; open('usd_fullapi.wasm.br','wb').write(brotli.compress(open('native/usd_fullapi.wasm','rb').read(), quality=11))"`
   (0.1.0 module: 15,841,297 bytes → 2,169,369 bytes.)
5. **Tag and create the GitHub Release** `vX.Y.Z` with assets:
   - `usd_fullapi.wasm.br`
   - `usd_fullapi.wasm.sha256` (hash of the *uncompressed* module)
   - if the imaging module is part of the release: build it with
     `scripts/build-imaging-module.sh`, run
     `tests/Imaging/run_imaging_tests.sh`, compress the same way, and
     attach `usd_imaging.wasm.br` + `usd_imaging.wasm.sha256`
     (the imaging module is optional; a release may omit it, but then
     say so in the notes)
   - optionally `NOTICE` + `licenses/` for convenience (they are
     also in the repo at the tag).
6. **Release notes** must include: version correspondence table,
   module size + sha256, first-time compile (no cache) and cache behaviour, known
   limitations summary, link to README's Development section
   (LLM-development disclosure), and third-party license pointers
   (NOTICE). Do not claim cross-platform verification beyond what
   CI actually ran.
7. **Smoke-test the fetch path** against the published release:
   `bash scripts/fetch-module.sh vX.Y.Z` (defaults to
   `apras/UsdWasmSharp`; `USD_WASM_SHARP_REPO` overrides)
   in a clean clone, then `bash scripts/verify.sh`.

Cache-upgrade note: the default per-user cache file name is
version-keyed, but an explicit `ModuleCachePath` is not. When a
release changes the engine configuration or cache format,
release notes must tell users with an explicit `ModuleCachePath`
to delete the old cache file (it may still deserialize, in which
case the new configuration's benefits do not apply). Also note
that a first-run-compile process can retain ~250 MiB more RSS
than a cache-hit process; restarting after first run or
generating the cache in a subprocess avoids that.

CI (`.github/workflows/ci.yml`) rebuilds the module from source and
verifies on Linux/Windows/macOS, but does **not** upload releases —
publishing is a manual step by the maintainer, with their own
GitHub credentials. No credentials live in this repo.
