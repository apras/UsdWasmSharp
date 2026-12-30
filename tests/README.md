# Tests

All test projects run on xUnit v3 (`dotnet test`); the scripts below
are the supported entry points.

- [`Verification/`](Verification/) — end-to-end verification tests
  (checksums, schema/Sdf APIs, write round-trip, multi-instance
  pool, leak check). Run via `bash scripts/verify.sh`. No Python
  needed; this is what the Linux/Windows/macOS CI matrix runs.
  The benchmark that used to be the program's `--bench` mode is the
  separate console project [`Verification.Bench/`](Verification.Bench/).
- [`Suite/`](Suite/) — full test suite: differential tests against
  Python `pxr` (1,654 leaf comparisons at last run), error paths,
  fuzz-lite round-trips, and real OSS USD assets (fetched pinned +
  sha256-verified into a cache outside the repo, never committed).
  Run via `bash tests/Suite/run_tests.sh` (needs a Python with
  `pxr`: `pip install usd-core`; `SKIP_ASSETS=1` skips asset
  downloads). The Linux CI job runs the full suite
  including the OSS-asset portion (assets cached, keyed on
  `tests/Suite/assets.json`).
- [`Imaging/`](Imaging/) — Imaging extraction tests against pxr
  ground truth. Run via `bash tests/Imaging/run_imaging_tests.sh`.
- [`NugetConsumer/`](NugetConsumer/) — consumer proof: the published
  NuGet packages consumed with zero path configuration, kept as its
  own project because consuming the packages (not the source
  projects) is the point. Run via
  `bash tests/NugetConsumer/run_consumer_proof.sh`.
- [`StageCachePerf/`](StageCachePerf/) — stage-cache performance
  measurement tool. Not a test suite, so it intentionally remains
  a console program.
- Samples with self-checks live in [`../samples/`](../samples/).
