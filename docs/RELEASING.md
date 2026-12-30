# Releasing UsdWasmSharp

Distribution form (decided 2026-12-19): **GitHub public repo for
sources + GitHub Releases for the module binary**. The `.wasm` is
never committed to git history (`.gitignore` excludes
`native/usd_fullapi.wasm`); each release attaches the
brotli-compressed module with its sha256. The release workflow
also packs the NuGet packages, attaches them to the Release,
and pushes them to nuget.org via Trusted Publishing (see the
NuGet push note under "Cutting a release"). The first-run compile +
per-user cache is the confirmed default (see README).

## Repository description and topics (set at creation)

When creating the GitHub repository, set:

- **Description:** OpenUSD for C# / .NET, powered by WebAssembly — generated typed bindings (94.8% API coverage), no Python required
- **Topics:** `csharp`, `dotnet`, `openusd`, `usd`, `webassembly`, `wasmtime`, `3d`, `scene-description`

## Version correspondence

| UsdWasmSharp | OpenUSD | Wasmtime (.NET) | Emscripten | .NET |
|---|---|---|---|---|
| 0.1.0 | 26.11.1 | 51.0.2 | 7.0.5 | 8.0 / 10.0 |
| 0.2.0 | 26.11.1 | 51.0.2 | 7.0.5 | 8.0 / 10.0 |
| 0.3.0 | 26.11.1 | 51.0.2 | 7.0.5 | 8.0 / 10.0 |
| 0.3.1 | 26.11.1 | 51.0.2 | 7.0.5 | 8.0 / 10.0 |

A new OpenUSD version means a new minor version here, regenerated
bindings (`scripts/generate-bindings.sh`), a reviewed patch under
`patches/`, and an updated row above and in README.

## Version stamp set

Version and size figures are recorded in more places than the
version table. This is the complete set: when any source of truth
changes (a version bump, a module rebuild), **every** row below
must be updated, and `dotnet run scripts/check-version-stamps.cs` must
pass. (Added after a 2026-12-20 audit found the set itself had
never been enumerated, and several stamps had silently gone stale.)

Sources of truth:

- **Wasmtime version** — `src/UsdWasmSharp/UsdWasmSharp.csproj`
  (Wasmtime `PackageReference`)
- **Library version / target frameworks** — same csproj
  (`<Version>`, `<TargetFrameworks>`)
- **Module sizes and hashes (local build)** — the module files
  themselves (`native/usd_fullapi.wasm`, `native/usd_imaging.wasm`)
  and the committed `native/*.wasm.sha256` files. These describe
  the local reference build; the release workflow rebuilds the
  modules in CI and the published assets may differ by a few KB
  (their exact sizes/hashes are the ones in the release notes and
  the attached `.sha256` assets)

| # | Location | Stamp |
|---|---|---|
| 1 | `src/UsdWasmSharp/UsdWasmSharp.csproj` | Wasmtime pin (source of truth), `<Version>`, `<TargetFrameworks>` |
| 2 | `src/UsdWasmSharp.Imaging/UsdWasmSharp.Imaging.csproj` | Wasmtime pin (must equal #1) |
| 3 | `.github/workflows/ci.yml` | `WASMTIME_VERSION` env + header comment |
| 4 | `README.md` | バージョン対応 table (Wasmtime, .NET); 基準モジュール size; Imaging section size + brotli; brotli approximations (約2.43MB / ~2.43 MB) |
| 5 | `BUILDING.md` | Intro line + pinned-versions table (Wasmtime); Imaging module section (size + brotli); intro brotli approximation |
| 6 | `docs/RELEASING.md` | Version correspondence table (all five columns) |
| 7 | `docs/third-party-inventory.md` | Wasmtime mentions (3 places, incl. the csproj path reference) |
| 8 | `NOTICE` | Wasmtime version, runtime-dependency section |
| 9 | `scripts/fetch-module.sh` / `.ps1`, `scripts/fetch-imaging-module.sh` / `.ps1` | Default release version (`v<Version>`) |
| 10 | `native/usd_fullapi.wasm.sha256`, `native/usd_imaging.wasm.sha256` | Recorded module hashes of the local build (written by the build scripts); the fetch scripts do NOT verify releases against these — they verify against the `.sha256` asset published with the release |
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

The v0.1.0 release (2026-12-21) promoted the entire surface at
that point (core: 13,758 entries; Imaging: 191) from
`PublicAPI.Unshipped.txt` into `PublicAPI.Shipped.txt` (keeping
the `#nullable enable` first line in each file). Since then, new
APIs go to Unshipped and are promoted to Shipped at each release.
Intentional API changes update the baseline files in
the same commit as the code change — that diff *is* the API
review.

## Cutting a release

Releases are automated by `.github/workflows/release.yml`.
Publishing is one action: **push a version tag**. The workflow
then does the rest — no manual asset upload, no pasted notes.

Before tagging:

1. Land every change for the release on `main`, with the full
   "Version stamp set" above updated (`<Version>` in the csproj
   must equal the tag being created, without the `v`), and
   `dotnet run scripts/check-version-stamps.cs` passing.
2. Add the new version's section to `CHANGELOG.md` (Keep a
   Changelog format, newest first, with the release date),
   describing what actually changed since the previous tag.
3. Review `.github/release-notes-template.md` in full against
   the current README limits and features — every number, limit,
   verification description, and version reference in the
   template must match the release being prepared; fix any
   staleness before tagging.
4. Make sure CI is green on `main` at that commit.

Then tag and push:

```
git tag -a vX.Y.Z -m "UsdWasmSharp X.Y.Z"
git push origin vX.Y.Z
```

The workflow checks out the tag and:

1. Fails immediately if the tag disagrees with the csproj
   `<Version>`.
2. Builds both modules from source at the tag
   (`scripts/build-module.sh`, `scripts/build-imaging-module.sh`;
   same setup-emsdk provisioning and OpenUSD prefix caching as
   CI).
3. Runs the verification gates: `scripts/verify.sh` (first run
   with no cache + later cached runs), `bash samples/run_samples.sh`,
   and `tests/Imaging/run_imaging_tests.sh`. All must PASS.
4. Compresses both modules with brotli quality 11 and generates
   the `.sha256` assets in the committed format
   (`<hash>  <basename>`).
5. Composes the release notes from
   `.github/release-notes-template.md`, filling in the version
   correspondence (from the csproj and the workflow's pinned
   versions) and the computed asset sizes and hashes. The run
   fails if any template placeholder is left unfilled.
6. Creates the GitHub Release with the four assets attached,
   using the workflow's built-in `GITHUB_TOKEN`
   (`contents: write`). If a Release for the tag already exists,
   the workflow fails instead of overwriting it.

Notes on the automated flow:

- A rebuild is not guaranteed byte-identical to a module built
  elsewhere — that is expected (CI-built release assets have
  differed from the local build by a few KB). The notes and the
  `.sha256` assets always describe the modules the workflow
  actually built and verified, and the fetch scripts verify
  downloads against those published `.sha256` assets — NOT
  against the committed `native/*.wasm.sha256` files. The
  committed files remain the local-build reference (used by
  `scripts/verify.sh` and the stamp check); do not overwrite
  them with the workflow-built hashes after a release.
- **Dry run**: Actions → Release → *Run workflow* takes an
  existing tag and defaults to `dry_run = true`: everything above
  runs, but the four assets and the composed notes are uploaded
  as a workflow artifact instead of creating a Release. Use it to
  validate the flow (or a future tag's notes) before a real
  release. A manual run with `dry_run = false` creates the
  Release for an existing tag. The optional `ref` input
  (dry run only) builds that ref's tree instead of the tag's,
  to exercise pipeline fixes landed on `main` after the tag
  (an old tag's own build scripts predate them); it is refused
  when `dry_run = false`, so a real Release always builds
  exactly the tagged tree.
- **NuGet push**: on a real Release the workflow also pushes
  the two `.nupkg` packages to nuget.org via Trusted Publishing
  (OIDC): the `NuGet/login` step exchanges the job's id-token
  for a short-lived API key, so no long-lived key is stored
  anywhere. One-time setup, on nuget.org: register a Trusted
  Publisher policy for this repository and the `release.yml`
  workflow (the login step names the nuget.org profile `apras`
  directly). Until that policy is registered, the login step
  fails soft — the push is skipped with a notice and the
  Release itself still succeeds.
- After publishing, **smoke-test the fetch path** against the
  published release: `bash scripts/fetch-module.sh vX.Y.Z`
  (defaults to `apras/UsdWasmSharp`; `USD_WASM_SHARP_REPO`
  overrides) in a clean clone, then `bash scripts/verify.sh`.
- After the Release is published, read the published release
  notes once and report any staleness found; fix the template on
  `main` for the next release (and correct the published notes
  where possible).

### Manual fallback

If the workflow is unavailable, the same release can be cut by
hand; v0.1.0 was published this way.

1. **Build both modules** from a clean checkout:
   `bash scripts/build-module.sh` and
   `bash scripts/build-imaging-module.sh` (see BUILDING.md).
2. **Verify**: `bash scripts/verify.sh`,
   `bash samples/run_samples.sh`,
   `tests/Imaging/run_imaging_tests.sh`, and the test suite
   (`bash tests/Suite/run_tests.sh`, needs a Python with pxr;
   `SKIP_ASSETS=1` skips the OSS-asset downloads). All checks
   must PASS, live handles 0.
3. **Update the recorded hashes**: the build scripts write
   `native/*.wasm.sha256` next to each module; make sure the
   committed copies match the modules being released (basename
   form), update every size/hash stamp in the "Version stamp
   set" above, then run `dotnet run scripts/check-version-stamps.cs`
   (must pass).
4. **Compress** each module with brotli quality 11:
   `brotli -q 11 -o usd_fullapi.wasm.br native/usd_fullapi.wasm`,
   or the Python equivalent from the workflow's packaging step.
5. **Tag and create the GitHub Release** `vX.Y.Z` with the four
   assets (`usd_fullapi.wasm.br`, `usd_fullapi.wasm.sha256`,
   `usd_imaging.wasm.br`, `usd_imaging.wasm.sha256`). Compose the
   notes from `.github/release-notes-template.md`, filling in the
   placeholders by hand. Do not claim cross-platform verification
   beyond what CI actually ran.

Cache-upgrade note: the default per-user cache file name is
version-keyed, but an explicit `ModuleCachePath` is not. When a
release changes the engine configuration or cache format,
release notes must tell users with an explicit `ModuleCachePath`
to delete the old cache file (it may still deserialize, in which
case the new configuration's benefits do not apply). Also note
that a first-run-compile process can retain ~250 MiB more RSS
than a cache-hit process; restarting after first run or
generating the cache in a subprocess avoids that.

CI (`.github/workflows/ci.yml`) rebuilds the module from source
and verifies on Linux/Windows/macOS; the release workflow above
publishes Releases. No credentials live in this repo: the
workflow uses the repository's built-in `GITHUB_TOKEN`, and the
manual fallback uses the maintainer's own GitHub login. The
nuget.org push likewise stores no key: each run obtains a
short-lived key via Trusted Publishing.
