# UsdWasmSharp

[![CI](https://github.com/apras/UsdWasmSharp/actions/workflows/ci.yml/badge.svg)](https://github.com/apras/UsdWasmSharp/actions)
[![Release](https://img.shields.io/github/v/release/apras/UsdWasmSharp)](https://github.com/apras/UsdWasmSharp/releases)
![License](https://img.shields.io/badge/License-Apache_2.0-brightgreen)
![.NET](https://img.shields.io/badge/.NET-8.0_%7C_10.0-512BD4)
![Platform](https://img.shields.io/badge/platform-win--x64_%7C_linux--x64-blue)
![OpenUSD](https://img.shields.io/badge/OpenUSD-26.11.1-blue)

**OpenUSD for C# / .NET, powered by WebAssembly**

> **ステータス: 実験的（experimental）**。自前コードの
> ライセンスは Apache License 2.0 です（下記「ライセンス」参照）。

本物の [OpenUSD](https://github.com/PixarAnimationStudios/OpenUSD)
v26.11.1 を WebAssembly 化し、.NET アプリの中で
[Wasmtime](https://github.com/bytecodealliance/wasmtime) 経由でホストする、
型付き C#（CSharp）バインディングです。C++ ヘッダから生成器で全面生成しており、
IDE のコード補完が効く形で Usd / Sdf / UsdGeom / UsdShade / UsdLux /
UsdSkel / UsdVol / UsdUI の API を使えます。Python は不要です。

**English summary:** UsdWasmSharp is an experimental,
generated, typed C# (CSharp) binding for the real OpenUSD 26.11.1 compiled to
WebAssembly and hosted in-process via Wasmtime. No Python required.
181 classes, 8,850 of 9,335 methods generated (94.8%). Not an official
Pixar or AOUSD project.

## 目次

- [公式プロジェクトではありません / Not official](#公式プロジェクトではありません--not-official)
- [特徴](#特徴)
- [クイックスタート](#クイックスタート)
- [導入とモジュール取得](#導入とモジュール取得)
- [機能](#機能)
- [性能サマリ](#性能サマリ)
- [制限事項](#制限事項)
- [セキュリティ上の利点](#セキュリティ上の利点)
- [バージョン対応](#バージョン対応)
- [ビルド](#ビルド)
- [開発体制 / Development](#開発体制--development)
- [ライセンス](#ライセンス)
- [コントリビュート](#コントリビュート)

## 公式プロジェクトではありません / Not official

本プロジェクトは Pixar Animation Studios および Alliance for OpenUSD
(AOUSD) の公式プロジェクトではなく、両者からの承認・後援もありません。
OpenUSD は Pixar の商標です（OpenUSD is a trademark of Pixar）。
NuGet にある無関係の "OpenUsd" .NET スタック
（marcschier/openusd-dotnet、ネイティブ C ABI 経由）とは別物です。
本プロジェクトの特徴は、OpenUSD 本体を WebAssembly サンドボックス
内で実行することと、C++ ヘッダから生成した全面 API カバレッジ
（94.8%）です。

This is not an official Pixar or AOUSD project and is not endorsed by
either. OpenUSD is a trademark of Pixar. UsdWasmSharp is unrelated to
the "OpenUsd" .NET stack on NuGet (marcschier/openusd-dotnet).

## 特徴

- **最新の OpenUSD を全面カバー**: 26.11.1 の型付き C# API（181 クラス・8,850 メソッド = 94.8%）を生成し、MaterialX を両モジュールに同梱。
- **サンドボックス実行**: パースと合成は WASM 内で実行され、不正な入力は `UsdTrapException` で捕捉でき、ホストプロセスは落ちません。
- **大規模シーンで低メモリ**: HostFileAccess 使用時の Moana フル島 open のピーク RSS は約0.71–0.75GiB（同一条件の比較計測で、ネイティブ C# 2種は約1.5–1.6GiB）。
- **単一のポータブルなモジュール**: OS ごとのネイティブバイナリが不要で、Windows / Linux / macOS で同じモジュールが同じ動作をします。
- **並列スループット**: `UsdRuntimePool` で複数インスタンスを持ち、独立したファイルやステージを並列に処理できます。

## クイックスタート

```csharp
using UsdWasmSharp;

// モジュールを自動探索し、初回はコンパイルしてユーザーキャッシュに保存
Usd.Initialize();

using var stage = UsdStage.OpenBuffer(File.ReadAllBytes("scene.usdc"), "usdc");
foreach (UsdPrim prim in stage.Traverse())
{
    using (prim)
        Console.WriteLine($"prim {prim.GetPath()} type={prim.GetTypeName()}");
}

using var cubePrim = stage.GetPrimAtPath("/World/Cube");
using var cube = new UsdGeomCube(cubePrim);
using var sizeAttr = cube.GetSizeAttr();
if (sizeAttr.Get(out object? size))
    Console.WriteLine($"Cube size = {size}");

UsdRuntime.Shutdown();
```

最小サンプルは [`sample/`](sample/)、テーマ別サンプル集は
[`samples/`](samples/)（`bash samples/run_samples.sh`）、検証プログラムは
[`tests/Verification/`](tests/Verification/)、pxr 差分テストを含む
テストスイートは [`tests/Suite/`](tests/Suite/) です。

## 導入とモジュール取得

### NuGet パッケージ（nuget.org への公開は 0.3.0 リリース時）

パッケージ ID は `UsdWasmSharp`（コア）と `UsdWasmSharp.Imaging`
（任意の Imaging 追加分）の2パッケージ構成です。

```sh
dotnet add package UsdWasmSharp
dotnet add package UsdWasmSharp.Imaging   # 任意
```

モジュールは Brotli 圧縮形で同梱され、`Usd.Initialize()` が
パス指定なしで自動探索し、初回だけ展開して同梱ハッシュと照合します。

- 導入が1コマンドで完了します。
- 版が `.csproj` に固定され、チーム・CI で再現できます。
- モジュールのパス設定が不要です。
- Wasmtime など依存パッケージも NuGet が解決します。

同梱形式・検証・明示指定（`UsdOptions.WasmPath` 等）の詳細は
[docs/features.md](docs/features.md) の「初期化の詳細」を参照してください。

### ソースから（従来の取得スクリプト）

モジュール本体（`usd_fullapi.wasm`、約18.3MB、Brotli 圧縮で
約2.43MB）は GitHub Releases で配布します。取得は
`bash scripts/fetch-module.sh`（Windows は `scripts/fetch-module.ps1`）で、
ダウンロード後に sha256 を検証してから配置します。
ライブラリが勝手にダウンロードすることはありません。
探索順・キャッシュ方針の詳細は [docs/features.md](docs/features.md) の
「初期化の詳細」、再ビルドは [BUILDING.md](BUILDING.md)、
リリース手順は [docs/RELEASING.md](docs/RELEASING.md) を参照してください。

## 機能

詳細はいずれも [docs/features.md](docs/features.md) にあります。

### 生成 API とカバレッジ

181 クラス・8,850 / 9,335 メソッド（94.8%）を生成しています。
カバレッジ表と除外の内訳は [docs/features.md](docs/features.md) の
「生成 API とカバレッジ」と [`docs/coverage.json`](docs/coverage.json) を参照してください。

### 高速 API（バッチ読み / スカラ高速経路）

生成 API に加えて、バッチ読み（`ReadBatch` 等）、型完全一致の
スカラ経路、ゼロコピー span、一括 authoring 用 `WriteBatch` などの
手書き高速経路があります。使い分けと意味論は
[docs/features.md](docs/features.md) を参照してください。

### 並列処理（マルチインスタンスプール）

モジュール自体は単一スレッドのため、並列化は `UsdRuntimePool` で
複数インスタンスを使います（実測: open + バッチ読み24件が
8インスタンスで 3.41 倍）。詳細は
[docs/features.md](docs/features.md) を参照してください。

**English:** The module is single-threaded; `UsdRuntimePool` runs
N independent WASM instances sharing the one compiled module for
parallel throughput across independent files/stages. Handles
belong to the instance that created them.

### ステージキャッシュ（同じファイルの繰り返しオープン）

`UsdStageCache` で、同じファイルの繰り返しオープンでは合成済み
ステージがそのまま返ります（実測: Moana coral で約25倍）。
詳細は [docs/features.md](docs/features.md) を参照してください。

### 大きなツリーの遅延ミラー

初期ミラー集合を必要分だけに絞り、ペイロードの実体は
`SyncFile` / `SyncDependencies` で必要になった時点でコピーイン
できます（総量約3.1GB の Moana でも初期ミラー 22 ファイルで
open 可能）。詳細は [docs/features.md](docs/features.md) を参照してください。

### ホストファイル直接アクセス（実験的）

`UsdOptions.HostFileAccess = true` で、dataDir をミラーせず
ホストファイルを直接読み書きします（実測: Moana フル島の
ピーク RSS 約0.71GiB、全量ミラー時は約3.77GiB）。詳細は
[docs/features.md](docs/features.md) を参照してください。

### カスタムスキーマ（コードレス）

独自スキーマを C++ クラスとして書かず、スキーマ定義レイヤー
だけで追加できます（登録は `UsdOptions.PluginPaths`）。詳細は
[docs/features.md](docs/features.md) を参照してください。

### MaterialX

コア・Imaging の両モジュールが MaterialX に対応し（usdMtlx
プラグイン＋標準ライブラリ同梱）、`.mtlx` を直接開けるほか、
参照するアセットも解決できます。詳細は
[docs/features.md](docs/features.md) を参照してください。

### Imaging（オプション）: レンダリング向けデータ抽出

UsdImaging + Hydra を WASM 内で動かし、描画向けデータを抽出する
別モジュールです。**これはレンダラではありません**（WASM 内に
GL が無く HdStorm は動きません。「Hydra が抽出し、ホストが描く」
方針です）。対応外は `ExtractedScene.Unsupported` に理由付きで
報告されます。詳細は [docs/features.md](docs/features.md) を参照してください。

**English:** Optional imaging module + `UsdWasmSharp.Imaging`:
UsdImaging/Hydra runs inside WASM and a hand-written capture
delegate extracts render-ready data (meshes, primvars, instancing
basics, UsdPreviewSurface materials, cameras, lights). It is
**not** a renderer — no HdStorm, no GPU inside WASM; the host
renders. Unsupported geometry/subsets are reported, never
silently dropped.

## 性能サマリ

開発機 / .NET 8 で、同一 OpenUSD v26.11.1 のネイティブ C++
ビルドと同条件比較した中央値です（全ワークロードで
チェックサム一致）。詳細と計測条件は
[`docs/benchmarks.md`](docs/benchmarks.md) を参照してください。

| ワークロード | ネイティブ C++ | UsdWasmSharp |
|---|---:|---:|
| 起動（初期化、キャッシュ有） | 即時 | 約90ms（初回コンパイル〔キャッシュなし〕約8.7秒） |
| open（大シーン） | 10.5ms | 13.9ms（1.3×） |
| bulk 走査+全属性（バッチ） | 12.3ms | 25.0ms（2.0×） |
| traverse のみ（バッチ） | 0.137ms | 0.72ms（5.3×） |
| 属性 Get（高速経路） | 228ns | 570ns（2.5×） |
| authoring（2,000 Cube、バッチ書き） | 180–232ms | 243.2ms（約1.1–1.4×） |
| open_big 後 RSS | 約62MiB | 約118MiB |

読み方: ネイティブが勝つのは、C#側とWasmモジュール側の間を頻繁に行き来する細粒度アクセス
（traverse、prim 取得、大配列の往復）で、接近するのは OpenUSD
本体の処理が支配的な操作（open、authoring）です。代償（起動
コスト・細粒度アクセスの遅さ・下記の制約）と引き換えに得るのは、
単一ファイル配布、サンドボックス安全性、型付き C# API です。

## 制限事項

- **実験的**です。検証は、pxr との差分テスト（差分 leaf 比較
  1,654件全一致）、実 OSS アセット6件の差分確認、サンプル・
  検証デモ、ベンチマークまで実施済みですが、全 API の網羅
  テストではありません。静的推定のメソッドカバレッジは
  195 / 8,247 unique (class, method) pairs = **2.36%**
  （クラス 38/181）です。代表操作の意味論一致は強く保証
  できますが、8,850メソッドの大半（特にスキーマ属性対）は
  未実行です。
- enum は対応する C# enum 型として生成されます（26種:
  `UsdStageInitialLoadSet`、`SdfVariability`、`UsdListPosition`
  など。ワイヤ形式は従来どおり整数のまま）。`TfToken` /
  `SdfPath` の引数・戻り値は `string`（VtValue 内では
  `UsdToken` / `SdfPath` struct）。callback / listener、
  `TfType`、stream、span、proxy / view / iterator 系は
  生成対象外です。
- 生成 API のパス引数（`UsdStage.Open(string)` など）は
  **ホストのファイルパスではなくゲスト内のパス**です。
  ホストのファイルを開くには `UsdOptions.DataDirectory` 配下に
  置き、`UsdStage.OpenWasi(...)` か `UsdStage.Open("/data/...")`
  を使ってください。
- オブジェクト同一性: 同じ実体でも経路が違えば別ハンドル /
  別ラッパーになります。同一性は prim Path 等で判定して
  ください。基底型引数に派生ラッパーのハンドルは一般に
  渡せません。
- 1ランタイムへの全呼び出しが内部ロックで直列化されます。
  並列化は `UsdRuntimePool` のマルチインスタンス方式のみで、
  単一ステージ内は並列化されません。バッチ応答の解析も
  ロック保持中に行われるため、大きなバッチ読みの間は
  他スレッドが待たされます。
- **メモリと上限**: 線形メモリ上限（4GiB）に、ミラー済み総量 +
  作業メモリが収まる必要があります。作業メモリはシーン依存の
  ため総量の実効上限は一律ではありませんが、総量約3.1GB
  （3,277,024,210 bytes）の Moana Island Scene フル島
  （135,034 prim）は全量ミラーで open + 走査でき、ネイティブ
  pxr と prim 数・チェックサム一致を確認済みです（2026-12-22、
  ピーク RSS 約3.7GiB）。遅延ミラーで初期集合を絞れば上限は
  「実際にミラーした分 + 作業メモリ」に移ります。HostFileAccess
  （実験的）ではミラー自体が無くなり、上限は「実際に開いた分の
  作業メモリ」に移ります（同条件でピーク RSS 約0.71GiB）。上限を超える
  と初期化や open が UsdTrapException で失敗することが
  あります。プールで複数インスタンスを使う場合は、
  インスタンスごとに最大4GiB 級の見積もりが要ります。
  仮想メモリ予約の上限（既定32MiB/予約）を小さくしても RSS は
  下がらず、超過時は guest heap 破壊 → trap でインスタンス
  再利用不可です。crate の読み取りは pread で行われ、開いた
  crate が線形メモリへ mmap コピーされることはありません。
  単一ファイル自体の上限は無く、683MB の実 USD ファイルの
  open + 走査 + 一括読みをネイティブ pxr とチェックサム一致で
  確認済みです。単一バッファで開く `UsdStage.OpenBuffer` は
  .NET の配列上限のため単一ファイル 2GiB 未満までです。
- **遅延ミラーの静かな欠落**: 初期ミラーを絞った状態
  （`InitialMirrorFiles`、または opt-in した
  `_mirror_init.txt`）で、不足ファイルをコピーインせずに
  素の Open をすると、ペイロードツリーは例外なく静かに
  欠けます（不足はコンポジションの中で初めて分かり、
  `IsLoaded()` でも検出できません）。開く前に
  `UsdRuntime.SyncDependencies` で依存閉包を揃えるか、
  大規模シーンではミラーの無い `HostFileAccess` を
  推奨します。`_mirror_init.txt` は
  `UsdOptions.UseDataDirectoryMirrorManifest` を明示した
  ときだけ適用されます（2026-12-22 に挙動変更。以前は
  ファイルがあるだけで自動適用されていました）。適用の
  有無と初期ミラーのファイル数は
  `UsdRuntime.InitialMirrorManifestApplied` /
  `InitialMirrorFileCount` で確認できます。
- **span の寿命**: `TryGetArraySpan<T>` の span は次の API
  呼び出しで失効します。保持した span を失効後に読むのは
  未定義動作です（保持用は `TryGetArrayPooled<T>` / `Get`）。
- **バッチ書きの原子性**: `WriteBatch` はロールバック
  しません。部分失敗時は項目別ステータスで確認してください。
  `UsdStage.OpenBuffer` の root layer identifier は内容
  ハッシュ名になります。
- **外部ファイル参照**: dataDir 外を指す reference / payload 等は
  解決できません。多ファイルアセットは flatten するか、アセット
  一式を dataDir 配下に置いてください。MaterialX（.mtlx）
  ファイルは usdMtlx で開けるため、.mtlx を参照するアセットも
  dataDir 配下に置けば解決できます。
- 型不一致の属性 `Set` は `false` を返しますが、OpenUSD 側の
  Coding Error が stderr に出ることがあります。USDA export で
  スキーマ外属性の `custom` 接頭辞が落ちるという観測があり、
  同一引数での確定確認が残っています。往復で custom フラグを
  厳密に保ちたい場合は要検証です。
- 現行の生成対象181クラスのメソッド署名に C++ `long` /
  `unsigned long` を取るものは 0件 です（WASM の `long` は
  32bit のため、将来の OpenUSD で追加された場合は切り捨てが
  起こり得ます）。
- 動作確認は Linux x64 で行っています。Windows / macOS は
  CI でビルドと検証（verify・サンプル・テストスイート）を
  実行しています。

## セキュリティ上の利点

USD のパースと合成は WASM サンドボックスの中で実行されます。
信頼できない USD ファイルを読む場合、ネイティブライブラリを直接
プロセスに読み込む方式より攻撃面を小さくできます。ファイルアクセスは
WASI プリオープンで明示したディレクトリと、ホストから渡した
バッファに限られます。

## バージョン対応

| 項目 | 版 |
|---|---|
| UsdWasmSharp | 0.3.0 |
| OpenUSD | v26.11.1 |
| Emscripten | 7.0.5 |
| Wasmtime（NuGet） | 51.0.2 |
| .NET | 8.0 / 10.0 |

> Wasmtime 51.0.2 は Godot サンプルの Android 経路でも必要な版です
> （条件の詳細は `samples-godot/README.md` を参照）。

基準モジュール:  約18.3MB（18,351,529 bytes）
（OpenUSD 本体 -O3 + shim -Oz リンク）、
SHA-256 は [`native/usd_fullapi.wasm.sha256`](native/usd_fullapi.wasm.sha256)
を参照。これはローカルビルドの基準値で、Release 資産は CI で
再ビルドされるため数 KB 程度異なることがあります。Release 資産の
正確なサイズと SHA-256 は各 Release のノートと同梱の
`.sha256` 資産に記載されています。

## ビルド

再現ビルド手順は [BUILDING.md](BUILDING.md) を参照してください。
生成器（`tools/gen_fullapi.py`）が OpenUSD の C++ ヘッダから
C# バインディングと C++ shim を生成し、再生成時には g++ オラクル
照合（`tools/oracle_check.py`）が回帰チェックとして走ります。
OpenUSD の新版へは再生成 + 再ビルドで追随する設計ですが、
意味的変更の再検証が必要です（他バージョンでの実証は未実施）。

## 開発体制 / Development

本プロジェクトは、メンテナの指示・判断のもとで、LLM である
**Muse（Meta のパーソナル AI エージェント、モデルは Muse Wonder）**
が実装しました。本プロジェクトは Meta の公式プロジェクトではなく、
Meta からの承認・後援もありません。層ごとに区別すると次のとおりです。

- **設計と手書きコード**（生成器 `tools/gen_fullapi.py`、C# ランタイム、
  C++ shim、ビルドスクリプト、ドキュメント）: Muse がメンテナの
  指示を受けて書いたものです。人間が1行ずつレビューしたものでは
  ありません。
- **生成物**（`Generated.cs`、`shim_generated.cpp`）: 上記生成器が
  OpenUSD の C++ ヘッダから機械生成したもので、手書きでも
  LLM が1行ずつ書いたものでもありません。
- **OpenUSD 本体**: Pixar の成果物です。本プロジェクトはそれを
  WebAssembly 化して利用しているだけです。

検証範囲は、pxr との差分テスト（差分 leaf 1,654件全一致）、
高速 API 検証（バッチ142件 + バッチ書き47件）、実 OSS アセット
6件、サンプル・検証デモ、ネイティブ C++ との同条件ベンチまで
実施済みです。ただし全 API の網羅テストではなく、静的推定
メソッドカバレッジは2.36%です（制限事項も参照）。
不具合報告は歓迎しますが、LLM 実装であることを踏まえて
再現手順付きでお願いします。

**English:** This project was directed by the maintainer and implemented by
Muse, an LLM (Meta's personal AI agent, powered by the Muse Wonder
model), under the maintainer's direction. This project is not affiliated with or
endorsed by Meta. The
generator, runtime, shim, build scripts, and docs are LLM-written and
were not reviewed line by line by a human. `Generated.cs` and
`shim_generated.cpp` are machine-generated by that generator from the
OpenUSD C++ headers. OpenUSD itself is Pixar's work. Verification covers differential tests
vs pxr (1,654 differential leaves, all matched), fast-API
checks (142 batch + 47 write-batch), six real
OSS assets, samples, demo, and a native C++ comparison — but it is
not exhaustive API testing (static method-pair coverage estimate:
2.36%).

## ライセンス

自前コードは Apache License 2.0（[LICENSE](LICENSE)）です。
OpenUSD の Tomorrow Open Source Technology License 1.0 と同じ
許容的ライセンスの系統で、その精神を継承する選択です。
モジュールに含まれる第三者コンポーネントとそのライセンスは
[NOTICE](NOTICE) と [`licenses/`](licenses/) を参照してください。
無保証です（ライセンスの免責条項参照）。

## コントリビュート

[CONTRIBUTING.md](CONTRIBUTING.md) を参照してください。issue には
再現手順（最小の USD ファイルまたは生成コード、OS、.NET 版、
モジュールの SHA-256）を含めてください。
