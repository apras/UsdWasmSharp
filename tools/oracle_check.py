#!/usr/bin/env python3
"""Traits oracle regression check for gen_fullapi.py.

Standing regression check (see ORACLE-SWEEP.md / PARSER-MIGRATION.md).
For every generated target class it compares the generator's traits
judgements (abstract / default_ctor / copyable / movable, after
finalize_traits, exactly as main() stores them) against a g++ oracle:
a generated TU that evaluates std::is_copy_constructible_v /
is_move_constructible_v / is_abstract_v / is_default_constructible_v
over the generator's own umbrella header set.

Allowlist (documented, intentional):
  * movable, generator=False / oracle=True: DEFINITION DIFFERENCE.
    std::is_move_constructible_v is also true when only a copy ctor can
    accept an rvalue; the generator's "movable" means a usable move ctor
    is declared. "movable" is not consumed anywhere by the emitters
    (verified in ORACLE-SWEEP.md), so this direction is harmless.
    The opposite direction (generator=True / oracle=False) FAILS.
Every other mismatch fails the check (exit 1).

Modes:
  (default)        traits sweep only.
  --regen-check D  additionally: regenerate with traits replaced by the
                   oracle values for ALL classes (patched copy of the
                   generator in a temp dir) and require Generated.cs /
                   shim_generated.cpp / coverage.json to be byte-identical
                   to directory D. This proves today's mismatches have
                   zero effect on the generated output.

Env (same as the generator): USD_INC, TBB_INC, CLANG_INC must be set.
Run with a Python that has the clang bindings AND pxr (the generator's
own requirement). The libclang native library is auto-located from the
pip `clang` package when present, and unknown cursor kinds from newer
libclang versions are tolerated (mapped to UNEXPOSED_DECL), matching
how the generator itself is run in practice.
"""
from __future__ import annotations

import argparse
import contextlib
import glob
import importlib.util
import json
import os
import subprocess
import sys
import tempfile
from types import ModuleType
from typing import Any

TRAITS = ["abstract", "default_ctor", "copyable", "movable"]

TraitRow = dict[str, bool]


def setup_libclang() -> None:
    """Point the clang bindings at the pip libclang, tolerating new kinds."""
    import clang.cindex as ci
    so = glob.glob(os.path.expanduser(
        "~/.local/lib/python*/site-packages/clang/native/libclang.so"))
    if so:
        with contextlib.suppress(Exception):
            ci.Config.set_library_file(so[0])
    orig = ci.CursorKind.from_id

    def safe(i: int) -> Any:
        try:
            return orig(i)
        except ValueError:
            return ci.CursorKind.UNEXPOSED_DECL
    ci.CursorKind.from_id = staticmethod(safe)


def find_gen_dir(cli_value: str | None) -> str:
    """Locate the directory containing gen_fullapi.py.

    Args:
        cli_value: Explicit --gen-dir value, or None to search the
            usual locations relative to this file.

    Returns:
        Absolute path of the generator directory.
    """
    if cli_value:
        return cli_value
    here = os.path.dirname(os.path.abspath(__file__))
    for cand in (here, os.path.join(here, ".."), os.path.join(here, "..", "tools")):
        if os.path.exists(os.path.join(cand, "gen_fullapi.py")):
            return os.path.abspath(cand)
    sys.exit("gen_fullapi.py not found; pass --gen-dir")


def load_gen(gen_dir: str) -> ModuleType:
    """Import gen_fullapi.py from gen_dir as a module.

    Args:
        gen_dir: Directory containing gen_fullapi.py.

    Returns:
        The loaded generator module.
    """
    spec = importlib.util.spec_from_file_location(
        "gen_fullapi", os.path.join(gen_dir, "gen_fullapi.py"))
    assert spec is not None and spec.loader is not None
    gen = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(gen)
    return gen


def _traits_via_clangsharp(gen: ModuleType, not_found: list[str],
                           tmp: str, umbrella: str) -> tuple[dict, dict]:
    """Extract generator traits through the ClangSharp model front-end."""
    assert gen.__file__ is not None
    sys.path.insert(0, os.path.dirname(os.path.abspath(gen.__file__)))
    import gen_model
    args = [a for a in gen.clang_args()
            if a != f"-I{gen.CLANG_INC}"]
    model_path = gen_model.run_extractor(
        umbrella, sorted(gen.TARGETS), args, tmp)
    class_defs = gen_model.load_class_defs(model_path, set(gen.TARGETS))
    rows: dict[str, TraitRow | None] = {}
    for cls in sorted(gen.TARGETS):
        cur = class_defs.get(cls)
        if cur is None:
            rows[cls] = None
            continue
        t = gen.finalize_traits(cur.traits)
        rows[cls] = {k: bool(t[k]) for k in TRAITS}
    with open(model_path, encoding="utf-8") as f:
        diags = json.load(f)["diagnostics"]
    return rows, {"targets": len(gen.TARGETS), "not_found": not_found,
                  "defs": len(class_defs), "diagnostics": diags,
                  "umbrella_dir": tmp}


def _traits_via_cindex(gen: ModuleType, not_found: list[str],
                       tmp: str, umbrella: str) -> tuple[dict, dict]:
    """Extract generator traits through the legacy libclang front-end."""
    from clang.cindex import Index, TranslationUnit
    tu = Index.create().parse(
        umbrella, args=gen.clang_args(),
        options=TranslationUnit.PARSE_SKIP_FUNCTION_BODIES)
    diags = [str(d) for d in tu.diagnostics]
    class_defs = gen.collect_class_defs(tu, set(gen.TARGETS))
    rows: dict[str, TraitRow | None] = {}
    for cls in sorted(gen.TARGETS):
        cur = class_defs.get(cls)
        if cur is None:
            rows[cls] = None
            continue
        t = gen.finalize_traits(gen.class_traits(cur))
        rows[cls] = {k: bool(t[k]) for k in TRAITS}
    return rows, {"targets": len(gen.TARGETS), "not_found": not_found,
                  "defs": len(class_defs), "diagnostics": diags,
                  "umbrella_dir": tmp}


def extract_gen_traits(gen: ModuleType) -> tuple[dict, dict]:
    """Replicate main()'s discovery + traits storage (finalize applied).

    Args:
        gen: The loaded generator module.

    Returns:
        (rows, meta): rows maps class name to its traits dict (or None
        when no definition was found); meta carries counts and the
        umbrella directory for the oracle build.
    """
    header_index = gen.build_header_index()
    targets, not_found = gen.discover_targets(header_index)
    gen.TARGETS.update(targets)
    gen.determine_storage()
    tmp = tempfile.mkdtemp(prefix="oracle-umbrella-")
    umbrella = os.path.join(tmp, "umbrella.h")
    headers = sorted({h for h, _m, _p in gen.TARGETS.values()})
    with open(umbrella, "w", encoding="utf-8") as f:
        f.write("".join(f'#include "{os.path.relpath(h, gen.USD_INC)}"\n'
                        for h in headers))
    if os.environ.get("GEN_FRONTEND") == "clangsharp":
        # New front-end: traits come from the ClangSharp model.
        return _traits_via_clangsharp(gen, not_found, tmp, umbrella)
    return _traits_via_cindex(gen, not_found, tmp, umbrella)


def build_oracle(classes: list[str], umbrella_dir: str) -> dict[str, TraitRow]:
    """Build and run the g++ type-traits oracle over the umbrella header.

    Args:
        classes: Class names to evaluate (as pxr::<name>).
        umbrella_dir: Directory containing umbrella.h.

    Returns:
        Mapping of class name to its oracle traits row.
    """
    lines = [
        '#include "umbrella.h"',
        "#include <cstdio>",
        "#include <type_traits>",
        "template <typename T> static void row(const char* name) {",
        '    std::printf("%s %d %d %d %d\\n", name,',
        "        (int)std::is_abstract_v<T>,",
        "        (int)std::is_default_constructible_v<T>,",
        "        (int)std::is_copy_constructible_v<T>,",
        "        (int)std::is_move_constructible_v<T>);",
        "}",
        "int main() {",
    ]
    for cls in classes:
        lines.append(f'    row<pxr::{cls}>("{cls}");')
    lines.append("    return 0;")
    lines.append("}")
    src = os.path.join(umbrella_dir, "oracle.cpp")
    with open(src, "w", encoding="utf-8") as f:
        f.write("\n".join(lines) + "\n")
    exe = os.path.join(umbrella_dir, "oracle")
    cmd = ["g++", "-std=c++17", "-O0", "-w",
           "-ffunction-sections", "-fdata-sections",
           "-I", umbrella_dir,
           "-I", os.environ["USD_INC"], "-I", os.environ["TBB_INC"],
           src, "-Wl,--gc-sections", "-o", exe]
    r = subprocess.run(cmd, capture_output=True, text=True, check=False)
    if r.returncode != 0:
        sys.exit(f"oracle build failed:\n{r.stderr[-4000:]}")
    out = subprocess.run([exe], capture_output=True, text=True,
                         check=False).stdout
    oracle = {}
    for line in out.splitlines():
        p = line.split()
        oracle[p[0]] = dict(zip(TRAITS, [bool(int(x)) for x in p[1:]]))
    return oracle


def allowlisted(cls: str, trait: str, gen_v: bool, ora_v: bool) -> str | None:
    """Return the allowlist reason for a mismatch, or None if it fails.

    Args:
        cls: Class name (unused; part of the report context).
        trait: The mismatching trait name.
        gen_v: Generator's value.
        ora_v: Oracle's value.

    Returns:
        The documented reason when the mismatch is the known movable
        definition difference, else None.
    """
    if trait == "movable" and gen_v is False and ora_v is True:
        return ("movable definition difference (is_move_constructible "
                "includes copy-ctor fallback; generator movable is unused)")
    return None


BOOTSTRAP = r'''
import glob, os, runpy, sys
sys.path.insert(0, os.environ["GEN_DIR"])
sys.path.insert(0, os.path.expanduser("~/.local/lib/python3.14/site-packages"))
import clang.cindex as ci
_so = glob.glob(os.path.expanduser("~/.local/lib/python*/site-packages/clang/native/libclang.so"))
if _so:
    try: ci.Config.set_library_file(_so[0])
    except Exception: pass
_orig = ci.CursorKind.from_id
def _safe(i):
    try: return _orig(i)
    except ValueError: return ci.CursorKind.UNEXPOSED_DECL
ci.CursorKind.from_id = staticmethod(_safe)
sys.argv = ["gen_fullapi.py"]
runpy.run_path(sys.argv[1] if False else os.environ["GEN_COPY"], run_name="__main__")
'''


def regen_check(gen_dir: str, oracle: dict[str, TraitRow],
                ref_dir: str) -> tuple[bool, str]:
    """Regenerate with oracle traits substituted; require byte identity.

    Patches a copy of the generator so main() stores the oracle traits
    (see the marker lines below — they must match gen_fullapi.py
    verbatim), runs it through BOOTSTRAP, and compares the three
    generated files against ref_dir.

    Args:
        gen_dir: Directory containing the real gen_fullapi.py.
        oracle: Oracle traits per class.
        ref_dir: Directory with the reference generated files.

    Returns:
        (ok, detail): ok when every compared file is byte-identical.
    """
    with open(os.path.join(gen_dir, "gen_fullapi.py"), encoding="utf-8") as f:
        src = f.read()
    marker = "TRAITS[_cls] = finalize_traits(class_traits(_cur))"
    if marker not in src:
        # Pre-finalize generators stored traits directly.
        marker = "TRAITS[_cls] = class_traits(_cur)"
    assert marker in src, "traits storage line not found in generator"
    override = (
        marker + "\n"
        "        _ov = _ORACLE_OVERRIDE.get(_cls)\n"
        "        if _ov:\n"
        "            TRAITS[_cls] = {k: _ov[k] for k in "
        "('abstract', 'default_ctor', 'copyable', 'movable')}")
    src = src.replace(marker, override, 1)
    inject = (
        "\nimport json as _ojson\n"
        "_ORACLE_OVERRIDE = _ojson.load(open(os.environ['ORACLE_TRAITS_JSON']))"
        " if os.environ.get('ORACLE_TRAITS_JSON') else {}\n")
    src = src.replace("\nTARGETS = {}", inject + "\nTARGETS = {}", 1)
    tmp = tempfile.mkdtemp(prefix="oracle-regen-")
    copy_path = os.path.join(tmp, "gen_fullapi.py")
    with open(copy_path, "w", encoding="utf-8") as f:
        f.write(src)
    traits_json = os.path.join(tmp, "oracle_traits.json")
    with open(traits_json, "w", encoding="utf-8") as f:
        json.dump(oracle, f)
    out_dir = os.path.join(tmp, "out")
    boot = os.path.join(tmp, "bootstrap.py")
    with open(boot, "w", encoding="utf-8") as f:
        f.write(BOOTSTRAP)
    # The substituted run uses the SAME front-end as the reference
    # generation (front-end differences, e.g. implicit-ctor visibility,
    # are not traits differences). GEN_DIR on sys.path lets the copy
    # import the real gen_model; the trait override is applied after
    # traits are stored, in main().
    env = dict(os.environ, OUT_DIR=out_dir, ORACLE_TRAITS_JSON=traits_json,
               GEN_COPY=copy_path, GEN_DIR=gen_dir)
    r = subprocess.run([sys.executable, boot], env=env,
                       capture_output=True, text=True, check=False)
    if r.returncode != 0:
        print(r.stdout[-2000:])
        print(r.stderr[-4000:])
        return False, "oracle-substituted regeneration failed to run"
    ok = True
    details = []
    for name in ("Generated.cs", "shim_generated.cpp", "coverage.json"):
        with open(os.path.join(out_dir, name), "rb") as f:
            a = f.read()
        with open(os.path.join(ref_dir, name), "rb") as f:
            b = f.read()
        same = a == b
        ok = ok and same
        details.append(f"{name}: {'IDENTICAL' if same else 'DIFFERS'}")
    return ok, "; ".join(details)


def compare_traits(rows: dict, oracle: dict[str, TraitRow],
                   classes: list[str]) -> tuple[list[dict[str, Any]],
                                                list[dict[str, Any]]]:
    """Split generator/oracle mismatches into failures and allowlisted.

    Args:
        rows: Generator traits per class (None rows already filtered).
        oracle: Oracle traits per class.
        classes: Class names to compare.

    Returns:
        (failures, allowed): report entry dicts; allowed entries carry
        the allowlist reason.
    """
    failures: list[dict[str, Any]] = []
    allowed: list[dict[str, Any]] = []
    for cls in classes:
        for t in TRAITS:
            if rows[cls][t] != oracle[cls][t]:
                reason = allowlisted(cls, t, rows[cls][t], oracle[cls][t])
                entry = {"class": cls, "trait": t,
                         "generator": rows[cls][t], "oracle": oracle[cls][t]}
                (allowed if reason else failures).append(
                    dict(entry, reason=reason) if reason else entry)
    return failures, allowed


def print_report(meta: dict, failures: list[dict[str, Any]],
                 allowed: list[dict[str, Any]]) -> None:
    """Print the sweep summary and the mismatch lists.

    Args:
        meta: Counts from extract_gen_traits().
        failures: Failing mismatch entries.
        allowed: Allowlisted mismatch entries.
    """
    print(f"targets {meta['targets']}, defs {meta['defs']}, "
          f"TU diagnostics {len(meta['diagnostics'])}")
    print(f"mismatches: {len(failures)} failing, {len(allowed)} allowlisted")
    for e in failures:
        print("  FAIL", e)
    for e in allowed[:5]:
        print("  allow", e["class"], e["trait"], "-", e["reason"])
    if len(allowed) > 5:
        print(f"  allow ... and {len(allowed) - 5} more (same rule)")


def main() -> int:
    """Run the traits sweep (and optionally the regen check).

    Returns:
        Process exit code: 0 when the check passes, 1 on failure.
    """
    ap = argparse.ArgumentParser()
    ap.add_argument("--gen-dir", default=None)
    ap.add_argument("--regen-check", default=None, metavar="REF_DIR")
    ap.add_argument("--report", default=None, metavar="JSON")
    args = ap.parse_args()
    for var in ("USD_INC", "TBB_INC", "CLANG_INC"):
        if not os.environ.get(var):
            sys.exit(f"set {var} (same env as the generator)")
    setup_libclang()
    gen_dir = find_gen_dir(args.gen_dir)
    gen = load_gen(gen_dir)
    rows, meta = extract_gen_traits(gen)
    classes = sorted(c for c, v in rows.items() if v is not None)
    oracle = build_oracle(classes, meta["umbrella_dir"])
    failures, allowed = compare_traits(rows, oracle, classes)
    print_report(meta, failures, allowed)
    ok = not failures
    if args.regen_check:
        rok, detail = regen_check(gen_dir, oracle, args.regen_check)
        print("regen-check:", detail)
        ok = ok and rok
    if args.report:
        with open(args.report, "w", encoding="utf-8") as f:
            json.dump({"failures": failures, "allowlisted": allowed,
                       "generator": rows, "oracle": oracle}, f, indent=1)
    print("ORACLE CHECK:", "PASS" if ok else "FAIL")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
