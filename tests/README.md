# Tests

- [`Verification/`](Verification/) — end-to-end verification demo
  (checksums, schema/Sdf APIs, write round-trip, leak check).
  Run via `bash scripts/verify.sh`. No Python needed; this is what
  the Linux/Windows/macOS CI matrix runs.
- [`Suite/`](Suite/) — full test suite: differential tests against
  Python `pxr` (1,654 leaf comparisons at last run), error paths,
  fuzz-lite round-trips, and real OSS USD assets (fetched pinned +
  sha256-verified into a cache outside the repo, never committed).
  Run via `bash tests/Suite/run_tests.sh` (needs a Python with
  `pxr`: `pip install usd-core`; `SKIP_ASSETS=1` skips asset
  downloads). The Linux CI job runs it with `SKIP_ASSETS=1`; the
  OSS-asset portion is a maintainer/local step.
- Samples with self-checks live in [`../samples/`](../samples/).
