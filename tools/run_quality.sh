#!/usr/bin/env bash
# Quality gates for the generator toolchain (tools/*.py).
#
# Runs, in order:
#   1. ruff     style, import order, Google-convention docstrings and
#               the mccabe ceiling from tools/pyproject.toml
#   2. mypy     every def fully typed (settings in pyproject.toml)
#   3. xenon    cyclomatic-complexity ratchet (radon): no block worse
#               than grade E (CC 40; current worst is 35), average
#               grade B or better, modules grade C or better
#   4. complexipy  cognitive-complexity ratchet: no function above 54
#               (the current worst, _classify_template)
#   5. pytest   the unit tests in tools/tests/ (pure logic only; they
#               need the clang/libclang Python packages but no OpenUSD
#               build)
#
# The thresholds are a ratchet: they freeze the post-cleanup state as
# the ceiling. Loosening one is a deliberate change, reviewed like a
# behaviour change. Tools are taken from PATH when present and fetched
# with uvx otherwise; pytest needs clang + libclang importable (the
# uvx fallback adds them).
set -euo pipefail
cd "$(dirname "$0")"

FILES=(gen_fullapi.py gen_model.py oracle_check.py gen_resources.py
       gen_test_data.py generate-imaging-models.py)

run() {
    local tool=$1
    shift
    if command -v "$tool" >/dev/null 2>&1; then
        "$tool" "$@"
    else
        uvx "$tool" "$@"
    fi
}

echo "== ruff =="
run ruff check "${FILES[@]}" tests

echo "== mypy =="
run mypy "${FILES[@]}"

echo "== xenon (cyclomatic complexity ratchet) =="
run xenon --max-absolute E --max-average B --max-modules C "${FILES[@]}"

echo "== complexipy (cognitive complexity ratchet) =="
run complexipy --max-complexity-allowed 54 "${FILES[@]}"

echo "== pytest =="
if command -v pytest >/dev/null 2>&1; then
    pytest tests -q
else
    uvx --with clang --with libclang --with pytest pytest tests -q
fi

echo "ALL QUALITY GATES PASSED"
