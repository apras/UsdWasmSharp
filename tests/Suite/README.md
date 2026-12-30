# UsdWasmSharp tests

xUnit v3 test suite plus a Python pxr differential oracle (the oracle
scripts live in the top-level `oracle/` directory). The tests
run via `dotnet test` (see `run_tests.sh` for the full orchestration:
oracle prepare -> test assembly -> oracle verify of the C#-authored
exports -> the `AuthoredVerify` test project).

## Run

```bash
./run_tests.sh            # everything, incl. OSS assets
SKIP_ASSETS=1 ./run_tests.sh
```

Requirements: .NET 10 SDK, the WASM module (default
`../../native/usd_fullapi.wasm`; fetch or build it first),
`test.usdc`/`big_test.usdc` in `../Verification/data`, and a Python
with `pxr` (`pip install usd-core`, override interpreter with
`PYTHON=`). The differential oracle needs pxr; without it, use
`scripts/verify.sh` + `samples/run_samples.sh` (no Python needed),
which is also what the cross-platform CI matrix runs. The Linux CI
job installs usd-core and runs this full suite, OSS assets included
(the asset cache is kept between runs, keyed on `assets.json`). First run compiles the WASM module
(~16 s) and caches it in `work/module-<name>.cwasm`.

## What is tested

- **Differential vs pxr** (`oracle.py`): both sides perform
  equivalent operations and emit canonical JSON observations; every leaf
  is compared — in-process by the tests (`DifferentialCompare.cs`) for
  the oracle-prepare output, and by the `AuthoredVerify` test project
  for pxr's reading of the C#-authored exports. Areas: existing scenes, value types (scalars/vectors/
  matrices/quats/arrays incl. empty and 50k-element), schema modules
  (UsdGeom/UsdShade/UsdLux/UsdSkel/UsdVol/UsdUI), Sdf layer/spec/metadata,
  composition (sublayers/references/payloads/variants/inherits/
  specializes, payload load/unload), time samples + interpolation,
  relationships, authoring round-trips (USDA string/file, USDC, and
  cross-reading each other's exports).
- **Real OSS assets** (`fetch_assets.cs`, `assets.json`,
  `asset_oracle.py`): pinned, sha256-verified downloads from official
  sources into a cache outside the repo (never committed). Per asset:
  open, traverse, type histogram, composition counts, attribute stats
  incl. time-sampled, representative values, largest array checksum,
  flatten round-trip — differentially vs pxr.
- **MaterialX** (`MaterialX.cs`): `.mtlx` files open through
  usdMtlx; a custom MaterialX library resolves through
  `UsdOptions.MaterialXLibraryPaths` (and the raw
  `PXR_MTLX_PLUGIN_SEARCH_PATHS` env route, incl. the merge
  rule) and through `xi:include`; without the library the same
  document degrades to unbound shader prims. Note the pxr oracle
  wheel ships without usdMtlx, so the differential comparison skips
  the whole-stage aggregates of the .mtlx-bearing assets (the chess
  set, the museum) as a known oracle divergence
  (`MTLX_ORACLE_SKIPS` in `DifferentialCompare.cs`); per-prim
  observations still compare.
- **Custom schemas (codeless plugins)** (`CustomSchema.cs`):
  hand-authored `plugInfo.json` + `generatedSchema.usda` fixtures
  (MyWidget typed prim, MyTaggingAPI applied API) registered via
  `UsdOptions.PluginPaths`; registry resolution, fallback values,
  `ApplyAPI` and USDA/USDC round-trips asserted against recorded
  native pxr ground truth, plus an unregistered negative-control
  phase (same files present, no registration channel used).
- **Lazy (on-demand) mirroring** (`LazyMirror.cs`): small two-payload
  fixture tree; init mirror restricted via a data-side
  `_mirror_init.txt` manifest and via `UsdOptions.InitialMirrorFiles`
  (incl. the empty set), mid-session `SyncFile`/`SyncDirectory`
  copy-in, the manifest-gate-scope regression pin (the gate applies
  to the init mirror only), missing-payload semantics (warning +
  stays unloaded, no throw), the cached-miss quirk and its
  Unload -> Load remedy (`UsdStage.LoadOnDemand`), write-back of an
  edited copied-in file, and an unrestricted-mirror control phase.
  The Moana island end-to-end (3.1 GB tree: 187-prim LoadNone open,
  selective isCoral load 114,177 prims / 728,486 attrs, ~0.7 GiB
  peak) is an opt-in local check — the dataset is not in the repo;
  see the LAZY-MIRROR report in the project workspace.
- **Large memory** (`LargeMemory.cs`): a staged ~2.5 GiB tree
  (small scene + sparse ballast files) whose Initialize-time full
  mirror alone exceeds the old 2 GiB linear-memory ceiling; the
  scene must open and traverse under the 4 GiB ceiling
  (-sMAXIMUM_MEMORY=4294967296 + zero-extended guest addresses).
  Peak host RSS for the phase is ~3.7 GiB.
- **Error paths**: stale/double dispose, missing prim/attribute,
  wrong-type Set, invalid paths/targets, C++ exception containment
  (clean `UsdException`, runtime survives), half/uchar degradation.
- **Fuzz-lite**: seeded random VtValue round-trips (exact equality),
  seeded random scene exported and verified by pxr.

`coverage.cs` estimates exercised generated-API surface from test
sources (see its output for method and caveats).
