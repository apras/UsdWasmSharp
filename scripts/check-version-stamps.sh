#!/bin/bash
# check-version-stamps.sh — verify that every version/size "stamp"
# recorded in the repo agrees with its source of truth.
#
# The full stamp set is listed in docs/RELEASING.md ("Version stamp
# set"). When you bump a version or rebuild a module, update the
# whole set, then run this script. Exit 0 = all stamps agree;
# exit 1 = at least one mismatch (each mismatch is printed).
#
# Sources of truth:
#   Wasmtime version : src/UsdWasmSharp/UsdWasmSharp.csproj
#                      (Wasmtime PackageReference)
#   Library version  : same csproj, <Version>
#   Target frameworks: same csproj, <TargetFrameworks>
#   Module size/hash : native/usd_fullapi.wasm and
#                      native/usd_imaging.wasm themselves (plus the
#                      committed *.wasm.sha256 files). Size checks
#                      are skipped when a module file is absent
#                      (fresh clone), and brotli checks are skipped
#                      when neither python3-brotli nor the brotli
#                      CLI is available.
#
# NOT stamps (excluded on purpose): dated build records in
# BUILDING.md (baseline / SIMD build entries with their own hashes),
# the 0.1.0 example figures in docs/RELEASING.md's release steps,
# and samples-godot/README.md's historical note that Wasmtime
# 50.0.1 aborted on Android (a fact about that version, not a pin).
set -uo pipefail
cd "$(dirname "$0")/.."

FAIL=0
mismatch() { echo "MISMATCH: $*"; FAIL=1; }
ok() { echo "ok: $*"; }

CORE_PROJ="src/UsdWasmSharp/UsdWasmSharp.csproj"
IMAGING_PROJ="src/UsdWasmSharp.Imaging/UsdWasmSharp.Imaging.csproj"

WASMTIME_VER="$(grep -oP 'PackageReference Include="Wasmtime" Version="\K[^"]+' "$CORE_PROJ" | head -1)"
LIB_VER="$(grep -oP '<Version>\K[^<]+' "$CORE_PROJ" | head -1)"
TFMS="$(grep -oP '<TargetFrameworks>\K[^<]+' "$CORE_PROJ" | head -1)"
# net8.0;net10.0 -> "8.0 / 10.0"
DOTNET_FMT="$(echo "$TFMS" | sed 's/net//g; s/;/ \/ /g')"

if [ -z "$WASMTIME_VER" ] || [ -z "$LIB_VER" ] || [ -z "$TFMS" ]; then
  echo "FATAL: could not parse $CORE_PROJ" >&2
  exit 2
fi
echo "sources of truth: Wasmtime $WASMTIME_VER, library $LIB_VER, .NET $DOTNET_FMT"

# --- Wasmtime pin: the second csproj and CI must agree -------------
IMG_VER="$(grep -oP 'PackageReference Include="Wasmtime" Version="\K[^"]+' "$IMAGING_PROJ" | head -1)"
[ "$IMG_VER" = "$WASMTIME_VER" ] \
  && ok "Imaging csproj Wasmtime == $WASMTIME_VER" \
  || mismatch "$IMAGING_PROJ pins Wasmtime $IMG_VER, core pins $WASMTIME_VER"

CI_VER="$(grep -oP 'WASMTIME_VERSION:\s*"\K[^"]+' .github/workflows/ci.yml | head -1)"
[ "$CI_VER" = "$WASMTIME_VER" ] \
  && ok "ci.yml WASMTIME_VERSION == $WASMTIME_VER" \
  || mismatch ".github/workflows/ci.yml WASMTIME_VERSION is $CI_VER, expected $WASMTIME_VER"

# --- Wasmtime version as written in prose/docs ----------------------
# The first version number following the word "Wasmtime" (within 40
# chars) on any line must be the pinned one. (Proximity matters: a
# line may also carry the OpenUSD version.) Lines about the
# standalone Wasmtime CLI (a separate spike tool, not the NuGet pin)
# are excluded.
for f in README.md BUILDING.md docs/RELEASING.md docs/third-party-inventory.md .github/workflows/ci.yml; do
  found="$(grep -i 'wasmtime' "$f" | grep -v 'CLI' | grep -oiP 'wasmtime[^0-9]{0,40}?\K[0-9]+\.[0-9]+\.[0-9]+' | sort -u)"
  for v in $found; do
    [ "$v" = "$WASMTIME_VER" ] \
      || mismatch "$f mentions Wasmtime $v (pinned: $WASMTIME_VER)"
  done
done
ok "prose Wasmtime mentions checked"

# The RELEASING correspondence row does not name Wasmtime on the row
# itself (it is in the header), so check its cell directly.
grep "^| $LIB_VER |" docs/RELEASING.md | grep -q "$WASMTIME_VER" \
  && ok "RELEASING correspondence row lists Wasmtime $WASMTIME_VER" \
  || mismatch "docs/RELEASING.md correspondence row lacks Wasmtime $WASMTIME_VER"

# NOTICE keeps the version on the line after "Wasmtime NuGet".
NOTICE_VER="$(grep -A1 'Wasmtime NuGet' NOTICE | grep -oE '[0-9]+\.[0-9]+\.[0-9]+' | head -1)"
[ "$NOTICE_VER" = "$WASMTIME_VER" ] \
  && ok "NOTICE Wasmtime == $WASMTIME_VER" \
  || mismatch "NOTICE says Wasmtime $NOTICE_VER, expected $WASMTIME_VER"

# --- Library version: fetch-script defaults and tables --------------
for f in scripts/fetch-module.sh scripts/fetch-module.ps1 \
         scripts/fetch-imaging-module.sh scripts/fetch-imaging-module.ps1; do
  grep -q "v$LIB_VER" "$f" \
    && ok "$f defaults to v$LIB_VER" \
    || mismatch "$f does not default to v$LIB_VER"
done
grep -q "| UsdWasmSharp | $LIB_VER" README.md \
  && ok "README version table == $LIB_VER" \
  || mismatch "README version table does not list UsdWasmSharp $LIB_VER"
grep -q "^| $LIB_VER |" docs/RELEASING.md \
  && ok "RELEASING correspondence row == $LIB_VER" \
  || mismatch "docs/RELEASING.md has no correspondence row for $LIB_VER"

# --- .NET frameworks: RELEASING row must mirror the csproj ----------
grep "^| $LIB_VER |" docs/RELEASING.md | grep -q "$DOTNET_FMT" \
  && ok "RELEASING .NET column == $DOTNET_FMT" \
  || mismatch "docs/RELEASING.md correspondence row lacks .NET $DOTNET_FMT"

# --- Module sizes / hashes ------------------------------------------
strip_commas() { tr -d ',' < "$1"; }

check_module() {
  # $1 = wasm path, $2 = display name
  local wasm="$1" name="$2"
  if [ ! -f "$wasm" ]; then
    echo "skip: $wasm not present (size/hash checks for $name skipped)"
    return
  fi
  local size hash recorded
  size="$(stat -c%s "$wasm")"
  hash="$(sha256sum "$wasm" | cut -d' ' -f1)"
  recorded="$(cut -d' ' -f1 "$wasm.sha256")"
  [ "$hash" = "$recorded" ] \
    && ok "$name sha256 matches $wasm.sha256" \
    || mismatch "$name sha256 is $hash, $wasm.sha256 records $recorded"

  strip_commas README.md | grep -qF "$size bytes" \
    && ok "README lists $name size $size" \
    || mismatch "README does not list $name size $size bytes"
  if [ "$name" = "imaging module" ]; then
    strip_commas BUILDING.md | grep -qF "$size bytes" \
      && ok "BUILDING lists imaging size $size" \
      || mismatch "BUILDING does not list imaging size $size bytes"
  fi

  # Brotli-11 size, when a brotli implementation is available.
  local br=""
  if command -v brotli >/dev/null 2>&1; then
    br="$(brotli -q 11 -c "$wasm" | wc -c)"
  elif python3 -c 'import brotli' >/dev/null 2>&1; then
    br="$(python3 -c 'import brotli,sys; sys.stdout.write(str(len(brotli.compress(open(sys.argv[1],"rb").read(), quality=11))))' "$wasm")"
  fi
  if [ -n "$br" ]; then
    if [ "$name" = "imaging module" ]; then
      strip_commas README.md | grep -qF "$br bytes" \
        && ok "README lists imaging brotli $br" \
        || mismatch "README does not list imaging brotli size $br bytes"
      strip_commas BUILDING.md | grep -qF "$br bytes" \
        && ok "BUILDING lists imaging brotli $br" \
        || mismatch "BUILDING does not list imaging brotli size $br bytes"
    fi
  else
    echo "skip: no brotli CLI / python3-brotli (brotli size checks skipped)"
  fi
}

check_module native/usd_fullapi.wasm "core module"
check_module native/usd_imaging.wasm "imaging module"

if [ "$FAIL" -ne 0 ]; then
  echo "version stamp check FAILED — see docs/RELEASING.md \"Version stamp set\""
  exit 1
fi
echo "all version stamps agree"
