# Contributing

実験的プロジェクトです。issue / PR は歓迎しますが、対応範囲・速度は
保証しません（個人プロジェクト、無保証）。

## 不具合報告に含めてほしいもの

- 再現手順（最小の USD ファイル、または生成コード片）
- OS / アーキテクチャ、.NET の版
- モジュール `usd_fullapi.wasm` の SHA-256
  （基準値は `native/usd_fullapi.wasm.sha256`）
- 期待した結果と実際の結果、例外メッセージ全文

## 生成コードについて

`src/UsdWasmSharp/Generated/Generated.cs` と
`native/shim_generated.cpp` は生成器（`tools/gen_fullapi.py`）の出力です。
直接編集せず、生成器側を直して再生成してください。再生成手順は
[BUILDING.md](BUILDING.md) を参照。

## 開発体制

本プロジェクトは Kanehira の指示のもと LLM（Muse）が実装しています。
詳細は README の「開発体制 / Development」を参照してください。
