#!/usr/bin/env bash
# Build usd_imaging.wasm: OpenUSD (WASM, monolithic, imaging ON,
# GL/Metal/Vulkan OFF) + the hand-written Hydra capture delegate
# (native/imaging/hdx_shim.cpp).
#
# This is the OPTIONAL imaging module. It is built separately from the
# core module (scripts/build-module.sh) and never changes it: the
# core build uses build_usd.py --no-imaging, while build_usd.py
# refuses --usd-imaging for wasm targets, so this script drives CMake
# directly (the configuration proven by the imaging spike).
#
# Extra ingredients vs the core build:
#   - OpenSubdiv 3.6.1 (required by pxOsd even with GL off), built
#     first into the same install prefix, with
#     patches/opensubdiv-3.6.1-wasm.patch.
#   - patches/openusd-v26.11.1-wasm-imaging.patch on top of the core
#     wasm patch (hgi: no platform Hgi when every GPU backend is off).
#   - oneTBB is reused from the core install (CORE_INSTALL_DIR).
#
# Environment overrides:
#   EMSDK_VERSION     default 7.0.5 (same pin as the core build)
#   OPENUSD_VERSION   default v26.11.1
#   OPENSUBDIV_VERSION  default 3.6.1 (archive tag v3_6_1)
#   EMSDK_DIR         default <repo>/.deps/emsdk
#   OPENUSD_DIR       default <repo>/.deps/OpenUSD-imaging
#                     (a separate checkout: the imaging patch must not
#                     leak into the core build's tree)
#   OPENSUBDIV_DIR    default <repo>/.deps/OpenSubdiv-3.6.1
#   INSTALL_DIR       default <repo>/.deps/openusd-imaging-install
#   CORE_INSTALL_DIR  default <repo>/.deps/openusd-install (oneTBB)
#   OUT               default <repo>/native/usd_imaging.wasm
#   JOBS              default: nproc
#   FORCE_IMAGING_BUILD=1  rebuild OpenSubdiv + OpenUSD imaging even
#                     if $INSTALL_DIR/lib/libusd_m.a exists
#
# If $INSTALL_DIR/lib/libusd_m.a already exists the library build is
# skipped (same cache contract as the core script: the key/bookkeeping
# is yours; patch or version changes are not auto-detected).
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
EMSDK_VERSION="${EMSDK_VERSION:-7.0.5}"
OPENUSD_VERSION="${OPENUSD_VERSION:-v26.11.1}"
OPENSUBDIV_VERSION="${OPENSUBDIV_VERSION:-3.6.1}"
OPENSUBDIV_TAG="v${OPENSUBDIV_VERSION//./_}"
EMSDK_DIR="${EMSDK_DIR:-$REPO_ROOT/.deps/emsdk}"
OPENUSD_DIR="${OPENUSD_DIR:-$REPO_ROOT/.deps/OpenUSD-imaging}"
OPENSUBDIV_DIR="${OPENSUBDIV_DIR:-$REPO_ROOT/.deps/OpenSubdiv-${OPENSUBDIV_VERSION//./_}}"
INSTALL_DIR="${INSTALL_DIR:-$REPO_ROOT/.deps/openusd-imaging-install}"
CORE_INSTALL_DIR="${CORE_INSTALL_DIR:-$REPO_ROOT/.deps/openusd-install}"
OUT="${OUT:-$REPO_ROOT/native/usd_imaging.wasm}"
JOBS="${JOBS:-$(nproc 2>/dev/null || echo 4)}"
CORE_PATCH="$REPO_ROOT/patches/openusd-${OPENUSD_VERSION}-wasm.patch"
IMAGING_PATCH="$REPO_ROOT/patches/openusd-${OPENUSD_VERSION}-wasm-imaging.patch"
OSD_PATCH="$REPO_ROOT/patches/opensubdiv-${OPENSUBDIV_VERSION}-wasm.patch"
# .NET 10 SDK for the file-based C# tools (tools/gen_resources.cs);
# a bare `dotnet` on PATH may be an older distro SDK (e.g. .NET 8),
# so prefer the per-user install when present.
if [ -x "$HOME/.dotnet/dotnet" ]; then
  DOTNET="$HOME/.dotnet/dotnet"
else
  DOTNET=dotnet
fi

WASMFLAGS="--use-port=zlib -fwasm-exceptions -sWASM_LEGACY_EXCEPTIONS=0 -sSUPPORT_LONGJMP=wasm -msimd128"

log() { printf '\n=== %s ===\n' "$*"; }

apply_git_patch() {
  # Idempotent: apply if clean, accept if already applied, else fail.
  local dir="$1" patch="$2"
  if git -C "$dir" apply --check "$patch" 2>/dev/null; then
    git -C "$dir" apply "$patch"
    echo "patch applied: $(basename "$patch")"
  elif git -C "$dir" apply --reverse --check "$patch" 2>/dev/null; then
    echo "patch already applied: $(basename "$patch")"
  else
    echo "error: patch neither applies nor is already applied: $patch" >&2
    echo "       check the checkout in $dir is a clean expected tree" >&2
    echo "       if the patch file changed since this tree was patched, reset it:" >&2
    echo "       git -C \"$dir\" checkout -- ." >&2
    exit 1
  fi
}

# ---------------------------------------------------------------- emsdk
log "emsdk $EMSDK_VERSION ($EMSDK_DIR)"
# A pre-provisioned emcc of exactly the pinned version (e.g. CI's
# emscripten-core/setup-emsdk step) is used as-is. The manual emsdk
# clone/install below remains for developer machines; on hosted CI
# runners the self-bootstrap died during the SDK download (release
# workflow dry run, 2026-12-21), so CI provisions emsdk with the
# standard action. (Same contract as scripts/build-module.sh.)
if command -v emcc >/dev/null 2>&1 && \
   emcc --version 2>/dev/null | head -1 | grep -q " $EMSDK_VERSION "; then
  echo "using pre-provisioned emcc: $(emcc --version | head -1)"
else
  if [ ! -d "$EMSDK_DIR/.git" ]; then
    git clone --depth 1 https://github.com/emscripten-core/emsdk.git "$EMSDK_DIR"
  fi
  # install/activate are no-ops when the pinned version is already present.
  "$EMSDK_DIR/emsdk" install "$EMSDK_VERSION"
  "$EMSDK_DIR/emsdk" activate "$EMSDK_VERSION"
  # shellcheck disable=SC1091
  source "$EMSDK_DIR/emsdk_env.sh" >/dev/null
  emcc --version | head -1
  if ! emcc --version | head -1 | grep -q " $EMSDK_VERSION "; then
    echo "error: emcc is not $EMSDK_VERSION (see above); refusing to build" >&2
    echo "       a module that would silently differ from the pinned toolchain" >&2
    exit 1
  fi
fi

# ------------------------------------------------------------- sources
log "OpenUSD $OPENUSD_VERSION ($OPENUSD_DIR)"
if [ ! -d "$OPENUSD_DIR/.git" ]; then
  git clone --depth 1 --branch "$OPENUSD_VERSION" \
    https://github.com/PixarAnimationStudios/OpenUSD.git "$OPENUSD_DIR"
fi
apply_git_patch "$OPENUSD_DIR" "$CORE_PATCH"
apply_git_patch "$OPENUSD_DIR" "$IMAGING_PATCH"

log "OpenSubdiv $OPENSUBDIV_VERSION ($OPENSUBDIV_DIR)"
if [ ! -d "$OPENSUBDIV_DIR" ]; then
  mkdir -p "$(dirname "$OPENSUBDIV_DIR")"
  TMP_ZIP="$(mktemp -d)/osd.zip"
  curl -fL -o "$TMP_ZIP" \
    "https://github.com/PixarAnimationStudios/OpenSubdiv/archive/refs/tags/${OPENSUBDIV_TAG}.zip"
  unzip -q "$TMP_ZIP" -d "$(dirname "$OPENSUBDIV_DIR")"
fi
if patch -p1 -d "$OPENSUBDIV_DIR" --dry-run --forward \
     < "$OSD_PATCH" >/dev/null 2>&1; then
  patch -p1 -d "$OPENSUBDIV_DIR" --forward < "$OSD_PATCH"
  echo "patch applied: $(basename "$OSD_PATCH")"
elif patch -p1 -d "$OPENSUBDIV_DIR" --dry-run -R \
       < "$OSD_PATCH" >/dev/null 2>&1; then
  echo "patch already applied: $(basename "$OSD_PATCH")"
else
  echo "error: OpenSubdiv patch neither applies nor is applied" >&2
  exit 1
fi

# ----------------------------------------------------------------- TBB
if [ ! -f "$CORE_INSTALL_DIR/lib/libtbb.a" ]; then
  log "oneTBB not found in $CORE_INSTALL_DIR; running the core build first"
  OUT_TMP="$REPO_ROOT/.deps/core-prereq.wasm" \
    "$REPO_ROOT/scripts/build-module.sh"
fi
ls -lh "$CORE_INSTALL_DIR/lib/libtbb.a"

# ------------------------------------------------------- library build
if [ -f "$INSTALL_DIR/lib/libusd_m.a" ] && \
   [ "${FORCE_IMAGING_BUILD:-0}" != "1" ]; then
  log "imaging OpenUSD build skipped ($INSTALL_DIR/lib/libusd_m.a exists)"
  echo "set FORCE_IMAGING_BUILD=1 or delete $INSTALL_DIR to rebuild"
else
  log "building OpenSubdiv $OPENSUBDIV_VERSION (WASM, no GL)"
  mkdir -p "$REPO_ROOT/.deps/build/opensubdiv"
  ( cd "$REPO_ROOT/.deps/build/opensubdiv" && \
    emcmake cmake "$OPENSUBDIV_DIR" \
      -DCMAKE_INSTALL_PREFIX="$INSTALL_DIR" \
      -DCMAKE_BUILD_TYPE=Release \
      -DNO_EXAMPLES=ON -DNO_TUTORIALS=ON -DNO_REGRESSION=ON -DNO_DOC=ON \
      -DNO_OMP=ON -DNO_CUDA=ON -DNO_OPENCL=ON -DNO_DX=ON -DNO_TESTS=ON \
      -DNO_GLEW=ON -DNO_GLFW=ON -DNO_PTEX=ON -DNO_TBB=ON -DNO_METAL=ON \
      -DNO_OPENGL=ON -DBUILD_SHARED_LIB=OFF \
      -DOSD_PATCH_SHADER_SOURCE_GLSL=ON \
      -DCMAKE_CXX_FLAGS="$WASMFLAGS" -DCMAKE_C_FLAGS="$WASMFLAGS" && \
    emmake cmake --build . --target install -j "$JOBS" )

  log "building OpenUSD $OPENUSD_VERSION with imaging (WASM, GL off)"
  mkdir -p "$REPO_ROOT/.deps/build/openusd-imaging"
  ( cd "$REPO_ROOT/.deps/build/openusd-imaging" && \
    emcmake cmake "$OPENUSD_DIR" \
      -DCMAKE_INSTALL_PREFIX="$INSTALL_DIR" \
      -DCMAKE_PREFIX_PATH="$INSTALL_DIR;$CORE_INSTALL_DIR" \
      -DCMAKE_BUILD_TYPE=Release \
      -DCMAKE_CXX_FLAGS="$WASMFLAGS" -DCMAKE_C_FLAGS="$WASMFLAGS" \
      -DPXR_BUILD_MONOLITHIC=ON \
      -DPXR_ENABLE_PYTHON_SUPPORT=OFF \
      -DPXR_PREFER_SAFETY_OVER_SPEED=OFF \
      -DTBB_USE_DEBUG_BUILD=OFF \
      -DPXR_FIND_TBB_IN_CONFIG=ON \
      -DCMAKE_FIND_ROOT_PATH="$INSTALL_DIR;$CORE_INSTALL_DIR" \
      -DTBB_INCLUDE_DIRS="$CORE_INSTALL_DIR/include" \
      -DTBB_tbb_LIBRARY_RELEASE="$CORE_INSTALL_DIR/lib/libtbb.a" \
      -DTBB_tbb_LIBRARY_DEBUG="$CORE_INSTALL_DIR/lib/libtbb.a" \
      -DOPENSUBDIV_INCLUDE_DIR="$INSTALL_DIR/include" \
      -DOPENSUBDIV_OSDCPU_LIBRARY="$INSTALL_DIR/lib/libosdCPU.a" \
      -DPXR_BUILD_IMAGING=ON \
      -DPXR_BUILD_USD_IMAGING=ON \
      -DPXR_ENABLE_GL_SUPPORT=OFF \
      -DPXR_ENABLE_METAL_SUPPORT=OFF \
      -DPXR_ENABLE_VULKAN_SUPPORT=OFF \
      -DPXR_BUILD_GPU_SUPPORT=OFF \
      -DPXR_BUILD_TESTS=OFF \
      -DPXR_BUILD_EXAMPLES=OFF \
      -DPXR_BUILD_TUTORIALS=OFF \
      -DPXR_BUILD_USD_TOOLS=OFF \
      -DPXR_BUILD_DOCUMENTATION=OFF \
      -DPXR_BUILD_HTML_DOCUMENTATION=OFF \
      -DPXR_BUILD_PYTHON_DOCUMENTATION=OFF \
      -DPXR_BUILD_USD_VALIDATION=OFF \
      -DPXR_BUILD_USDVIEW=OFF \
      -DPXR_ENABLE_PTEX_SUPPORT=OFF \
      -DPXR_ENABLE_OPENVDB_SUPPORT=OFF \
      -DPXR_BUILD_EMBREE_PLUGIN=OFF \
      -DPXR_BUILD_PRMAN_PLUGIN=OFF \
      -DPXR_ENABLE_MATERIALX_SUPPORT=ON \
      -DPXR_BUILD_OPENCOLORIO_PLUGIN=OFF \
      -DPXR_BUILD_OIIO_PLUGIN=OFF \
      -DPXR_BUILD_ALEMBIC_PLUGIN=OFF \
      -DPXR_ENABLE_DRACO_SUPPORT=OFF && \
    emmake cmake --build . --target install -j "$JOBS" )
fi
ls -lh "$INSTALL_DIR/lib/libusd_m.a" "$INSTALL_DIR/lib/libosdCPU.a"

# ------------------------------------------------------- embedded files
log "generating native/imaging/embedded_resources.h"
"$DOTNET" run "$REPO_ROOT/tools/gen_resources.cs" \
  "$INSTALL_DIR" "$REPO_ROOT/native/imaging/embedded_resources.h"

# ----------------------------------------------------------------- link
# Same recipe family as the core module (lib -O3 + shim -Oz, WASMFS,
# whole-archive monolith), including -sMAXIMUM_MEMORY=4294967296
# (the 4 GiB linear-memory ceiling; see build-module.sh). The
# imaging shim additionally links
# libusdShaders + libsdrGlslfx whole-archive: without them the Sdr
# registry has no UsdPreviewSurface node definitions and material
# networks come out empty (warnings only). hdx_mesh_* are the raw
# geometry buffer exports; everything else crosses as summary JSON.
log "linking $OUT"
time em++ "$REPO_ROOT/native/imaging/hdx_shim.cpp" \
  -Oz -std=c++17 -ferror-limit=0 \
  -msimd128 \
  -I "$REPO_ROOT/native/imaging" -I "$INSTALL_DIR/include" \
  -I "$CORE_INSTALL_DIR/include" \
  -fwasm-exceptions -sWASM_LEGACY_EXCEPTIONS=0 -sSUPPORT_LONGJMP=wasm \
  --use-port=zlib \
  -sSTANDALONE_WASM=1 -sWASMFS=1 --no-entry \
  -sALLOW_MEMORY_GROWTH=1 -sMAXIMUM_MEMORY=4294967296 \
  -sSTACK_SIZE=8388608 \
  -sEXPORTED_FUNCTIONS=_hdx_init,_hdx_open_buffer,_hdx_extract,_hdx_summary_json,_hdx_mesh_points,_hdx_mesh_normals,_hdx_mesh_indices,_hdx_mesh_face_counts,_hdx_last_error,_malloc,_free \
  -Wl,--whole-archive "$INSTALL_DIR/lib/libusd_m.a" \
                      "$INSTALL_DIR/lib/libusdShaders.a" \
                      "$INSTALL_DIR/lib/libsdrGlslfx.a" \
  -Wl,--no-whole-archive \
  "$INSTALL_DIR/lib/libosdCPU.a" "$CORE_INSTALL_DIR/lib/libtbb.a" \
  "$CORE_INSTALL_DIR/lib/libMaterialXCore.a" "$CORE_INSTALL_DIR/lib/libMaterialXFormat.a" \
  -o "$OUT"

log "result"
ls -lh "$OUT"
if command -v sha256sum >/dev/null 2>&1; then
  sha256sum "$OUT" | tee "$OUT.sha256"
else
  shasum -a 256 "$OUT" | tee "$OUT.sha256"
fi
echo "note: the imaging module must import WASI only (no env.*);"
echo "      the C# host defines no env imports and fails otherwise."
