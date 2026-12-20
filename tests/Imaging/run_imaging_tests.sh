#!/usr/bin/env bash
# UsdWasmSharp.Imaging test suite: extraction vs pxr ground truth.
#
# Environment:
#   WASM    imaging module (default <repo>/native/usd_imaging.wasm)
#   PYTHON  python with pxr (default: ~/usd-facade/.venv/bin/python if
#           present, else python3; pip install usd-core provides pxr)
#   CONFIG  dotnet configuration (default Release)
set -euo pipefail

# Prefer a user-local .NET 10 SDK when the system dotnet is older.
if [ -x "$HOME/.dotnet/dotnet" ]; then
  export PATH="$HOME/.dotnet:$PATH"
fi

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$HERE/../.." && pwd)"
WASM="${WASM:-$REPO_ROOT/native/usd_imaging.wasm}"
CONFIG="${CONFIG:-Release}"
PYTHON="${PYTHON:-$HOME/usd-facade/.venv/bin/python}"
[ -x "$PYTHON" ] || PYTHON="$(command -v python3)"
DATA_DIR="$HERE/data"
WORK="$HERE/work"

[ -f "$WASM" ] || { echo "error: imaging module not found: $WASM" >&2
  echo "       build it with scripts/build-imaging-module.sh" >&2; exit 1; }

rm -rf "$WORK"
mkdir -p "$WORK"

echo "=== generate instancing fixture (pxr) ==="
"$PYTHON" "$HERE/make_instancing.py" "$WORK"

echo "=== build imaging tests ==="
dotnet build "$HERE/ImagingTests.csproj" -c "$CONFIG" --nologo -v q

echo "=== run imaging tests ==="
dotnet "$HERE/bin/$CONFIG/net10.0/UsdWasmSharp.Imaging.Tests.dll" \
  "$WASM" "$DATA_DIR" "$WORK/module.cwasm" "$WORK"

echo "IMAGING TESTS PASSED"
