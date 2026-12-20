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
import json
import os
import subprocess
import sys
from types import SimpleNamespace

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
    def __init__(self, node, model):
        self._node = node or {"spelling": "", "kind": "other",
                              "pointee": None, "decl": None}
        self._model = model

    @property
    def spelling(self):
        return self._node["spelling"]

    @property
    def kind(self):
        return _TYPE_KINDS[self._node["kind"]]

    def get_pointee(self):
        return JsonType(self._node.get("pointee"), self._model)

    def get_declaration(self):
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

    def __init__(self, node, model):
        self._node = node
        self._model = model

    @property
    def kind(self):
        return _DECL_KINDS[self._node["kind"]]

    @property
    def spelling(self):
        return self._node["spelling"]

    @property
    def underlying_typedef_type(self):
        return JsonType(self._node.get("underlying"), self._model)

    @property
    def semantic_parent(self):
        return SimpleNamespace(
            kind=_PARENT_KINDS[self._node.get("parentKind", "other")],
            spelling=self._node.get("parentSpelling"))

    def is_definition(self):
        return bool(self._node.get("isDefinition"))


class JsonParam:
    def __init__(self, node, model):
        self._node = node
        self.type = JsonType(node["type"], model)

    @property
    def spelling(self):
        return self._node["name"]

    def get_children(self):
        if self._node.get("hasDefault"):
            # has_default() scans child kind names for "EXPR"/"LITERAL".
            return [SimpleNamespace(kind=CursorKind.UNEXPOSED_EXPR)]
        return []


class JsonMethod:
    def __init__(self, node, model, parent_name):
        self._node = node
        self._model = model
        self._parent_name = parent_name

    @property
    def kind(self):
        return (CursorKind.DESTRUCTOR if self._node.get("destructor")
                else CursorKind.CXX_METHOD)

    @property
    def spelling(self):
        return self._node["name"]

    @property
    def access_specifier(self):
        return _ACCESS[self._node["access"]]

    @property
    def semantic_parent(self):
        return SimpleNamespace(spelling=self._parent_name)

    @property
    def result_type(self):
        return JsonType(self._node.get("resultType"), self._model)

    def get_arguments(self):
        return [JsonParam(p, self._model) for p in self._node["params"]]

    def is_static_method(self):
        return bool(self._node.get("isStatic"))

    def is_pure_virtual_method(self):
        return bool(self._node.get("isPureVirtual"))

    def is_deleted_method(self):
        return bool(self._node.get("isDeleted"))


class JsonCtor:
    def __init__(self, node, model, parent_name=None):
        self._node = node
        self._model = model
        self._parent_name = parent_name

    @property
    def semantic_parent(self):
        return SimpleNamespace(spelling=self._parent_name)

    @property
    def kind(self):
        return CursorKind.CONSTRUCTOR

    @property
    def access_specifier(self):
        return _ACCESS[self._node["access"]]

    def get_arguments(self):
        return [JsonParam(p, self._model) for p in self._node["params"]]

    def is_copy_constructor(self):
        return bool(self._node.get("isCopy"))

    def is_move_constructor(self):
        return bool(self._node.get("isMove"))

    def is_deleted_method(self):
        return bool(self._node.get("isDeleted"))


class JsonBase:
    def __init__(self, node, model):
        self.type = JsonType(node["type"], model)

    @property
    def kind(self):
        return CursorKind.CXX_BASE_SPECIFIER


class JsonField:
    def __init__(self, node, model):
        self.type = JsonType(node["type"], model)

    @property
    def kind(self):
        return CursorKind.FIELD_DECL


class JsonCursor:
    """A class-record definition cursor backed by the JSON model."""

    def __init__(self, usr, record, model):
        self._usr = usr
        self._record = record
        self._model = model
        self.traits = record["traits"]

    @property
    def spelling(self):
        return self._record["name"]

    @property
    def kind(self):
        return (CursorKind.STRUCT_DECL if self._record.get("isStruct")
                else CursorKind.CLASS_DECL)

    @property
    def location(self):
        return SimpleNamespace(
            file=SimpleNamespace(name=self._record.get("file")))

    @property
    def semantic_parent(self):
        return SimpleNamespace(spelling=None)

    def is_definition(self):
        return True

    def get_children(self):
        rec = self._record
        name = rec["name"]
        children = []
        children += [JsonBase(b, self._model) for b in rec["bases"]]
        children += [JsonCtor(c, self._model, name) for c in rec["ctors"]]
        children += [JsonMethod(m, self._model, name) for m in rec["methods"]]
        children += [JsonField(f, self._model) for f in rec["fields"]]
        return children


class Model:
    def __init__(self, data):
        self.data = data
        self._cursors = {}

    def cursor_for_usr(self, usr):
        if usr is None:
            return None
        if usr not in self._cursors:
            record = self.data["records"].get(usr)
            if record is None:
                return None
            self._cursors[usr] = JsonCursor(usr, record, self)
        return self._cursors[usr]


def load_class_defs(model_path, wanted):
    with open(model_path, encoding="utf-8") as f:
        model = Model(json.load(f))
    found = {}
    for name, usr in model.data["targets"].items():
        if name in wanted:
            cur = model.cursor_for_usr(usr)
            if cur is not None:
                found[name] = cur
    return found


def run_extractor(umbrella_path, target_names, clang_args_list, out_dir):
    """Build (if needed) and run the ClangSharp extractor; returns the
    model JSON path. Extractor dir: GEN_EXTRACTOR_DIR or ./extractor
    next to this file. Resource dir: GEN_RESOURCE_DIR or the bundled
    extractor/clang-resource (llvm-21 headers, works with libclang 23;
    see extractor/UsdExtractor.csproj header)."""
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
                           capture_output=True, text=True)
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
    r = subprocess.run(cmd, capture_output=True, text=True)
    if r.returncode != 0:
        sys.exit(f"extractor failed:\n{r.stdout}\n{r.stderr}")
    print(r.stdout.strip())
    return model_path
