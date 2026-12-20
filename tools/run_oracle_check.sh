#!/bin/bash
# Run the traits oracle regression check (oracle_check.py).
#
# Env (defaults match the maintainer PC layout; override as needed):
#   GEN_PYTHON  python with clang bindings + pxr (generator requirement)
#   USD_INC     OpenUSD headers of the WASM install
#   TBB_INC     oneTBB headers (same tree as USD_INC for build_usd.py)
#   CLANG_INC   builtin headers matching the libclang in use. NOTE: with
#               libclang 18 bindings, use the gcc builtin include dir
#               (e.g. /usr/lib/gcc/x86_64-linux-gnu/13/include); a newer
#               clang resource dir degrades the parse and changes counts.
# Extra args are passed to oracle_check.py, e.g.:
#   ./run_oracle_check.sh --regen-check ../generated
set -u
cd "$(dirname "$0")"
export USD_INC="${USD_INC:-$HOME/usd-wasm-spike/install/include}"
export TBB_INC="${TBB_INC:-$USD_INC}"
export CLANG_INC="${CLANG_INC:-/usr/lib/gcc/x86_64-linux-gnu/13/include}"
GEN_PYTHON="${GEN_PYTHON:-$HOME/usd-facade/.venv/bin/python}"
export PYTHONPATH="$HOME/.local/lib/python3.14/site-packages${PYTHONPATH:+:$PYTHONPATH}"
exec "$GEN_PYTHON" oracle_check.py "$@"
