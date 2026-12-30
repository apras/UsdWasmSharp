#!/usr/bin/env bash
# Build the C# library + verification tests and run them against a
# prebuilt usd_fullapi.wasm. Works on Linux, macOS, and Windows (Git
# Bash); requires only the .NET 10 SDK (the library itself also builds for .NET 8) -- no Emscripten/OpenUSD needed.
#
# The verification tests (tests/Verification, xUnit) exercise the
# generated API end to end: reading test.usdc (traverse,
# UsdGeomCube/Sphere schema attrs, Sdf layer APIs), an in-memory
# write round-trip with USDA export, the big_test.usdc checksum
# (2002 prims etc.), the multi-instance pool, and a live-handle leak
# check. Any failed check fails the run. The old program's --bench
# mode is a separate console project (tests/Verification.Bench),
# run after the tests in the cached pass.
#
# Modes (VERIFY_MODE):
#   cold+cached  (default) run the tests twice: first with no module
#                cache (cold Wasmtime compile, ~16.5 s), then again
#                reusing the serialized-module cache they wrote
#                (~0.2 s load), plus the benchmark. This is the
#                local / pre-release check.
#   cached-only  run the tests once against $CACHE_FILE (cold if the
#                file does not exist yet, populating it), plus the
#                benchmark. CI uses this with actions/cache so
#                repeat runs skip the cold compile.
#
# Environment:
#   WASM        module path   (default <repo>/native/usd_fullapi.wasm)
#   DATA_DIR    test data dir (default <repo>/tests/Verification/data; needs test.usdc
#               and big_test.usdc)
#   CACHE_FILE  serialized-module cache path
#               (default: a temp file in cold+cached mode,
#                <repo>/.cache/usd_fullapi.cwasm in cached-only mode)
#   CONFIG      dotnet configuration (default Release)
#
# Note: the .cwasm cache is Wasmtime-version- and CPU-dependent
# (~61 MB). Never share it across machines/OSes; a stale or foreign
# cache is detected by the runtime and falls back to a cold compile.
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
WASM="${WASM:-$REPO_ROOT/native/usd_fullapi.wasm}"
DATA_DIR="${DATA_DIR:-$REPO_ROOT/tests/Verification/data}"
CONFIG="${CONFIG:-Release}"
VERIFY_MODE="${VERIFY_MODE:-cold+cached}"

[ -f "$WASM" ] || { echo "error: module not found: $WASM" >&2
  echo "       build it with scripts/build-module.sh or download a release" >&2; exit 1; }
for f in test.usdc big_test.usdc; do
  [ -f "$DATA_DIR/$f" ] || { echo "error: $DATA_DIR/$f not found" >&2; exit 1; }
done

run_tests() {
  # $1 = cache path
  local cache="$1"
  echo "wasm=$WASM data=$DATA_DIR cache=$cache"
  USDWASM_VERIFY_WASM="$WASM" USDWASM_VERIFY_DATA="$DATA_DIR" \
  USDWASM_VERIFY_CACHE="$cache" \
    dotnet test "$REPO_ROOT/tests/Verification/Verification.csproj" \
      -c "$CONFIG" --nologo
}

run_bench() {
  # $1 = cache path
  local cache="$1"
  dotnet build "$REPO_ROOT/tests/Verification.Bench/Verification.Bench.csproj" \
    -c "$CONFIG" --nologo -v q
  echo "=== bench ==="
  time dotnet "$REPO_ROOT/tests/Verification.Bench/bin/$CONFIG/net10.0/Verification.Bench.dll" \
    "$WASM" "$DATA_DIR" "$cache"
}

case "$VERIFY_MODE" in
  cold+cached)
    CACHE_FILE="${CACHE_FILE:-$(mktemp -u "${TMPDIR:-/tmp}/usd_fullapi.XXXXXX.cwasm")}"
    rm -f "$CACHE_FILE"
    echo
    echo "=== test run: 1/2 cold compile (writes cache) ==="
    run_tests "$CACHE_FILE"
    echo
    echo "=== test run: 2/2 serialized-module cache ==="
    run_tests "$CACHE_FILE"
    run_bench "$CACHE_FILE"
    ls -lh "$CACHE_FILE" || true
    ;;
  cached-only)
    CACHE_FILE="${CACHE_FILE:-$REPO_ROOT/.cache/usd_fullapi.cwasm}"
    mkdir -p "$(dirname "$CACHE_FILE")"
    if [ -f "$CACHE_FILE" ]; then
      echo "=== test run: cached (cache file present) ==="
    else
      echo "=== test run: cold compile (populating cache) ==="
    fi
    run_tests "$CACHE_FILE"
    run_bench "$CACHE_FILE"
    ls -lh "$CACHE_FILE" || true
    ;;
  *)
    echo "error: unknown VERIFY_MODE=$VERIFY_MODE (cold+cached|cached-only)" >&2
    exit 1
    ;;
esac

echo
echo "verify OK ($VERIFY_MODE)"
