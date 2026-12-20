"""ClangSharp JSON-model adapter for gen_fullapi.py.

When GEN_FRONTEND=clangsharp, gen_fullapi.py's main() calls
run_extractor() (the .NET ClangSharp extractor in ./extractor) and then
load_class_defs(). The returned objects present exactly the libclang
(cindex) cursor/type surface the generator consumes — spelling, kind,
get_pointee(), get_declaration(), get_children(), get_arguments(),
result_type, access_specifier, is_static_method(), semantic_parent —
backed by the JSON model instead of a live translation unit. The
emitters and the type classifier are untouched.

Fidelity notes (what the model carries that cindex made awkward):
  * param hasDefault is ParmVarDecl.HasDefaultArg (first-class), not
    the child-cursor-kind substring hack in has_default(); the shim
    below still answers has_default() through fake child cursors.
  * traits come from the extractor (IsAbstract / IsDeleted are
    first-class there); finalize_traits() is applied by main() as
    usual, and oracle_check.py verifies the values against g++.
"""
from __future__ import annotations

import json
import os
import subprocess
import sys
from types import SimpleNamespace
from typing import Any

from clang.cindex import AccessSpecifier, CursorKind, TypeKind

_TYPE_KINDS = {
    "lvalue_ref": TypeKind.LVALUEREFERENCE,
    "rvalue_ref": TypeKind.RVALUEREFERENCE,
    "pointer": TypeKind.POINTER,
    "other": TypeKind.UNEXPOSED,
}
_DECL_KINDS = {
    "typedef": CursorKind.TYPEDEF_DECL,
    "alias": CursorKind.TYPE_ALIAS_DECL,
    "enum": CursorKind.ENUM_DECL,
    "class": CursorKind.CLASS_DECL,
    "struct": CursorKind.STRUCT_DECL,
    "other": CursorKind.UNEXPOSED_DECL,
}
_PARENT_KINDS = {
    "class": CursorKind.CLASS_DECL,
    "struct": CursorKind.STRUCT_DECL,
    "other": CursorKind.NAMESPACE,
}
_ACCESS = {
    "PUBLIC": AccessSpecifier.PUBLIC,
    "PROTECTED": AccessSpecifier.PROTECTED,
    "PRIVATE": AccessSpecifier.PRIVATE,
    "NONE": AccessSpecifier.INVALID,
}


class JsonType:
    """A cindex Type view backed by one JSON model type node."""

    def __init__(self, node: dict[str, Any] | None, model: Model) -> None:
        """Wrap a model type node (None means an empty type)."""
        self._node = node or {"spelling": "", "kind": "other",
                              "pointee": None, "decl": None}
        self._model = model

    @property
    def spelling(self) -> str:
        """The type spelling exactly as written in the header."""
        return self._node["spelling"]

    @property
    def kind(self) -> TypeKind:
        """The cindex TypeKind corresponding to the model kind."""
        return _TYPE_KINDS[self._node["kind"]]

    def get_pointee(self) -> JsonType:
        """Return the pointee type (for pointer/reference kinds)."""
        return JsonType(self._node.get("pointee"), self._model)

    def get_declaration(self) -> JsonDecl | JsonCursor | None:
        """Return the declaration cursor for this type, if any.

        Class/struct declarations resolve to the model's class cursor
        (so traits and members are available); other declarations
        return a lightweight JsonDecl view.
        """
        decl = self._node.get("decl")
        if decl is None:
            return None
        if decl["kind"] in ("class", "struct"):
            cur = self._model.cursor_for_usr(decl.get("usr"))
            if cur is not None:
                return cur
        return JsonDecl(decl, self._model)


class JsonDecl:
    """Typedef/alias/enum declaration view (non-record declarations)."""

    def __init__(self, node: dict[str, Any], model: Model) -> None:
        """Wrap a model declaration node."""
        self._node = node
        self._model = model

    @property
    def kind(self) -> CursorKind:
        """The cindex CursorKind for this declaration."""
        return _DECL_KINDS[self._node["kind"]]

    @property
    def spelling(self) -> str:
        """The declared name."""
        return self._node["spelling"]

    @property
    def enumerators(self) -> list[SimpleNamespace] | None:
        """Enumerator views (spelling + enum_value) for enum decls.

        None when the model carries no member list for this decl
        (non-enum declarations, or an extractor that predates member
        emission); an empty list means an enum with no enumerators.
        """
        members = self._node.get("members")
        if members is None:
            return None
        return [SimpleNamespace(spelling=m["name"],
                                enum_value=m["value"])
                for m in members]

    @property
    def underlying_typedef_type(self) -> JsonType:
        """The type a typedef/alias refers to."""
        return JsonType(self._node.get("underlying"), self._model)

    @property
    def semantic_parent(self) -> SimpleNamespace:
        """Namespace-like parent view (kind + spelling)."""
        return SimpleNamespace(
            kind=_PARENT_KINDS[self._node.get("parentKind", "other")],
            spelling=self._node.get("parentSpelling"))

    def is_definition(self) -> bool:
        """Whether this declaration is a definition."""
        return bool(self._node.get("isDefinition"))


class JsonParam:
    """A function-parameter view (type + name + default flag)."""

    def __init__(self, node: dict[str, Any], model: Model) -> None:
        """Wrap a model parameter node."""
        self._node = node
        self.type = JsonType(node["type"], model)

    @property
    def spelling(self) -> str:
        """The parameter name (may be empty)."""
        return self._node["name"]

    def get_children(self) -> list[SimpleNamespace]:
        """Fake child cursors answering gen_fullapi.has_default().

        Returns one UNEXPOSED_EXPR child when the parameter has a
        default argument, else no children.
        """
        if self._node.get("hasDefault"):
            # has_default() scans child kind names for "EXPR"/"LITERAL".
            return [SimpleNamespace(kind=CursorKind.UNEXPOSED_EXPR)]
        return []


class JsonMethod:
    """A C++ method view backed by a model method node."""

    def __init__(self, node: dict[str, Any], model: Model,
                 parent_name: str) -> None:
        """Wrap a model method node of the class named parent_name."""
        self._node = node
        self._model = model
        self._parent_name = parent_name

    @property
    def kind(self) -> CursorKind:
        """CXX_METHOD, or DESTRUCTOR for destructor nodes."""
        return (CursorKind.DESTRUCTOR if self._node.get("destructor")
                else CursorKind.CXX_METHOD)

    @property
    def spelling(self) -> str:
        """The method name."""
        return self._node["name"]

    @property
    def access_specifier(self) -> AccessSpecifier:
        """The declared access (public/protected/private)."""
        return _ACCESS[self._node["access"]]

    @property
    def semantic_parent(self) -> SimpleNamespace:
        """Parent view carrying the owning class name."""
        return SimpleNamespace(spelling=self._parent_name)

    @property
    def result_type(self) -> JsonType:
        """The return type."""
        return JsonType(self._node.get("resultType"), self._model)

    def get_arguments(self) -> list[JsonParam]:
        """The method parameters, in declaration order."""
        return [JsonParam(p, self._model) for p in self._node["params"]]

    def is_static_method(self) -> bool:
        """Whether the method is static."""
        return bool(self._node.get("isStatic"))

    def is_pure_virtual_method(self) -> bool:
        """Whether the method is pure virtual."""
        return bool(self._node.get("isPureVirtual"))

    def is_deleted_method(self) -> bool:
        """Whether the method is declared = delete."""
        return bool(self._node.get("isDeleted"))


class JsonCtor:
    """A constructor view backed by a model ctor node."""

    def __init__(self, node: dict[str, Any], model: Model,
                 parent_name: str | None = None) -> None:
        """Wrap a model ctor node of the class named parent_name."""
        self._node = node
        self._model = model
        self._parent_name = parent_name

    @property
    def semantic_parent(self) -> SimpleNamespace:
        """Parent view carrying the owning class name."""
        return SimpleNamespace(spelling=self._parent_name)

    @property
    def kind(self) -> CursorKind:
        """Always CONSTRUCTOR."""
        return CursorKind.CONSTRUCTOR

    @property
    def access_specifier(self) -> AccessSpecifier:
        """The declared access (public/protected/private)."""
        return _ACCESS[self._node["access"]]

    def get_arguments(self) -> list[JsonParam]:
        """The constructor parameters, in declaration order."""
        return [JsonParam(p, self._model) for p in self._node["params"]]

    def is_copy_constructor(self) -> bool:
        """Whether this is a copy constructor."""
        return bool(self._node.get("isCopy"))

    def is_move_constructor(self) -> bool:
        """Whether this is a move constructor."""
        return bool(self._node.get("isMove"))

    def is_deleted_method(self) -> bool:
        """Whether the constructor is declared = delete."""
        return bool(self._node.get("isDeleted"))


class JsonBase:
    """A base-class specifier view."""

    def __init__(self, node: dict[str, Any], model: Model) -> None:
        """Wrap a model base node."""
        self.type = JsonType(node["type"], model)

    @property
    def kind(self) -> CursorKind:
        """Always CXX_BASE_SPECIFIER."""
        return CursorKind.CXX_BASE_SPECIFIER


class JsonField:
    """A field declaration view."""

    def __init__(self, node: dict[str, Any], model: Model) -> None:
        """Wrap a model field node."""
        self.type = JsonType(node["type"], model)

    @property
    def kind(self) -> CursorKind:
        """Always FIELD_DECL."""
        return CursorKind.FIELD_DECL


class JsonCursor:
    """A class-record definition cursor backed by the JSON model."""

    def __init__(self, usr: str, record: dict[str, Any],
                 model: Model) -> None:
        """Wrap the model record identified by usr."""
        self._record = record
        self._model = model
        self.traits: dict[str, Any] = record["traits"]

    @property
    def spelling(self) -> str:
        """The class name."""
        return self._record["name"]

    @property
    def kind(self) -> CursorKind:
        """STRUCT_DECL for structs, CLASS_DECL otherwise."""
        return (CursorKind.STRUCT_DECL if self._record.get("isStruct")
                else CursorKind.CLASS_DECL)

    @property
    def location(self) -> SimpleNamespace:
        """Source location view (file name only)."""
        return SimpleNamespace(
            file=SimpleNamespace(name=self._record.get("file")))

    @property
    def semantic_parent(self) -> SimpleNamespace:
        """Parent view (the model does not track namespaces here)."""
        return SimpleNamespace(spelling=None)

    def is_definition(self) -> bool:
        """Always True: model records are definitions by construction."""
        return True

    def get_children(self) -> list[Any]:
        """Child views in generator order: bases, ctors, methods, fields."""
        rec = self._record
        name = rec["name"]
        children: list[Any] = []
        children += [JsonBase(b, self._model) for b in rec["bases"]]
        children += [JsonCtor(c, self._model, name) for c in rec["ctors"]]
        children += [JsonMethod(m, self._model, name) for m in rec["methods"]]
        children += [JsonField(f, self._model) for f in rec["fields"]]
        return children


class Model:
    """The extractor's JSON model plus a per-USR cursor cache."""

    def __init__(self, data: dict[str, Any]) -> None:
        """Wrap the parsed model JSON document."""
        self.data = data
        self._cursors: dict[str, JsonCursor] = {}

    def cursor_for_usr(self, usr: str | None) -> JsonCursor | None:
        """Return the (cached) class cursor for a USR, or None."""
        if usr is None:
            return None
        if usr not in self._cursors:
            record = self.data["records"].get(usr)
            if record is None:
                return None
            self._cursors[usr] = JsonCursor(usr, record, self)
        return self._cursors[usr]


def load_class_defs(model_path: str,
                    wanted: set[str]) -> dict[str, JsonCursor]:
    """Load class cursors for the wanted class names from a model file.

    Args:
        model_path: Path to the extractor's model.json.
        wanted: Class names to resolve.

    Returns:
        Mapping of class name to its JsonCursor, for names found.
    """
    with open(model_path, encoding="utf-8") as f:
        model = Model(json.load(f))
    found = {}
    for name, usr in model.data["targets"].items():
        if name in wanted:
            cur = model.cursor_for_usr(usr)
            if cur is not None:
                found[name] = cur
    return found


def run_extractor(umbrella_path: str, target_names: list[str],
                  clang_args_list: list[str], out_dir: str) -> str:
    """Build (if needed) and run the ClangSharp extractor.

    Extractor dir: GEN_EXTRACTOR_DIR or ./extractor next to this file.
    Resource dir: GEN_RESOURCE_DIR or the bundled extractor/clang-
    resource (llvm-21 headers, works with libclang 23; see
    extractor/UsdExtractor.csproj header).

    Args:
        umbrella_path: Umbrella header the extractor parses.
        target_names: Class names to extract records for.
        clang_args_list: Clang arguments forwarded to the extractor.
        out_dir: Directory for extractor-targets.txt and model.json.

    Returns:
        The model JSON path.
    """
    here = os.path.dirname(os.path.abspath(__file__))
    ext_dir = os.environ.get("GEN_EXTRACTOR_DIR",
                             os.path.join(here, "extractor"))
    dll = os.path.join(ext_dir, "bin", "Release", "net10.0",
                       "linux-x64", "UsdExtractor.dll")
    home_dotnet = os.path.expanduser("~/.dotnet/dotnet")
    dotnet = home_dotnet if os.path.exists(home_dotnet) else "dotnet"
    if not os.path.exists(dll):
        r = subprocess.run([dotnet, "build", "-c", "Release", "--nologo",
                            "-v", "q", os.path.join(ext_dir,
                                                    "UsdExtractor.csproj")],
                           capture_output=True, text=True, check=False)
        if r.returncode != 0:
            sys.exit(f"extractor build failed:\n{r.stdout}\n{r.stderr}")
    targets_path = os.path.join(out_dir, "extractor-targets.txt")
    with open(targets_path, "w", encoding="utf-8") as f:
        f.write("\n".join(target_names) + "\n")
    model_path = os.path.join(out_dir, "model.json")
    cmd = [dotnet, dll, "--umbrella", umbrella_path,
           "--targets", targets_path, "--out", model_path]
    resource_dir = os.environ.get("GEN_RESOURCE_DIR")
    if resource_dir is None:
        bundled = os.path.join(
            ext_dir, "clang-resource", "usr", "lib", "llvm-21",
            "lib", "clang", "21")
        if os.path.isdir(bundled):
            resource_dir = bundled
    if resource_dir:
        cmd += ["--resource-dir", resource_dir]
    cmd += ["--"] + list(clang_args_list)
    r = subprocess.run(cmd, capture_output=True, text=True, check=False)
    if r.returncode != 0:
        sys.exit(f"extractor failed:\n{r.stdout}\n{r.stderr}")
    print(r.stdout.strip())
    return model_path
