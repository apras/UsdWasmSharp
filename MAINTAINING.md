# Maintaining（暫定方針）

保守方針は暫定です。個人プロジェクトとして無保証であり、
issue 対応・バージョン追随の範囲は未確定です。

## バージョン追随の手順（想定）

1. OpenUSD 新版: `patches/` のローカルパッチが当たるか確認 →
   WASM ビルド → `tools/gen_fullapi.py` で再生成 →
   カバレッジ差分（`docs/coverage.json`）確認 → 検証デモ →
   チェックサム・ベンチ再計測 → バージョン刻印集合
   （docs/RELEASING.md の "Version stamp set"）を全て更新し、
   `scripts/check-version-stamps.sh` で全一致を確認。
   新しい型パターンでカバレッジが落ちる可能性と、意味的変更の
   再検証が必要（他バージョンでの実証は未実施）。
2. Wasmtime 新版: NuGet 参照を更新 → キャッシュ互換性は
   キー付け（モジュールハッシュ + Wasmtime 版 + アーキテクチャ）で
   自動失効する想定 → 検証デモ。
3. Emscripten 新版: libc++ 等の互換性問題（過去に oneTBB /
   trace/event.h への小パッチが必要だった）に注意。

## OpenUSD 新版の検知（自動）

`.github/workflows/openusd-watch.yml` が週1回（月曜 09:00 JST、
手動実行も可）、`scripts/build-module.sh` のピンと
PixarAnimationStudios/OpenUSD の最新リリースを比較し、
版ごとに1件だけ追跡 Issue（ラベル `openusd-upgrade`）を保つ。

- 正式版が新しい: Issue「OpenUSD <版> available」を起票し、
  上流リリースへのリンクと追随チェックリストを載せる。
  リリースノートにセキュリティ関連キーワード（CVE 等）があれば
  ラベル `security` も付ける。
- プリリリース（RC 等）だけが新しい: 「upcoming」Issue で予告し、
  進行したらコメントで知らせる。正式版が出たら同じ Issue を
  「available」に切り替える。
- 再実行しても重複は作らない（タイトル完全一致で検索してから起票）。

検知のみで、追随作業の自動 PR はしない。版別パッチファイルが
無い時点でビルドが必ず落ちるため、PR は常に赤くなってノイズ化
する。作業は上記 Issue を起点に「バージョン追随の手順」で行う。

## リリース前チェック

- [ ] 検証デモ全 PASS（Linux、可能なら Windows/macOS CI）
- [ ] モジュール SHA-256 とサイズを README / リリースノートに記録
- [ ] `scripts/check-version-stamps.sh` が全一致で PASS
- [ ] NOTICE / licenses/ が同梱コンポーネントと一致
- [ ] 個人パス・秘密情報の混入 grep
- [ ] 制限事項・検証範囲の記述が現状と一致
