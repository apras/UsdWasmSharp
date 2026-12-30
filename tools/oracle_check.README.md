# Traits oracle regression check

Standing regression check for `gen_fullapi.py`'s traits judgements
(abstract / default_ctor / copyable / movable).

> **Status (2026-12-30): retired as a runnable gate.** The generator
> is C# now (`tools/gen_fullapi.cs`); this check works by importing
> and source-patching the Python generator, so with `gen_fullapi.py`
> deleted it exits with "gen_fullapi.py not found" and cannot run
> end-to-end. It is kept in the tree as reference for its comparison
> logic (the allowlist / compare-traits helpers are still unit-tested
> in `tools/tests/test_oracle_check.py`). `scripts/generate-bindings.sh`
> no longer invokes it.

Background: ORACLE-SWEEP.md
found one real misjudgement (UsdStage copyable) that was masked by its
RefPtr storage; this check re-verifies the judgements across OpenUSD
version bumps and generator changes.

## What it does

1. Extracts the generator's traits for all target classes (same discovery
   and `finalize_traits` as `main()`).
2. Builds a g++ oracle TU over the generator's umbrella headers and
   evaluates `std::is_abstract_v` / `is_default_constructible_v` /
   `is_copy_constructible_v` / `is_move_constructible_v` per class.
3. Compares. Only allowlisted difference: `movable` generator=False /
   oracle=True (definition difference — `is_move_constructible` includes
   the copy-ctor fallback; the generator's `movable` is unused by the
   emitters). Any other mismatch fails.
4. With `--regen-check <dir>`: regenerates with ALL traits replaced by
   oracle values and requires Generated.cs / shim_generated.cpp /
   coverage.json to be byte-identical to `<dir>` — proving remaining
   mismatches have zero effect on generated output.

## Run

```bash
./run_oracle_check.sh                      # sweep
./run_oracle_check.sh --regen-check ../generated   # + byte-identity
```

Env: see the header of `run_oracle_check.sh` (USD_INC / TBB_INC /
CLANG_INC / GEN_PYTHON). Runtime is dominated by the TU parse and the
g++ oracle build (order of a minute).

In the publish repo this lives in `tools/` and is invoked from
`scripts/generate-bindings.sh` on every regeneration.
