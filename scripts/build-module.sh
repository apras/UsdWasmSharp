#!/usr/bin/env bash
# Build usd_fullapi.wasm: OpenUSD (WASM, monolithic) + generated shim.
#
# This is the publishable, parameterized version of the ad-hoc stage1/
# stage3/stage4 + fullapi build.sh sequence used for the baseline module
# (15,841,297 bytes; OpenUSD lib -O3 + shim -Oz relink,
# with /data mirror + batch/fast/write/pending/reserve-cap exports). Linux only (the OpenUSD WASM build and the binding
# generator both assume a Linux toolchain); the resulting .wasm is
# platform-independent and is verified on Linux/Windows/macOS by
# scripts/verify.sh.
#
# Generated binding sources (src/UsdWasmSharp/Generated/Generated.cs,
# native/shim_generated.cpp, native/umbrella.h) are CHECKED IN and
# used as-is by default: regenerating them runs the C# generator
# (see scripts/generate-bindings.sh). Set REGENERATE=1 only when
# intentionally updating the bindings.
#
# Environment overrides:
#   EMSDK_VERSION     Emscripten version to install/activate (default 7.0.5,
#                     the version the baseline module was built with;
#                     the original build used "latest", which happened
#                     to be 7.0.5 -- do not float this)
#   OPENUSD_VERSION   OpenUSD git tag (default v26.11.1)
#   EMSDK_DIR         emsdk checkout   (default <repo>/.deps/emsdk)
#   OPENUSD_DIR       OpenUSD checkout (default <repo>/.deps/OpenUSD)
#   INSTALL_DIR       build_usd.py install prefix
#                     (default <repo>/.deps/openusd-install)
#   OUT               output .wasm path (default <repo>/native/usd_fullapi.wasm)
#   JOBS              parallelism for build_usd.py (default: nproc)
#   FORCE_OPENUSD_BUILD=1  rebuild OpenUSD even if libusd_m.a exists
#   REGENERATE=1      regenerate bindings first (maintainer-only, see above)
#
# If $INSTALL_DIR/lib/libusd_m.a already exists the OpenUSD build is
# skipped (this is what makes CI caching of INSTALL_DIR effective).
# Delete INSTALL_DIR or set FORCE_OPENUSD_BUILD=1 to force a rebuild;
# note the cache key / your own bookkeeping must then also account for
# patch and version changes -- this script cannot detect that a cached
# install was built from different inputs.
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
EMSDK_VERSION="${EMSDK_VERSION:-7.0.5}"
OPENUSD_VERSION="${OPENUSD_VERSION:-v26.11.1}"
EMSDK_DIR="${EMSDK_DIR:-$REPO_ROOT/.deps/emsdk}"
OPENUSD_DIR="${OPENUSD_DIR:-$REPO_ROOT/.deps/OpenUSD}"
INSTALL_DIR="${INSTALL_DIR:-$REPO_ROOT/.deps/openusd-install}"
OUT="${OUT:-$REPO_ROOT/native/usd_fullapi.wasm}"
JOBS="${JOBS:-$(nproc 2>/dev/null || echo 4)}"
PATCH_FILE="$REPO_ROOT/patches/openusd-${OPENUSD_VERSION}-wasm.patch"
TBB_PATCH_FILE="$REPO_ROOT/patches/onetbb-2021.12.0-concurrent-queue.patch"
MTLX_PATCH_FILE="$REPO_ROOT/patches/materialx-1.39.5-config-x11-guard.patch"
# .NET 10 SDK for the file-based C# tools (tools/gen_resources.cs);
# a bare `dotnet` on PATH may be an older distro SDK (e.g. .NET 8),
# so prefer the per-user install when present.
if [ -x "$HOME/.dotnet/dotnet" ]; then
  DOTNET="$HOME/.dotnet/dotnet"
else
  DOTNET=dotnet
fi

log() { printf '\n=== %s ===\n' "$*"; }

# ---------------------------------------------------------------- emsdk
log "emsdk $EMSDK_VERSION ($EMSDK_DIR)"
# A pre-provisioned emcc of exactly the pinned version (e.g. CI's
# emscripten-core/setup-emsdk step) is used as-is. The manual emsdk
# clone/install below remains for developer machines; on hosted CI
# runners it died silently during the SDK download (first runs,
# 2026-12-20), so CI provisions emsdk with the standard action.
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

# -------------------------------------------------------------- OpenUSD
log "OpenUSD $OPENUSD_VERSION ($OPENUSD_DIR)"
if [ ! -d "$OPENUSD_DIR/.git" ]; then
  git clone --depth 1 --branch "$OPENUSD_VERSION" \
    https://github.com/PixarAnimationStudios/OpenUSD.git "$OPENUSD_DIR"
fi
if [ ! -f "$PATCH_FILE" ]; then
  echo "error: no patch file for $OPENUSD_VERSION: $PATCH_FILE" >&2
  echo "       (a new OpenUSD version needs its patch reviewed/added first)" >&2
  exit 1
fi
# Idempotent patch application: apply if clean, accept if already applied,
# fail loudly on any other state (e.g. a dirty or wrong-version tree).
if git -C "$OPENUSD_DIR" apply --check "$PATCH_FILE" 2>/dev/null; then
  git -C "$OPENUSD_DIR" apply "$PATCH_FILE"
  echo "patch applied: $(basename "$PATCH_FILE")"
elif git -C "$OPENUSD_DIR" apply --reverse --check "$PATCH_FILE" 2>/dev/null; then
  echo "patch already applied: $(basename "$PATCH_FILE")"
else
  echo "error: patch neither applies nor is already applied in $OPENUSD_DIR" >&2
  echo "       check the checkout is a clean $OPENUSD_VERSION tree" >&2
  exit 1
fi

# oneTBB fix (see patches/onetbb-2021.12.0-concurrent-queue.patch): the
# header lives in dependency sources build_usd.py downloads into
# $INSTALL_DIR/src, so on a cold tree it does not exist yet. Patch it if
# present; the build step below retries after patching (see the
# cold-tree retry loop there) when an attempt downloaded it and then
# failed to compile it.
patch_onetbb() {
  local hdr root
  for hdr in "$INSTALL_DIR"/src/oneTBB-*/include/oneapi/tbb/concurrent_queue.h; do
    [ -f "$hdr" ] || continue
    if grep -q '#include <algorithm>' "$hdr"; then
      echo "oneTBB <algorithm> fix already present: $hdr"
    else
      # Apply the shipped patch file itself (single source of truth);
      # it produces exactly the line the old inline sed used to insert
      # (verified byte-identical against the sed-patched header).
      root="${hdr%/include/oneapi/tbb/concurrent_queue.h}"
      if ! patch -p1 --batch -d "$root" < "$TBB_PATCH_FILE"; then
        echo "error: failed to apply $TBB_PATCH_FILE under $root" >&2
        return 1
      fi
      grep -q '#include <algorithm>' "$hdr" || {
        echo "error: failed to patch $hdr" >&2; return 1; }
      echo "oneTBB <algorithm> fix applied: $hdr"
      return 2  # signal: newly patched
    fi
  done
  return 0
}

# MaterialX fix (see patches/materialx-1.39.5-config-x11-guard.patch):
# the dependency sources and the installed CMake package config both
# live under $INSTALL_DIR, so on a cold tree they do not exist yet.
# Two targets: the extracted template (so any later MaterialX rebuild
# installs a guarded config), and the already-installed
# MaterialXConfig.cmake (a first attempt installs the package before
# OpenUSD's configure trips over its X11 requirement, and build_usd.py
# does not reinstall it on the retry). Same return convention as
# patch_onetbb: 2 = newly patched, 1 = error, 0 = nothing to do.
patch_materialx() {
  local newly=0 src tpl cfg
  for src in "$INSTALL_DIR"/src/MaterialX-*/; do
    [ -d "$src" ] || continue
    tpl="${src}cmake/modules/MaterialXConfig.cmake.in"
    [ -f "$tpl" ] || continue
    if grep -q '@MATERIALX_BUILD_RENDER@ AND UNIX' "$tpl"; then
      echo "MaterialX X11 guard already present: $tpl"
    else
      if ! patch -p1 --batch -d "$src" < "$MTLX_PATCH_FILE"; then
        echo "error: failed to apply $MTLX_PATCH_FILE under $src" >&2
        return 1
      fi
      grep -q '@MATERIALX_BUILD_RENDER@ AND UNIX' "$tpl" || {
        echo "error: failed to patch $tpl" >&2; return 1; }
      echo "MaterialX X11 guard applied: $tpl"
      newly=1
    fi
  done
  cfg="$INSTALL_DIR/lib/cmake/MaterialX/MaterialXConfig.cmake"
  if [ -f "$cfg" ] && grep -q '^if(UNIX AND NOT APPLE)' "$cfg"; then
    # Generated from the unpatched template. This build always
    # configures MaterialX with MATERIALX_BUILD_RENDER=OFF (see the
    # OpenUSD patch), so OFF is the correct guard value here; the
    # result is byte-identical to an install from the patched
    # template.
    python3 - "$cfg" <<'PYEOF'
import pathlib, sys
cfg = pathlib.Path(sys.argv[1])
text = cfg.read_text()
old = "if(UNIX AND NOT APPLE)\n    find_dependency(X11 REQUIRED COMPONENTS Xt)"
new = "if(OFF AND UNIX AND NOT APPLE)\n    find_dependency(X11 REQUIRED COMPONENTS Xt)"
assert text.count(old) == 1, "installed MaterialXConfig.cmake: X11 block not found"
cfg.write_text(text.replace(old, new))
PYEOF
    grep -q '^if(OFF AND UNIX AND NOT APPLE)' "$cfg" || {
      echo "error: failed to patch $cfg" >&2; return 1; }
    echo "MaterialX X11 guard applied: $cfg"
    newly=1
  fi
  [ "$newly" -eq 1 ] && return 2
  return 0
}

# Apply every dependency-source fix (oneTBB, MaterialX) whose target
# is already downloaded. Return convention: 2 = at least one fix was
# newly applied, 1 = error, 0 = nothing new.
apply_dep_patches() {
  local rc_tbb=0 rc_mtlx=0
  patch_onetbb || rc_tbb=$?
  [ "$rc_tbb" -eq 1 ] && return 1
  patch_materialx || rc_mtlx=$?
  [ "$rc_mtlx" -eq 1 ] && return 1
  if [ "$rc_tbb" -eq 2 ] || [ "$rc_mtlx" -eq 2 ]; then return 2; fi
  return 0
}

build_openusd() {
  python3 "$OPENUSD_DIR/build_scripts/build_usd.py" \
    --build-target wasm --build-monolithic --materialx \
    --no-examples --no-imaging --no-python --no-tools --no-tutorials \
    -j "$JOBS" \
    "$INSTALL_DIR"
}

if [ -f "$INSTALL_DIR/lib/libusd_m.a" ] && [ "${FORCE_OPENUSD_BUILD:-0}" != "1" ]; then
  log "OpenUSD build skipped ($INSTALL_DIR/lib/libusd_m.a exists)"
  echo "set FORCE_OPENUSD_BUILD=1 or delete $INSTALL_DIR to rebuild"
else
  log "building OpenUSD (monolithic WASM; ~6.5 min on the development machine,"
  log "expect roughly 20-40 min on a 4-core CI runner)"
  apply_dep_patches || [ $? -eq 2 ]
  # Cold-tree path: dependency sources are downloaded by the build
  # itself, so a dependency fix (oneTBB header, MaterialX X11 guard)
  # may only become patchable after an attempt has failed -- and the
  # fixes unblock the build one at a time: the oneTBB compile failure
  # surfaces first, and only once oneTBB installs does the MaterialX
  # install produce the config whose X11 requirement then fails the
  # OpenUSD configure. Retry while each failure lets apply_dep_patches
  # newly apply a fix, bounded so a genuinely broken build still
  # terminates. (A single retry was not enough once there were two
  # cold-tree fixes: CI runs #14/#15, 2026-12-21.)
  attempt=1
  while ! build_openusd; do
    rc=0; apply_dep_patches || rc=$?
    if [ "$rc" -eq 2 ] && [ "$attempt" -lt 3 ]; then
      attempt=$((attempt + 1))
      log "retrying OpenUSD build after dependency fixes (attempt $attempt of 3)"
    else
      echo "error: build_usd.py failed (see output above)" >&2
      exit 1
    fi
  done
fi
ls -lh "$INSTALL_DIR/lib/libusd_m.a" "$INSTALL_DIR/lib/libtbb.a"

# ------------------------------------------------------- embedded files
# plugInfo/schema resources are baked in as C arrays (not --embed-file,
# which would pull in a JS env.* import) and written to WASMFS by
# usd_init. Output is a generated header; keep it out of git.
log "generating native/shim/embedded_resources.h"
"$DOTNET" run "$REPO_ROOT/tools/gen_resources.cs" \
  "$INSTALL_DIR" "$REPO_ROOT/native/shim/embedded_resources.h"

# ------------------------------------------------------------- bindings
if [ "${REGENERATE:-0}" = "1" ]; then
  log "regenerating bindings (REGENERATE=1)"
  USD_INC="$INSTALL_DIR/include" \
  TBB_INC="$INSTALL_DIR/include" \
    "$REPO_ROOT/scripts/generate-bindings.sh"
else
  log "using checked-in generated sources (REGENERATE=1 to regenerate)"
fi

# ----------------------------------------------------------------- link
# Flags are exactly those of the baseline build, plus -msimd128
# (added 2026-12-20; the OpenUSD libs get it via the patch's
# compileFlags, the shim here -- the module requires a SIMD-capable
# runtime, which Wasmtime enables by default). The --wrap,mmap/
# munmap/mprotect flags are REQUIRED for the virtual-memory reserve
# cap (SdfPath node pools): without them the memory fix silently
# does nothing and RSS returns to ~710 MB. The generated exports
# (usdgen_*) are kept alive via EMSCRIPTEN_KEEPALIVE in the shim; only
# the hand-written runtime exports are listed here.
# -sMAXIMUM_MEMORY=4294967296 (added 2026-12-22, "Route A") raises
# the linear-memory ceiling from the wasm32 default of 2 GiB to the
# full 4 GiB the 32-bit address space allows, so the binding limit
# becomes "mirrored total + stage working set <= 4 GiB". The C#
# runtime zero-extends guest addresses (see UsdRuntime.MemSpan);
# without that half, addresses at or above 2 GiB break host-side.
# The HostFs backend (Route C) compiles against the WASMFS
# internal headers, which live in the Emscripten source tree next
# to emcc (they are not part of the installed sysroot headers).
EMSCRIPTEN_DIR="$(cd "$(dirname "$(command -v emcc)")" && pwd)"
log "linking $OUT"
time em++ "$REPO_ROOT/native/shim/shim_runtime.cpp" \
          "$REPO_ROOT/native/shim/hostfs_backend.cpp" \
          "$REPO_ROOT/native/shim_generated.cpp" \
  -Oz -std=c++17 -ferror-limit=0 \
  -msimd128 \
  -I "$REPO_ROOT/native/shim" -I "$REPO_ROOT/native" \
  -I "$INSTALL_DIR/include" \
  -I "$EMSCRIPTEN_DIR/system/lib/wasmfs" \
  -fwasm-exceptions -sWASM_LEGACY_EXCEPTIONS=0 -sSUPPORT_LONGJMP=wasm \
  --use-port=zlib \
  -sSTANDALONE_WASM=1 -sWASMFS=1 --no-entry \
  -sALLOW_MEMORY_GROWTH=1 -sMAXIMUM_MEMORY=4294967296 \
  -sSTACK_SIZE=8388608 \
  -sEXPORTED_FUNCTIONS=_usd_module_api_version,_usd_init,_usd_release,_usd_handle_count,_usd_last_error,_usd_fetch_pending,_usd_stage_open_buffer,_usd_stage_open_wasi,_usd_stage_cache_open,_usd_stage_cache_open_wasi,_usd_stage_cache_open_buffer,_usd_sdf_value_type_name_from_token,_usd_sync_data,_usd_mirror_file,_usd_mirror_dir,_malloc,_free,_usd_batch_read,_usd_batch_write,_usd_fast_attr_get_double,_usd_fast_attr_get_float,_usd_fast_attr_get_int32,_usd_fast_attr_get_int64,_usd_fast_attr_get_bool,_usd_fast_attr_set_double,_usd_fast_attr_set_float,_usd_fast_attr_set_int32,_usd_fast_attr_set_int64,_usd_fast_attr_set_bool,_usd_fast_stage_prim_info,_usd_pending_ptr,_usd_pending_size,_usd_pending_clear,_usd_mem_set_reserve_cap \
  -Wl,--wrap,mmap -Wl,--wrap,munmap -Wl,--wrap,mprotect \
  -Wl,--whole-archive "$INSTALL_DIR/lib/libusd_m.a" -Wl,--no-whole-archive \
  "$INSTALL_DIR/lib/libtbb.a" \
  -Wl,--start-group "$INSTALL_DIR"/lib/libMaterialX*.a -Wl,--end-group \
  -o "$OUT"

log "result"
ls -lh "$OUT"
if command -v sha256sum >/dev/null 2>&1; then
  sha256sum "$OUT" | tee "$OUT.sha256"
else
  shasum -a 256 "$OUT" | tee "$OUT.sha256"
fi
echo "generated exports (strings): $(strings "$OUT" | grep -c '^usdgen_' || true)"
echo "baseline for comparison: 15841297 bytes,"
echo "  sha256 306528add40eaabdcf3780134e5157b3d121f60c7be318c718bbb8da6a9b7386"
echo "(a byte-identical rebuild is NOT guaranteed -- paths/timestamps may"
echo " differ; treat size/export-count/demo PASS as the equivalence check)"
