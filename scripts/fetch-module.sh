#!/usr/bin/env bash
# Fetch the prebuilt WASM module from GitHub Releases and verify it.
#
# Distribution design (decided 2026-12-19): sources live in the GitHub
# repo; the module binary is NOT in git history. Each release attaches
# a brotli-compressed module (usd_fullapi.wasm.br, ~2.17 MB) plus its
# sha256. This script downloads, decompresses, and verifies the
# sha256 against native/usd_fullapi.wasm.sha256 in this repo before
# installing it to native/usd_fullapi.wasm. The library itself never
# downloads anything implicitly -- fetching is an explicit step.
#
# Usage:
#   bash scripts/fetch-module.sh [version]
#   USD_WASM_SHARP_REPO=owner/repo bash scripts/fetch-module.sh [version]
# Environment:
#   USD_WASM_SHARP_REPO       GitHub owner/repo
#                             (default: apras/UsdWasmSharp)
#   USD_WASM_SHARP_MODULE_URL full URL of usd_fullapi.wasm.br
#                             (overrides repo/version)
#   OUT                       install path (default native/usd_fullapi.wasm)
# Requires: curl, and brotli CLI or python3 with the brotli module.
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
VERSION="${1:-v0.1.0}"
OUT="${OUT:-$REPO_ROOT/native/usd_fullapi.wasm}"
EXPECTED_FILE="$REPO_ROOT/native/usd_fullapi.wasm.sha256"

REPO="${USD_WASM_SHARP_REPO:-apras/UsdWasmSharp}"
if [ -n "${USD_WASM_SHARP_MODULE_URL:-}" ]; then
  URL="$USD_WASM_SHARP_MODULE_URL"
else
  URL="https://github.com/${REPO}/releases/download/${VERSION}/usd_fullapi.wasm.br"
fi

TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

echo "downloading $URL"
curl -fL --progress-bar -o "$TMP/usd_fullapi.wasm.br" "$URL"

echo "decompressing (brotli)"
if command -v brotli >/dev/null 2>&1; then
  brotli -d -o "$TMP/usd_fullapi.wasm" "$TMP/usd_fullapi.wasm.br"
elif python3 -c 'import brotli' 2>/dev/null; then
  python3 - "$TMP/usd_fullapi.wasm.br" "$TMP/usd_fullapi.wasm" <<'PY'
import brotli, sys
data = open(sys.argv[1], 'rb').read()
open(sys.argv[2], 'wb').write(brotli.decompress(data))
PY
else
  echo "error: need brotli CLI or python3 brotli module (pip install brotli)" >&2
  exit 1
fi

echo "verifying sha256 against $EXPECTED_FILE"
EXPECTED="$(awk '{print $1}' "$EXPECTED_FILE")"
if command -v sha256sum >/dev/null 2>&1; then
  ACTUAL="$(sha256sum "$TMP/usd_fullapi.wasm" | awk '{print $1}')"
else
  ACTUAL="$(shasum -a 256 "$TMP/usd_fullapi.wasm" | awk '{print $1}')"
fi
if [ "$ACTUAL" != "$EXPECTED" ]; then
  echo "error: sha256 mismatch" >&2
  echo "  expected $EXPECTED" >&2
  echo "  actual   $ACTUAL" >&2
  echo "refusing to install" >&2
  exit 1
fi

mkdir -p "$(dirname "$OUT")"
mv "$TMP/usd_fullapi.wasm" "$OUT"
echo "installed $OUT (sha256 verified: $ACTUAL)"
echo "next: bash scripts/verify.sh   # or run the sample"
