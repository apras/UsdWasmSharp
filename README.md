# UsdWasmSharp

[![CI](https://github.com/apras/UsdWasmSharp/actions/workflows/ci.yml/badge.svg)](https://github.com/apras/UsdWasmSharp/actions)
[![Release](https://img.shields.io/github/v/release/apras/UsdWasmSharp)](https://github.com/apras/UsdWasmSharp/releases)
![License](https://img.shields.io/badge/License-Apache_2.0-brightgreen)
![.NET](https://img.shields.io/badge/.NET-8.0_%7C_10.0-512BD4)
![Platform](https://img.shields.io/badge/platform-win--x64_%7C_linux--x64-blue)
![OpenUSD](https://img.shields.io/badge/OpenUSD-26.11.1-blue)

**OpenUSD for C# / .NET, powered by WebAssembly**

> **Status: experimental.** The API surface may change without notice.

UsdWasmSharp is a generated, typed C# binding for the real
[OpenUSD](https://github.com/PixarAnimationStudios/OpenUSD) 26.11.1,
compiled to WebAssembly and hosted in-process from .NET via
[Wasmtime](https://github.com/bytecodealliance/wasmtime). Parsing and
composition run inside the Wasm sandbox: no Python and no native
OpenUSD build are needed at runtime, and malformed input surfaces as
a catchable `UsdTrapException` instead of crashing the host process.

This is not an official Pixar or Alliance for OpenUSD (AOUSD)
project, and it is not endorsed by either. OpenUSD is a trademark of
Pixar. It is also unrelated to the "OpenUsd" .NET stack on NuGet
(marcschier/openusd-dotnet), which binds OpenUSD through a native
C ABI — the difference here is that OpenUSD itself runs inside the
Wasm sandbox, behind a fully generated API.

## Coverage

- 181 classes, 8,850 of 9,335 methods (94.8%), generated from the
  C++ headers: Usd, Sdf, UsdGeom, UsdShade, UsdLux, UsdSkel, UsdVol,
  UsdUI and more, including 26 typed C# enums.
- MaterialX is built into both modules (the usdMtlx plug-in plus the
  full standard library), so `.mtlx` files open directly and assets
  that reference them resolve.
- The optional Imaging module runs UsdImaging/Hydra inside Wasm and
  extracts render-ready data — meshes, primvars, instancing basics,
  UsdPreviewSurface materials, cameras, lights — through a capture
  delegate. It is **not** a renderer: there is no GPU or HdStorm
  inside Wasm; the host draws. Unsupported items are reported in
  `ExtractedScene.Unsupported` with reasons, never silently dropped.

Verification so far: differential tests against Pixar's pxr (1,654
differential leaves, all matched), six real open-source assets, the
sample and verification suites, and same-conditions benchmarks
against a native C++ build of the same OpenUSD version (checksums
matched on every workload). That is not exhaustive API testing —
see *Limitations*. Details: [docs/features.md](docs/features.md),
[docs/coverage.json](docs/coverage.json).

## Features

- **Sandboxed execution.** Parsing and composition happen inside
  Wasm. File access is limited to explicitly preopened directories
  and buffers passed in by the host, which shrinks the attack
  surface when reading untrusted USD files.
- **Large scenes, low memory.** The module's linear-memory ceiling
  is 4 GiB. With host file access (`UsdOptions.HostFileAccess`,
  experimental) there is no mirror at all: opening the full Moana
  island scene (about 3.1 GB of USD, 135,034 prims) peaks at about
  0.71 GiB RSS. A lazy mirror keeps the initial copy-in small when
  you do mirror.
- **One portable module.** The same `.wasm` (about 18.3 MB,
  2.43 MB Brotli-compressed) runs on Windows, Linux and macOS —
  no per-OS native binaries or plug-in trees to ship.
- **Parallel throughput.** The module is single-threaded;
  `UsdRuntimePool` runs multiple instances of the one compiled
  module so independent files and stages process in parallel.
- **Fast paths.** Hand-written batch reads and writes, exact-type
  scalar fast paths and zero-copy spans sit next to the generated
  API, plus a stage cache (`UsdStageCache`) for repeated opens of
  the same file.
- **Codeless custom schemas.** Add schemas as definition layers
  only, registered via `UsdOptions.PluginPaths` — no C++ classes.

Full feature details: [docs/features.md](docs/features.md).
Performance numbers and method: [docs/benchmarks.md](docs/benchmarks.md).

## Quick start

```csharp
using UsdWasmSharp;

// Locate the module automatically; the first run compiles it
// and stores it in the user cache.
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

Samples: [`sample/`](sample/) is the minimal one,
[`samples/`](samples/) is a themed set (`bash samples/run_samples.sh`),
and the test suites live in [`tests/Verification/`](tests/Verification/)
and [`tests/Suite/`](tests/Suite/).

## Installing

The prebuilt module is distributed as a GitHub Release asset; the
library never downloads anything on its own.

```sh
bash scripts/fetch-module.sh          # Windows: scripts\fetch-module.ps1
bash scripts/fetch-imaging-module.sh  # optional Imaging module
```

The scripts verify the download against the `.sha256` asset shipped
with the Release, then place the module where `Usd.Initialize()`
finds it automatically. Search order and caching are described in
[docs/features.md](docs/features.md).

The packages are published on nuget.org — `dotnet add package
UsdWasmSharp` (Imaging: `UsdWasmSharp.Imaging`). They bundle the
modules in Brotli form and verify the hash on first `Initialize()`.
The fetch scripts above remain available as an alternative.
Packaging details are in [docs/features.md](docs/features.md).

## Limitations

Summary — the full list is the *Limitations* section of
[docs/features.md](docs/features.md):

- Experimental: most of the 8,850 generated methods are not
  individually exercised (static estimate of tested method pairs:
  2.36%, 195 of 8,247). Core semantics are differentially verified;
  the long tail is not.
- Not generated: callbacks/listeners, `TfType`, streams, spans, and
  proxy/view/iterator types. Object identity is per handle — the
  same entity reached by a different path is a different wrapper,
  so compare by prim path, not by reference.
- All calls into one runtime are serialized by a lock; parallelism
  is multi-instance only, never within a single stage.
- Generated API path arguments are paths *inside the guest*, not
  host paths. Open host files from `UsdOptions.DataDirectory` via
  `UsdStage.OpenWasi(...)` / `UsdStage.Open("/data/...")`, or use
  `HostFileAccess`.
- A restricted initial mirror can silently drop payload trees on a
  plain open. Mirror the dependency closure first with
  `UsdRuntime.SyncDependencies`, or prefer `HostFileAccess` for
  large scenes.
- Spans returned by `TryGetArraySpan<T>` are invalidated by the
  next API call; `WriteBatch` does not roll back on partial
  failure.
- Verified on Linux x64; Windows and macOS are covered by CI
  (build, verify, samples, test suite).

## Versions

| Item | Version |
|---|---|
| UsdWasmSharp | 0.3.1 |
| OpenUSD | 26.11.1 |
| Emscripten | 7.0.5 |
| Wasmtime (.NET package) | 51.0.2 |
| .NET | 8.0 / 10.0 |

The reference module is about 18.3 MB; the exact size and SHA-256
of each Release asset are in that Release's notes and its bundled
`.sha256` asset (assets are rebuilt by CI and can differ from a
local build by a few KB).

## Building

See [BUILDING.md](BUILDING.md) for the reproducible build. The
binding is regenerated from the OpenUSD C++ headers by the
generator (`tools/gen_fullapi.py`), and regeneration runs a g++
oracle check as a regression gate. Release procedure:
[docs/RELEASING.md](docs/RELEASING.md).

## Development

This project was written by **Muse (Muse Wonder)**, Meta's
personal AI agent, working under the direction of the maintainer.
It is not a Meta project and is not endorsed by Meta.

- The generator, C# runtime, C++ shim, build scripts and docs are
  LLM-written under the maintainer's direction and have not been
  reviewed line by line by a human.
- `Generated.cs` and `shim_generated.cpp` are machine-generated by
  that generator from the OpenUSD C++ headers — not hand-written.
- OpenUSD itself is Pixar's work; this project only compiles it to
  WebAssembly and wraps it.

Bug reports are welcome; given the LLM authorship, please include
a minimal repro (a small USD file or generated code), OS, .NET
version, and the module's SHA-256. See
[CONTRIBUTING.md](CONTRIBUTING.md).

## License

Original code in this repository is licensed under the Apache
License 2.0 — see [LICENSE](LICENSE). Third-party components
bundled into the module and their licenses are listed in
[NOTICE](NOTICE) and [`licenses/`](licenses/). No warranty is
provided (see the license disclaimer).
