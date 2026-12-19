#!/usr/bin/env bash
# Build the C# library + verification demo and run the demo against a
# prebuilt usd_fullapi.wasm. Works on Linux, macOS, and Windows (Git
# Bash); requires only the .NET 10 SDK (the library itself also builds for .NET 8) -- no Emscripten/OpenUSD needed.
#
# The verification program (tests/Verification/Program.cs) exercises the generated API end to end:
# reading test.usdc (traverse, UsdGeomCube/Sphere schema attrs, Sdf
# layer APIs), an in-memory write round-trip with USDA export, and the
# big_test.usdc checksum (2002 prims etc.), finishing with a
# live-handle leak check. It exits non-zero if any check FAILs.
#
# Modes (VERIFY_MODE):
#   cold+cached  (default) run twice: first with no module cache (cold
#                Wasmtime compile, ~16.5 s), then again reusing the
#                serialized-module cache it wrote (~0.2 s load). This
#                is the local / pre-release check.
#   cached-only  run once against $CACHE_FILE (cold if the file does not
#                exist yet, populating it). CI uses this with
#                actions/cache so repeat runs skip the cold compile.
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
  echo "       build it with scripts/build-module.sh or download a release" >&2
  exit 1; }
for f in test.usdc big_test.usdc; do
  [ -f "$DATA_DIR/$f" ] || { echo "error: $DATA_DIR/$f not found" >&2; exit 1; }
done

echo "=== dotnet build (verification, $CONFIG) ==="
dotnet build "$REPO_ROOT/tests/Verification/Verification.csproj" -c "$CONFIG" --nologo -v q
DEMO_DLL="$REPO_ROOT/tests/Verification/bin/$CONFIG/net10.0/Verification.dll"

run_demo() {
  # $1 = label, $2 = cache path, extra args passed through
  local label="$1" cache="$2"; shift 2
  echo
  echo "=== demo run: $label ==="
  echo "wasm=$WASM data=$DATA_DIR cache=$cache"
  time dotnet "$DEMO_DLL" "$WASM" "$DATA_DIR" "$cache" "$@"
}

case "$VERIFY_MODE" in
  cold+cached)
    CACHE_FILE="${CACHE_FILE:-$(mktemp -u "${TMPDIR:-/tmp}/usd_fullapi.XXXXXX.cwasm")}"
    rm -f "$CACHE_FILE"
    run_demo "1/2 cold compile (writes cache)" "$CACHE_FILE"
    run_demo "2/2 serialized-module cache + bench" "$CACHE_FILE" --bench
    ls -lh "$CACHE_FILE" || true
    ;;
  cached-only)
    CACHE_FILE="${CACHE_FILE:-$REPO_ROOT/.cache/usd_fullapi.cwasm}"
    mkdir -p "$(dirname "$CACHE_FILE")"
    if [ -f "$CACHE_FILE" ]; then
      run_demo "cached (cache file present)" "$CACHE_FILE" --bench
    else
      run_demo "cold compile (populating cache)" "$CACHE_FILE" --bench
    fi
    ls -lh "$CACHE_FILE" || true
    ;;
  *)
    echo "error: unknown VERIFY_MODE=$VERIFY_MODE (cold+cached|cached-only)" >&2
    exit 1
    ;;
esac

echo
echo "verify OK ($VERIFY_MODE)"
