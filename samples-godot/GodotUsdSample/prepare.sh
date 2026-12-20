#!/usr/bin/env bash
# UsdWasmSharp の WASM モジュール (usd_fullapi.wasm) を、この Godot
# プロジェクトの usd/ フォルダにコピーする。モジュールのバイナリは
# git で管理していないため、実行前にこのスクリプトで配置する。
#
# 使い方:
#   bash prepare.sh [モジュールのパス]
# 引数省略時はリポジトリの native/usd_fullapi.wasm を使う
# (scripts/fetch-module.sh で取得するか、scripts/build-module.sh で
# ビルドしておくこと)。
set -euo pipefail
cd "$(dirname "$0")"
SRC="${1:-../../native/usd_fullapi.wasm}"
if [ ! -f "$SRC" ]; then
  echo "module not found: $SRC" >&2
  echo "先に scripts/fetch-module.sh か scripts/build-module.sh でモジュールを用意してください。" >&2
  exit 1
fi
mkdir -p usd
cp "$SRC" usd/usd_fullapi.wasm
echo "copied: $SRC -> usd/usd_fullapi.wasm"
