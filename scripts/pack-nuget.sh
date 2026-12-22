#!/usr/bin/env bash
# Pack the NuGet packages (UsdWasmSharp + UsdWasmSharp.Imaging).
#
# The packages bundle the WASM modules in brotli-compressed form
# (native/usd_fullapi.wasm.br / native/usd_imaging.wasm.br, the same
# form as the GitHub Release assets). This script compresses the
# locally built modules (quality 11) and then runs `dotnet pack`
# for both projects. The csproj files refuse a bare `dotnet pack`
# when the .br is missing, so a module-less package cannot be
# produced by accident.
#
# Usage:
#   bash scripts/pack-nuget.sh [output-dir]     (default: artifacts/nuget)
# Requires: the built modules in native/, dotnet, and the brotli
# CLI or python3 with the brotli module (same requirement as the
# fetch scripts).
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$REPO_ROOT"
OUT="${1:-$REPO_ROOT/artifacts/nuget}"
DOTNET="${DOTNET:-dotnet}"

compress() {
  # $1 = module base name (usd_fullapi / usd_imaging)
  local wasm="native/$1.wasm" br="native/$1.wasm.br"
  if [ ! -f "$wasm" ]; then
    echo "error: $wasm not found; build it first (scripts/build-module.sh /" >&2
    echo "scripts/build-imaging-module.sh) or fetch a Release module." >&2
    exit 1
  fi
  if [ -f "$br" ] && [ "$br" -nt "$wasm" ]; then
    echo "up to date: $br"
    return
  fi
  echo "compressing $wasm -> $br (brotli quality 11)"
  if command -v brotli >/dev/null 2>&1; then
    brotli -q 11 -f -o "$br" "$wasm"
  elif python3 -c 'import brotli' 2>/dev/null; then
    python3 - "$wasm" "$br" <<'PY'
import brotli, sys
data = open(sys.argv[1], "rb").read()
open(sys.argv[2], "wb").write(brotli.compress(data, quality=11))
PY
  else
    echo "error: no brotli tool found (need the brotli CLI or python3-brotli)." >&2
    exit 1
  fi
}

compress usd_fullapi
compress usd_imaging

mkdir -p "$OUT"
"$DOTNET" pack src/UsdWasmSharp/UsdWasmSharp.csproj -c Release -o "$OUT"
"$DOTNET" pack src/UsdWasmSharp.Imaging/UsdWasmSharp.Imaging.csproj -c Release -o "$OUT"
ls -l "$OUT"
echo "packed NuGet packages into $OUT"
