#!/bin/bash
# UsdWasmSharp test suite: differential vs pxr + error paths + fuzz-lite
# + real OSS assets. Single command; nonzero exit on any failure.
#
# Env overrides:
#   WASM          module path (default ../../native/usd_fullapi.wasm)
#   DATA_DIR      dir with test.usdc/big_test.usdc
#                 (default ../Verification/data)
#   PYTHON        python with pxr (default: python3;
#                 pip install usd-core provides pxr)
#   SKIP_ASSETS=1 skip OSS asset fetch/tests
#   USDWASM_TEST_ASSET_CACHE  asset cache dir (outside repo)
set -euo pipefail
cd "$(dirname "$0")"
TESTS_DIR="$PWD"
WASM="${WASM:-$TESTS_DIR/../../native/usd_fullapi.wasm}"
DATA_DIR="${DATA_DIR:-$TESTS_DIR/../Verification/data}"
PYTHON="${PYTHON:-$(command -v python3)}"
# dotnet must be .NET 10 (file-based helpers + net10.0 tests); the bare
# system dotnet may be older, so prefer a user-local .NET 10 install.
if [ -z "${DOTNET:-}" ] && [ -x "$HOME/.dotnet/dotnet" ]; then
  DOTNET="$HOME/.dotnet/dotnet"
fi
DOTNET="${DOTNET:-dotnet}"
ASSET_CACHE="${USDWASM_TEST_ASSET_CACHE:-$HOME/.cache/usdwasmsharp-test-assets}"

# WASI preopen cannot follow symlinks escaping the preopen root
# (raw_path_open errno=63), so stage real directories/copies.
rm -rf work/preopen
mkdir -p work/preopen/data work/preopen/work
cp "$DATA_DIR/test.usdc" "$DATA_DIR/big_test.usdc" work/preopen/data/
cp -r "$TESTS_DIR/fixtures" work/preopen/fixtures

ASSET_ARGS=()
COMPARE_ASSET_ARGS=()
if [ "${SKIP_ASSETS:-0}" != "1" ] && [ -f fetch_assets.cs ]; then
  echo "=== fetch OSS assets (cache: $ASSET_CACHE) ==="
  "$DOTNET" run --file fetch_assets.cs --cache-dir "$ASSET_CACHE"
  # Hardlink (fallback copy) the cache into the preopen; symlinks escape.
  cp -al "$ASSET_CACHE" work/preopen/assets-cache 2>/dev/null || \
    cp -r "$ASSET_CACHE" work/preopen/assets-cache
  "$PYTHON" asset_oracle.py --manifest "$ASSET_CACHE/resolved.json" \
    --out work/asset-py.json
  # Guest manifest: paths relative to the WASI preopen.
  "$PYTHON" - "$ASSET_CACHE" <<'PY'
import json, os, sys
cache = os.path.abspath(sys.argv[1])
resolved = json.load(open(os.path.join(cache, "resolved.json")))
guest = []
for e in resolved:
    rel = os.path.relpath(os.path.abspath(e["rootPath"]), cache)
    guest.append({"id": e["id"], "guestPath": "assets-cache/" + rel})
json.dump(guest, open("work/assets-guest.json", "w"), indent=2)
print("guest manifest:", guest)
PY
  ASSET_ARGS=(--assets-manifest work/assets-guest.json)
  COMPARE_ASSET_ARGS=(--asset-py work/asset-py.json)
fi

echo "=== pxr oracle (prepare) ==="
"$PYTHON" oracle.py prepare --fixtures fixtures --data-dir "$DATA_DIR" \
  --work work --out work/py-results.json

# Python-authored files must be visible inside the preopen.
cp work/py-authored.usda work/py-authored.usdc work/preopen/work/

echo "=== build C# tests ==="
"$DOTNET" build Tests.csproj -c Release --nologo -v q

echo "=== run C# tests ==="
"$DOTNET" bin/Release/net10.0/UsdWasmSharp.Tests.dll \
  --wasm "$WASM" --data work/preopen --cache "work/module-$(basename "$WASM" .wasm).cwasm" \
  --out work/cs-results.json --work work "${ASSET_ARGS[@]}"

# C# exports land in the preopen work dir; surface them for the oracle.
cp work/preopen/work/cs-authored.usda work/preopen/work/cs-authored.usdc work/

echo "=== pxr oracle (verify C# exports) ==="
"$PYTHON" oracle.py verify-csharp --work work --out work/py-verify.json

echo "=== differential compare ==="
"$DOTNET" run --file compare.cs --cs work/cs-results.json --py work/py-results.json \
  --py-verify work/py-verify.json "${COMPARE_ASSET_ARGS[@]}"

if [ -f coverage.cs ]; then
  echo "=== API coverage estimate ==="
  "$DOTNET" run --file coverage.cs --out work/coverage.json || true
fi

echo "ALL TESTS PASSED"
