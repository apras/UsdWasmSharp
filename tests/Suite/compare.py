#!/usr/bin/env python3
"""Compare canonical observations: C# (WASM) vs Python pxr oracle.

Numeric comparison uses abs/rel tolerance 1e-6 (float32 rounding in
schema attributes); structure, strings, bools and counts must match
exactly. Exit nonzero on any mismatch.
"""
import argparse
import json
import math
import sys

MISMATCHES = []
LEAVES = 0
SKIPPED = 0

# Known oracle divergence: the usd-core wheel used as the pxr
# oracle ships WITHOUT usdMtlx, so it cannot translate .mtlx
# files. The module (MaterialX support on) does translate them,
# so for the test assets that contain .mtlx content (the chess
# set's materials; the museum's MaterialX exhibit) the oracle
# legitimately sees fewer prims. Whole-stage aggregates of those
# assets (prim counts, type histograms, first-paths order,
# reference counts, attribute aggregates, flatten exports)
# therefore differ by construction and are skipped here;
# per-prim observations of the assets still compare. The
# module's MaterialX behaviour itself is covered by the
# materialx-* areas of the C# suite (MaterialX.cs).
_MTLX_ORACLE_ASSETS = ("usdwg-chess-set", "usd-museum")
_MTLX_ORACLE_AGGREGATES = (
    "primCount", "typeHistogram", "firstPaths", "attrStats",
    "flatten")
MTLX_ORACLE_SKIPS = {
    *(f"assets.{a}.{k}" for a in _MTLX_ORACLE_ASSETS
      for k in _MTLX_ORACLE_AGGREGATES),
    *(f"assets.{a}.compositionCounts.references"
      for a in _MTLX_ORACLE_ASSETS),
}


def compare(path, cs, py):
    global LEAVES, SKIPPED
    if path in MTLX_ORACLE_SKIPS:
        SKIPPED += 1
        return
    if isinstance(cs, bool) or isinstance(py, bool):
        LEAVES += 1
        if cs is not py:
            MISMATCHES.append(f"{path}: cs={cs!r} py={py!r}")
        return
    if isinstance(cs, (int, float)) and isinstance(py, (int, float)):
        LEAVES += 1
        if not math.isclose(float(cs), float(py),
                            rel_tol=1e-6, abs_tol=1e-6):
            MISMATCHES.append(f"{path}: cs={cs!r} py={py!r}")
        return
    if isinstance(cs, dict) and isinstance(py, dict):
        for key in sorted(set(cs) | set(py)):
            if key not in cs:
                MISMATCHES.append(f"{path}.{key}: missing in cs")
            elif key not in py:
                MISMATCHES.append(f"{path}.{key}: missing in py")
            else:
                compare(f"{path}.{key}", cs[key], py[key])
        return
    if isinstance(cs, list) and isinstance(py, list):
        if len(cs) != len(py):
            MISMATCHES.append(
                f"{path}: length cs={len(cs)} py={len(py)}")
            return
        for i, (a, b) in enumerate(zip(cs, py)):
            compare(f"{path}[{i}]", a, b)
        return
    LEAVES += 1
    if cs != py:
        MISMATCHES.append(f"{path}: cs={cs!r} py={py!r}")


def load(path):
    with open(path) as f:
        return json.load(f)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--cs", required=True)
    ap.add_argument("--py", required=True)
    ap.add_argument("--py-verify")
    ap.add_argument("--asset-py")
    args = ap.parse_args()

    cs = load(args.cs)
    py = load(args.py)

    for key in ["existing", "values", "schemas", "sdf", "composition",
                "time", "relationships"]:
        if key not in cs:
            MISMATCHES.append(f"{key}: missing in cs results")
        elif key not in py:
            MISMATCHES.append(f"{key}: missing in py results")
        else:
            compare(key, cs[key], py[key])

    # Round-trip: equivalent authoring on both sides.
    cs_rt, py_rt = cs.get("roundtrip", {}), py.get("roundtrip", {})
    for key in ["authored", "usda", "usdc"]:
        compare(f"roundtrip.{key}", cs_rt.get(key), py_rt.get(key))
    # C# reading Python-authored files vs Python's authored observation.
    compare("roundtrip.pythonAuthoredUsda",
            cs_rt.get("pythonAuthoredUsda"), py_rt.get("authored"))
    compare("roundtrip.pythonAuthoredUsdc",
            cs_rt.get("pythonAuthoredUsdc"), py_rt.get("authored"))
    # C# USDA-string round-trip vs its own authored observation.
    compare("roundtrip.usdaString",
            cs_rt.get("usdaString"), cs_rt.get("authored"))

    if args.py_verify:
        verify = load(args.py_verify)
        authored = verify.get("csharpAuthored", {})
        compare("verify.csharpAuthored.usda",
                authored.get("usda"), cs_rt.get("authored"))
        compare("verify.csharpAuthored.usdc",
                authored.get("usdc"), cs_rt.get("authored"))
        compare("verify.csharpRandom",
                verify.get("csharpRandom"), cs.get("random"))

    if args.asset_py:
        asset_py = load(args.asset_py)
        compare("assets", cs.get("assets"), asset_py)

    print(f"differential leaf comparisons: {LEAVES}")
    if SKIPPED:
        print(f"known oracle divergences skipped: {SKIPPED} "
              "(.mtlx-bearing asset aggregates; pxr wheel has "
              "no usdMtlx - see MTLX_ORACLE_SKIPS)")
    if MISMATCHES:
        print(f"MISMATCHES: {len(MISMATCHES)}")
        for m in MISMATCHES[:100]:
            print("  " + m)
        if len(MISMATCHES) > 100:
            print(f"  ... and {len(MISMATCHES) - 100} more")
        return 1
    print("differential: ALL MATCH")
    return 0


if __name__ == "__main__":
    sys.exit(main())
