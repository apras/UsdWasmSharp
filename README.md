# UsdWasmSharp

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

## 公式プロジェクトではありません / Not official

本プロジェクトは Pixar Animation Studios および Alliance for OpenUSD
(AOUSD) の公式プロジェクトではなく、両者からの承認・後援もありません。
OpenUSD は Pixar の商標です（OpenUSD is a trademark of Pixar）。
本プロジェクトは OpenUSD を基盤として利用する独立した実験的実装です。

This is not an official Pixar or AOUSD project and is not endorsed by
either. OpenUSD is a trademark of Pixar.

なお、NuGet にある無関係の "OpenUsd" .NET スタック
（marcschier/openusd-dotnet、ネイティブ C ABI 経由）とは別物です。
本プロジェクトの特徴は、OpenUSD 本体を WebAssembly サンドボックス
内で実行することと、C++ ヘッダから生成した全面 API カバレッジ
（94.8%）です。

UsdWasmSharp is unrelated to the "OpenUsd" .NET stack on NuGet
(marcschier/openusd-dotnet, native C ABI). Its differentiators are
running OpenUSD itself inside a WebAssembly sandbox and generated
full-API coverage (94.8%).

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

最小サンプルは [`sample/`](sample/)、テーマ別サンプル集（読み取り /
作成 / コンポジション / タイムサンプル / マテリアル・ライト /
リレーションシップ・メタデータ / エラー処理、各自己検証付き）は
[`samples/`](samples/) にあります（`bash samples/run_samples.sh`）。
検証プログラムは [`tests/Verification/`](tests/Verification/)、
pxr との差分テスト・実 OSS アセット・エラー系・ファズ的
ラウンドトリップを含むテストスイートは
[`tests/Suite/`](tests/Suite/) です。

### 初期化とモジュール探索・キャッシュ

- `Usd.Initialize()` は `usd_fullapi.wasm` を次の順で探します:
  環境変数 `USD_WASM_SHARP_WASM_PATH` → アプリのベースディレクトリ →
  `runtimes/any/native/` 配下 → カレントディレクトリ → 親方向への探索。
  見つからない場合は探索したパス一覧を含む例外を投げます。
- 明示指定も可能です:
  `UsdRuntime.Initialize(new UsdOptions { WasmPath = ..., `
  `DataDirectory = ..., ModuleCachePath = ... })`。
  `DataDirectory` は WASI プリオープン（ゲスト `/data`）として
  `UsdStage.OpenWasi(relativePath)` から使えます。
- **キャッシュ方針**: 初回実行時にモジュール（約15.9MB、
  Brotli 圧縮で約2.17MB）をコンパイル（約16.5秒）し、
  シリアライズ済みキャッシュ（約61.3MB）をユーザーキャッシュ
  ディレクトリに保存します。2回目以降の初期化は約90ms です
  （dataDir のミラー分を含む。ミラー代償は dataDir 総量に比例）。
  冷間コンパイルはモジュールを小さくしても約15〜16秒で頭打ちに
  なるため、初回キャッシュ生成が前提の設計です。キャッシュはモジュール内容ハッシュ + Wasmtime 版 +
  アーキテクチャでキー付けされ、壊れている・互換性がない場合は
  自動で再コンパイルにフォールバックします。明示指定した
  `ModuleCachePath` はこのバージョンキー付けの対象外なので、
  ライブラリ更新でエンジン設定が変わった場合は旧キャッシュ
  ファイルを削除してください（残っていても読み込める場合が
  あり、その場合は新しい設定の利点を受けられません）。
  初回コンパイルを行ったプロセスは、キャッシュ生成後も
  常駐メモリがキャッシュヒット時より約250MiB多く残り得ます。
  メモリが厳しい環境では、初回実行後に再起動するか、
  子プロセスでキャッシュを生成してから本プロセスを
  起動してください。
- **配布形態**: ソースは GitHub リポジトリ
  [apras/UsdWasmSharp](https://github.com/apras/UsdWasmSharp)、
  モジュール本体は GitHub Releases で配布します（Brotli 圧縮 約2.17MB + sha256）。
  モジュール本体は git 履歴に入れず、
  [`native/usd_fullapi.wasm.sha256`](native/usd_fullapi.wasm.sha256)
  にハッシュを記録しています。取得は
  `bash scripts/fetch-module.sh`（Windows は
  `scripts/fetch-module.ps1`）で、ダウンロード後に sha256 を
  検証してから配置します。ライブラリが勝手にダウンロードする
  ことはありません。NuGet 配布は反応を見てから検討します。
  モジュールは [BUILDING.md](BUILDING.md) の手順で再ビルドも
  できます。リリース手順は
  [docs/RELEASING.md](docs/RELEASING.md) 参照。

### 大きなツリーの遅延ミラー（ペイロード単位のオンデマンド読み込み）

既定では Initialize は dataDir 全体をゲストへミラーしますが、
初期ミラー集合を「開くのに必要なファイルだけ」に絞り、
ペイロードの実体は必要になった時点でコピーインできます。
USD 自身のペイロード／遅延ロードの発想を、ファイル配置の
層にそのまま持ち込んだものです。

- 初期集合の指定（どちらか一方。オプション指定が優先）:
  - dataDir 直下に `_mirror_init.txt` を置く
    （1行に1つの相対パス、`#` 始まりはコメント）。
  - `UsdOptions.InitialMirrorFiles` に相対パスのリストを渡す
    （空リスト = 何もミラーしない。`null` = 従来どおり全量）。
  どちらも無ければ従来どおり全量ミラーで、既存の使い方の
  挙動は変わりません。
- 開き方: `UsdStage.Open(path, loadPolicy: LoadNone)` で
  骨格だけ開きます。まだミラーされていないペイロードを
  Load すると、例外にはならず USD の警告が出て、その prim には
  ペイロードの中身が合成されないだけです（USD 標準の
  missing payload の意味論そのまま）。
- コピーイン: `UsdRuntime.SyncFile("sub/payload.usda")`
  （成功で 0、失敗は例外）/ `UsdRuntime.SyncDirectory("elements/isCoral")`
  （コピーしたファイル数を返す）。コピーインしたファイルは
  初期ミラーと同じ扱いで登録されるため、編集後の
  `SyncDataDir()` 書き戻しも効きます。再 Sync はホスト側の
  編集を取り込みます（削除の伝播はありません）。
- ロード: コピーイン後に素の `Load` を再試行しても効きません
  （失敗したロードは prim index にキャッシュされ、ファイルが
  増えても再解決されない）。`Unload` を挟むのが正解で、
  合成ヘルパー `stage.LoadOnDemand(primPath, dataSubtree)` が
  Sync → Unload → Load をまとめて行います。Sync の粒度は
  ペイロードの置かれたサブツリーが実用的です（ペイロード自身の
  参照は同じサブツリー内にあります）。
- 成功判定: `UsdPrim.IsLoaded()` は「ロード状態」であって
  合成の成否ではありません（開けなかったペイロードでも
  loaded と出ます）。中身（子 prim や属性値）があるかで
  判定してください。
- プール: `UsdRuntimePoolOptions.InitialMirrorFiles` と
  リースの `SyncFile` / `SyncDirectory` が同じ形で使えます。

実測（Moana Island Scene、総量 3,277,024,210 bytes のツリー）:
初期ミラー 22 ファイル / 81,247 bytes で初期化し、LoadNone で
187 prims を開き（ネイティブ pxr と一致）、
`SyncDirectory("elements/isCoral")`（104 ファイル /
435,337,076 bytes、0.75 秒）ののち `LoadOnDemand` で
114,177 prims、サブツリー一括読み 728,486 属性まで
ネイティブと一致を確認しました。全量ミラーでは初期化自体が
上限に当たっていたツリーです。

## カスタムスキーマ（コードレス）

独自スキーマを C++ クラスとして書かず、スキーマ定義レイヤーだけで
追加する「コードレススキーマ」に対応しています。usdGenSchema が
生成するのと同じ形式の `plugInfo.json` と
`resources/generatedSchema.usda`（fallback 値を含むクラス定義）を
プラグインディレクトリに用意し、データディレクトリ内に配置して、
初期化時に登録します。

```csharp
using UsdWasmSharp;

Usd.Initialize(new UsdOptions
{
    DataDirectory = "data",                      // ゲスト /data になるフォルダ
    PluginPaths = new[] { "plugins/MySchemas" }, // DataDirectory からの相対パス
});

using var stage = UsdStage.CreateInMemory();
using var prim = stage.DefinePrim("/Widget", "MyWidget"); // 自作スキーマの型名がそのまま使える
using var size = prim.GetAttribute("size");               // fallback 値も解決される
```

使うときの注意:

- `PluginPaths` の各要素は **plugInfo.json を含むディレクトリ
  そのもの**を指してください。親ディレクトリは走査されません。
- プラグインディレクトリは DataDirectory の下に置く必要があります
  （ゲストにミラーされるのは /data 配下のため）。DataDirectory
  配下の絶対パスや、`/data/...` のゲストパスでも指定できます。
- スキーマの TfType 名と schemaIdentifier を同じ名前にすると
  エイリアス競合で登録に失敗します。本家の慣習どおり、TfType は
  `MyLibWidget` のような接頭辞付き、識別子は `MyWidget` のように
  分けてください。
- 一般のゲスト環境変数は `UsdOptions.EnvironmentVariables` で
  渡せます（`PXR_PLUGINPATH_NAME` を直接指定しても登録できます）。
  プール（`UsdRuntimePoolOptions`）にも同じ2つのオプションが
  あります。
- C++ クラスとしてコンパイルする方式（usdGenSchema → モジュール
  再ビルドへの組み込み）は、ライブラリ利用者のフローではなく
  上級パスです。

検証はテストスイート（`tests/Suite`）の custom-schema エリアで
行っています（ネイティブ pxr の ground truth と一致を確認）。

## Imaging（オプション）: レンダリング向けデータ抽出

コアとは別に、**任意の imaging モジュール**
（`native/usd_imaging.wasm`、14,177,192 bytes (約14.2MB、Brotli 圧縮で 2,335,624 bytes)）と
`UsdWasmSharp.Imaging` パッケージがあります。コアのモジュールと
利用者は影響を受けません。

中身は OpenUSD の UsdImaging + Hydra レンダインデックスを WASM 内で
動かし、手書きのキャプチャデリゲートで「描画に必要なデータ」を
取り出すものです。公開 API は全面生成ではなく、データクラスを
厳選生成 + 抽出 API 手書きという構成です。

```csharp
using UsdWasmSharp.Imaging;

ImagingRuntime.Initialize();  // usd_imaging.wasm を自動探索
var scene = ImagingStage.Open("scene.usdc").Extract();
foreach (var mesh in scene.Meshes)
    Console.WriteLine($"{mesh.Path}: {mesh.Points.Length} points, " +
                      $"material={mesh.MaterialPath}");
foreach (var mat in scene.Materials)
    Console.WriteLine($"{mat.Path}: diffuse=" +
        string.Join(",", mat.PreviewSurface()?.DiffuseColor ?? []));
ImagingRuntime.Shutdown();
```

抽出できるもの: メッシュ（トポロジ・頂点・法線・primvar 全般・
ワールド変換・マテリアル束縛）、PointInstancer のインスタンシング
基礎（instance indices / instance primvars / 合成済みワールド変換）、
UsdPreviewSurface のパラメータとマテリアルネットワーク、
カメラ（Hydra 報告値 = scene unit の 1/10。mm 換算プロパティ付き）、
ライト（型・パラメータ・変換）。

**これはレンダラではありません。** WASM 内で HdStorm は動きません
（GL が無いため）。方針は「Hydra が抽出し、ホストが描く」です。
ホスト側で描く実演として、抽出データだけで CPU ラスタライズして
PNG を出すサンプル [`samples/RenderPreview/`](samples/RenderPreview/)
があります（`bash samples/run_imaging_sample.sh`）。

制限（黙って落とさず `ExtractedScene.Unsupported` に理由付きで
報告されるものを含む）:

- 対応外ジオメトリ: Points / BasisCurves / NurbsCurves / Volume は
  抽出されず unsupported として報告される。
- GeomSubset 単位のマテリアル分割は未対応（親メッシュは
  subset なしで抽出され、subset は unsupported として報告される）。
- ネストしたインスタンシングは未対応（報告され、変換は省略される）。
- 時刻は Default のみ（アニメーション抽出は未対応）。
- ステージは単一ファイル前提。外部参照・ペイロードを含むステージは
  コア API 側の WASI ミラー経路が imaging にはまだ無いため未対応。
- マテリアルは束縛されたものだけが populated される（Hydra の仕様）。
  UsdPreviewSurface 以外のシェーダのパラメータはネットワークの
  ノード情報として得られるが、意味解釈はホスト側の仕事。
- 法線は subdivisionScheme="none" のときだけ Hydra から流れる
  （OpenSubdiv による細分割面の生成はホスト側レンダラの仕事）。
- primvar の `TypeName` は Vt 型名（例 `VtArray<float>`）で、
  Sdf 型名（`float[]`）ではない。
- インスタンシングされたプロトタイプは、Hydra の
  instancer-scoped な rprim ID（例 `/World/Copies/proto0_Box_id0`）
  で別メッシュとして現れ、元のプロトタイプも非インスタンスとして
  抽出される。対応付けは `InstancerPath` で行う。

ビルドは `bash scripts/build-imaging-module.sh`、取得は
`bash scripts/fetch-imaging-module.sh`、テストは
`bash tests/Imaging/run_imaging_tests.sh` です。詳細は
[BUILDING.md](BUILDING.md) の "Imaging module" 節を参照。

**English:** Optional imaging module + `UsdWasmSharp.Imaging`:
UsdImaging/Hydra runs inside WASM and a hand-written capture delegate
extracts render-ready data (meshes, primvars, instancing basics,
UsdPreviewSurface materials, cameras, lights). It is **not** a
renderer — no HdStorm, no GPU inside WASM; the host renders.
Unsupported geometry/subsets are reported, never silently dropped.

## カバレッジ

| 項目 | 数 |
|---|---:|
| 対象クラス | 181 |
| 生成メソッド | 8,850 / 9,335（94.8%） |
| 生成コンストラクタ | 283 / 320 |
| 生成 export | 12,869（総 export 12,901） |

除外 485 メソッドの主な内訳: 戻り値 `UsdPrimDefinition*` 101件
（コピー不可）、`TfType` 引数/戻り値 42件、`SdfDictionaryProxy` 17件、
`ArResolverContext` 15件、`Usd_PrimFlagsPredicate` 13件、
`SdfSchemaBase` 11件、C# 署名重複 11件、`ostream` 10件。
残りは proxy/view/iterator/callback 等の小口です。
詳細は [`docs/coverage.json`](docs/coverage.json) を参照してください。

## 高速 API（バッチ読み / スカラ高速経路）

生成 API に加えて、手書きの高速経路があります（いずれも追加的で、
生成 API の意味論は不変）:

```csharp
// サブツリー全体を1回の境界呼び出しで読む（ハンドル生成なし）
UsdBatchResult batch = stage.ReadBatch(new UsdBatchReadOptions
{
    RootPath = "/World",          // 既定 "/"
    AuthoredAttributesOnly = false,
    MaxPrims = 0,                 // 0 = 無制限（Truncated で通知）
});
foreach (UsdBatchPrim prim in batch.Prims)
    Console.WriteLine($"{prim.Path} ({prim.TypeName})");

// 完全一致型のみ・変換なしのスカラ高速経路
if (sizeAttr.TryGetDouble(out double size)) { /* ... */ }
sizeAttr.SetDouble(4.5);          // 型不一致なら false（値は不変）

// ハンドル生成なしの prim 情報
if (stage.TryGetPrimInfo("/World/Cube", out UsdPrimInfo info)) { /* ... */ }

// struct レコード版バッチ読み（per-record alloc なし）
UsdBatchStructResult batch2 = stage.ReadBatchStruct();

// 配列のゼロコピー span（次回 API 呼び出しで失効。下記寿命規則参照）
if (pointsAttr.TryGetArraySpan<Vec3f>(out var lease) && lease != null)
{
    using (lease)
        Console.WriteLine(lease.Span.Length); // 次の API 呼び出し前に使う
}

// バッチ書き（構築・一括 authoring 用。原子性なし、下記参照）
var write = new UsdWriteBatch()
    .DefinePrim("/World/Box", "Cube")
    .CreateAndSetAttribute("/World/Box", "size", "double", 2.0, custom: false);
UsdWriteBatchResult written = stage.WriteBatch(write);
```

使い分け: **スカラー主体**の全属性走査は `ReadBatch` /
`ReadBatchStruct` が速く、**大配列主体**（メッシュ点列など）は
生成 API の `Get`（POD 配列 memcpy 化済み）や
`TryGetArraySpan<T>` / `TryGetArrayPooled<T>` が速いです
（下表 chess bulk: 旧 API 15.7ms vs バッチ 18.8ms）。
`TryGetDouble` 等は完全一致型のみで変換しません（値なし・型不一致は
`false`）。`Get<T>()` は高速経路を試し、必要なら従来経路へ
フォールバックします。バッチの上限到達時は走査を停止し
`Truncated=true`、root prim は述語に関わらず常に含まれます。
バッチ応答の解析は内部ロック（Gate）保持中に行われるため、
並行利用では他スレッドの API 呼び出しがその間待たされます。

**span の寿命規則**: `TryGetArraySpan<T>` が返す
`ReadOnlySpan<T>` は WASM 線形メモリへのゼロコピー参照で、
**次の API 呼び出しで失効**します（generation チェックは
取得時にのみ働きます）。失効後に保持した span を読むのは
未定義動作で、解放・再利用されたバッファの無関係な
データが見えることもあります。呼び出しを跨いで保持したい場合は
`TryGetArrayPooled<T>`（ArrayPool、返却必須）か通常の `Get`
を使ってください。

**バッチ書きの意味論**: `WriteBatch` は **原子性がありません**
（ロールバックしません）。既定では全アイテムを順に試行し、
項目別ステータス（Success / Failed / NotAttempted + エラー文）を
返します。`StopOnFirstError` で最初の失敗で停止できます。
全体が不正なリクエストや dispose 済み stage では例外となり、
何も適用されません。関係・メタデータ・primvar・variant・参照等の
authoring は未対応で、生成 API を使ってください。使い分けは
**構築・一括 authoring は `WriteBatch`、保持ハンドルの繰り返し
更新は高速スカラー `SetDouble` 等**です（authoring は USD 本体が
支配的で、境界跨ぎを1回にしても改善は約8%でした）。

**メモリ使用量と仮想メモリ予約の上限**: Linux x64・
キャッシュヒット時の実測で、初期化直後（after_init）RSS は
約112MiB、open_big 後は約118MiB、big_test を保持したままの
チェスセット bulk 後は約160MiBです。RSS には共有クリーン
ページ（実測で約37MiB）が含まれるため、実コストは PSS の方が
低く出ます。Initialize 後は既定でホスト側 glibc arena の
free 保持分を OS へ返します（Linux 以外では no-op。
`UsdOptions.TrimHostAllocatorAfterInitialize = false` で
無効化可）。大きな batch 結果バッファも復号後・次回の小さい
呼び出しで解放され、`UsdRuntime.TrimBuffers()` で明示解放も
できます。さらに絞りたい場合は
`UsdOptions.LowMemory = true`（プールは
`UsdRuntimePoolOptions.LowMemory = true`）で、結果バッファの
解放閾値、batch 予約 hint、scratch 保持閾値を下げられます。

SdfPath ノードプールは 256MiB + 320MiB の仮想メモリを
予約します。native では仮想のみですが、Emscripten 上では
そのまま実確保化して RSS が約710MB に膨らんでいました。
現在は予約ごとに上限付き backing（既定 **32MiB/予約**、
prim 約209万 / prop 約168万ノード分）に差し替えています。
`UsdRuntime.SetVirtualMemoryReserveCap(bytes)` で変更できますが
（0 = 上限無効、Initialize 後・stage を開く前に呼ぶこと）、
小さくしても backing が未タッチのため RSS は下がらず、
線形メモリの footprint と収容ノード数だけが減ります。
**警告**: 上限超過はきれいなエラーではなく、guest heap の
破壊から trap となり、そのインスタンスは再利用できません。
容量が確実に収まる場合以外は既定の32MiBを維持してください。
168万 prop ノード級の実シーンは未検証です。

**OpenBuffer のレイヤ識別子**: `UsdStage.OpenBuffer` は内容アドレス
方式（ハッシュ名）の内部ファイルを使うため、root layer の
identifier がハッシュ名になります（繰り返し open でのメモリ蓄積を
止めるための観測可能な変更です）。

## 並列処理（マルチインスタンスプール）

WASM モジュール自体は単一スレッドです（WASM スレッドは現行の
Wasmtime スタックではホストできません）。そのため1つのランタイム
への呼び出しは内部ロックで直列化されます。複数スレッドから呼ぶ
こと自体は安全ですが、並列にはなりません。

独立した作業（ファイルごと・ステージごと）を並列化するには
`UsdRuntimePool` を使います。コンパイル済みモジュールを共有する
独立した WASM インスタンス（各自 Store・線形メモリ・ハンドル表を
持つ）を複数持ち、リースしたインスタンス上で通常の API がそのまま
動きます:

```csharp
Usd.Initialize();
using var pool = UsdRuntimePool.Create(4);

var results = files.AsParallel().Select(f => pool.Run(() =>
{
    using var stage = UsdStage.OpenBuffer(File.ReadAllBytes(f));
    return stage.ReadBatch().Prims.Count;
})).ToArray();
```

- `pool.Run(work)` / `pool.RunAsync(work)` がリース取得・返却を
  担います。明示的に取る場合は `using var lease = pool.Lease();`
  （空きがなければブロック、`TryLease(timeout)` もあります）。
- **ハンドルは作成したインスタンス専用**です。リースの外や別
  リースで使うと `InvalidOperationException` になります
  （Dispose だけはどこからでも可）。ステージを跨いで渡すのではなく、
  作業単位ごとに開いてください。
- プール作成は安価です（モジュール共有、インスタンス化のみで
  1つ約6ms）。メモリはインスタンス数に比例します: 大きなステージを
  開いてバッチ読みした状態で1インスタンスあたり RSS 約15〜20MB
  増（デフォルトランタイム込みの全体で、8インスタンス時 約266MB）。
  コア数を超えるプールはメモリだけ増えます。
- `dataDir` をプールに渡すこともできますが、ミラーと
  `SyncDataDir` はインスタンスごとに独立するため、同じパスへの
  並行書き込みは競合します。並列作業では `OpenBuffer` か
  インスタンスごとの別ディレクトリが素直です。
- メモリを絞りたい場合は `UsdRuntimePoolOptions.LowMemory`
  を有効化できます（結果バッファ解放・batch hint・scratch
  保持閾値を各インスタンスで下げます。予約上限は不変です）。
- プールを Dispose してから `Usd.Shutdown()` してください
  （プール生存中の Shutdown は例外になります）。

実測（開発機、固定総作業量、5ラウンド中央値、
チェックサム全一致）: big_test open+バッチ読み24件は
2/4/8インスタンスで **1.82 / 2.82 / 3.41倍**、チェスセット
open+バッチ読み24件は **1.78 / 2.77 / 3.35倍**、authoring
（2000 Cube 構築）16件は **1.95 / 3.66 / 4.93倍**でした。
単一ステージ内の処理は速くなりません（コンポジションの TBB 並列に
相当するものはありません）。効くのは独立作業のスループットです。

**English:** The WASM module is single-threaded, so one runtime
serializes all calls. `UsdRuntimePool` runs N independent WASM
instances sharing the one compiled module (about 6 ms to create
each, roughly 15-20 MB RSS each with a large stage open) for
parallel throughput across independent files/stages. Handles belong
to the instance that created them; cross-instance use throws.
Measured speedups at 2/4/8 instances: 1.8/2.8/3.4x (big scene
open+batch read), 1.8/2.8/3.4x (chess set), 2.0/3.7/4.9x
(authoring). A single stage does not get faster.
`UsdRuntimePoolOptions.LowMemory` lowers per-instance buffer
retention thresholds without changing the reserve cap.

## 同じファイルの繰り返しオープン（ステージキャッシュ）

同じファイルを何度も開くワークロード（プレビューの再生成、
バリデーションの再実行など）では、`UsdStageCache` を使うと
2回目以降のオープンが合成済みステージの再利用になります:

```csharp
using var cache = new UsdStageCache();
using var stage1 = cache.OpenWasi("scene.usda");   // 合成が走る
using var stage2 = cache.OpenWasi("scene.usda");   // 同じステージが返る
```

- 開き方は `Open` / `OpenWasi` / `OpenBuffer` の3形状で、
  `UsdStage` 側の対応する開き方と同じ引数です。キャッシュ自体は
  生成バインディングのクラスで、`Size()` / `Contains(stage)` /
  `Erase(stage)` / `EraseAll(…)` / `Clear()` もそのまま使えます。
- **ヒット時は同じステージそのもの**が返ります（ラッパーだけが
  新しいハンドル）。片方のラッパーでの編集はもう片方からも見え、
  ロード状態も共有されます。
- マッチングは USD 本来の規則です: ルートレイヤー・セッション
  レイヤー・リゾルバコンテキスト・（あれば）ステージ人口マスクが
  一致すればヒットします。**`InitialLoadSet` はマッチングに
  含まれません** — `LoadNone` で開いたステージを `LoadAll` で
  開き直しても、キャッシュヒット時はそのまま（ペイロードは
  未ロードのまま）返ります。ロードセットが効くのはステージが
  新規作成されるときだけです。
- キャッシュはランタイムインスタンスごとです。プールの別リース
  とは共有されません（別リースのキャッシュを使うと
  `InvalidOperationException`）。永続化はしません（プロセス内
  のみ）— OpenUSD の `UsdStageCache` そのままの意味論です。
- 実測（本番モジュール、C# API 経由の open+traverse、
  同一プロセスで同一ファイルを繰り返しオープン）:
  museum（12,019 prims）722 ms → 5.8 ms（約125倍）、
  Moana coral（113,967 prims）2,355 ms → 93 ms（約25倍）。
  繰り返し側の残りコストはほぼ traverse のハンドル往復で、
  オープン自体はミリ秒未満です。初回オープンのコストは
  消えません（レイヤーの初回タッチが支配的）。別ファイルを
  次々に開く作業には効かず、そちらはプール（上の節）の
  担当です。再測定は `tests/StageCachePerf`（opt-in、
  スイートには含めない）でできます。

**English:** For repeated opens of the same file, `UsdStageCache`
(the generated binding class) gains hand-written `Open` /
`OpenWasi` / `OpenBuffer` overloads that bind it during the open
— `UsdStageCacheContext` is scoped RAII and cannot be generated.
A hit returns the same stage (a fresh wrapper handle over it):
edits and load state are shared, `Size()` does not grow, and the
initial load set is not part of matching (a `LoadAll` re-open of a
`LoadNone` stage returns it still unloaded — USD's own semantics).
Caches are per runtime instance and in-memory only. Measured on
the production module (open+traverse through the C# API):
museum 722 ms → 5.8 ms (~125x), Moana coral 2,355 ms → 93 ms
(~25x) for repeat opens — the repeat remainder is the traverse's
handle round-trips; the open itself is sub-millisecond. First
opens are unchanged. Re-measure with the opt-in
`tests/StageCachePerf` program.

## 性能とネイティブ C++ OpenUSD との比較

開発機 / .NET 8.0.124、交互計測（新規プロセス、中央値、
負荷約1.0〜1.1。最適化第2弾の値は5ラウンド、ネイティブ列は
前回計測の引用）。ネイティブは同一 OpenUSD v26.11.1 の C++
コアビルド（Release、共有ライブラリ、imaging/python 無し）。
全ワークロードでチェックサム一致。ネイティブは合成に TBB 並列を
使え、WASM は単一スレッドです。詳細は
[`docs/benchmarks.md`](docs/benchmarks.md)。

なお上表の数値は .NET 8 での計測です。.NET 10 でも同一条件で
再計測しており、大半のワークロードは同等〜数%高速でした
（ライブラリは net8.0;net10.0 マルチターゲット、アプリは
net10.0）。例外として配列読みは経路で差が出ます：generic な
`Get` 経路は .NET 10 で約44%低速、ゼロコピー span 経路
（`TryGetArraySpan<T>`）は約2.6倍高速でした。配列読みは
span 経路の利用を推奨します。

| ワークロード | ネイティブ C++ | UsdWasmSharp | 比（WASM/native） |
|---|---:|---:|---:|
| 起動（初期化、キャッシュ有） | 即時（ローダ分除く） | 89ms | — |
| open（大シーン） | 10.5ms | 13.9ms | 1.3× |
| 属性 Get（高速経路） | 228ns | 570ns | 2.5× |
| 属性 Set（高速経路） | 2,529ns | 4,176ns | 1.7× |
| prim 情報取得 | 233ns | 1,561ns | 6.7× |
| bulk 走査+全属性（バッチ） | 12.3ms | 25.0ms（struct 22.9ms） | 2.0× |
| traverse のみ（バッチ） | 0.137ms | 0.72ms | 5.3× |
| 50,000点配列 読み | 0.038ms | 0.44ms（span 0.15ms） | 12×（span 4×） |
| 50,000点配列 書き | 0.087ms | 0.39ms | 4.5× |
| チェスセット open | 0.84ms | 1.98ms | 2.4× |
| チェスセット bulk（旧API+POD） | 3.98ms | 15.7ms（バッチ 18.8ms） | 3.9× |
| authoring（2,000 Cube 定義、バッチ書き） | 180–232ms | 243.2ms | 約1.1–1.4× |
| open_big RSS | 約62MB | 約118MiB | 約2.0× |
| チェスセット bulk 後 RSS | 約62MB | 約160MiB | 約2.7× |

読み方: **ネイティブが勝つ**のは境界を頻繁に跨ぐ細粒度
アクセス（traverse、prim 取得、大配列の往復）で、差はそのまま
出ます。**接近する**のは OpenUSD 本体の処理が支配的な操作
（open、authoring、export は概ね1.1〜1.5×）です。メモリは
仮想メモリ予約の上限化とホスト側バッファ解放で
open_big RSS 約118MiB まで下がり、
残差は主に Wasmtime コンパイル済みコード等のホスト側です。
冷間起動はキャッシュ無しで約16.5秒、キャッシュ有で約90ms。以前の
pythonnet ファサード比較では定常読み取りで全面優位でした
（bulk 49.1ms vs 229ms 等。最適化前の数値、`docs/benchmarks.md`）。

### 特性比較

| 項目 | ネイティブ C++ OpenUSD | UsdWasmSharp |
|---|---|---|
| API カバレッジ | 全 API（imaging/Hydra・ツール含む） | コア生成 94.8%（imaging/Hydra・MaterialX 無し） |
| スレッド | TBB 並列合成・並列処理可 | 1ランタイムは単一スレッド（直列化）。独立作業は UsdRuntimePool でマルチインスタンス並列可 |
| 配布 | プラットフォーム別ネイティブライブラリ＋プラグインツリー（実測 lib 約79MB / .so 65個） | 単一 .wasm 15.9MB（Brotli 約2.17MB）＋ Wasmtime NuGet |
| サンドボックス | プロセス内実行、フルファイルアクセス | WASM 内実行、アクセスは WASI プリオープンとバッファのみ |
| 起動 | 即時 | 冷間約16.5秒 → キャッシュ後約90ms |
| メモリ | ベンチ peak RSS 約62MB | after_init RSS 約112MiB、open_big 約118MiB、チェス bulk 後 約160MiB（予約上限既定32MiB/予約） |
| 言語 | C++ / Python (pxr) | 型付き C#（補完可）、Python 不要 |
| 外部参照 | フルリゾルバ | dataDir 内ミラー経由。dataDir 外の参照は解決不可（flatten か dataDir 内配置が前提） |

代償（起動コスト・細粒度アクセスの遅さ・多ファイル制約）と
引き換えに得るのは、単一ファイル配布、サンドボックス安全性、
型付き C# API です。シーン一括読み処理では十分実用的で、
pxr 直接より速い位置にありますが、全属性を C# ループで舐める・
大配列を往復させる用途ではネイティブとの差が残ります。

**English — native comparison:** Measured on the development machine (.NET 8),
interleaved rounds, medians, checksums matched.
The table values were measured on .NET 8; the same workloads
were re-measured on .NET 10 (library multi-targets
net8.0;net10.0, apps run on net10.0) and were mostly equal or
a few percent faster. One exception: array reads differ by
path — the generic `Get` path is ~44% slower on .NET 10 while
the zero-copy span path (`TryGetArraySpan<T>`) is ~2.6x
faster, so prefer the span path for array reads.
(round-2 values from 5 rounds at load ~1.1; native column quoted
from the previous measurement). Native is the same OpenUSD
v26.11.1 C++ core build (Release, shared libs, no imaging/Python;
TBB-parallel composition vs single-threaded WASM). Native wins
fine-grained boundary-heavy access (traverse 5.3×, prim info
6.7×, 50k array read 12× / span 4×, chess bulk 3.9×);
core-dominated operations are close (open_big 1.3×, authoring /
export ~1.1–1.5×). Bulk batch read is 25.0 ms (struct records
22.9 ms) vs native 12.3 ms (~2.0×); fast scalar Get 570 ns vs
228 ns (2.5×); array write 0.39 ms vs 0.087 ms. Startup: native
immediate, WASM ~16.5 s cold / ~90 ms cached. Memory (Linux x64,
cache hit): after-init RSS is ~112 MiB, open_big ~118 MiB, and
chess bulk (with big_test still open) ~160 MiB vs native ~62 MB.
RSS includes roughly 37 MiB of shared clean pages, so PSS is
lower and closer to the incremental cost. After Initialize the
library returns free glibc arena memory to the OS by default
(no-op off Linux; opt out with
`UsdOptions.TrimHostAllocatorAfterInitialize = false`), large
batch result buffers are released after decode / on the next
small call, and `UsdRuntime.TrimBuffers()` releases retained
buffers explicitly. `UsdOptions.LowMemory` /
`UsdRuntimePoolOptions.LowMemory` lower the buffer-retention
thresholds further. The SdfPath node pools reserve
256 MiB + 320 MiB of virtual memory, which became fully resident
under Emscripten (~710 MB RSS); the shim caps each reservation's
backing (default 32 MiB per reservation,
`UsdRuntime.SetVirtualMemoryReserveCap`, 0 disables). Lowering
the cap does not reduce RSS (the backing is untouched until
used); it only shrinks linear-memory footprint and node capacity
(default ≈2.09M prim / 1.68M prop nodes). **Warning:** exceeding
the cap corrupts the guest heap and traps, and the instance is
unusable afterwards — keep the 32 MiB default unless scene sizes
are known to fit. A process that performs the first-run compile
can stay ~250 MiB above a cache-hit process; restart after the
first run, or generate the cache in a subprocess, when memory is
tight. An explicit `ModuleCachePath` is not version-keyed:
delete the old cache file after upgrading when the engine
configuration changes. Coverage: native full API incl.
imaging/Hydra vs generated core 94.8% (no imaging/MaterialX).
Deployment: per-platform native libs + plugin tree (~79 MB,
65 .so measured) vs a single 15.9 MB .wasm (~2.17 MB brotli) +
Wasmtime NuGet. Sandbox: native runs in-process with full
filesystem access; WASM confines access to the WASI preopen and
host-passed buffers. External references outside the data
directory do not resolve in WASM (flatten, or place assets under
the data directory). Fast APIs: `ReadBatch`/`ReadBatchStruct`
(batch parse holds the internal Gate, so concurrent callers
wait), `TryGetArraySpan<T>` (zero-copy span, invalidated by the
next API call; reading a retained span afterwards is undefined
behaviour and may observe unrelated data from a freed/reused
buffer — use `TryGetArrayPooled<T>` or `Get` to keep data),
and `WriteBatch` (non-atomic, per-item status, no rollback;
bulk authoring only — repeated updates through held handles are
faster with the fast scalar setters). `OpenBuffer` root-layer
identifiers are content-hash names. The trade: startup cost and
fine-grained latency in exchange for single-file deployment,
sandbox safety, and a typed C# API.

## 制限事項

- **実験的**です。検証は、pxr との差分テスト（内部チェック173件 +
  差分 leaf 比較1,654件全一致）、実 OSS アセット6件の差分確認、
  サンプル・検証デモ、ベンチマークまで実施済みですが、全 API の
  網羅テストではありません。静的推定のメソッドカバレッジは
  181 / 8,247 unique (class, method) pairs = **2.19%**
  （クラス 38/181）。代表操作の意味論一致は強く保証できますが、
  8,850メソッドの大半（特にスキーマ属性対）は未実行です。
- enum は対応する C# enum 型として生成されます（26種:
  `UsdStageInitialLoadSet`、`SdfVariability`、`UsdListPosition`
  など。ワイヤ形式は従来どおり整数のまま）。`TfToken` /
  `SdfPath` の引数・戻り値は `string`（VtValue 内では
  `UsdToken` / `SdfPath` struct）。
- 生成 API のパス引数（`UsdStage.Open(string)` など）は
  **ホストのファイルパスではなくゲスト内のパス**です。
  ホストのファイルを開くには `UsdOptions.DataDirectory` 配下に
  置き、`UsdStage.OpenWasi("data/...")`（DataDirectory からの
  相対）か `UsdStage.Open("/data/...")`（ゲスト絶対パス）を
  使ってください。
- callback / listener、`TfType`、stream、span、proxy/view/iterator 系は
  生成対象外です（内訳は coverage.json）。
- オブジェクト同一性: 同じ実体でも経路が違えば別ハンドル/別ラッパーに
  なります。同一性は prim Path 等で判定してください。
- 基底型引数に派生ラッパーのハンドルは一般に渡せません
  （kind 完全一致チェックのため）。
- 1ランタイムへの全呼び出しが内部ロックで直列化されます
  （単一スレッド前提）。並列化は `UsdRuntimePool` の
  マルチインスタンス方式のみで、単一ステージ内は並列化されません。
  ハンドルは作成したインスタンス専用です。
  利用者コードに lock を書く必要はありません。バッチ応答の解析も
  ロック保持中に行われるため、大きなバッチ読みの間は他スレッドが
  待たされます。
- **メモリ**: after_init RSS 約112MiB、open_big 約118MiB、
  チェス bulk 後 約160MiBです（ネイティブ約62MB、残差は主に
  ホスト側。RSS には共有クリーンページ約37MiBが含まれ、PSS は
  より低く出ます）。`LowMemory` オプションと `TrimBuffers()` で
  保持バッファをさらに絞れます。仮想メモリ予約上限
  （既定32MiB/予約）を小さくしても RSS は下がらず、超過時は
  guest heap 破壊→trap でインスタンス再利用不可です。
  dataDir は既定では初期化時に WASM 内へ全量ミラー複製
  されるため、大容量 dataDir では起動時間・メモリが比例して
  増えます。線形メモリ自体は縮まないため、解放の利点は
  将来の成長回避です。ミラー済み総量＋作業メモリは線形
  メモリ上限（2GiB）に収まる必要があります。全量ミラー
  （既定）では実効上限は dataDir 総量 ≲1.9GiB です
  （総量 1,960MiB のダミーツリーは初期化でき、2,100MiB は
  できませんでした）。ただし遅延ミラー（前述「大きなツリーの
  遅延ミラー」）で初期ミラー集合を絞れば、上限は dataDir
  総量ではなく「実際にミラーした分＋作業メモリ」に移ります:
  USD ファイル総量約3.1GB の Moana Island Scene 一式
  （総量 3,277,024,210 bytes）でも、初期ミラー 22 ファイルで
  開き、必要なペイロードだけを選択的にロードできることを
  実測で確認済みです（LoadNone で 187 prims、isCoral 選択
  ロードで 114,177 prims / 728,486 属性、ネイティブ pxr と
  一致）。一方、全ペイロードをロードし切るような使い方は
  引き続き上限に当たります。crate ファイルの読み取りは、
  shim が初期化時に upstream の USDC_USE_PREAD スイッチを
  有効化するため pread で行われ、開いた crate が線形メモリへ
  mmap コピーされることはありません。単一ファイル自体の
  上限は無く、683MB / 1.5GBの単一ファイルでの初期化と、
  683MB の実 USD ファイル（Moana xgGroundCover.usd）の
  open＋走査＋一括読みを、ネイティブ pxr とチェックサム一致で
  確認済みです。
- **span の寿命**: `TryGetArraySpan<T>` の span は次の API
  呼び出しで失効します。保持した span を失効後に読むのは未定義
  動作で、無関係なデータが見えることもあります
  （保持用は `TryGetArrayPooled<T>` / `Get`）。
- **バッチ書きの原子性**: `WriteBatch` はロールバックしません。
  部分失敗時は項目別ステータスで結果を確認してください。
- **OpenBuffer の識別子**: root layer identifier は内容ハッシュ名に
  なります。識別子文字列に依存するコードは注意してください。
- **外部ファイル参照**: dataDir 外を指す reference/payload 等は
  解決できません。多ファイルアセットは flatten するか、アセット
  一式を dataDir 配下に置いてください。MaterialX（.mtlx）プラグインは
  無く、参照するアセットは開けません（pxr wheel も同様）。
- 型不一致の属性 `Set` は `false` を返しますが、OpenUSD 側の
  Coding Error が stderr に出ることがあります。
- USDA export でスキーマ外属性の `custom` 接頭辞が落ちるという
  観測がありましたが、ベンチ条件の不一致（custom 明示有無）で
  説明できる可能性が高く、同一引数での確定確認が残っています。
  往復で custom フラグを厳密に保ちたい場合は要検証です。
- `timecode` / `timecode[]` 値の codec に既知の劣化があります
  （読みは `UsdUnknownValue("GfTimeCode")`、`timecode[]` の Set は
  false。最適化前からの既存問題）。
- モジュール約15.9MB（Brotli 約2.17MB）、冷間コンパイル約16.5秒、
  キャッシュ約61.3MB。代替構成: OpenUSD 本体 -Os で13.1MB
  （冷間14.9秒、属性Get +11%）、本体 -Oz で11.5MB（属性Get +27%）。
- 動作確認済みは現時点で **Linux x64 のみ**です。Windows / macOS は
  CI マトリクスで確認するまで「クロスプラットフォーム」とは言いません。
- OpenUSD 本体オブジェクトは内部 `-pthread` コンパイルのまま
  単一スレッドリンク/ホストで動作確認しています。
- WASM の `long` は32bitのため、C++ `long` を取る API では
  C# `long`（64bit）との変換で切り捨てが起こり得ますが、
  現行の生成対象181クラスのメソッド署名に C++ `long` /
  `unsigned long` を取るものは **0件** です（抽出モデルから
  列挙・確認済み、2026-12-20）。将来の OpenUSD で追加された
  場合はこの限りではありません。

## セキュリティ上の利点

USD のパースと合成は WASM サンドボックスの中で実行されます。
信頼できない USD ファイルを読む場合、ネイティブライブラリを直接
プロセスに読み込む方式より攻撃面を小さくできます。ファイルアクセスは
WASI プリオープンで明示したディレクトリと、ホストから渡した
バッファに限られます。

## バージョン対応

| 項目 | 版 |
|---|---|
| UsdWasmSharp | 0.1.0（未公開） |
| OpenUSD | v26.11.1 |
| Emscripten | 7.0.5 |
| Wasmtime（NuGet） | 51.0.2 |
| .NET | 8.0 / 10.0 |

> Wasmtime 51.0.2 は Godot サンプルの Android 経路でも必要な版です
> （50.0.1 は Android 上で初期化中にネイティブ abort することを実測。
> 条件の詳細は `samples-godot/README.md` を参照）。

基準モジュール:  15,902,119 bytes
（OpenUSD 本体 -O3 + shim -Oz リンク）、
SHA-256 は [`native/usd_fullapi.wasm.sha256`](native/usd_fullapi.wasm.sha256)
を参照。

## ビルド

再現ビルド手順は [BUILDING.md](BUILDING.md) を参照してください。
生成器（`tools/gen_fullapi.py`）は OpenUSD の C++ ヘッダから
C# バインディングと C++ shim を生成します。解析フロントエンドは
既定で ClangSharp ベースの抽出器（`tools/extractor/`、JSON モデル経由）
で、再生成時には traits の g++ オラクル照合
（`tools/oracle_check.py`）が回帰チェックとして走ります。OpenUSD の新版では
再生成 + 再ビルドで追随する設計ですが、新しい型パターンで
カバレッジが落ちる可能性と意味的変更の再検証が必要です
（他バージョンでの実証は未実施）。

## 開発体制 / Development

本プロジェクトは、Kanehira の指示・判断のもとで、LLM である
**Muse（Meta のパーソナル AI エージェント、モデルは Muse Wonder）**
が実装しました。本プロジェクトは Meta の公式プロジェクトではなく、
Meta からの承認・後援もありません。層ごとに区別すると次のとおりです。

- **設計と手書きコード**（生成器 `tools/gen_fullapi.py`、C# ランタイム、
  C++ shim、ビルドスクリプト、ドキュメント）: Muse が Kanehira の
  指示を受けて書いたものです。人間が1行ずつレビューしたものでは
  ありません。
- **生成物**（`Generated.cs`、`shim_generated.cpp`）: 上記生成器が
  OpenUSD の C++ ヘッダから機械生成したもので、手書きでも
  LLM が1行ずつ書いたものでもありません。
- **OpenUSD 本体**: Pixar の成果物です。本プロジェクトはそれを
  WebAssembly 化して利用しているだけです。

開発過程は、(1) 公式構成が Wasmtime でホストできないことを小さな
probe で先に判定し、(2) ハンドルテーブルと VtValue 符号化の縦切りで
核を証明し、(3) 生成器で全 API に広げ、(4) pythonnet ファサードと
同一マシン・同一ワークロードでベンチ比較する、という順序でした。

検証範囲は、pxr との差分テスト（内部チェック173件 + 差分 leaf
1,654件）、高速 API 検証（バッチ142件 + バッチ書き47件）、
実 OSS アセット6件、サンプル・検証デモ、ネイティブ
C++ との同条件ベンチまで実施済みです。ただし全 API の網羅
テストではなく、静的推定メソッドカバレッジは2.19%です
（制限事項も参照）。
不具合報告は歓迎しますが、LLM 実装であることを踏まえて
再現手順付きでお願いします。

**English:** This project was directed by Kanehira and implemented by
Muse, an LLM (Meta's personal AI agent, powered by the Muse Wonder
model), under his direction. This project is not affiliated with or
endorsed by Meta. The
generator, runtime, shim, build scripts, and docs are LLM-written and
were not reviewed line by line by a human. `Generated.cs` and
`shim_generated.cpp` are machine-generated by that generator from the
OpenUSD C++ headers. OpenUSD itself is Pixar's work. Development went:
probe (official config cannot be hosted in Wasmtime) → vertical slice
(handle table + VtValue encoding) → full-API generation →
same-conditions benchmark. Verification covers differential tests
vs pxr (173 internal checks + 1,654 differential leaves), fast-API
checks (142 batch + 47 write-batch), six real
OSS assets, samples, demo, and a native C++ comparison — but it is
not exhaustive API testing (static method-pair coverage estimate:
2.19%).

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
