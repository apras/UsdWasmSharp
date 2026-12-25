# 機能の詳細 / Feature details

README から移した各機能の詳細です。概要は [README](../README.md) を
参照してください。

## 初期化の詳細

- `Usd.Initialize()` は `usd_fullapi.wasm` を次の順で探します:
  環境変数 `USD_WASM_SHARP_WASM_PATH` → アプリのベースディレクトリ →
  `runtimes/any/native/` 配下 → カレントディレクトリ → 親方向への探索。
  見つからない場合は探索したパス一覧を含む例外を投げます。
- 明示指定も可能です:
  `UsdRuntime.Initialize(new UsdOptions { WasmPath = ..., `
  `DataDirectory = ..., ModuleCachePath = ... })`。
  `DataDirectory` は WASI プリオープン（ゲスト `/data`）として
  `UsdStage.OpenWasi(relativePath)` から使えます。
- **キャッシュ方針**: 初回実行時にモジュールをコンパイル
  （初回コンパイル〔キャッシュなし〕約8.7秒）し、シリアライズ済みキャッシュをユーザーキャッシュ
  ディレクトリに保存します。2回目以降の初期化は約90ms です
  （dataDir のミラー分を含む。ミラー代償は dataDir 総量に比例）。
  キャッシュはモジュール内容ハッシュ + Wasmtime 版 +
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
  モジュール本体は GitHub Releases で配布します（Brotli 圧縮 約2.43MB + sha256）。
  モジュール本体は git 履歴に入れず、ローカルビルドのハッシュを
  [`native/usd_fullapi.wasm.sha256`](../native/usd_fullapi.wasm.sha256)
  に記録しています。取得は
  `bash scripts/fetch-module.sh`（Windows は
  `scripts/fetch-module.ps1`）で、ダウンロード後に sha256 を
  検証してから配置します。検証は Release に同梱された `.sha256`
  資産に対して行います。Release 資産はタグのツリーから CI で
  再ビルドされるため、ローカルビルドとバイト同一になるとは限らず、
  サイズが数 KB 程度異なることがあります。ライブラリが勝手にダウンロードする
  ことはありません。モジュールは [BUILDING.md](../BUILDING.md) の手順で再ビルドも
  できます。リリース手順は
  [docs/RELEASING.md](RELEASING.md) 参照。

- **NuGet 配布**: パッケージ `UsdWasmSharp`（コア）と
  `UsdWasmSharp.Imaging`（任意の Imaging 追加分）の
  2パッケージ構成で、モジュールの分割（コア／Imaging、
  取得スクリプトの分割）に対応します。Imaging はコアに
  依存しない独立パッケージです。各パッケージにはモジュールが
  Brotli 圧縮形（`runtimes/any/native/usd_fullapi.wasm.br`、
  約2.43MB）で同梱され、アプリの出力へコピーされます。
  `Usd.Initialize()` はパス指定なしで同梱モジュールを
  自動探索し、初回だけユーザーキャッシュへ展開して同梱の
  `.wasm.sha256` と照合します（モジュール版数ハンドシェイクも
  従来どおり適用されます）。明示指定の `UsdOptions.WasmPath` や
  環境変数も従来どおり使えます（`.wasm.br` のパスも指定できます）。
  ローカルでのパッケージ作成は `bash scripts/pack-nuget.sh`、
  ローカルフィードだけを使った消費者証明は
  `bash tests/NugetConsumer/run_consumer_proof.sh` です。
  nuget.org への公開はまだ行っていません（パッケージ化とローカルフィードでの消費者証明まで完了しており、公開は 2027-01-21 以降の予定です）。それまでは、上記の取得スクリプト経由が正規の導入経路です。

## 生成 API とカバレッジ

| 項目 | 数 |
|---|---:|
| 対象クラス | 181 |
| 生成メソッド | 8,850 / 9,335（94.8%） |
| 生成コンストラクタ | 284 / 321 |
| 生成 export | 12,869（総 export 12,905） |

除外 485 メソッドの主因は、コピー不可の戻り値型、`TfType`、
proxy / view / iterator / callback 系などです。内訳は
[coverage.json](coverage.json) を参照してください。

## 大きなツリーの遅延ミラー（ペイロード単位のオンデマンド読み込み）

既定では Initialize は dataDir 全体をゲストへミラーしますが、
初期ミラー集合を「開くのに必要なファイルだけ」に絞り、
ペイロードの実体は必要になった時点でコピーインできます。
USD 自身のペイロード／遅延ロードの発想を、ファイル配置の
層にそのまま持ち込んだものです。

- 初期集合の指定（どちらか一方。オプション指定が優先）:
  - dataDir 直下に `_mirror_init.txt` を置き、かつ
    `UsdOptions.UseDataDirectoryMirrorManifest = true` を
    指定する（1行に1つの相対パス、`#` 始まりはコメント）。
  - `UsdOptions.InitialMirrorFiles` に相対パスのリストを渡す
    （空リスト = 何もミラーしない。`null` = 従来どおり全量）。
  どちらも無ければ従来どおり全量ミラーで、既存の使い方の
  挙動は変わりません。
  - **挙動変更（2026-12-22）**: 以前は `_mirror_init.txt` が
    dataDir にあるだけで自動で適用されました。呼び出し側に
    何の通知もなく初期ミラーが制限され、マニフェストに無い
    ペイロード先が静かに欠けたまま素の Open が通ってしまう
    ため、現在は明示的な opt-in が必要です。opt-in しなければ
    ファイルは無視され、全量ミラーになります。適用されたか
    どうかと初期ミラーのファイル数は
    `UsdRuntime.InitialMirrorManifestApplied` /
    `UsdRuntime.InitialMirrorFileCount` で確認できます。
- 開き方: `UsdStage.Open(path, loadPolicy: LoadNone)` で
  骨格だけ開きます。まだミラーされていないペイロードを
  Load すると、例外にはならず USD の警告が出て、その prim には
  ペイロードの中身が合成されないだけです（USD 標準の
  missing payload の意味論そのまま）。
- **警告（静かな欠落）**: 初期集合を絞った状態で、不足
  ファイルをコピーインせずに素の Open をすると、ペイロード
  ツリーは**例外なく静かに欠けます**。不足はコンポジション
  の中で初めて分かるため、ルートレイヤーしか初期集合に
  入っていない入れ子ツリー（ペイロード先がさらに参照／
  ペイロードを持つ）では、開けた prim 数が正解より大幅に
  少なくなることがあります。`IsLoaded()` でも検出
  できません。大規模シーンを確実に開きたい場合は、次項の
  `SyncDependencies` で依存閉包を先に揃えるか、ミラー自体を
  無くす `UsdOptions.HostFileAccess`（後述）を使って
  ください。大規模シーンの推奨は HostFileAccess です。
- コピーイン: `UsdRuntime.SyncFile("sub/payload.usda")`
  （成功で 0、失敗は例外）/ `UsdRuntime.SyncDirectory("elements/isCoral")`
  （コピーしたファイル数を返す）。コピーインしたファイルは
  初期ミラーと同じ扱いで登録されるため、編集後の
  `SyncDataDir()` 書き戻しも効きます。再 Sync はホスト側の
  編集を取り込みます（削除の伝播はありません）。
- 依存閉包のコピーイン: `UsdRuntime.SyncDependencies("root.usda")`
  は、ルートレイヤーから sublayer / reference / payload
  （variant 内の payload は全 variant 分を保守的に）を
  再帰的に辿り、到達可能なファイル全部を先にコピーイン
  してから、その一覧を返します。その後の素の Open が
  ツリー全体を解決します。依存の発見はゲスト側でレイヤーを
  読みながら行うため、バイナリ crate でも辿れます。
  「どのサブツリーを Sync すべきか分からない」場合の標準
  経路はこれです。ステージを開く前に呼んでください
  （開いてしまったステージのキャッシュ済みミスは回復
  しません）。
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
- プール: `UsdRuntimePoolOptions.InitialMirrorFiles` /
  `UseDataDirectoryMirrorManifest` と、リースの `SyncFile` /
  `SyncDirectory` / `SyncDependencies` が同じ形で使えます。

実測（Moana Island Scene、総量 3,277,024,210 bytes のツリー）:
初期ミラー 22 ファイル / 81,247 bytes で初期化し、LoadNone で
187 prims を開き（ネイティブ pxr と一致）、
`SyncDirectory("elements/isCoral")`（104 ファイル /
435,337,076 bytes、0.75 秒）ののち `LoadOnDemand` で
114,177 prims、サブツリー一括読み 728,486 属性まで
ネイティブと一致を確認しました。当時は全量ミラーでは初期化
自体が上限（2GiB）に当たっていたツリーですが、線形メモリ上限が
4GiB に上がった現在は全量ミラーでも開けます（上限の詳細は
README の「メモリと上限」参照）。遅延ミラーの利点は、初期化の
速さとメモリ節約に移っています。

## ホストファイル直接アクセス（実験的、Route C）

既定のミラーは「ツリー総量」がそのまま初期メモリになる仕組み
でした。`UsdOptions.HostFileAccess = true` を指定すると、
モジュール内の WASMFS カスタムバックエンド（HostFs）が
`/data` を WASI プリオープン（fd 3）へ直接結び、ミラーを
丸ごと省略します。

- 読み書き: ファイル内容は raw WASI（path_open / fd_pread /
  fd_pwrite / fd_readdir 等）でオンデマンドに行き来します。
  開かれなかったファイルはゲストメモリを一切消費しません。
  crate の読み取りは従来どおり pread 主体で、開いた crate が
  線形メモリへコピーされることもありません。
- 書き戻し: ゲストの書き込み（レイヤー編集・Save・Export）は
  その場でホストへ届きます。`SyncDataDir()` / `SyncFile` /
  `SyncDirectory` はこのモードでは no-op で 0 を返します
  （コピーインするものが無いため）。`UsdStage.OpenWasi` は
  ミラー時と同じく `/data` 上のファイルを直接開きます
  （/tmp コピー経由だと相対参照が壊れるため）。
- 指定方法: `UsdOptions.HostFileAccess`（既定 false）。
  DataDirectory が必須で、`InitialMirrorFiles` とは併用
  できません（ミラーが無いので絞る対象がありません）。
  プールは `UsdRuntimePoolOptions.HostFileAccess` で同じ意味
  ですが、ミラーの書き込み隔離も無くなる点に注意してください
  （どのインスタンスの書き込みも共有ホストへ即届きます）。
- 実装上の注意（実測で踏んだもの）:
  - ホストの fd_pread / fd_pwrite は 1 回で最大 64KiB しか
    転送しない（Wasmtime で実測）ため、バックエンド側で
    要求量までループします。上位の読み手は 1 回の read() で
    ファイル全体を期待することがあり、短い返却は内容の
    切り捨てに直結します。
  - モジュールはホストが定義する WASI import だけを使えます。
    `path_filestat_set_size` は Wasmtime が定義しないため、
    サイズ変更は一時的な読み書きオープン経由で行います。
  - ゲストから見えるメタデータは合成値です: 権限ビットは
    ファイル 0666 / ディレクトリ 0777 固定、タイムスタンプは
    File オブジェクトの生成時刻（メモリバックエンドと同じ
    割り切り）。ディレクトリのリネームは、既に実体化した
    子孫の保持パスが古くなる既知の制限があります
    （Node バックエンドと同じ）。

実測（Moana Island Scene、同一モジュール・同一条件の対照）:

| ツリー | モード | open + 走査 | ピーク RSS |
|---|---|---|---|
| フル島 3,277,024,210 bytes / 135,034 prims | 全量ミラー | 9,458ms | 約3.77GiB |
| フル島 同上 | HostFileAccess | 10,830ms | 約0.71GiB |
| coral 435,125,578 bytes / 113,967 prims | 全量ミラー | 2,710ms | 約1.34GiB |
| coral 同上 | HostFileAccess | 2,925ms | 約0.28GiB |

prim 数とチェックサムは全モードでネイティブ pxr と一致。
時間は約1割増しですが、ピーク RSS はツリー総量にほぼ比例する
分が消え、USD 自身の作業分だけになります。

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

## MaterialX

コアモジュールは MaterialX に対応しています。usdMtlx ファイル
形式プラグインと MaterialX 標準ライブラリ一式をモジュールに
同梱しているため、`.mtlx` ファイルをそのまま開けるほか、
USDA 等から `.mtlx` を参照するアセットも解決できます
（MaterialX の無いモジュールでは「Cannot determine file
format」で開けませんでした）。対応はファイル形式レベルで、
型付きの UsdMtlx クラスは生成対象外です。

imaging モジュールも MaterialX に対応しています
（usdMtlx + hdMtlx、標準ライブラリ一式を同梱）。`.mtlx` を
参照するステージを imaging 経由で開いても参照が解決され、
合成が成立します。ただし、キャプチャデリゲートは MaterialX
マテリアルを抽出対象にしていないため、MaterialX 由来の
マテリアルは `ExtractedScene.Materials` には現れません
（UsdPreviewSurface 等、USD 側で authoring されたマテリアル
は従来どおり抽出されます）。

独自ライブラリ（カスタム nodedef を定義した `.mtlx`）を
アプリ側から追加するには、ライブラリファイルを入れた
ディレクトリをデータディレクトリ内に置き、初期化時に
`MaterialXLibraryPaths` で渡します。

```csharp
using UsdWasmSharp;

Usd.Initialize(new UsdOptions
{
    DataDirectory = "data",
    MaterialXLibraryPaths = new[] { "userlib" }, // data/userlib 直下の *.mtlx が対象
});
```

使うときの注意:

- 各要素は **`.mtlx` ファイルを直下に含むディレクトリ
  そのもの**を指してください。サブディレクトリは走査され
  ません。ディレクトリの存在と `.mtlx` の有無は初期化時に
  検証されます。
- 内部的には usdMtlx の検索パス環境変数
  `PXR_MTLX_PLUGIN_SEARCH_PATHS`（ゲストパス、コロン区切り）
  に設定されます。同変数を `EnvironmentVariables` で直接
  指定することもでき、両方指定した場合は
  `MaterialXLibraryPaths` の分が先に並ぶ形でマージされます。
  usdMtlx はこの変数をゲストごとに一度だけ読むため、
  初期化時の設定がそのまま効きます。
- アセットに同梱する形なら、`.mtlx` 文書側で
  `<xi:include href="..."/>` と書いてライブラリを取り込む
  方法もあります。オプション不要で、その文書の中でだけ
  有効です。実装 nodegraph まで文書に取り込まれる点が、
  検索パス経由（nodedef の解決のみ）と異なります。
- ライブラリが見つからないカスタムノードは、エラーではなく
  「nodedef が見つからない」警告とともに id を持たない
  Shader prim になり、出力が接続されません（マテリアルが
  静かに劣化します）。ネイティブ usdMtlx と同じ挙動です。

検証はテストスイート（`tests/Suite`）の materialx-* エリアで
行っています（ライブラリ有無の両挙動、xi:include、USDA からの
`.mtlx` 参照、マージ順序、オプションの検証エラー）。

## Imaging（オプション）: レンダリング向けデータ抽出

コアとは別に、**任意の imaging モジュール**
（`native/usd_imaging.wasm`、約16.8MB（16,762,832 bytes）、Brotli 圧縮で約2.61MB（2,614,059 bytes））と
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
PNG を出すサンプル [`samples/RenderPreview/`](../samples/RenderPreview/)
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
- MaterialX 由来のマテリアルは抽出されない（`.mtlx` 参照の
  合成自体は可能だが、`Materials` には現れない）。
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
[BUILDING.md](../BUILDING.md) の "Imaging module" 節を参照。

**English:** Optional imaging module + `UsdWasmSharp.Imaging`:
UsdImaging/Hydra runs inside WASM and a hand-written capture delegate
extracts render-ready data (meshes, primvars, instancing basics,
UsdPreviewSurface materials, cameras, lights). It is **not** a
renderer — no HdStorm, no GPU inside WASM; the host renders.
Unsupported geometry/subsets are reported, never silently dropped.

## 高速 API（バッチ読み / スカラ高速経路）

生成 API に加えて、手書きの高速経路があります（いずれも追加的で、
生成 API の意味論は不変）:

```csharp
// サブツリー全体を1回の呼び出しでまとめて読む（ハンドル生成なし）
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
（ベンチの chess bulk: 旧 API 15.7ms vs バッチ 18.8ms）。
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
データが見えることもあります。呼び出しが終わった後も保持したい場合は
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
支配的で、呼び出しを1回にまとめても改善は約8%でした）。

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
そのまま実確保化して RSS が約710MiB に膨らんでいました。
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
  開いてバッチ読みした状態で1インスタンスあたり RSS 約15〜20MiB
  増（デフォルトランタイム込みの全体で、8インスタンス時 約266MiB）。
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
each, roughly 15-20 MiB RSS each with a large stage open) for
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

## ネイティブとの特性比較

性能の数値表は [benchmarks.md](benchmarks.md) を参照。
ここでは特性の対比を置きます。

| 項目 | ネイティブ C++ OpenUSD | UsdWasmSharp |
|---|---|---|
| API カバレッジ | 全 API（imaging/Hydra・ツール含む） | コア生成 94.8%（imaging/Hydra 無し。.mtlx ファイル形式は対応） |
| スレッド | TBB 並列合成・並列処理可 | 1ランタイムは単一スレッド（直列化）。独立作業は UsdRuntimePool でマルチインスタンス並列可 |
| 配布 | プラットフォーム別ネイティブライブラリ＋プラグインツリー（実測 lib 約79MB / .so 65個） | 単一 .wasm 18.3MB（Brotli 約2.43MB）＋ Wasmtime NuGet |
| サンドボックス | プロセス内実行、フルファイルアクセス | WASM 内実行、アクセスは WASI プリオープンとバッファのみ |
| 起動 | 即時 | キャッシュなしの初回約8.7秒 → 2回目以降（キャッシュあり）約90ms |
| メモリ | ベンチ peak RSS 約62MiB | after_init RSS 約112MiB、open_big 約118MiB、チェス bulk 後 約160MiB（予約上限既定32MiB/予約） |
| 言語 | C++ / Python (pxr) | 型付き C#（補完可）、Python 不要 |
| 外部参照 | フルリゾルバ | dataDir 内ミラー経由。dataDir 外の参照は解決不可（flatten か dataDir 内配置が前提） |

代償（起動コスト・細粒度アクセスの遅さ・多ファイル制約）と
引き換えに得るのは、単一ファイル配布、サンドボックス安全性、
型付き C# API です。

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

