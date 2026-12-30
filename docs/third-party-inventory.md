# UsdWasmSharp（仮称）第三者ライセンス棚卸し

対象モジュール: `usd_fullapi.wasm`（棚卸し時は41,191,893 bytes、
sha256 `b282fed4725d4d29ed83ae9a594766f90dc393406fc7b5056bf96ac508076a35`。
採用モジュールは同一リンク入力（自前 shim の最適化改修と
`--wrap,mmap/munmap/mprotect` 追加のみ、第三者入力不変）の
shim -Oz 再リンク版 15,841,297 bytes、
sha256 `306528add40eaabdcf3780134e5157b3d121f60c7be318c718bbb8da6a9b7386` で、
リンク入力・第三者コンポーネントは不変のため本棚卸しはそのまま有効、
開発機、2026-12-19 20:48 ビルド）。
追記（2026-12-21）: コアモジュールは MaterialX 対応で再ビルド
され、第三者コンポーネントに MaterialX 1.39.5 が加わった
（18,338,011 bytes、sha256
`45d19bd00e71a9a0d026fb9ff42e2bfb8b5835661dc6483237ce8dac06a79049`）。
本書の MaterialX に関する記述（結論サマリ、OpenUSD ビルド設定、
(d) 節の行）は 2026-12-19 棚卸し時点の旧モジュールについての
記録であり、現行の同梱状態は末尾の「追記: MaterialX の同梱
（2026-12-21）」節を正とする。
調査日: 2026-12-19。方法は推測ではなく、リンク入力・ビルド設定・
アーカイブメンバー・依存ファイル（.d）・埋め込みリソース一覧・
モジュール内文字列の照合による。

> 注意: これは法的助言ではない。公開前に最終確認すること。
> 特に「不確実性」節の項目は、リンクマップ付き再リンクで確定できる。

## 結論サマリ

モジュール内に実際に入っている第三者コードは次の系統だけである。

1. OpenUSD v26.11.1（pxr/base + pxr/usd のみ、モノリシック
   `libusd_m.a` を whole-archive）＋その埋め込みリソース77ファイル
2. OpenUSD に vendored された部品のうち実際にコンパイルされたもの
   （RapidJSON、double-conversion、LZ4、OpenEXR/IlmBase Half、
   PEGTL、Tessil robin-map）
3. oneTBB 2021.12.0（`libtbb.a`、ITT 含む）
4. Emscripten 7.0.5 ランタイム系（musl libc、libc++、libc++abi、
   WASMFS、standalone-wasm 支援、dlmalloc、libemcc setjmp/exception
   支援、compiler-rt builtins（可能性）、libunwind（可能性））

OpenSubdiv / MaterialX / Alembic / Imath / OpenEXR（ライブラリ）/
Draco / Boost / stb / pugixml / CLI11 / LibAvif 等は入っていない
（根拠は「(d) 含まれていないもの」節）。
ただし MaterialX は 2026-12-21 の再ビルドで同梱に変わっている
（追記節参照）。zlib はリンク指定
（`--use-port=zlib`）はあるが、参照シンボルが無く、実コードは
入っていないと判断した（根拠と残存リスクは同節）。

Wasmtime 51.0.2 は NuGet 実行時依存であり、モジュールにも
リポジトリ成果物にも同梱されない（「(c)」節）。

---

## 証拠の土台

### リンク入力（最終リンク）

`~/usd-wasm-fullapi/build.sh`（PC）より。入力は次のとおり。

- 自前: `shim/shim_runtime.cpp`、`generated/shim_generated.cpp`
  （生成 shim。ヘッダは `shim/shim_common.h`、`generated/umbrella.h`
  経由で OpenUSD ヘッダ179件と C++ 標準ヘッダを include）
- `shim/embedded_resources.h`（下記リソースの C 配列化。
  `~/usd-wasm-spike/wrapper/embedded_resources.h` と sha256 一致:
  `5f7a4641f4f152b5fe60e61c3f49fe1495d898f8b1c34cadb867ec8913639cc3`）
- whole-archive: `~/usd-wasm-spike/install/lib/libusd_m.a`
- 通常アーカイブ: `~/usd-wasm-spike/install/lib/libtbb.a`
- Emscripten 設定: standalone WASM、WASMFS 有効、Wasm 例外
  （legacy 例外無効）、`SUPPORT_LONGJMP=wasm`、メモリ成長許可、
  `--use-port=zlib`、エクスポート指定（手書き10件＋生成分は
  KEEPALIVE）、`-O1`、pthread 無し
- リンクログは空（0 bytes）で、リンクマップは保存されていない。
  これが Emscripten sysroot 側のメンバー単位確定を妨げる主因。

モジュール実測（`build.log` と文字列検査）: import は
`wasi_snapshot_preview1` の9関数（path_open / fd_read / fd_close /
fd_write / proc_exit / environ_sizes_get / environ_get /
clock_time_get / random_get）のみ、export 12,900件、共有メモリ無し。
文字列には `wasmfs::` 型名（RTTI）25件、`std::__1`（libc++ の
inline namespace）、oneTBB のバージョン文字列
（`oneTBB: VERSION 2021.12.0` 等）、PEGTL / robin_map の
マングル名、`pxrInternal_v0_26_11__pxrReserved__` が含まれる。

### OpenUSD ビルド設定

- ソース: `~/usd-wasm-spike/OpenUSD`、v26.11.1
  （commit `96c1989167d2aaab5bd34627f32a321a6b79866b`）。
  ローカルパッチはビルドフラグ2件＋`pxr/base/trace/event.h` への
  include 追加1件のみ（`~/usd-wasm-spike/local-patch.diff`）。
- `install/build/OpenUSD/CMakeCache.txt` / `build.log` より:
  monolithic ON、static（BUILD_SHARED_LIBS=OFF）、
  imaging / usdImaging / usdview / tools / examples / tutorials /
  tests / documentation / validation OFF、Python OFF、
  MaterialX OFF、Alembic plugin OFF、Draco plugin OFF、
  Embree OFF、OpenColorIO OFF、OpenImageIO OFF、HDF5 OFF、
  OpenVDB OFF、OSL OFF、Ptex OFF、Vulkan OFF、Metal OFF。
  依存として明示されたのは oneTBB のみ。
- `OPENSUBDIV_INCLUDE_DIR` / `OPENSUBDIV_OSDCPU_LIBRARY` は
  build_usd.py が機械的に渡しているが、実ファイル
  （`install/lib/libosdCPU.a`、`install/include/opensubdiv`）は
  存在せず、imaging OFF のためリンク対象になっていない。
- コンパイル単位: `compile_commands.json` 691件 =
  pxr/usd 444 + pxr/base 246 + `usd_m.cpp` 1。
  モジュール別内訳の上位: sdf 99、tf 82、gf 60、usd 58、
  usdGeom 42、pcp 39、trace 27、usdLux 25、arch 23、usdVol 21、
  ar 20、usdSkel 20、usdPhysics 20、usdUtils 19、ts 17、sdr 15、
  usdShade 15、vt 14、work 10、plug 9、usdLod 9、usdUI 9、
  usdRender 7、usdRi 6、usdHydra 5、usdMedia 4、usdProfiles 4、
  js 3、usdSemantics 3、usdProc 2、pegtl 1、kind 1、plugin 1。
  `bin/`・`testenv`・`usdAbc`・`usdDraco`・`usdMtlx`・imaging・
  external（Boost.Python）の TU は0件。
- `libusd_m.a` は690メンバー（`ar t`）。compile_commands との差は
  `pxr/usd/plugin/usdShaders/discoveryPlugin.cpp` 1件のみで、これは
  別アーカイブ `libusdShaders.a`（1メンバー）に入っており、
  最終リンク入力に無い。whole-archive のため690メンバー全てが
  リンク対象として取り込まれる（未参照関数の最終的な残存量は
  リンクマップ無しでは未確定だが、ライセンス帰属の判断には
  「取り込まれた」として扱うのが安全）。
- 依存ファイル `.o.d` 691件の集計（ユニーク2,594パス）:
  OpenUSD ヘッダ、Emscripten sysroot ヘッダ777件＋clang 25件、
  oneTBB ヘッダ86件。vendored 系では rapidjson 31パス、
  pegtl 170パス、pxrDoubleConversion 20パス、pxrLZ4 2パス、
  ilmbase 5パス、pxrTslRobinMap 4パスが実在。
  boost / opensubdiv / materialx / alembic / imath / openexr /
  draco / stb / pugixml / avif / vulkan / spirv / pxrCLI11 /
  zlib.h はいずれも0件。

### 埋め込みリソース

`tools/gen_resources.cs`（旧 `gen_resources.py`）が `install/lib/usd` と `install/plugin`
配下の全ファイルを C 配列化し、`usd_init` が WASMFS に書き出す。
実測77ファイル・合計810,366 bytes。内訳は各スキーマの
`schema.usda` / `generatedSchema.usda` / `plugInfo.json`、
usdShaders / usdHydra の shaderDefs・glslfx、
`usd/resources/codegenTemplates/*`（15ファイル、テンプレート
ソース含む）、`plugin/usd/plugInfo.json`。
これらは OpenUSD 由来データとしてモジュール内にそのまま入る。

文字列検査で見つかる "OpenSubdiv"（5件）・"Alembic"（1件）・
"OpenEXR"（3件）・"boost"（6件）は、いずれも上記埋め込み
リソース（usdGeom/schema.usda の説明文、codegenTemplates の
wrapTokens.cpp / wrapSchemaClass.cpp 等）に由来するテキストであり、
それらライブラリのコードではないことを install 側ファイルで
照合済み。

---

## (a) モジュールバイナリに含まれるもの

### A1. OpenUSD v26.11.1 本体

- 内容: pxr/base（arch/tf/gf/vt/work/plug/trace/ts/js/pegtl）と
  pxr/usd（sdf/usd/pcp/ar/kind/sdr/各スキーマ）の690オブジェクト
  ＋埋め込みリソース77ファイル（810,366 bytes）。
- ライセンス: Tomorrow Open Source Technology License 1.0
  （Apache 2.0 との差異は第6条 Trademarks のみ、と LICENSE.txt
  冒頭に明記）。`NOTICE.txt` は Pixar 著作権表記。
- 必要対応: ライセンス全文と NOTICE 内容を配布物に同梱
  （Apache 系の 4(a)/(b)/(d) 相当。変更した旨の表示として
  ローカルパッチの存在を NOTICE / README に記す）。
  商標条項により OpenUSD / Pixar 名を製品名・推奨表示に使わない。
- 本文: `texts/OpenUSD-LICENSE.txt`（出典
  `~/usd-wasm-spike/OpenUSD/LICENSE.txt`、49,827 bytes。
  後述 vendored 部品のライセンスもこの1ファイルに集約されている）、
  `texts/OpenUSD-NOTICE.txt`（出典同 `NOTICE.txt`）。

### A2. OpenUSD に vendored され、実際にコンパイルされた部品

いずれも OpenUSD の `LICENSE.txt` 内に対応節があり、全文同梱は
A1 のファイルで足りる。NOTICE には個別に列挙する。

| 部品 | 証拠 | ライセンス |
|---|---|---|
| RapidJSON | `pxr/base/js/json.cpp` が `rapidjson/*.h` を include、.d に31パス。msinttypes サブディレクトリ含む | MIT（msinttypes は BSD。JSON_checker の JSON License 部分は `bin/jsonchecker/` で、ここには含まれていない） |
| double-conversion | `pxr/base/tf/pxrDoubleConversion/*.cc` 8 TU が libusd_m.a 内、著作権表記は V8 project authors | BSD 3-Clause |
| LZ4 | `pxr/base/tf/pxrLZ4/lz4.cpp` 1 TU、`fastCompression.cpp` が使用。モジュール内に LZ4 エラー文字列 | BSD 2-Clause |
| OpenEXR/IlmBase Half | `pxr/base/gf/ilmbase_half.cpp`＋ilmbase_*.h 4件、ILM 著作権表記 | BSD 3-Clause |
| PEGTL | `pxr/base/pegtl`（build-workaround 1 TU＋ヘッダ170パス）、sdf のパーサ群が使用。モジュール内に PEGTL マングル名 | MIT |
| Tessil robin-map | `pxr/base/tf/pxrTslRobinMap/*.h` 4件、mallocTag / crateData 等が使用。モジュール内に robin_map マングル名 | MIT |

補足: `pxr/base/arch/debugger.cpp` には Apple Technical Q&A QA1361
への参照コメントがあるが、これは macOS 向けデバッガ検出の出典
注記であり、WASM ビルドでそのコードが有効かは未確認。
LICENSE.txt には同節があるため、全文同梱でカバーされる。

### A3. oneTBB 2021.12.0

- 内容: `install/lib/libtbb.a` 32メンバー（task/arena/market 等＋
  `itt_notify.cpp.o`）。最終リンクでは通常アーカイブとして渡され、
  参照されたメンバーが取り込まれる。モジュール内に
  `oneTBB: VERSION 2021.12.0` 等の文字列があり、実在を確認。
  ヘッダは OpenUSD 側 TU から86パス参照（テンプレート実体化分も
  モジュール内に入る）。
- ローカル変更: `concurrent_queue.h` への include 追加
  （ビルド互換のため。`install/src/oneTBB-2021.12.0` 内）。
- ライセンス: Apache License 2.0。ITT 部分は
  `third-party-programs.txt` 第1項の BSD 3-Clause。
  同ファイルの他項目（Python recipe、hwloc、gperftools、
  libstdc++ workaround、Doctest）は、libtbb.a のメンバー構成
  （上記32件）に該当コードが無く、取り込まれていないと判断。
  ただし全文は念のため同梱候補として保持する。
- 含まれないもの: `libtbbmalloc.a`（6メンバー）は install には
  あるが最終リンク入力に無い。
- 本文: `texts/oneTBB-LICENSE.txt`、
  `texts/oneTBB-third-party-programs.txt`
  （出典 `~/usd-wasm-spike/install/src/oneTBB-2021.12.0/`）。

### A4. Emscripten 7.0.5 ランタイム系

Emscripten 本体（`~/emsdk/upstream/emscripten`、
version 7.0.5、revision `8a4769663e53a3b44b1da03809cb079b45e032a4`）
の sysroot ライブラリから、設定に応じて取り込まれる。
リンクマップが無いため、メンバー単位ではなく系統単位の確定である。

| 部品 | 根拠 | ライセンス |
|---|---|---|
| musl libc（v1.2.6 ベース＋Emscripten 変更） | sysroot `libc.a`（1,075メンバー）、`system/lib/libc/README.md`。WASI import 9件と整合 | MIT（`texts/musl-COPYRIGHT.txt`） |
| libc++（`_LIBCPP_VERSION 230103`） | `libc++-wasmexcept.a`（58メンバー）、モジュール内 `std::__1` 型名、sysroot ヘッダ `c++/v1` 690パス | Apache 2.0 with LLVM Exceptions（`texts/LLVM-libcxx-LICENSE.txt`） |
| libc++abi | `libc++abi-wasmexcept.a`（18メンバー）。Wasm 例外有効時の標準構成 | 同上（`texts/LLVM-libcxxabi-LICENSE.txt`） |
| WASMFS | WASMFS 有効設定、`libwasmfs.a`（15メンバー）、モジュール内 `wasmfs::` 型名25件 | Emscripten 本体ライセンス（MIT / UIUC NCSA のデュアル。`texts/Emscripten-LICENSE.txt`） |
| standalone-wasm 支援・libemcc（setjmp/longjmp・例外支援） | standalone 設定＋`SUPPORT_LONGJMP=wasm`、`libstandalonewasm-memgrow.a`（15メンバー）、`libemcc-wasmsjlj.a`（7メンバー） | Emscripten 本体ライセンス |
| dlmalloc 2.8.6 | `MALLOC` 既定値が dlmalloc（`src/settings.js`）、`libdlmalloc.a`（dlmalloc.o＋sbrk.o）、malloc/free エクスポート | パブリックドメイン（Doug Lea。`texts/dlmalloc-public-domain-excerpt.txt` は出典ファイル冒頭の抜粋） |
| compiler-rt builtins | `libclang_rt.builtins.a`（156メンバー）が標準でリンク候補。128bit 演算等の参照有無は未確定 | Apache 2.0 with LLVM Exceptions（`texts/LLVM-compiler-rt-LICENSE.txt`） |
| libunwind | `libunwind-wasmexcept.a`（1メンバー）。Wasm 例外構成で実際に引かれたか未確定 | Apache 2.0 with LLVM Exceptions（`texts/LLVM-libunwind-LICENSE.txt`） |
| llvm-libc 由来部分 | Emscripten の libc 構成に混在する可能性。メンバー単位では未確定 | Apache 2.0 with LLVM Exceptions（`texts/LLVM-llvm-libc-LICENSE.txt`） |

LLVM 系ライセンスの例外条項により、コンパイル結果に埋め込まれた
部分は Apache 2.0 の 4(a)/(b)/(d) を満たさずに再配布できるが、
NOTICE への列挙と全文同梱は行う（保守的対応）。
Emscripten の LICENSE には Node.js 由来部分（`src/library_path.js`）
の MIT 表記も含まれるが、これは JS ランタイム側の話であり、
standalone WASM モジュールには JS が含まれないため対象外。
ただし全文同梱により表記自体は保持される。

### A5. 自前コード（参考）

shim（手書き＋生成）、生成 C#、生成器は自前。生成コードに
OpenUSD ヘッダの文書転載が無いことは PUBLISH-CHECKLIST.md の
2026-12-19 監査済み。埋め込みリソース生成物
（embedded_resources.h）は OpenUSD データの機械的変換であり、
A1 の帰属で扱う。

---

## (b) ビルド時のみ（配布物に含まれない）

- Emscripten 7.0.5 ツールチェーン本体（clang 24 / lld 等、
  `~/emsdk/upstream/bin`）。コンパイラ出力への帰属は
  A4 のランタイム系のみ。
- emsdk インストーラ、Node.js（`~/emsdk/node/24.19.0_64bit`、
  ビルド時実行のみ）。
- CMake / Make（OpenUSD・oneTBB のビルド駆動）。
- .NET SDK（C# ビルドと、生成器 `tools/gen_fullapi.cs` の実行。
  生成物は A5）。生成器の対象クラスは凍結済みマニフェスト
  `tools/targets.txt`（pxr 発見の結果）で、配布物には入らない。
- Wasmtime CLI v51.0.2（`~/usd-wasm-spike/wasmtime/`、spike 検証用。
  NuGet 51.0.2 とは別物）。
- OpenUSD の usdGenSchema 等コード生成ツール（Python 無効のため
  スキップされたもの含む）。生成された schema コード自体は A1。

これらに配布時の NOTICE 対応は不要。ただし再現ビルド手順を
公開する場合は、各ツールの取得元とバージョンを README に書く。

## (c) 実行時 NuGet 依存（同梱されない）

- Wasmtime 51.0.2（`src/UsdWasmSharp/UsdWasmSharp.csproj` の PackageReference）。
  nuspec のライセンス表記は `Apache-2.0 WITH LLVM-exception`。
  ネイティブ `libwasmtime` は NuGet パッケージ側から配布され、
  本リポジトリ／パッケージには同梱しない前提。
  もし将来 self-contained 配布等で同梱する場合は、その時点で
  Wasmtime / Cranelift の NOTICE 対応が別途必要になる。
- net8.0 ターゲットでは Wasmtime パッケージ自体に推移的依存は無い
  （nuspec の net8.0 グループは空。.NET Standard 向けの
  IndexRange / System.Memory は対象外）。

## (d) 含まれていないもの（証拠付き）

| 候補 | 除外根拠 |
|---|---|
| OpenSubdiv | imaging OFF、libosdCPU.a 実ファイル無し、.d に0件。文字列は schema.usda 説明文由来 |
| MaterialX | `PXR_ENABLE_MATERIALX_SUPPORT=OFF`、usdMtlx TU 0件、.d に0件、文字列0件（2026-12-19 棚卸し時点。2026-12-21 の再ビルドで同梱に変更 — 追記節参照） |
| Alembic | plugin OFF、usdAbc TU 0件、.d に0件。文字列1件は schema.usda のコメント由来 |
| Imath / OpenEXR（ライブラリ） | .d に0件。Half のみ A2 として実在。文字列は schema.usda 由来 |
| Draco | plugin OFF、usdDraco TU 0件、文字列0件 |
| Boost（pxr/external/boost） | Python OFF、external TU 0件、.d に boost 0件。文字列は codegenTemplates 由来 |
| stb / pugixml / CLI11 / LibAvif / dav1d / libyuv / libaom / Vulkan Memory Allocator / Spirv Reflect / khrplatform / pbrt / Cycles / surfgrad / Roboto フォント / Doxygen Awesome | いずれも imaging・ドキュメント・ツール側の部品で、コンパイル TU（pxr/base+pxr/usd の691件）と .d のどちらにも現れない。OpenUSD LICENSE.txt には節があるが、本モジュールには入っていない |
| libdeflate | TU・.d に現れない（圧縮は LZ4＝A2） |
| zlib 1.4（Emscripten port） | `--use-port=zlib` 指定はあるが、OpenUSD/shim ソースに zlib 参照無し、.d に zlib.h 0件、libusd_m.a / libtbb.a / sysroot 主要アーカイブ / 最終モジュールに inflate・deflate・crc32・adler32 等のシンボル文字列0件。アーカイブは未参照メンバーを取り込まないため、実コードは入っていないと判断。ライセンス本文は念のため `texts/zlib-LICENSE.txt` に保持（出典 `~/emsdk/upstream/emscripten/cache/ports/zlib/zlib-1.4/LICENSE`）。NOTICE 案には含めていない |
| libtbbmalloc | install にはあるが最終リンク入力に無い |
| libusdShaders.a のコード | 最終リンク入力に無い（リソースのみ A1 として埋め込み） |
| mimalloc / emmalloc / OpenMP / embind / fetch / GL 系 | 設定で選択されておらず、文字列・import に痕跡無し（malloc は dlmalloc） |
| Python 本体 | Python OFF、モジュールに Python 由来コード無し |

---

## Imaging モジュール（optional）の追加棚卸し

上記の棚卸しはコアモジュール (`usd_fullapi.wasm`) についてのもので、
imaging 統合後もコアモジュールの内容は変わっていない。
オプションの imaging モジュール (`usd_imaging.wasm`) は追加で次を含む:

| 部品 | 帰属・ライセンス | 備考 |
|---|---|---|
| OpenSubdiv 3.6.1 のコード (libosd*.a) | Modified Apache 2.0 License (OpenSubdiv 独自の改変版)。本文を `licenses/OpenSubdiv-LICENSE.txt` として同梱 | コアモジュールには含まれない (上記 (d) の除外根拠はコアについての記述として有効)。imaging では細分割ライブラリとしてリンクされる |
| MaterialX 1.39.5 のコード (libMaterialXCore.a / libMaterialXFormat.a) | Apache License 2.0。本文を `licenses/MaterialX-LICENSE.txt` として同梱（NOTICE に項目あり） | 2026-12-21 の imaging 再ビルドで追加。コアモジュールと同じ MaterialX で、コア prefix からリンクされる。imaging 側は usdMtlx に加えて hdMtlx が参照し、標準ライブラリ一式も埋め込みリソースに含む |
| OpenUSD の imaging 系ライブラリ (usdImaging / hd / hio / usdShaders / sdr 等) のコード | OpenUSD 本体と同じ (Tomorrow Open Source Technology License 1.0 / OpenUSD LICENSE.txt) | コアでは usdShaders はリソースのみだったが、imaging では `libusdShaders.a` と `libsdrGlslfx.a` のコードも whole-archive で含む |

それ以外の構成要素 (OpenUSD 本体、oneTBB、Emscripten ランタイム等)
はコアモジュールと同じ帰属である。

---

## 不確実性と残作業

1. **リンクマップ不在**: 最終リンクのマップが保存されておらず
   （link.log は0 bytes）、Emscripten sysroot 側は系統単位の確定に
   とどまる。compiler-rt builtins / libunwind / llvm-libc 部分の
   実在は未確定のため、ライセンス本文は予防的に同梱する。
   確定するには同一条件で `-Wl,-Map=...` 付き再リンクし、
   取り込まれたアーカイブメンバーを列挙すること（モジュール
   ハッシュは変わるため、配布バイナリと対応付けて行う）。
2. **zlib 判断の残存リスク**: シンボル文字列検査は強い証拠だが、
   リンクマップによる直接証明ではない。上記再リンクで同時に
   確定できる。もし入っていた場合の対応は zlib ライセンス表記の
   追加のみで、既に本文を保持している。
3. **whole-archive の残存量**: libusd_m.a 690メンバー全てを
   「含まれる」として扱った。未参照関数の除去がどこまで効いたかは
   未確定だが、帰属表示を多めに出す方向の誤差であり安全側。
4. **oneTBB third-party-programs の他項目**: ITT 以外は
   メンバー構成から除外判断した。全文同梱すれば判断ミスの
   影響は表記過剰のみ。
5. **Apple QA1361 由来コード**: WASM で有効か未確認。
   OpenUSD LICENSE.txt 全文同梱でカバーされる。
6. **生成コードの権利関係**: 生成 shim / C# は OpenUSD ヘッダの
   API 形状から機械生成したもので、文書転載は無い（監査済み）。
   API 名・型名の使用は相互運用目的であり、通常問題にならないが、
   最終判断は公開者の責任。
7. **商標**: Tomorrow ライセンス第6条により OpenUSD 名の
   使用は制限される。プロジェクト名・NuGet ID は独自名とし、
   「based on OpenUSD」等の事実説明にとどめること。

## 同梱すべきファイル（配布形態共通）

- 自前コードの LICENSE（未決定: Apache 2.0 / MIT 等）
- `NOTICE`（`NOTICE.draft` を基に確定）
- `licenses/` 以下に `texts/` の本文一式
  （OpenUSD / oneTBB / Emscripten / musl / LLVM 系 / dlmalloc 抜粋。
  zlib と oneTBB third-party 全文は予防的同梱）
- バイナリ配布（NuGet / Releases）にも同じ NOTICE と licenses/ を
  含めること。モジュール単体配布でも同様。

## texts/ 出典一覧

| ファイル | 出典（PC） |
|---|---|
| OpenUSD-LICENSE.txt | `~/usd-wasm-spike/OpenUSD/LICENSE.txt` |
| OpenUSD-NOTICE.txt | `~/usd-wasm-spike/OpenUSD/NOTICE.txt` |
| oneTBB-LICENSE.txt | `~/usd-wasm-spike/install/src/oneTBB-2021.12.0/LICENSE.txt` |
| oneTBB-third-party-programs.txt | 同 `third-party-programs.txt` |
| Emscripten-LICENSE.txt | `~/emsdk/upstream/emscripten/LICENSE` |
| musl-COPYRIGHT.txt | `~/emsdk/upstream/emscripten/system/lib/libc/musl/COPYRIGHT` |
| LLVM-libcxx-LICENSE.txt | `~/emsdk/upstream/emscripten/system/lib/libcxx/LICENSE.TXT` |
| LLVM-libcxxabi-LICENSE.txt | `~/emsdk/upstream/emscripten/system/lib/libcxxabi/LICENSE.TXT` |
| LLVM-compiler-rt-LICENSE.txt | `~/emsdk/upstream/emscripten/system/lib/compiler-rt/LICENSE.TXT` |
| LLVM-libunwind-LICENSE.txt | `~/emsdk/upstream/emscripten/system/lib/libunwind/LICENSE.TXT` |
| LLVM-llvm-libc-LICENSE.txt | `~/emsdk/upstream/emscripten/system/lib/llvm-libc/LICENSE.TXT` |
| zlib-LICENSE.txt | `~/emsdk/upstream/emscripten/cache/ports/zlib/zlib-1.4/LICENSE`（予防的保持） |
| dlmalloc-public-domain-excerpt.txt | `~/emsdk/upstream/emscripten/system/lib/dlmalloc.c` 45–70行の抜粋 |

---

## 追記: MaterialX の同梱（2026-12-21）

2026-12-21 の再ビルドで、コアモジュールは MaterialX 対応に
なった（モジュール 18,338,011 bytes、sha256
`45d19bd00e71a9a0d026fb9ff42e2bfb8b5835661dc6483237ce8dac06a79049`）。
本節が MaterialX に関する現行の棚卸しであり、上記の旧記述
（結論サマリ、OpenUSD ビルド設定の「MaterialX OFF」、(d) 節の
MaterialX 行）は棚卸し時点の旧モジュールについての記録として
残す。

- ビルド設定: `PXR_ENABLE_MATERIALX_SUPPORT=ON`
  （`build_usd.py --materialx`）。上流の wasm ブロックを外す等の
  変更は `patches/openusd-v26.11.1-wasm.patch`、MaterialX 本体の
  X11 依存の修正は
  `patches/materialx-1.39.5-config-x11-guard.patch` を参照。
- MaterialX 1.39.5 を静的ビルド
  （`MATERIALX_BUILD_SHARED_LIBS=OFF`、
  `MATERIALX_BUILD_RENDER=OFF`）。最終リンクに取り込まれるのは
  usdMtlx が参照する MaterialXCore / MaterialXFormat のみ
  （GenShader 等の他ライブラリはビルドされるが未参照）。
- usdMtlx は `libusd_m.a` の一部として含まれ、`.mtlx` の
  ファイル形式プラグインとして働く。埋め込みリソースは
  395ファイル / 2,587,719 bytes に増え、usdMtlx の plugInfo と
  MaterialX 標準ライブラリ一式
  （`lib/usd/usdMtlx/resources/libraries/` 配下、stdlib /
  pbrlib / nprlib / cmlib / bxdf / lights / mdl / targets）
  を含む。
- ライセンス: MaterialX は Apache License 2.0
  （`licenses/MaterialX-LICENSE.txt`、NOTICE に項目あり）。
- 機能の証拠: テストスイートの materialx-* エリアで、`.mtlx`
  の直接オープン、USDA からの `.mtlx` 参照、カスタム
  ライブラリの解決を確認している。
- 同日、imaging モジュールも MaterialX 対応で再ビルドされた
  （モジュール 16,762,832 bytes、sha256
  `e6a247500d5f87256b4d35183634c293ba43ca7ab44a16e2d399eb495686916e`）。
  imaging 側は usdMtlx に加えて hdMtlx を含み、リンクされる
  MaterialX ライブラリは同じく Core / Format のみ（hdSt は
  ビルドされないためシェーダ生成系は含まれない）。

---

## 追記: 4GiB 化再リンク（2026-12-22）

2026-12-22、両モジュールは線形メモリ上限を 4GiB に引き上げる
ため `-sMAXIMUM_MEMORY=4294967296` を追加して再リンクされた
（Route A）。リンク入力・第三者コンポーネントは不変のため、
本棚卸しの内容はそのまま有効。現行モジュールは次のとおり:

- コア: 18,338,011 bytes、sha256
  `d9e5691e5c2a7c70fa71aeaaa2a758432e6da4613827706ec8bb6d29dfe328c8`
- imaging: 16,762,832 bytes、sha256
  `846f3bdf704247c93244a5363d9535777012e80af6d30d64846cf666109314dd`
  （brotli-11: 2,614,059 bytes）
---

## 追記: HostFs バックエンド追加（2026-12-22、Route C 実験）

2026-12-22、コアモジュールは WASMFS カスタムバックエンド
（HostFs、native/shim/hostfs_backend.cpp）を追加して再リンク
された（Route C 実験ブランチ）。追加コードは本リポジトリ自身の
もので、第三者コンポーネントの構成は不変のため、本棚卸しの
内容はそのまま有効。現行コアモジュールは次のとおり:

- コア: 18,351,529 bytes、sha256
  `0551e6b13af0f189145d95794524710ce4cf5199abc68b00cfbc54aaaf9be9ea`
  （brotli-11: 2,429,250 bytes）
- imaging: 変更なし（16,762,832 bytes、sha256
  `846f3bdf704247c93244a5363d9535777012e80af6d30d64846cf666109314dd`）
