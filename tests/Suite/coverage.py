#!/usr/bin/env python3
"""Estimate how much of the generated UsdWasmSharp API the tests exercise.

This is a *static, source-level estimator*, not a runtime coverage tool.
It parses ``Generated.cs`` for the generated classes and their public
method signatures, then scans C# test sources for class references and
method calls, inferring receiver types where that is feasible with
simple, documented heuristics.  A call is "mapped" when it can be
attributed to a ``(class, methodName)`` pair that exists in the
generated API.

The headline number is the count of mapped ``(class, methodName)``
pairs, reported against two denominators:

* the number of unique ``(class, methodName)`` pairs in Generated.cs
  (the like-for-like denominator), and
* ``methods_generated`` from coverage.json (8,850 C++ methods), where
  the mapped-pair count is only a lower-bound-ish estimate: overloads
  collapse into one pair, so a pair may stand for several exercised
  C++ methods, while unmapped/chained/helper-mediated calls are
  missed entirely.  No scaling factor is applied -- inventing one
  would be false precision.  See ``CAVEATS`` below / in the output.

Constructors are reported separately and never counted as methods.

Usage (defaults are relative to this script's location, so it works
from any working directory):

    python3 coverage.py                     # scan tests/ (this dir)
    python3 coverage.py --tests ../demo     # scan the demo instead
    python3 coverage.py --out report.json   # also write JSON to a file

Stdlib only, deterministic output (all lists sorted, no timestamps).
Exit status is 0 whenever the estimate could be produced; this tool
reports, it does not gate.
"""

from __future__ import annotations

import argparse
import json
import re
import sys
from collections import Counter, defaultdict
from dataclasses import dataclass, field
from pathlib import Path

# Module buckets, longest prefix first so e.g. UsdGeom wins over Usd.
MODULE_PREFIXES = ("UsdGeom", "UsdShade", "UsdLux", "UsdSkel",
                   "UsdVol", "UsdUI", "Sdf", "Usd")

CAVEATS = [
    "Static source scan only: calls in dead code, disabled #if branches, "
    "or helpers that are never invoked are still counted; code paths "
    "taken at runtime are not verified.",
    "Overloads collapse: one mapped (class, methodName) pair may stand "
    "for several exercised C++ overloads, so mapped pairs vs the "
    "8,850 generated C++ methods is a lower-bound-ish estimate, "
    "not a percentage of C++ methods proven exercised.",
    "Chained calls (a.B().C()), indexed receivers (xs[0].M()), "
    "property-chain receivers (a.B.M()), bare/using-static calls, "
    "extension methods, and reflection/dynamic calls are not mapped; "
    "chained/indexed call sites are counted separately.",
    "Receiver types are inferred heuristically (declarations, new, "
    "static factories, unambiguous generated return types, foreach "
    "elements, parameters). Same-named variables in different scopes "
    "of one file are pooled; a call is mapped only if exactly one "
    "candidate type has the method.",
    "A static call to a method that is not in Generated.cs (a "
    "hand-written convenience partial such as UsdStage.OpenWasi) is "
    "assumed to return its own class for inference purposes; this "
    "heuristic is counted separately in the inference stats and can "
    "mis-type a variable.",
    "Convenience partials and generic helpers that share a name with "
    "a generated method (e.g. UsdAttribute.Get<T>()) credit the "
    "generated (class, methodName) pair even though that exact "
    "signature is not generated; convenience methods with no "
    "generated namesake are unmapped even if they call generated "
    "code underneath.",
    "Property accesses are not counted (the generated surface is "
    "methods and constructors only); constructors are reported "
    "separately and excluded from method pairs.",
    "Helper-mediated calls count once per distinct pair regardless of "
    "how often the helper runs; calls inside generic helpers whose "
    "receiver type cannot be inferred are missed.",
]


def module_of(class_name: str) -> str:
    """Return the module bucket for a generated class name."""
    for prefix in MODULE_PREFIXES:
        if class_name.startswith(prefix):
            return prefix
    return "other"


# --------------------------------------------------------------------------
# C# source scrubbing: remove comments and string/char literals so that
# mentions inside them (e.g. a test label "UsdGeomCube.GetSizeAttr()")
# are not mistaken for code.  Interpolation holes ($"...{expr}...") are
# real code and are kept.
# --------------------------------------------------------------------------

_CHAR_LITERAL = re.compile(r"'(?:\\.|[^'\\\n])'")


def _string_prefix(src: str, i: int):
    """If a string literal starts at ``i``, describe it, else None.

    Returns (dollars, verbatim, quote_start, quote_count).  Handles
    "...", $"...", @"...", $@"...", @$"...", and raw strings with
    three or more quotes (optionally $-prefixed).
    """
    j, dollars, verbatim = i, 0, False
    while j < len(src) and src[j] in "$@":
        if src[j] == "$":
            dollars += 1
        else:
            verbatim = True
        j += 1
    if j >= len(src) or src[j] != '"':
        return None
    if j == i and src[i] != '"':
        return None
    quotes = 0
    while j + quotes < len(src) and src[j + quotes] == '"':
        quotes += 1
    return dollars, verbatim, j, quotes


def _skip_comment(src: str, i: int):
    """If a comment starts at ``i``, return its end index, else None."""
    if src.startswith("//", i):
        end = src.find("\n", i)
        return len(src) if end < 0 else end
    if src.startswith("/*", i):
        end = src.find("*/", i + 2)
        return len(src) if end < 0 else end + 2
    return None


def _consume_string(src: str, i: int):
    """Consume the string literal at ``i``.

    Returns (end_index, [raw interpolation-hole code, ...]).
    """
    dollars, verbatim, qstart, quotes = _string_prefix(src, i)
    holes: list[str] = []
    if quotes == 2:  # empty string ""
        return qstart + 2, holes
    raw = quotes >= 3
    j = qstart + quotes
    n = len(src)
    while j < n:
        if raw and src.startswith('"' * quotes, j):
            return j + quotes, holes
        c = src[j]
        if not raw and not verbatim and c == "\\":
            j += 2
            continue
        if not raw and c == '"':
            if verbatim and src.startswith('""', j):
                j += 2
                continue
            return j + 1, holes
        if dollars and c == "{":
            run = 0
            while j + run < n and src[j + run] == "{":
                run += 1
            if run >= dollars:
                # Excess braces are literal; the last `dollars` open a hole.
                hole_start = j + run
                hole_code, j = _consume_hole(src, hole_start, dollars)
                holes.append(hole_code)
                continue
            j += run
            continue
        if dollars and c == "}":  # literal closing brace(s)
            while j < n and src[j] == "}":
                j += 1
            continue
        j += 1
    return n, holes  # unterminated: consume the rest


def _consume_hole(src: str, i: int, dollars: int):
    """Consume an interpolation hole body starting just after its '{'s.

    Returns (raw hole code, index just past the closing brace(s)).
    Nested braces, strings, char literals and comments are skipped
    correctly; the raw code is scrubbed by the caller.
    """
    depth, j, n = 1, i, len(src)
    while j < n:
        end = _skip_comment(src, j)
        if end is not None:
            j = end
            continue
        if _string_prefix(src, j) is not None:
            j, _ = _consume_string(src, j)
            continue
        m = _CHAR_LITERAL.match(src, j)
        if m:
            j = m.end()
            continue
        c = src[j]
        if c == "{":
            depth += 1
        elif c == "}":
            if depth == 1:
                run = 0
                while j + run < n and src[j + run] == "}":
                    run += 1
                if run >= dollars:
                    return src[i:j], j + dollars
                j += run
                continue
            depth -= 1
        j += 1
    return src[i:], n


def scrub_csharp(src: str) -> str:
    """Remove comments and literals, keeping interpolation-hole code.

    Newlines are preserved so line structure stays recognisable.
    """
    out: list[str] = []
    i, n = 0, len(src)
    while i < n:
        end = _skip_comment(src, i)
        if end is not None:
            out.append("".join(ch if ch == "\n" else " "
                               for ch in src[i:end]))
            i = end
            continue
        if _string_prefix(src, i) is not None:
            end, holes = _consume_string(src, i)
            out.append(" ")
            for hole in holes:
                out.append(scrub_csharp(hole))
                out.append(" ")
            out.append("\n" * src[i:end].count("\n"))
            i = end
            continue
        m = _CHAR_LITERAL.match(src, i)
        if m:
            out.append("''")
            i = m.end()
            continue
        out.append(src[i])
        i += 1
    return "".join(out)


# --------------------------------------------------------------------------
# Generated.cs parsing
# --------------------------------------------------------------------------

@dataclass(frozen=True)
class MethodSig:
    class_name: str
    name: str
    return_type: str
    param_types: tuple[str, ...]
    is_static: bool


@dataclass
class GeneratedApi:
    classes: list[str] = field(default_factory=list)
    methods: list[MethodSig] = field(default_factory=list)
    ctor_signatures: int = 0            # public ctor overload variants
    ctor_classes: set[str] = field(default_factory=set)
    internal_handle_ctors: int = 0      # excluded plumbing ctors
    # (class, name) -> signatures; name -> classes having it
    by_pair: dict[tuple[str, str], list[MethodSig]] = field(
        default_factory=lambda: defaultdict(list))
    classes_by_method: dict[str, set[str]] = field(
        default_factory=lambda: defaultdict(set))

    @property
    def unique_pairs(self) -> set[tuple[str, str]]:
        return set(self.by_pair)

    @property
    def distinct_method_names(self) -> set[str]:
        return set(self.classes_by_method)


_CLASS_DECL = re.compile(
    r"^public\s+(?:sealed\s+|partial\s+|abstract\s+|static\s+)*"
    r"class\s+(\w+)")
_CTOR_SIG = re.compile(r"^public\s+(\w+)\s*\((.*)\)\s*$", re.S)
_METHOD_SIG = re.compile(
    r"^public\s+(static\s+)?(.+?)\s+(\w+)(?:<[^>]*>)?\s*\((.*)\)\s*"
    r"(?:where\b.*)?$", re.S)
_INTERNAL_CTOR = re.compile(r"^internal\s+(\w+)\s*\(")


def _split_top_level(text: str, sep: str = ",") -> list[str]:
    """Split on ``sep`` occurrences not nested in <>, (), [] or {}."""
    parts, depth, start = [], 0, 0
    for idx, ch in enumerate(text):
        if ch in "<([{":
            depth += 1
        elif ch in ">)]}":
            depth -= 1
        elif ch == sep and depth == 0:
            parts.append(text[start:idx])
            start = idx + 1
    parts.append(text[start:])
    return [p.strip() for p in parts if p.strip()]


def _param_types(params: str) -> tuple[str, ...]:
    """Extract parameter types from a C# parameter list."""
    types = []
    for param in _split_top_level(params):
        # Drop a top-level default value.
        depth, cut = 0, len(param)
        for idx, ch in enumerate(param):
            if ch in "<([{":
                depth += 1
            elif ch in ">)]}":
                depth -= 1
            elif ch == "=" and depth == 0:
                cut = idx
                break
        param = param[:cut].strip()
        param = re.sub(r"^\[[^\]]*\]\s*", "", param)  # attributes
        # Split into whitespace-separated tokens at nesting depth 0;
        # the last token is the parameter name, the rest is the type.
        tokens, depth, start = [], 0, 0
        for idx, ch in enumerate(param):
            if ch in "<([{":
                depth += 1
            elif ch in ">)]}":
                depth -= 1
            elif ch.isspace() and depth == 0:
                if start < idx:
                    tokens.append(param[start:idx])
                start = idx + 1
        if start < len(param):
            tokens.append(param[start:])
        tokens = [t for t in tokens
                  if t not in ("out", "ref", "in", "params", "this",
                               "scoped")]
        if len(tokens) >= 2:
            types.append(" ".join(tokens[:-1]))
        elif tokens:
            types.append(tokens[0])
    return tuple(types)


def parse_generated(path: Path) -> GeneratedApi:
    """Parse classes and public method/ctor signatures from Generated.cs.

    The generator emits one signature per line, but wrapped signatures
    are accumulated until their parentheses balance, so formatting
    changes do not silently drop methods.
    """
    api = GeneratedApi()
    current: str | None = None
    pending = ""
    for raw_line in path.read_text(encoding="utf-8").splitlines():
        line = raw_line.strip()
        if pending:
            pending += " " + line
            if pending.count("(") <= pending.count(")"):
                line, pending = pending, ""
            else:
                continue
        m = _CLASS_DECL.match(line)
        if m:
            current = m.group(1)
            api.classes.append(current)
            continue
        if current is None or line.startswith("//"):
            continue
        m = _INTERNAL_CTOR.match(line)
        if m and m.group(1) == current:
            api.internal_handle_ctors += 1
            continue
        if not line.startswith("public ") or "(" not in line:
            continue
        if line.count("(") > line.count(")"):
            pending = line
            continue
        m = _CTOR_SIG.match(line)
        if m and m.group(1) == current:
            api.ctor_signatures += 1
            api.ctor_classes.add(current)
            continue
        m = _METHOD_SIG.match(line)
        if m:
            sig = MethodSig(class_name=current,
                            name=m.group(3),
                            return_type=m.group(2).strip(),
                            param_types=_param_types(m.group(4)),
                            is_static=bool(m.group(1)))
            api.methods.append(sig)
            api.by_pair[(current, sig.name)].append(sig)
            api.classes_by_method[sig.name].add(current)
    api.classes.sort()
    return api


# --------------------------------------------------------------------------
# Return-type interpretation for receiver inference
# --------------------------------------------------------------------------

_COLLECTION_RE = re.compile(
    r"^(?:[\w.]+\.)?(?:IReadOnlyList|IReadOnlyCollection|List|"
    r"IEnumerable|ICollection|HashSet)<(.+)>$")


def classify_return(return_type: str, class_set: set[str]):
    """Classify a generated return type for inference.

    Returns ("value", class_name) if it returns a generated class,
    ("element", class_name) if it returns a collection/array of one,
    or None otherwise (primitives, strings, dictionaries, ...).
    """
    rt = return_type.strip().rstrip("?").strip()
    m = _COLLECTION_RE.match(rt)
    if m:
        inner = m.group(1).strip().rstrip("?").rsplit(".", 1)[-1]
        return ("element", inner) if inner in class_set else None
    if rt.endswith("[]"):
        inner = rt[:-2].strip().rstrip("?").rsplit(".", 1)[-1]
        return ("element", inner) if inner in class_set else None
    name = rt.rsplit(".", 1)[-1]
    return ("value", name) if name in class_set else None


def inferred_return(api: GeneratedApi, class_set: set[str],
                    class_name: str, method: str):
    """Unambiguous inference from calling ``class_name.method``.

    Returns classify_return()'s verdict only if *every* generated
    overload agrees on it; mixed/ambiguous returns yield None.
    """
    sigs = api.by_pair.get((class_name, method))
    if not sigs:
        return None
    verdicts = {classify_return(s.return_type, class_set) for s in sigs}
    if len(verdicts) == 1:
        return verdicts.pop()
    return None


# --------------------------------------------------------------------------
# Test-source scanning
# --------------------------------------------------------------------------

_GENERIC_ARGS = r"(?:\s*<(?:[^<>]|<[^<>]*>)*>)?"
_CALL_RE = re.compile(
    r"(\w+)\s*\??\.\s*(\w+)" + _GENERIC_ARGS + r"\s*\(")
_CHAINED_CALL_RE = re.compile(
    r"[)\]]\s*\??\.\s*(\w+)" + _GENERIC_ARGS + r"\s*\(")


@dataclass
class FileScan:
    path: str
    named_classes: set[str] = field(default_factory=set)
    ctor_classes: set[str] = field(default_factory=set)
    # variable -> candidate generated types (pooled across scopes)
    var_types: dict[str, set[str]] = field(
        default_factory=lambda: defaultdict(set))
    # variable -> candidate element types if it holds a collection
    var_elements: dict[str, set[str]] = field(
        default_factory=lambda: defaultdict(set))
    inference_sources: Counter = field(default_factory=Counter)
    calls: list[tuple[str, str]] = field(default_factory=list)
    chained_calls: list[str] = field(default_factory=list)


class TestScanner:
    """Scan one scrubbed C# source file against the generated API."""

    def __init__(self, api: GeneratedApi):
        self.api = api
        self.class_set = set(api.classes)
        alt = "|".join(re.escape(c) for c in
                       sorted(api.classes, key=len, reverse=True))
        self._named_re = re.compile(r"\b(" + alt + r")\b")
        self._ctor_re = re.compile(
            r"\bnew\s+(?:\w+\.)?(" + alt + r")\s*(?:\(|\{)")
        # Explicit declaration / parameter / foreach / field / property:
        #   UsdPrim prim = ... ;  (UsdPrim prim)  foreach (UsdPrim p in ..)
        # The terminator requirement excludes method declarations
        # (name followed by '(') and casts.
        self._explicit_re = re.compile(
            r"\b(?:\w+\.)?(" + alt + r")(\?|\[\])?\s+(\w+)\s*"
            r"(?==(?!=)|;|,|\)|\bin\b|\{|=>)")
        self._collection_decl_re = re.compile(
            r"\b(?:IReadOnlyList|IReadOnlyCollection|List|IEnumerable|"
            r"ICollection|HashSet)<(?:\w+\.)?(" + alt + r")>\s+(\w+)\s*"
            r"(?==(?!=)|;|,|\)|\bin\b)")
        self._pattern_re = re.compile(
            r"\bis\s+(?:\w+\.)?(" + alt + r")\s+(\w+)\b")
        self._cast_re = re.compile(
            r"\bvar\s+(\w+)\s*=\s*\(\s*(?:\w+\.)?(" + alt + r")\s*\)")
        self._as_re = re.compile(
            r"\bvar\s+(\w+)\s*=[^\n;]*?\bas\s+(?:\w+\.)?(" + alt + r")\b")
        # Assignment prefix (var / using var / plain).  Only the prefix
        # is matched; the RHS expression that follows is resolved by
        # _resolve_chain, which parses just the leading call chain and
        # ignores the rest of the statement.
        self._assign_re = re.compile(
            r"(?:\busing\s+)?(?:\bvar\s+)?(?<![\w.])(\w+)\s*=(?![=>])\s*"
            r"(?:await\s+)?")
        self._foreach_var_re = re.compile(
            r"\bforeach\s*\(\s*var\s+(\w+)\s+in\s+")

    # -- inference helpers -------------------------------------------------

    def _add(self, scan: FileScan, table, var: str, cls: str,
             source: str) -> bool:
        if cls in table[var]:
            return False
        table[var].add(cls)
        scan.inference_sources[source] += 1
        return True

    def _resolve_chain(self, scan: FileScan, expr: str):
        """Resolve an RHS/foreach expression to a type verdict.

        Handles:  new Class(...)  |  new List<Class>(...)
        Class.Method(...).Method(...)  |  receiver.Method(...)....
        Returns (kind, class_name, source) where kind is "value" or
        "element", or None.  Any ambiguous or unknown step makes the
        whole chain unknown -- a wrong type is worse than no type.
        Trailing statement text after the chain is ignored, unless an
        operator follows the chain (``a.B() + c``), in which case the
        expression type is not the call's return type.
        """
        expr = expr.strip()
        m = re.match(
            r"new\s+(?:\w+\.)?(?:IReadOnlyList|List|IEnumerable|"
            r"ICollection|HashSet)<(?:\w+\.)?(\w+)>\s*(?:\(|\{)", expr)
        if m:
            return (("element", m.group(1), "new")
                    if m.group(1) in self.class_set else None)
        m = re.match(r"new\s+(?:\w+\.)?(\w+)\s*(?:\(|\{)", expr)
        if m:
            return (("value", m.group(1), "new")
                    if m.group(1) in self.class_set else None)
        m = re.match(r"(?:\w+\.)?(\w+)\s*\??\.\s*(\w+)" + _GENERIC_ARGS
                     + r"\s*\(", expr)
        if not m:
            return None
        receiver, method = m.group(1), m.group(2)
        source = "call-return"
        if receiver in self.class_set and receiver not in scan.var_types:
            verdict = inferred_return(self.api, self.class_set,
                                      receiver, method)
            if verdict is None and (receiver, method) not in \
                    self.api.by_pair:
                # Convenience-partial factory heuristic (see CAVEATS).
                verdict = ("value", receiver)
                source = "static-self-return-heuristic"
        else:
            verdicts = {inferred_return(self.api, self.class_set, cls,
                                         method)
                        for cls in scan.var_types.get(receiver, ())}
            verdict = verdicts.pop() if len(verdicts) == 1 else None
        # Follow further .Method(...) links in the chain.
        rest = expr[m.end() - 1:]  # starts at the call's '('
        while verdict is not None:
            close = _matching_paren(rest, 0)
            if close is None:
                return None
            tail = rest[close + 1:].lstrip()
            link = re.match(r"\??\.\s*(\w+)" + _GENERIC_ARGS + r"\s*\(",
                            tail)
            if not link:
                if tail[:1] in tuple("+-*/%?:&|^<>="):
                    return None  # combined expression, not a plain call
                return verdict[0], verdict[1], source
            if verdict[0] != "value":
                return None  # calling a method on a collection: give up
            verdict = inferred_return(self.api, self.class_set,
                                      verdict[1], link.group(1))
            source = "call-return"
            rest = tail[link.end() - 1:]
        return None

    def _infer_once(self, scan: FileScan, src: str) -> bool:
        """One inference pass; returns True if anything new was learned."""
        changed = False
        for cls, suffix, var in self._explicit_re.findall(src):
            table = scan.var_elements if suffix == "[]" else scan.var_types
            changed |= self._add(scan, table, var, cls, "explicit-type")
        for cls, var in self._collection_decl_re.findall(src):
            changed |= self._add(scan, scan.var_elements, var, cls,
                                 "explicit-type")
        for cls, var in self._pattern_re.findall(src):
            changed |= self._add(scan, scan.var_types, var, cls,
                                 "pattern-match")
        for var, cls in self._cast_re.findall(src):
            changed |= self._add(scan, scan.var_types, var, cls, "cast")
        for var, cls in self._as_re.findall(src):
            changed |= self._add(scan, scan.var_types, var, cls, "cast")
        for m in self._assign_re.finditer(src):
            var = m.group(1)
            if var in ("if", "while", "for", "return", "case"):
                continue
            rhs = src[m.end():m.end() + 1000]
            lone = re.match(r"(\w+)\s*(?:;|\)|,|\n)", rhs)
            if lone:  # var copy = otherVariable;
                for cls in scan.var_types.get(lone.group(1), ()):
                    changed |= self._add(scan, scan.var_types, var, cls,
                                         "copy")
                for cls in scan.var_elements.get(lone.group(1), ()):
                    changed |= self._add(scan, scan.var_elements, var, cls,
                                         "copy")
                continue
            verdict = self._resolve_chain(scan, rhs)
            if verdict is None:
                continue
            kind, cls, source = verdict
            table = scan.var_types if kind == "value" else scan.var_elements
            changed |= self._add(scan, table, var, cls, source)
        for m in self._foreach_var_re.finditer(src):
            var = m.group(1)
            # Expression runs to the ')' matching foreach's '('.
            open_paren = src.rindex("(", 0, m.end())
            close = _matching_paren(src, open_paren)
            if close is None:
                continue
            expr = src[m.end():close].strip()
            if re.fullmatch(r"\w+", expr):
                for cls in scan.var_elements.get(expr, ()):
                    changed |= self._add(scan, scan.var_types, var, cls,
                                         "foreach-element")
                continue
            verdict = self._resolve_chain(scan, expr)
            if verdict is not None and verdict[0] == "element":
                changed |= self._add(scan, scan.var_types, var, verdict[1],
                                     "foreach-element")
        return changed

    # -- main entry --------------------------------------------------------

    def scan(self, path_label: str, source: str) -> FileScan:
        src = scrub_csharp(source)
        scan = FileScan(path=path_label)
        scan.named_classes = set(self._named_re.findall(src))
        scan.ctor_classes = set(self._ctor_re.findall(src))
        # Fixpoint: later declarations may depend on earlier inferences
        # (var b = a.M(); var c = b.N();).  Sets only grow, so this
        # terminates; the cap is just belt-and-braces.
        for _ in range(20):
            if not self._infer_once(scan, src):
                break
        scan.calls = [(recv, name) for recv, name in _CALL_RE.findall(src)]
        scan.chained_calls = _CHAINED_CALL_RE.findall(src)
        return scan


def _matching_paren(src: str, open_index: int):
    """Index of the ')' matching src[open_index] == '(', or None.

    Safe on scrubbed source: parentheses inside literals/comments are
    already gone.
    """
    depth = 0
    for idx in range(open_index, len(src)):
        if src[idx] == "(":
            depth += 1
        elif src[idx] == ")":
            depth -= 1
            if depth == 0:
                return idx
    return None


# --------------------------------------------------------------------------
# Aggregation
# --------------------------------------------------------------------------

def collect_test_files(tests_path: Path) -> list[Path]:
    if tests_path.is_file():
        return [tests_path]
    return sorted(
        p for p in tests_path.rglob("*.cs")
        if not ({"obj", "bin"} & set(p.relative_to(tests_path).parts)))


def build_report(api: GeneratedApi, scans: list[FileScan],
                 coverage_json: dict | None, inputs: dict,
                 top_n: int) -> dict:
    class_set = set(api.classes)
    named: set[str] = set()
    ctor_used: set[str] = set()
    inference_sources: Counter = Counter()
    variables_typed = 0
    for scan in scans:
        named |= scan.named_classes
        ctor_used |= scan.ctor_classes
        inference_sources.update(scan.inference_sources)
        variables_typed += len(scan.var_types)

    mapped_pairs: set[tuple[str, str]] = set()
    invoked_names: set[str] = set()
    call_sites = Counter()
    unmapped_names: Counter = Counter()
    unmapped_on_known: Counter = Counter()  # (receiver class, method)
    inferred_receiver_classes: set[str] = set()

    for scan in scans:
        for receiver, method in scan.calls:
            invoked_names.add(method)
            call_sites["receiver_calls"] += 1
            candidates: set[str] = set()
            if receiver in scan.var_types:
                candidates = set(scan.var_types[receiver])
                inferred_receiver_classes |= candidates
            elif receiver in class_set:
                candidates = {receiver}
            if not candidates:
                call_sites["unmapped_unknown_receiver"] += 1
                unmapped_names[method] += 1
                continue
            hits = {c for c in candidates
                    if (c, method) in api.by_pair}
            if len(hits) == 1:
                mapped_pairs.add((hits.pop(), method))
                call_sites["mapped"] += 1
            elif len(hits) > 1:
                call_sites["unmapped_ambiguous_receiver"] += 1
                unmapped_names[method] += 1
            else:
                call_sites["unmapped_known_receiver"] += 1
                unmapped_names[method] += 1
                for cls in candidates:
                    unmapped_on_known[(cls, method)] += 1
        for method in scan.chained_calls:
            invoked_names.add(method)
            call_sites["chained_or_indexed_calls"] += 1

    touched = named | ctor_used | inferred_receiver_classes | \
        {cls for cls, _ in mapped_pairs}
    unique_pairs = api.unique_pairs
    cpp_methods = (coverage_json or {}).get("methods_generated")
    # Ceiling: if every overload variant of every mapped pair were
    # exercised.  A bound for orientation, not an estimate.
    signature_ceiling = sum(len(api.by_pair[pair]) for pair in mapped_pairs)

    per_module = {}
    for module in MODULE_PREFIXES + ("other",):
        classes = [c for c in api.classes if module_of(c) == module]
        if not classes:
            continue
        pairs = [p for p in unique_pairs if module_of(p[0]) == module]
        per_module[module] = {
            "classes_total": len(classes),
            "classes_touched": sum(c in touched for c in classes),
            "unique_pairs_total": len(pairs),
            "mapped_pairs": sum(p in mapped_pairs for p in pairs),
        }

    def top(counter: Counter, key_name: str) -> list[dict]:
        return [{key_name: name, "call_sites": count}
                for name, count in sorted(
                    counter.items(), key=lambda kv: (-kv[1], kv[0]))
                [:top_n]]

    def pct(part: int, whole) -> float | None:
        return round(100.0 * part / whole, 2) if whole else None

    return {
        "inputs": inputs,
        "generated": {
            "classes": len(api.classes),
            "method_signatures_csharp": len(api.methods),
            "unique_class_method_pairs": len(unique_pairs),
            "distinct_method_names": len(api.distinct_method_names),
            "public_ctor_signatures_csharp": api.ctor_signatures,
            "classes_with_public_ctor": len(api.ctor_classes),
            "internal_handle_ctors_excluded": api.internal_handle_ctors,
            "coverage_json": (
                {k: coverage_json.get(k) for k in (
                    "classes", "methods_total", "methods_generated",
                    "ctors_total", "ctors_generated")}
                if coverage_json else None),
        },
        "tests": {
            "files_scanned": len(scans),
            "files": [s.path for s in scans],
            "classes_touched": len(touched),
            "classes_touched_pct": pct(len(touched), len(api.classes)),
            "classes_named_in_source": len(named),
            "classes_touched_only_via_inference":
                sorted(touched - named),
            "touched_class_names": sorted(touched),
            "ctor_classes_exercised": len(ctor_used),
            "ctor_class_names": sorted(ctor_used),
            "distinct_invoked_method_names": len(invoked_names),
            "distinct_invoked_names_in_generated_api":
                len(invoked_names & api.distinct_method_names),
            "mapped_pairs": len(mapped_pairs),
            "mapped_pairs_pct_of_unique_pairs":
                pct(len(mapped_pairs), len(unique_pairs)),
            "estimated_exercised_cpp_methods_lower_bound":
                len(mapped_pairs),
            "mapped_pairs_pct_of_cpp_methods_generated":
                pct(len(mapped_pairs), cpp_methods),
            "mapped_pair_csharp_signature_ceiling": signature_ceiling,
            "mapped_pair_names": sorted(f"{c}.{m}"
                                        for c, m in mapped_pairs),
            "call_sites": {
                "receiver_calls": call_sites["receiver_calls"],
                "mapped": call_sites["mapped"],
                "unmapped_known_receiver":
                    call_sites["unmapped_known_receiver"],
                "unmapped_unknown_receiver":
                    call_sites["unmapped_unknown_receiver"],
                "unmapped_ambiguous_receiver":
                    call_sites["unmapped_ambiguous_receiver"],
                "chained_or_indexed_calls":
                    call_sites["chained_or_indexed_calls"],
            },
            "inference": {
                "variables_typed": variables_typed,
                "assignments_by_source": dict(sorted(
                    inference_sources.items())),
            },
            "per_module": per_module,
            "top_unmapped_invoked_names": top(unmapped_names, "method"),
            "top_unmapped_names_in_generated_api": top(
                Counter({n: c for n, c in unmapped_names.items()
                         if n in api.distinct_method_names}), "method"),
            "top_unmapped_on_known_generated_receivers": [
                {"receiver_class": cls, "method": method,
                 "call_sites": count}
                for (cls, method), count in sorted(
                    unmapped_on_known.items(),
                    key=lambda kv: (-kv[1], kv[0]))[:top_n]],
        },
        "caveats": CAVEATS,
    }


# --------------------------------------------------------------------------
# Human-readable summary
# --------------------------------------------------------------------------

def human_summary(report: dict) -> str:
    gen, tests = report["generated"], report["tests"]
    cov = gen["coverage_json"] or {}
    lines = [
        "UsdWasmSharp API coverage estimate (static source scan)",
        "=" * 57,
        f"Generated: {gen['classes']} classes, "
        f"{gen['method_signatures_csharp']:,} C# method signatures "
        f"(overload variants), {gen['unique_class_method_pairs']:,} "
        f"unique (class, method) pairs, "
        f"{gen['distinct_method_names']:,} distinct method names",
        f"           {gen['public_ctor_signatures_csharp']} public ctor "
        f"signatures across {gen['classes_with_public_ctor']} classes "
        f"(counted separately, not as methods)",
    ]
    if cov:
        lines.append(
            f"coverage.json: {cov.get('methods_generated'):,} C++ methods "
            f"generated of {cov.get('methods_total'):,} total; "
            f"{cov.get('ctors_generated')} ctors generated of "
            f"{cov.get('ctors_total')} total")
    lines += [
        f"Scanned:   {tests['files_scanned']} test source file(s)",
        "",
        f"Classes touched:        {tests['classes_touched']} / "
        f"{gen['classes']} ({tests['classes_touched_pct']}%)"
        + (f"  (inference-only: "
           f"{', '.join(tests['classes_touched_only_via_inference'])})"
           if tests["classes_touched_only_via_inference"] else ""),
        f"Ctor classes exercised: {tests['ctor_classes_exercised']} / "
        f"{gen['classes_with_public_ctor']} classes with a public ctor",
        f"Distinct invoked method names: "
        f"{tests['distinct_invoked_method_names']} "
        f"({tests['distinct_invoked_names_in_generated_api']} exist in "
        f"the generated API)",
        f"Mapped (class, method) pairs:  {tests['mapped_pairs']} / "
        f"{gen['unique_class_method_pairs']:,} unique pairs "
        f"({tests['mapped_pairs_pct_of_unique_pairs']}%)",
    ]
    if cov:
        lines.append(
            f"  -> lower-bound-ish estimate vs C++ methods: "
            f"{tests['estimated_exercised_cpp_methods_lower_bound']} / "
            f"{cov.get('methods_generated'):,} "
            f"({tests['mapped_pairs_pct_of_cpp_methods_generated']}%)"
            f"  [overloads collapse; see caveats]")
    lines.append(
        f"  -> ceiling if every overload variant of mapped pairs were "
        f"exercised: {tests['mapped_pair_csharp_signature_ceiling']} "
        f"C# signatures (a bound, not an estimate)")
    cs = tests["call_sites"]
    lines += [
        "",
        f"Call sites: {cs['receiver_calls']} receiver calls "
        f"({cs['mapped']} mapped, "
        f"{cs['unmapped_known_receiver']} on a known generated receiver "
        f"but not a generated method, "
        f"{cs['unmapped_unknown_receiver']} unknown receiver, "
        f"{cs['unmapped_ambiguous_receiver']} ambiguous receiver) + "
        f"{cs['chained_or_indexed_calls']} chained/indexed (unmapped)",
        "",
        "Per module (classes touched / total, mapped pairs / unique):",
    ]
    for module, stats in tests["per_module"].items():
        lines.append(
            f"  {module:<9} {stats['classes_touched']:>3}/"
            f"{stats['classes_total']:<3} classes   "
            f"{stats['mapped_pairs']:>4}/{stats['unique_pairs_total']:<4} "
            f"pairs")
    if tests["top_unmapped_on_known_generated_receivers"]:
        lines += ["", "Top unmapped calls on known generated receivers "
                      "(likely convenience partials):"]
        for item in tests["top_unmapped_on_known_generated_receivers"][:10]:
            lines.append(f"  {item['receiver_class']}.{item['method']} "
                         f"x{item['call_sites']}")
    if tests["top_unmapped_invoked_names"]:
        lines += ["", "Top unmapped invoked names (any receiver):"]
        for item in tests["top_unmapped_invoked_names"][:10]:
            lines.append(f"  {item['method']} x{item['call_sites']}")
    lines += ["", "Caveats:"]
    lines += [f"  - {caveat}" for caveat in report["caveats"]]
    return "\n".join(lines)


# --------------------------------------------------------------------------
# CLI
# --------------------------------------------------------------------------

def main(argv: list[str] | None = None) -> int:
    script_dir = Path(__file__).resolve().parent
    parser = argparse.ArgumentParser(
        description="Estimate generated-API coverage of the C# tests "
                    "by static source scanning (see module docstring).")
    parser.add_argument(
        "--generated", type=Path,
        default=script_dir / ".." / ".." / "src" / "UsdWasmSharp" / "Generated" / "Generated.cs",
        help="Generated.cs to parse "
             "(default: ../../src/UsdWasmSharp/Generated/Generated.cs)")
    parser.add_argument(
        "--tests", type=Path, default=script_dir,
        help="directory of C# test sources, scanned recursively "
             "excluding obj/bin (default: this script's directory)")
    parser.add_argument(
        "--coverage-json", type=Path,
        default=script_dir / ".." / ".." / "docs" / "coverage.json",
        help="generator coverage.json for C++ method totals "
             "(default: ../../docs/coverage.json relative to script; "
             "missing file is tolerated)")
    parser.add_argument(
        "--out", type=Path, default=None,
        help="also write the JSON report to this file")
    parser.add_argument(
        "--top", type=int, default=20,
        help="how many unmapped names to list (default: 20)")
    parser.add_argument(
        "--json-only", action="store_true",
        help="print only JSON to stdout (no human summary)")
    args = parser.parse_args(argv)

    if not args.generated.is_file():
        print(f"error: generated file not found: {args.generated}",
              file=sys.stderr)
        return 2
    if not args.tests.exists():
        print(f"error: tests path not found: {args.tests}",
              file=sys.stderr)
        return 2

    api = parse_generated(args.generated)
    coverage_json = None
    if args.coverage_json.is_file():
        coverage_json = json.loads(
            args.coverage_json.read_text(encoding="utf-8"))
    else:
        print(f"note: coverage.json not found at {args.coverage_json}; "
              f"C++ totals unavailable", file=sys.stderr)

    scanner = TestScanner(api)
    scans = []
    for path in collect_test_files(args.tests):
        label = (str(path.relative_to(args.tests))
                 if args.tests.is_dir() else path.name)
        scans.append(scanner.scan(
            label, path.read_text(encoding="utf-8", errors="replace")))

    inputs = {
        "generated": str(args.generated),
        "tests": str(args.tests),
        "coverage_json": (str(args.coverage_json)
                          if coverage_json else None),
    }
    report = build_report(api, scans, coverage_json, inputs,
                          top_n=max(args.top, 0))
    json_text = json.dumps(report, indent=2, ensure_ascii=False) + "\n"

    if args.out:
        args.out.write_text(json_text, encoding="utf-8")
    if args.json_only:
        sys.stdout.write(json_text)
    else:
        print(human_summary(report))
        print("\n--- JSON ---")
        sys.stdout.write(json_text)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
