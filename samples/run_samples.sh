#!/bin/bash
# UsdWasmSharp samples: build and run all (or named) samples.
#
# Usage:
#   bash samples/run_samples.sh              # all samples
#   bash samples/run_samples.sh ReadScene    # one sample
#
# Env overrides:
#   WASM   module path (default: ../native/usd_fullapi.wasm)
#   CACHE  serialized-module cache path (default: samples/work/module.cwasm)
set -euo pipefail
cd "$(dirname "$0")"
SAMPLES_DIR="$PWD"

WASM="${WASM:-$SAMPLES_DIR/../native/usd_fullapi.wasm}"
CACHE="${CACHE:-$SAMPLES_DIR/work/module.cwasm}"

# dataDir はゲスト側 /data として見える。サンプル用データを複製し、
# 書き出し先 work/ も用意する (元の data/ は変更しない)。
rm -rf work/preopen
mkdir -p work/preopen/work "$(dirname "$CACHE")"
cp -r data/. work/preopen/

ALL=(ReadScene AuthorScene Composition TimeSamples MaterialsAndLights
     RelationshipsAndMetadata ErrorHandling ParallelPool)
if [ "$#" -gt 0 ]; then
  SELECTED=("$@")
else
  SELECTED=("${ALL[@]}")
fi

for name in "${SELECTED[@]}"; do
  echo "=== build $name ==="
  dotnet build "$name/$name.csproj" -c Release --nologo -v q
  echo "=== run $name ==="
  dotnet "$name/bin/Release/net10.0/$name.dll" \
    --wasm "$WASM" --data "$SAMPLES_DIR/work/preopen" --cache "$CACHE"
done

echo "ALL SAMPLES PASSED"
