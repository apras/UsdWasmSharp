#!/usr/bin/env bash
# Regenerate the checked-in generated sources (Generated.cs,
# shim_generated.cpp, umbrella.h, coverage.json) from the OpenUSD C++
# headers. MAINTAINER-ONLY.
#
# Normal builds (including CI) use the checked-in generated sources and
# never run this. Regeneration is only needed when moving to a new
# OpenUSD version or changing the generator, and its output must be
# reviewed as a diff before committing.
#
# The generator is a file-based C# program (tools/gen_fullapi.cs, run
# directly with `dotnet run`, no project file) — the whole toolchain
# is C#/.NET now. The target class set is the frozen manifest
# tools/targets.txt (the pxr discovery result for the pinned OpenUSD
# version; see the header comment there for the refresh procedure).
# The generator needs, on Linux:
#   * the .NET 10 SDK (for `dotnet run` and the ClangSharp extractor),
#   * the WASM install prefix headers (USD_INC / TBB_INC) so the parsed
#     headers match the module being built, and
#   * the Linux libstdc++ include paths (/usr/include/c++/*;
#     GEN_LIBSTDCXX_INC overrides the auto-detected directories).
#
# Parsing front-end: the TU is parsed by the ClangSharp extractor
# (tools/extractor, .NET 10, packages pinned at 23.1.5) which emits a
# JSON model that the generator consumes. (The legacy libclang/cindex
# front-end and the pxr-based class discovery retired together with
# the Python generator; CLANG_INC is no longer used.)
#
# After generation, the traits oracle regression check
# (tools/oracle_check.cs) runs as a regression gate: the
# generator's traits for all classes are compared against a g++
# std::is_* oracle, and an oracle-substituted regeneration must
# be byte-identical to the fresh output.
#
# Environment:
#   USD_INC     OpenUSD headers   (default <repo>/.deps/openusd-install/include)
#   TBB_INC     oneTBB headers    (default: same as USD_INC; build_usd.py
#               installs oneapi/tbb headers into the same include tree)
#   GEN_LIBSTDCXX_INC  libstdc++ include dirs, space-separated
#               (default: auto-detected from /usr/include/c++/*)
#   OUT_DIR     staging output directory (default <repo>/.deps/generated-out;
#               files are then distributed into src/, native/, docs/)
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
USD_INC="${USD_INC:-$REPO_ROOT/.deps/openusd-install/include}"
TBB_INC="${TBB_INC:-$USD_INC}"
OUT_DIR="${OUT_DIR:-$REPO_ROOT/.deps/generated-out}"

for d in "$USD_INC" "$TBB_INC"; do
  [ -d "$d" ] || { echo "error: not a directory: $d" >&2; exit 1; }
done
# The file-based generator needs the .NET 10 SDK; a bare `dotnet`
# on PATH may be an older SDK (e.g. a distro .NET 8), so prefer the
# per-user install when present.
if [ -x "$HOME/.dotnet/dotnet" ]; then
  DOTNET="$HOME/.dotnet/dotnet"
elif command -v dotnet >/dev/null 2>&1; then
  DOTNET=dotnet
else
  echo "error: dotnet (.NET 10 SDK) not found" >&2; exit 1
fi

echo "=== generating bindings -> $OUT_DIR ==="
echo "USD_INC=$USD_INC"
echo "TBB_INC=$TBB_INC"
mkdir -p "$OUT_DIR"
USD_INC="$USD_INC" TBB_INC="$TBB_INC" \
OUT_DIR="$OUT_DIR" "$DOTNET" run "$REPO_ROOT/tools/gen_fullapi.cs"

echo "=== traits oracle regression check ==="
USD_INC="$USD_INC" TBB_INC="$TBB_INC" \
  "$REPO_ROOT/tools/run_oracle_check.sh" --regen-check "$OUT_DIR"

# Distribute into the repo layout.
cp "$OUT_DIR/Generated.cs" "$REPO_ROOT/src/UsdWasmSharp/Generated/Generated.cs"
cp "$OUT_DIR/shim_generated.cpp" "$REPO_ROOT/native/shim_generated.cpp"
cp "$OUT_DIR/umbrella.h" "$REPO_ROOT/native/umbrella.h"
cp "$OUT_DIR/coverage.json" "$REPO_ROOT/docs/coverage.json"

echo
echo "Done. Review the diff of the distributed files before committing,"
echo "then rebuild the module (scripts/build-module.sh) and run scripts/verify.sh."
echo "Baseline coverage: 181 classes, 8850/9335 methods (94.8%),"
echo "12869 generated exports -- a large drop usually means a new"
echo "OpenUSD version introduced a type pattern the generator skips;"
echo "see docs/coverage.json for the exclusion reasons."
