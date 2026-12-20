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
# Why maintainer-only: gen_fullapi.py discovers the target class set by
# importing the native pxr Python modules (pxr.Usd, pxr.Sdf, ...); it
# also needs the Linux libstdc++ include paths (/usr/include/c++/*;
# GEN_LIBSTDCXX_INC overrides the auto-detected directories).
# So it needs, on Linux:
#   * a Python with the `clang` bindings AND a native OpenUSD Python
#     install importable as `pxr` (the baseline was generated from a
#     local venv with both; building that native install is out of
#     scope for this repo's scripts), and
#   * the WASM install prefix headers (USD_INC / TBB_INC) so the parsed
#     headers match the module being built.
#
# Parsing front-end (GEN_FRONTEND, default clangsharp): the TU is
# parsed by the ClangSharp extractor (tools/extractor, .NET 10,
# packages pinned at 23.1.5) which emits a JSON model that
# tools/gen_model.py presents to the generator; the Python emitters
# are unchanged. GEN_FRONTEND=cindex selects the legacy libclang
# (python clang bindings) front-end. After generation, the traits
# oracle check (tools/oracle_check.py) runs as a regression gate:
# generator traits for all classes are compared against a g++
# std::is_* oracle, and an oracle-substituted regeneration must be
# byte-identical to the fresh output.
#
# Environment:
#   GEN_PYTHON  python interpreter with clang + pxr (default: python3)
#   USD_INC     OpenUSD headers   (default <repo>/.deps/openusd-install/include)
#   TBB_INC     oneTBB headers    (default: same as USD_INC; build_usd.py
#               installs oneapi/tbb headers into the same include tree)
#   CLANG_INC   builtin headers for the cindex front-end, e.g. the gcc
#               builtin include dir /usr/lib/gcc/x86_64-linux-gnu/13/include
#               (REQUIRED by the generator module; the clangsharp
#               front-end instead uses tools/extractor's bundled
#               resource dir -- see tools/extractor/README.md)
#   GEN_FRONTEND  clangsharp (default) | cindex (legacy)
#   GEN_LIBSTDCXX_INC  libstdc++ include dirs, space-separated
#               (default: auto-detected from /usr/include/c++/*)
#   OUT_DIR     staging output directory (default <repo>/.deps/generated-out;
#               files are then distributed into src/, native/, docs/)
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
GEN_PYTHON="${GEN_PYTHON:-python3}"
USD_INC="${USD_INC:-$REPO_ROOT/.deps/openusd-install/include}"
TBB_INC="${TBB_INC:-$USD_INC}"
OUT_DIR="${OUT_DIR:-$REPO_ROOT/.deps/generated-out}"

if [ -z "${CLANG_INC:-}" ]; then
  echo "error: set CLANG_INC to your libclang resource include dir, e.g." >&2
  echo "  CLANG_INC=/usr/lib/llvm-18/lib/clang/18/include $0" >&2
  exit 1
fi
for d in "$USD_INC" "$TBB_INC" "$CLANG_INC"; do
  [ -d "$d" ] || { echo "error: not a directory: $d" >&2; exit 1; }
done

echo "=== checking generator prerequisites in $GEN_PYTHON ==="
"$GEN_PYTHON" - <<'PY'
import sys
try:
    import clang.cindex  # noqa: F401
except ImportError as e:
    sys.exit(f"error: python 'clang' bindings not importable: {e}")
try:
    import pxr.Usd  # noqa: F401
except ImportError as e:
    sys.exit("error: native pxr Python modules not importable "
             f"(needed for class discovery): {e}")
print("clang bindings + pxr modules OK")
PY

echo "=== generating bindings -> $OUT_DIR ==="
echo "USD_INC=$USD_INC"
echo "TBB_INC=$TBB_INC"
echo "CLANG_INC=$CLANG_INC"
mkdir -p "$OUT_DIR"
GEN_FRONTEND="${GEN_FRONTEND:-clangsharp}"
export GEN_FRONTEND
USD_INC="$USD_INC" TBB_INC="$TBB_INC" CLANG_INC="$CLANG_INC" \
OUT_DIR="$OUT_DIR" "$GEN_PYTHON" "$REPO_ROOT/tools/gen_fullapi.py"

echo "=== traits oracle regression check ==="
GEN_PYTHON="$GEN_PYTHON" USD_INC="$USD_INC" TBB_INC="$TBB_INC" \
CLANG_INC="$CLANG_INC" GEN_FRONTEND="$GEN_FRONTEND" \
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
