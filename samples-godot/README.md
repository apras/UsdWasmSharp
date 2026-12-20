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

`.sln` は同梱していない。エディタでプロジェクトを開くと生成される。
CLI で作る場合は `dotnet new sln --format sln` を使うこと
(.NET 10 SDK の既定は `.slnx` で、Godot 4.8 では使えない)。
`.sln` が無いと Android エクスポートで dll を 1 つも含まない APK が
静かに出来上がるので注意 (下記の検証状況を参照)。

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
- モバイル / Web エクスポート (2026-12-20 検証):
  - **Android**: 条件付きで動作する (Android API 35 / x86_64
    エミュレータで prim ツリー出力まで実証)。必要な条件は次の 4 点。
    1. mono 版エクスポートテンプレート、Android SDK build-tools
       36.1.0、JDK 17、プロジェクト設定で ETC2/ASTC
       (`rendering/textures/vram_compression/import_etc2_astc`) を
       有効化すること。
    2. プロジェクトに `.sln` があること。無いと .NET エクスポート段が
       エラーになるのに全体は「警告付き完了」となり、C# アセンブリを
       1 つも含まない APK が静かに出来上がる (作り方は上記)。
    3. エクスポートプリセットの `include_filter` に
       `*.wasm, *.usda` を指定すること (非リソースファイルは既定では
       輸出されない)。
    4. Wasmtime 51.0.2 以降を使い、公式 Android 版 libwasmtime.so に
       差し替えること。Wasmtime の NuGet には Android 向け
       ネイティブ資産が無く、既定では glibc 版 Linux 用 .so が
       同梱されて実行時に `DllNotFoundException` になる。また
       50.0.1 の Android 版では初期化中にネイティブ abort する
       問題があり (根本原因は未特定)、51.0.2 では発生しないことを
       実測した。エミュレータでの初期化は約 20 秒。arm64 版 .so への
       差し替えは同じ手順で可能だが、arm64 での実行は未検証。
  - **Web**: 不可。Godot 4 では C#/.NET プロジェクトの Web
    エクスポート自体が未サポートで、エクスポート開始時点で
    エラーになる (Wasmtime 以前の段階で塞がっている)。
  - **iOS**: 不可 (現時点)。エクスポートに macOS ホストが必要な上、
    Wasmtime の iOS 向けネイティブ資産が存在せず、iOS の JIT 禁止
    制約もある。三層すべてで塞がっている。
- ライブラリ参照は、このリポジトリ内では相対パスの ProjectReference。
  リポジトリ外で使う場合は、ビルドした UsdWasmSharp プロジェクトへの
  ProjectReference か、公開後の NuGet パッケージ参照に置き換える。
