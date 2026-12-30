# Traits oracle regression check

Standing regression check for `gen_fullapi.cs`'s traits judgements
(abstract / default_ctor / copyable / movable).

Background: ORACLE-SWEEP.md
found one real misjudgement (UsdStage copyable) that was masked by its
RefPtr storage; this check re-verifies the judgements across OpenUSD
version bumps and generator changes.

## What it does

1. Runs a temp patched copy of the generator that dumps the traits it
   stored for every target class (post-`FinalizeTraits`, exactly as
   `GenFullApi.Run` stores them in `Gen.Traits`).
2. Builds a g++ oracle TU over the generator's umbrella headers and
   evaluates `std::is_abstract_v` / `is_default_constructible_v` /
   `is_copy_constructible_v` / `is_move_constructible_v` per class.
3. Compares. Only allowlisted difference: `movable` generator=False /
   oracle=True (definition difference — `is_move_constructible`
   includes the copy-ctor fallback; the generator's `movable` is
   unused by the emitters). Any other mismatch fails.
4. With `--regen-check <dir>`: regenerates with ALL traits replaced by
   oracle values (a second patched temp copy, driven by
   `ORACLE_TRAITS_JSON`) and requires Generated.cs /
   shim_generated.cpp / coverage.json to be byte-identical to `<dir>`
   — proving remaining mismatches have zero effect on generated
   output.

The generator itself is never modified: both patches apply to temp
copies of `gen_fullapi.cs`, anchored on the traits-storage statement
in `GenFullApi.Run` (the check fails loudly if that line changes).
No Python and no pxr are involved; the parse front-end is the
generator's own ClangSharp extractor. The comparison helpers are
unit-tested in `tools/GenTests` (OracleCheckTests).

## Run

```bash
./run_oracle_check.sh                      # sweep
./run_oracle_check.sh --regen-check ../generated   # + byte-identity
```

Env: USD_INC / TBB_INC (defaults as in scripts/generate-bindings.sh:
the repo's `.deps` OpenUSD install). Runtime is dominated by the
extractor parse and the g++ oracle build (order of a minute).

In the publish repo this lives in `tools/` and is invoked from
`scripts/generate-bindings.sh` on every regeneration, as a gate
before the fresh output is distributed into the repo layout.
