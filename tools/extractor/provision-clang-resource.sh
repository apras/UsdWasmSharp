#!/bin/bash
# Provision the clang builtin (resource-dir) headers for UsdExtractor.
# The NuGet libclang runtime ships no builtin headers; without them the
# parse reports 8 "definition of builtin function" errors from GCC's
# intrinsic headers. Downloads the distro libclang-common dev package
# and extracts it locally (no sudo, no system install).
# Verified: LLVM 21 headers + LLVM 23 libclang -> 0 diagnostics.
set -euo pipefail
cd "$(dirname "$0")"
if [ -d clang-resource/usr/lib/llvm-21/lib/clang/21/include ]; then
  echo "clang-resource already provisioned"
  exit 0
fi
tmp="$(mktemp -d)"
cd "$tmp"
apt-get download libclang-common-21-dev
dpkg-deb -x libclang-common-21-dev_*.deb extracted
dest="$(dirname "$0")/clang-resource"
mkdir -p "$dest"
cp -r extracted/usr "$dest/"
echo "provisioned: $dest/usr/lib/llvm-21/lib/clang/21"
