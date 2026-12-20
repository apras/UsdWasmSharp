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
import argparse
import glob
import importlib.util
import json
import os
import subprocess
import sys
import tempfile

TRAITS = ["abstract", "default_ctor", "copyable", "movable"]


def setup_libclang():
    import clang.cindex as ci
    so = glob.glob(os.path.expanduser(
        "~/.local/lib/python*/site-packages/clang/native/libclang.so"))
    if so:
        try:
            ci.Config.set_library_file(so[0])
        except Exception:
            pass
    orig = ci.CursorKind.from_id

    def safe(i):
        try:
            return orig(i)
        except ValueError:
            return ci.CursorKind.UNEXPOSED_DECL
    ci.CursorKind.from_id = staticmethod(safe)


def find_gen_dir(cli_value):
    if cli_value:
        return cli_value
    here = os.path.dirname(os.path.abspath(__file__))
    for cand in (here, os.path.join(here, ".."), os.path.join(here, "..", "tools")):
        if os.path.exists(os.path.join(cand, "gen_fullapi.py")):
            return os.path.abspath(cand)
    sys.exit("gen_fullapi.py not found; pass --gen-dir")


def load_gen(gen_dir):
    spec = importlib.util.spec_from_file_location(
        "gen_fullapi", os.path.join(gen_dir, "gen_fullapi.py"))
    gen = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(gen)
    return gen


def extract_gen_traits(gen):
    """Replicates main()'s discovery + traits storage (finalize applied)."""
    from clang.cindex import Index, TranslationUnit
    header_index = gen.build_header_index()
    targets, not_found = gen.discover_targets(header_index)
    gen.TARGETS.update(targets)
    gen.determine_storage()
    tmp = tempfile.mkdtemp(prefix="oracle-umbrella-")
    umbrella = os.path.join(tmp, "umbrella.h")
    headers = sorted({h for h, _m, _p in gen.TARGETS.values()})
    with open(umbrella, "w", encoding="utf-8") as f:
        for h in headers:
            f.write(f'#include "{os.path.relpath(h, gen.USD_INC)}"\n')
    if os.environ.get("GEN_FRONTEND") == "clangsharp":
        # New front-end: traits come from the ClangSharp model.
        sys.path.insert(0, os.path.dirname(os.path.abspath(gen.__file__)))
        import gen_model
        args = [a for a in gen.clang_args()
                if a != f"-I{gen.CLANG_INC}"]
        model_path = gen_model.run_extractor(
            umbrella, sorted(gen.TARGETS), args, tmp)
        class_defs = gen_model.load_class_defs(model_path, set(gen.TARGETS))
        rows = {}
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
    tu = Index.create().parse(
        umbrella, args=gen.clang_args(),
        options=TranslationUnit.PARSE_SKIP_FUNCTION_BODIES)
    diags = [str(d) for d in tu.diagnostics]
    class_defs = gen.collect_class_defs(tu, set(gen.TARGETS))
    rows = {}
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


def build_oracle(classes, umbrella_dir):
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
    with open(src, "w") as f:
        f.write("\n".join(lines) + "\n")
    exe = os.path.join(umbrella_dir, "oracle")
    cmd = ["g++", "-std=c++17", "-O0", "-w",
           "-ffunction-sections", "-fdata-sections",
           "-I", umbrella_dir,
           "-I", os.environ["USD_INC"], "-I", os.environ["TBB_INC"],
           src, "-Wl,--gc-sections", "-o", exe]
    r = subprocess.run(cmd, capture_output=True, text=True)
    if r.returncode != 0:
        sys.exit(f"oracle build failed:\n{r.stderr[-4000:]}")
    out = subprocess.run([exe], capture_output=True, text=True).stdout
    oracle = {}
    for line in out.splitlines():
        p = line.split()
        oracle[p[0]] = dict(zip(TRAITS, [bool(int(x)) for x in p[1:]]))
    return oracle


def allowlisted(cls, trait, gen_v, ora_v):
    if trait == "movable" and gen_v is False and ora_v is True:
        return "movable definition difference (is_move_constructible " \
               "includes copy-ctor fallback; generator movable is unused)"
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


def regen_check(gen_dir, oracle, ref_dir):
    """Regenerate with oracle traits substituted; require byte identity."""
    src = open(os.path.join(gen_dir, "gen_fullapi.py")).read()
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
    with open(copy_path, "w") as f:
        f.write(src)
    traits_json = os.path.join(tmp, "oracle_traits.json")
    with open(traits_json, "w") as f:
        json.dump(oracle, f)
    out_dir = os.path.join(tmp, "out")
    boot = os.path.join(tmp, "bootstrap.py")
    with open(boot, "w") as f:
        f.write(BOOTSTRAP)
    # The substituted run uses the SAME front-end as the reference
    # generation (front-end differences, e.g. implicit-ctor visibility,
    # are not traits differences). GEN_DIR on sys.path lets the copy
    # import the real gen_model; the trait override is applied after
    # traits are stored, in main().
    env = dict(os.environ, OUT_DIR=out_dir, ORACLE_TRAITS_JSON=traits_json,
               GEN_COPY=copy_path, GEN_DIR=gen_dir)
    r = subprocess.run([sys.executable, boot], env=env,
                       capture_output=True, text=True)
    if r.returncode != 0:
        print(r.stdout[-2000:])
        print(r.stderr[-4000:])
        return False, "oracle-substituted regeneration failed to run"
    ok = True
    details = []
    for name in ("Generated.cs", "shim_generated.cpp", "coverage.json"):
        a = open(os.path.join(out_dir, name), "rb").read()
        b = open(os.path.join(ref_dir, name), "rb").read()
        same = a == b
        ok = ok and same
        details.append(f"{name}: {'IDENTICAL' if same else 'DIFFERS'}")
    return ok, "; ".join(details)


def main():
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
    failures, allowed = [], []
    for cls in classes:
        for t in TRAITS:
            if rows[cls][t] != oracle[cls][t]:
                reason = allowlisted(cls, t, rows[cls][t], oracle[cls][t])
                entry = {"class": cls, "trait": t,
                         "generator": rows[cls][t], "oracle": oracle[cls][t]}
                (allowed if reason else failures).append(
                    dict(entry, reason=reason) if reason else entry)
    print(f"targets {meta['targets']}, defs {meta['defs']}, "
          f"TU diagnostics {len(meta['diagnostics'])}")
    print(f"mismatches: {len(failures)} failing, {len(allowed)} allowlisted")
    for e in failures:
        print("  FAIL", e)
    for e in allowed[:5]:
        print("  allow", e["class"], e["trait"], "-", e["reason"])
    if len(allowed) > 5:
        print(f"  allow ... and {len(allowed) - 5} more (same rule)")
    ok = not failures
    if args.regen_check:
        rok, detail = regen_check(gen_dir, oracle, args.regen_check)
        print("regen-check:", detail)
        ok = ok and rok
    if args.report:
        with open(args.report, "w") as f:
            json.dump({"failures": failures, "allowlisted": allowed,
                       "generator": rows, "oracle": oracle}, f, indent=1)
    print("ORACLE CHECK:", "PASS" if ok else "FAIL")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
