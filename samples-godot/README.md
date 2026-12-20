# Godot サンプル (需要探り)

Godot 4 (.NET / C# 版) のプロジェクトから UsdWasmSharp を使う小さな
サンプル。エディタのツールスクリプトが、プロジェクトに置いた USD
ファイルを開いて prim ツリーと属性を Godot の出力に表示する。

「Godot の C# ツールから USD を読みたい」という需要があるかを測る
ための最小構成で、ゲーム本体への組み込み例ではない。

## 中身

- `GodotUsdSample/` — Godot 4.8 プロジェクト
  - `UsdInspector.cs` — `[Tool]` スクリプト。シーン再生時と、エディタで
    シーンを開いたときに USD を読み取る
  - `main.tscn` — UsdInspector ノードだけのシーン
  - `usd/data/scene.usda` — サンプル USD (`samples/data/read-scene.usda`
    と同じ内容)
  - `prepare.sh` — WASM モジュールをプロジェクト内にコピーする

## 動かし方

前提: Godot 4.8 (.NET 版) と .NET 10 SDK。

```sh
# 1) モジュールを用意する (リポジトリルートで、未取得の場合)
bash scripts/fetch-module.sh        # または scripts/build-module.sh

# 2) モジュールを Godot プロジェクト内に配置する
bash samples-godot/GodotUsdSample/prepare.sh

# 3) Godot で samples-godot/GodotUsdSample を開く
#    - main.tscn を開くと、出力パネルに prim ツリーが表示される
#    - シーンを再生 (F6) しても同じ出力が得られる
```

ヘッドレスでも確認できる:

```sh
GODOT=/path/to/Godot_v4.8-stable_mono_linux.x86_64
$GODOT --headless --path samples-godot/GodotUsdSample
```

初回は WASM モジュールのコンパイルに十数秒かかる。2 回目以降は
モジュールキャッシュ (ユーザーキャッシュフォルダ) で高速になる。

## 検証状況と制約

- 検証済み: Linux 上の Godot 4.8 (.NET 版) で、ヘッドレス実行
  (シーン再生とエディタ起動) の出力に prim ツリーが表示されること。
- デスクトップのエディタ / ツール用途を想定している。
  モバイル / Web エクスポート先で Wasmtime のネイティブライブラリと
  WASM モジュールがそのまま動くかは未検証。
- ライブラリ参照は、このリポジトリ内では相対パスの ProjectReference。
  リポジトリ外で使う場合は、ビルドした UsdWasmSharp プロジェクトへの
  ProjectReference か、公開後の NuGet パッケージ参照に置き換える。
