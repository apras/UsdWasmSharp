# UsdWasmSharp.Imaging テスト

公開 API (`UsdWasmSharp.Imaging`) の抽出結果を pxr の ground truth と
照合するテストです。コアのテストスイート (`tests/Suite/`) とは独立で、
imaging モジュールだけを対象にします。

```sh
bash tests/Imaging/run_imaging_tests.sh
```

- `data/scene.usdc` + `truth.json`: 自作シーン (キューブ + 球、
  UsdPreviewSurface ×2、カメラ、Distant/Sphere ライト)。スパイクの
  58 チェックを公開 API 向けに移植したもの。
- `data/teapot.usdc` + `teapot_truth.json`: usd-wg の Teapot (CC0、
  flatten 済み)。Hydra の仕様差 (束縛されたマテリアルだけが populated
  される、法線なし) は仕様として明示的に検証する。
- `oracle/make_instancing.py` が実行時に生成する PointInstancer フィクスチャ:
  instance indices / instance primvars / 合成済み world transform、
  通常 primvar の値、Points と GeomSubset の unsupported 報告。
- エラーパス: 不正バイト列は `ImagingException` になること。

データは合成データか CC0 アセットのみで、実在の顧客情報は含みません。
