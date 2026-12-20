# UsdWasmSharp サンプル集

型付き C# API の使い方を、テーマごとの小さなコンソールプログラムで
示すサンプル集です。各サンプルは期待値を自分で検証し、失敗すると
非ゼロで終了します。コメントは日本語メインです。

**English:** Small, self-checking console samples for the typed C# API,
one folder per topic. Comments are mainly in Japanese.

## 実行方法

リポジトリルートから:

```sh
bash samples/run_samples.sh              # 全サンプル
bash samples/run_samples.sh ReadScene    # 1つだけ
```

- モジュールは既定で `native/usd_fullapi.wasm` を使います
  （先に `scripts/fetch-module.sh` か `scripts/build-module.sh` で用意）。
  `WASM=/path/to/module.wasm` で上書きできます。
- 初回はモジュールのコンパイルに約16秒かかります。2回目以降は
  `samples/work/module.cwasm` のキャッシュで高速に起動します。
- サンプル用データ (`samples/data/`) は `samples/work/preopen/` に
  複製され、ゲスト側 `/data` として見えます。書き出し先もその中です。

個別に実行する場合は、ビルド後に DLL を直接起動します:

```sh
dotnet build samples/ReadScene/ReadScene.csproj -c Release
dotnet samples/ReadScene/bin/Release/net8.0/ReadScene.dll \
  --wasm native/usd_fullapi.wasm \
  --data samples/work/preopen \
  --cache samples/work/module.cwasm
```

## サンプル一覧

| サンプル | 内容 | 期待出力 (抜粋) |
|---|---|---|
| [ReadScene](ReadScene/Program.cs) | USD を開き、prim ツリーと属性値を表示。型付き読み取り | `/World/Cube (Cube)`、`Cube.size = 2.5` |
| [AuthorScene](AuthorScene/Program.cs) | Xform/Cube/Sphere/Mesh と custom 属性を作成し、USDA 書き出し→読み直し | `exported: work/authored.usda` |
| [Composition](Composition/Program.cs) | sublayer / reference / payload load-unload / variant 選択 | `variant detail: low=77, high=88` |
| [TimeSamples](TimeSamples/Program.cs) | 時刻サンプルの作成、線形補間と held 補間 | `height @ 5 = 50.0` |
| [MaterialsAndLights](MaterialsAndLights/Program.cs) | UsdPreviewSurface、テクスチャ接続、マテリアル割り当て、UsdLux ライト | `material: /World/Mat bound to /World/Cube` |
| [RelationshipsAndMetadata](RelationshipsAndMetadata/Program.cs) | relationship target の編集、prim/stage メタデータ、customData | `focusTargets = [/Scene/Backdrop, /Scene/Hero]` |
| [ErrorHandling](ErrorHandling/Program.cs) | invalid ハンドル、Dispose 済み使用、UsdException、未知型の劣化 | `ucharVal -> <unknown type: unsigned char>` |
| [ParallelPool](ParallelPool/Program.cs) | UsdRuntimePool で独立ジョブを並列処理。ハンドルのランタイム帰属ガード | `parallel jobs: 16, prims/job=4, Cube.size=2.5` |

### Imaging（別モジュール・別ランナー）

| サンプル | 内容 | 期待出力 (抜粋) |
|---|---|---|
| [RenderPreview](RenderPreview/Program.cs) | `UsdWasmSharp.Imaging` でシーンを抽出し、ホスト側 CPU ラスタライザで PNG 描画 | `render: wrote .../render-preview.png` |

RenderPreview はコア API ではなく imaging モジュール
(`native/usd_imaging.wasm`) を使うため、`run_samples.sh` の対象外で、
専用の `bash samples/run_imaging_sample.sh` で実行します
（`Directory.Build.props` も RenderPreview フォルダ内で imaging 用に
差し替えてあります）。

## 構成

- 各サンプルは独立した小さなプロジェクトで、本体は `Program.cs`
  1ファイルです。
- 初期化・検証・値表示だけを `Shared/SampleHost.cs` にまとめています。
- サンプル用 USD は `data/` にあります (自前作成の合成データ)。
- `Directory.Build.props` が `../src/UsdWasmSharp` を参照します。

## 注意

- 生成 API のラッパーは `IDisposable` です。`using` で破棄するのが
  基本形で、サンプルでも徹底しています (終了時にリークを検査します)。
- enum は C# enum ではなく `int` で渡します (例: 補間タイプ、
  UsdShade の属性種別)。
- ファイル書き出しはゲスト側パス (`/data/...`) へ行い、
  `UsdRuntime.SyncDataDir()` でホスト側へ戻します。
