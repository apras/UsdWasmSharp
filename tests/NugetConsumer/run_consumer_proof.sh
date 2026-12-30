#!/usr/bin/env bash
# NuGet consumer proof: pack both packages into a local feed, then
# build and run tests/NugetConsumer against that feed ONLY for the
# UsdWasmSharp packages (package source mapping; nuget.org may serve
# dependencies such as Wasmtime). The consumer tests call
# Usd.Initialize() / ImagingRuntime.Initialize() with no paths and
# read a real scene (tests/Verification/data/test.usdc).
#
# Usage: bash tests/NugetConsumer/run_consumer_proof.sh
# Requires: dotnet, python3-brotli or the brotli CLI (via pack script).
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
FEED="$WORK/feed"
DOTNET="${DOTNET:-dotnet}"

bash "$REPO_ROOT/scripts/pack-nuget.sh" "$FEED"

mkdir -p "$WORK/consumer"
cp "$REPO_ROOT/tests/NugetConsumer/ConsumerTests.cs" \
   "$REPO_ROOT/tests/NugetConsumer/NugetConsumer.csproj" "$WORK/consumer/"
cat > "$WORK/consumer/nuget.config" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="$FEED" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local">
      <package pattern="UsdWasmSharp" />
      <package pattern="UsdWasmSharp.Imaging" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
EOF

cd "$WORK/consumer"
USDWASM_CONSUMER_SCENE="$REPO_ROOT/tests/Verification/data/test.usdc" \
  "$DOTNET" test -c Release --nologo
echo "run_consumer_proof: OK"
