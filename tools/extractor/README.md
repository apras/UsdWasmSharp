# UsdExtractor — ClangSharp parsing front-end

Parses gen_fullapi.py's umbrella TU with ClangSharp (pinned 23.1.5,
lock-step with LLVM) and emits the JSON model that `../gen_model.py`
presents to the generator through the libclang cursor/type surface.
Used when `GEN_FRONTEND=clangsharp` (the default in
`scripts/generate-bindings.sh` since the parser migration; see
PARSER-MIGRATION.md in the project records).

## Build / run

`gen_model.py` builds and runs this automatically
(`bin/Release/net10.0/linux-x64/UsdExtractor.dll`). Manual:

```bash
dotnet build -c Release UsdExtractor.csproj
dotnet bin/Release/net10.0/linux-x64/UsdExtractor.dll \
  --umbrella umbrella.h --targets targets.txt --out model.json \
  --resource-dir clang-resource/usr/lib/llvm-21/lib/clang/21 \
  -- -x c++ -std=c++17 -I<usd>/include -I/usr/include/c++/15 \
     -I/usr/include/x86_64-linux-gnu/c++/15 -I/usr/include/x86_64-linux-gnu
```

## clang resource dir (builtin headers)

The NuGet `libclang` runtime ships **no** builtin headers. Provision
them once (no sudo; downloads the distro package and extracts it):

```bash
./provision-clang-resource.sh   # -> clang-resource/usr/lib/llvm-21/...
```

LLVM 21 headers with the LLVM 23 libclang are verified to give a
0-diagnostic parse of the full 183-header umbrella. `clang-resource/`,
`bin/` and `obj/` are gitignored — they are build artifacts, not
sources. Alternatively pass any compatible builtin include dir via
the clang args and omit `--resource-dir`.

## Version pinning

All four packages (ClangSharp, ClangSharp.Interop, libclang,
libClangSharp) must stay at the same version; the project file must
not be named `clangsharp.csproj` (NU1108 self-reference).
