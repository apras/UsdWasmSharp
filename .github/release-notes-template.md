## UsdWasmSharp {{VERSION}}

OpenUSD for C# / .NET, powered by WebAssembly — generated typed bindings (94.8% API coverage), no Python required.

### Version correspondence

| UsdWasmSharp | OpenUSD | Wasmtime (.NET) | Emscripten | .NET |
|---|---|---|---|---|
| {{VERSION}} | {{OPENUSD_VERSION}} | {{WASMTIME_VERSION}} | {{EMSCRIPTEN_VERSION}} | {{DOTNET_VERSIONS}} |

### Assets

- `usd_fullapi.wasm.br` — core module, brotli q11 ({{CORE_BR_SIZE}} bytes). Uncompressed: {{CORE_SIZE}} bytes, sha256 `{{CORE_SHA256}}` (also in the attached `usd_fullapi.wasm.sha256`).
- `usd_imaging.wasm.br` — optional imaging module, brotli q11 ({{IMAGING_BR_SIZE}} bytes). Uncompressed: {{IMAGING_SIZE}} bytes, sha256 `{{IMAGING_SHA256}}` (also in `usd_imaging.wasm.sha256`).

In a clone of this repo, fetch and verify with:

    bash scripts/fetch-module.sh {{TAG}}
    bash scripts/fetch-imaging-module.sh {{TAG}}

The scripts verify the sha256 against the `.sha256` asset published in the same Release before installing.

### First run / module cache

First initialization compiles the module (about 9 s with Wasmtime {{WASMTIME_VERSION}}) and writes a per-user serialized-module cache; later runs load from the cache (about 0.1 s). Note: an explicit `ModuleCachePath` is NOT version-keyed — if you set one and upgrade, delete the old cache file. A process that performs the first-run compile can retain roughly 250 MiB more RSS than a cache-hit process; restarting after the first run avoids that.

### Verification

The GitHub Actions release workflow rebuilt both modules from source at this tag and ran `scripts/verify.sh` (first run with no cache + later cached runs), the samples, and the imaging test suite on Linux:
{{RUN_URL}}

The CI workflow verifies the hosting layer on Linux, Windows, and macOS for commits on main, including the full differential test suite against Pixar's pxr (1,654 leaf comparisons) and the Godot C# sample.

### Known limitations (summary)

- Experimental. Generated API covers 8,850 / 9,335 methods (94.8%); method-level test coverage is representative, not exhaustive.
- The guest is single-threaded; parallelism is multi-instance only (`UsdRuntimePool`). All calls into one runtime are serialized internally.
- Mirrored data + working set must fit the 4 GiB WASM linear-memory ceiling; the lazy mirror narrows the bound to what is actually mirrored, and HostFileAccess (experimental) removes the mirror entirely (see README). `UsdStage.OpenBuffer` is separately bounded by the .NET array limit (a single buffer must be under 2 GiB).
- The imaging module extracts scene data for host-side rendering; it is not a renderer.
- Full list: README section "制限事項".

### Development disclosure

This library was developed with an LLM (Muse, Meta's personal AI agent) — see the README section "開発体制 / Development":
https://github.com/apras/UsdWasmSharp#%E9%96%8B%E7%99%BA%E4%BD%93%E5%88%B6--development

### Licenses

UsdWasmSharp is Apache 2.0 (LICENSE in the repo). Third-party notices are in NOTICE and licenses/ at this tag. OpenUSD itself is Pixar's work.
