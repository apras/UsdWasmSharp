#!/usr/bin/env bash
# RenderPreview サンプル (imaging) の実行スクリプト。
# コアの run_samples.sh とは別: imaging モジュールを使う。
#
#   bash samples/run_imaging_sample.sh
#   WASM=/path/to/usd_imaging.wasm bash samples/run_imaging_sample.sh
set -euo pipefail

# Prefer a user-local .NET 10 SDK when the system dotnet is older.
if [ -x "$HOME/.dotnet/dotnet" ]; then
  export PATH="$HOME/.dotnet:$PATH"
fi

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
WASM="${WASM:-$REPO_ROOT/native/usd_imaging.wasm}"
CONFIG="${CONFIG:-Release}"
WORK="$REPO_ROOT/samples/work"
mkdir -p "$WORK"

[ -f "$WASM" ] || { echo "error: imaging module not found: $WASM" >&2
  echo "       build it with scripts/build-imaging-module.sh" >&2; exit 1; }

dotnet build "$REPO_ROOT/samples/RenderPreview/RenderPreview.csproj" \
  -c "$CONFIG" --nologo -v q
dotnet "$REPO_ROOT/samples/RenderPreview/bin/$CONFIG/net10.0/RenderPreview.dll" \
  --wasm "$WASM" \
  --scene "$REPO_ROOT/samples/RenderPreview/scene.usdc" \
  --out "$WORK/render-preview.png" \
  --cache "$WORK/usd_imaging.cwasm"
echo "output: $WORK/render-preview.png"
