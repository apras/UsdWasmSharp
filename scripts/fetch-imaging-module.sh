#!/usr/bin/env bash
# Fetch the prebuilt imaging WASM module from GitHub Releases and verify it.
#
# Distribution design (decided 2026-12-19): sources live in the GitHub
# repo; the module binary is NOT in git history. Each release attaches
# a brotli-compressed module (usd_imaging.wasm.br, ~2.61 MB) plus its
# sha256 (usd_imaging.wasm.sha256). This script downloads both,
# decompresses, and verifies the module against the sha256 published
# with the SAME release before installing it to
# native/usd_imaging.wasm. It deliberately does NOT verify against
# the committed native/usd_imaging.wasm.sha256: release assets are
# rebuilt in CI from the tagged tree and a rebuild is not guaranteed
# byte-identical to a local build, so the committed file (the
# local-build reference) would not match. The library itself never
# downloads anything implicitly -- fetching is an explicit step.
#
# Usage:
#   bash scripts/fetch-module.sh [version]
#   USD_WASM_SHARP_REPO=owner/repo bash scripts/fetch-module.sh [version]
# Environment:
#   USD_WASM_SHARP_REPO       GitHub owner/repo
#                             (default: apras/UsdWasmSharp)
#   USD_WASM_SHARP_MODULE_URL full URL of usd_imaging.wasm.br
#                             (overrides repo/version)
#   USD_WASM_SHARP_SHA256_URL full URL of usd_imaging.wasm.sha256
#                             (default: derived from the module URL
#                              by replacing the trailing .br, or the
#                              same release when no override is set)
#   OUT                       install path (default native/usd_imaging.wasm)
# Requires: curl, and the brotli CLI or python3 with the brotli module
# (if neither is found, the script prints install options).
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
VERSION="${1:-v0.3.0}"
OUT="${OUT:-$REPO_ROOT/native/usd_imaging.wasm}"

REPO="${USD_WASM_SHARP_REPO:-apras/UsdWasmSharp}"
if [ -n "${USD_WASM_SHARP_MODULE_URL:-}" ]; then
  URL="$USD_WASM_SHARP_MODULE_URL"
else
  URL="https://github.com/${REPO}/releases/download/${VERSION}/usd_imaging.wasm.br"
fi
if [ -n "${USD_WASM_SHARP_SHA256_URL:-}" ]; then
  SHA_URL="$USD_WASM_SHARP_SHA256_URL"
elif [ -n "${USD_WASM_SHARP_MODULE_URL:-}" ]; then
  case "$URL" in
    *.br) SHA_URL="${URL%.br}.sha256" ;;
    *)    SHA_URL="${URL}.sha256" ;;
  esac
else
  SHA_URL="https://github.com/${REPO}/releases/download/${VERSION}/usd_imaging.wasm.sha256"
fi

TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

echo "downloading $URL"
curl -fL --progress-bar -o "$TMP/usd_imaging.wasm.br" "$URL"
echo "downloading $SHA_URL"
curl -fL --progress-bar -o "$TMP/usd_imaging.wasm.sha256" "$SHA_URL"

echo "decompressing (brotli)"
if command -v brotli >/dev/null 2>&1; then
  brotli -d -o "$TMP/usd_imaging.wasm" "$TMP/usd_imaging.wasm.br"
elif python3 -c 'import brotli' 2>/dev/null; then
  python3 - "$TMP/usd_imaging.wasm.br" "$TMP/usd_imaging.wasm" <<'PY'
import brotli, sys
data = open(sys.argv[1], 'rb').read()
open(sys.argv[2], 'wb').write(brotli.decompress(data))
PY
else
  cat >&2 <<'HINT'
error: no brotli decompression tool found.
Install one of the following, then re-run this script:
  1. brotli CLI (recommended):
       Debian/Ubuntu:    sudo apt install brotli
       macOS (Homebrew): brew install brotli
  2. Python brotli module in a virtual environment:
       python3 -m venv .venv && source .venv/bin/activate && pip install brotli
  3. Python brotli module in your user site-packages:
       pip install --user --break-system-packages brotli
     (plain "pip install brotli" is refused on PEP 668 externally-managed
      systems such as recent Ubuntu/Debian; option 3 opts out of that guard
      for your user account only)
HINT
  exit 1
fi

echo "verifying sha256 against the release's usd_imaging.wasm.sha256 ($SHA_URL)"
EXPECTED="$(awk '{print $1}' "$TMP/usd_imaging.wasm.sha256")"
if command -v sha256sum >/dev/null 2>&1; then
  ACTUAL="$(sha256sum "$TMP/usd_imaging.wasm" | awk '{print $1}')"
else
  ACTUAL="$(shasum -a 256 "$TMP/usd_imaging.wasm" | awk '{print $1}')"
fi
if [ "$ACTUAL" != "$EXPECTED" ]; then
  echo "error: sha256 mismatch" >&2
  echo "  expected $EXPECTED" >&2
  echo "  actual   $ACTUAL" >&2
  echo "refusing to install" >&2
  exit 1
fi

mkdir -p "$(dirname "$OUT")"
mv "$TMP/usd_imaging.wasm" "$OUT"
echo "installed $OUT (sha256 verified: $ACTUAL)"
echo "next: bash tests/Imaging/run_imaging_tests.sh   # or run samples/RenderPreview"
