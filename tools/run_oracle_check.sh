#!/bin/bash
# Run the traits oracle regression check (oracle_check.cs).
#
# Env (defaults match scripts/generate-bindings.sh):
#   USD_INC     OpenUSD headers (default <repo>/.deps/openusd-install/include)
#   TBB_INC     oneTBB headers (default: same as USD_INC)
# Extra args are passed to oracle_check.cs, e.g.:
#   ./run_oracle_check.sh --regen-check ../generated
set -euo pipefail
cd "$(dirname "$0")"
REPO_ROOT="$(cd .. && pwd)"
export USD_INC="${USD_INC:-$REPO_ROOT/.deps/openusd-install/include}"
export TBB_INC="${TBB_INC:-$USD_INC}"
# The file-based check needs the .NET 10 SDK; a bare `dotnet` on PATH
# may be an older SDK (e.g. a distro .NET 8), so prefer the per-user
# install when present (same resolution as generate-bindings.sh).
if [ -x "$HOME/.dotnet/dotnet" ]; then
  DOTNET="$HOME/.dotnet/dotnet"
elif command -v dotnet >/dev/null 2>&1; then
  DOTNET=dotnet
else
  echo "error: dotnet (.NET 10 SDK) not found" >&2
  exit 1
fi
exec "$DOTNET" run "$REPO_ROOT/tools/oracle_check.cs" "$@"
