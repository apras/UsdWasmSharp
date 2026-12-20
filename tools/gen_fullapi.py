#!/usr/bin/env python3
# ====================================================================
# Stage 2: full-API generator for the typed C# layer over OpenUSD WASM.
#
# From OpenUSD C++ headers (libclang) emit:
#   (a) shim_generated.cpp - one C ABI export per method/ctor, each with
#       try/catch containment (see shim_common.h for the protocol)
#   (b) Generated.cs - typed C# classes (lock inside each method,
#       IDisposable handles, no Wasmtime types in the public surface)
#   (c) coverage.json - generated/excluded counts with reasons
#
# Unlike the pythonnet facade generator, "not exposed to Python" is NOT
# an exclusion reason (implementation is direct C++). Target class set is
# discovered the same way (pxr modules Usd/Sdf/UsdGeom/UsdShade/UsdLux/
# UsdSkel/UsdVol/UsdUI -> same-named C++ class), 183 classes.
#
# Env: USD_INC, TBB_INC, CLANG_INC (as gen_facade.py), OUT_DIR.
# Run with the spike venv python (has clang + pxr).
# ====================================================================
import glob
import importlib
import json
import os
import re
import sys
from collections import Counter

from clang.cindex import Index, CursorKind, TranslationUnit, TypeKind

USD_INC = os.environ.get("USD_INC", "")
TBB_INC = os.environ.get("TBB_INC", "")
CLANG_INC = os.environ.get("CLANG_INC", "")
OUT_DIR = os.environ.get("OUT_DIR", os.path.join(
    os.path.dirname(os.path.abspath(__file__)), "generated"))
if not (USD_INC and TBB_INC and CLANG_INC):
    sys.exit("set USD_INC / TBB_INC / CLANG_INC")

MODULES = ["pxr.Usd", "pxr.Sdf", "pxr.UsdGeom", "pxr.UsdShade",
           "pxr.UsdLux", "pxr.UsdSkel", "pxr.UsdVol", "pxr.UsdUI"]
# Value structs in the C# layer instead of generated handle classes.
EXCLUDE_CLASSES = {"SdfPath", "SdfAssetPath", "UsdTimeCode"}

CS_KEYWORDS = {
    "abstract", "as", "base", "bool", "break", "byte", "case", "catch",
    "char", "checked", "class", "const", "continue", "decimal", "default",
    "delegate", "do", "double", "else", "enum", "event", "explicit",
    "extern", "false", "finally", "fixed", "float", "for", "foreach",
    "goto", "if", "implicit", "in", "int", "interface", "internal", "is",
    "lock", "long", "namespace", "new", "null", "object", "operator",
    "out", "override", "params", "private", "protected", "public",
    "readonly", "ref", "return", "sbyte", "sealed", "short", "sizeof",
    "stackalloc", "static", "string", "struct", "switch", "this", "throw",
    "true", "try", "typeof", "uint", "ulong", "unchecked", "unsafe",
    "ushort", "using", "virtual", "void", "volatile", "while",
}

TARGETS = {}          # cpp class -> (header, module, py name)
TRAITS = {}           # cpp class -> dict(abstract, default_ctor, copyable)
HANDLE_SPECS = set()  # (cpp type spelling, class) needing decode/encode overloads
STORAGE = {}          # cpp class -> canonical storage type spelling
DECODE_SPECS = {}     # cpp type spelling -> impl expression template
COVERAGE = Counter()
EXCLUDED = Counter()


# --------------------------------------------------------------------
# small helpers (adapted from gen_facade.py)
# --------------------------------------------------------------------
def base_name(spelling: str) -> str:
    s = spelling.strip()
    s = re.sub(r"^(const\s+)", "", s)
    s = s.rstrip("&* ").strip()
    if "<" in s:
        s = s[:s.index("<")]
    return s.split("::")[-1].strip()


def split_template_args(inner: str):
    parts, depth, cur = [], 0, ""
    for ch in inner:
        if ch == "<":
            depth += 1
        elif ch == ">":
            depth -= 1
        if ch == "," and depth == 0:
            parts.append(cur.strip())
            cur = ""
        else:
            cur += ch
    if cur.strip():
        parts.append(cur.strip())
    return parts


def clang_args():
    cpp_inc = glob.glob("/usr/include/c++/*")[0]
    ver = cpp_inc.rstrip("/").split("/")[-1]
    return ["-x", "c++", "-std=c++17",
            f"-I{CLANG_INC}", f"-I{USD_INC}", f"-I{TBB_INC}",
            f"-I{cpp_inc}",
            f"-I/usr/include/x86_64-linux-gnu/c++/{ver}",
            "-I/usr/include/x86_64-linux-gnu"]


def build_header_index():
    index = {}
    pat = re.compile(
        r"class\s+(?:[A-Za-z_][A-Za-z0-9_]*\s+)?(Usd\w+|Sdf\w+)\s*(?:final\s*)?(?::|\{)")
    for root, _dirs, files in os.walk(USD_INC):
        for fn in files:
            if not fn.endswith(".h"):
                continue
            path = os.path.join(root, fn)
            try:
                text = open(path, encoding="utf-8", errors="ignore").read()
            except OSError:
                continue
            for m in pat.finditer(text):
                if text[max(0, m.start() - 6):m.start()].rstrip().endswith("enum"):
                    continue
                index.setdefault(m.group(1), path)
    return index


def discover_targets(header_index):
    targets, not_found = {}, []
    for mod_name in MODULES:
        mod = importlib.import_module(mod_name)
        prefix = mod_name.split(".")[-1]
        for py_name in dir(mod):
            obj = getattr(mod, py_name)
            if not isinstance(obj, type) or getattr(obj, "__module__", None) != mod_name:
                continue
            if py_name.startswith("_"):
                continue
            cpp_name = prefix + py_name
            if cpp_name in EXCLUDE_CLASSES:
                continue
            header = header_index.get(cpp_name)
            if header is None:
                not_found.append(f"{mod_name}.{py_name}")
                continue
            targets[cpp_name] = (header, mod_name, py_name)
    return targets, not_found


def collect_class_defs(tu, wanted):
    found = {}
    stack = [tu.cursor]
    while stack:
        cur = stack.pop()
        if cur.kind in (CursorKind.CLASS_DECL, CursorKind.STRUCT_DECL) \
                and cur.spelling in wanted and cur.is_definition() \
                and cur.spelling not in found:
            found[cur.spelling] = cur
        stack.extend(cur.get_children())
    return found


def collect_members(class_cursor):
    """Public methods/ctors, derived class first (flattened, deduped)."""
    methods, ctors = {}, {}
    method_order, ctor_order = [], []

    def add(cur, own=False):
        for child in cur.get_children():
            if child.kind == CursorKind.CXX_METHOD:
                if str(child.access_specifier) != "AccessSpecifier.PUBLIC":
                    continue
                name = child.spelling
                if not name or name.startswith("operator") or name.startswith("~"):
                    continue
                params = list(child.get_arguments())
                key = (name, tuple(p.type.spelling for p in params))
                if key not in methods:
                    methods[key] = (child, params)
                    method_order.append(key)
            elif child.kind == CursorKind.CONSTRUCTOR and own:
                if str(child.access_specifier) != "AccessSpecifier.PUBLIC":
                    continue
                if child.is_copy_constructor() or child.is_move_constructor():
                    continue
                params = list(child.get_arguments())
                key = tuple(p.type.spelling for p in params)
                if key not in ctors:
                    ctors[key] = (child, params)
                    ctor_order.append(key)

    def walk(cur, own=False):
        add(cur, own)
        for child in cur.get_children():
            if child.kind == CursorKind.CXX_BASE_SPECIFIER:
                base = child.type.get_declaration()
                if base and base.is_definition():
                    walk(base)

    walk(class_cursor, own=True)
    return [methods[k] for k in method_order], [ctors[k] for k in ctor_order]


def has_default(parm) -> bool:
    for c in parm.get_children():
        n = c.kind.name
        if "EXPR" in n or "LITERAL" in n or n in (
                "UNARY_OPERATOR", "BINARY_OPERATOR", "CONDITIONAL_OPERATOR",
                "INIT_LIST_EXPR", "PAREN_EXPR", "ARRAY_SUBSCRIPT_EXPR"):
            return True
    return False


def arg_name(parm, i):
    name = parm.spelling
    if not name or not re.match(r"^[A-Za-z_][A-Za-z0-9_]*$", name):
        name = f"arg{i}"
    if name in CS_KEYWORDS:
        name = "@" + name
    return name


_file_text_cache = {}


def _cursor_text(cur):
    try:
        ext = cur.extent
        path = ext.start.file.name
        if path not in _file_text_cache:
            _file_text_cache[path] = open(path, encoding="utf-8",
                                          errors="ignore").read()
        return _file_text_cache[path][ext.start.offset:ext.end.offset]
    except Exception:
        return ""


_traits_memo = {}


# Member types that make the implicit copy ctor deleted even though the
# field-type recursion cannot resolve them (template specializations such
# as std::unique_ptr<T> have no usable declaration to recurse into).
# "atomic" was already special-cased inline; it lives here now too.
_NONCOPYABLE_MEMBER_TOKENS = (
    "std::unique_ptr", "std::mutex", "std::recursive_mutex",
    "std::condition_variable", "std::unique_lock", "std::lock_guard",
    "std::scoped_lock", "std::atomic")


def _member_forbids_copy(spelling):
    return any(tok in spelling for tok in _NONCOPYABLE_MEMBER_TOKENS)


def class_traits(cursor, depth=0):
    key = cursor.spelling + "@" + (cursor.location.file.name
                                   if cursor.location.file else "")
    if key in _traits_memo:
        return _traits_memo[key]
    if depth > 8:
        return {"abstract": False, "default_ctor": True,
                "copyable": True, "movable": True}
    _traits_memo[key] = {"abstract": False, "default_ctor": True,
                         "copyable": True, "movable": True}  # cycle guard
    bases = []
    members = []
    own_pure = set()
    own_declared = set()
    for child in cursor.get_children():
        if child.kind in (CursorKind.CXX_METHOD, CursorKind.DESTRUCTOR):
            nm = "~" if child.kind == CursorKind.DESTRUCTOR else child.spelling
            own_declared.add(nm)
            if child.is_pure_virtual_method():
                own_pure.add(nm)
    base_pure = set()
    stack = [cursor]
    seen = set()
    while stack:
        cur = stack.pop()
        if id(cur) in seen:
            continue
        seen.add(id(cur))
        for child in cur.get_children():
            if cur is not cursor and child.kind in (
                    CursorKind.CXX_METHOD, CursorKind.DESTRUCTOR) \
                    and child.is_pure_virtual_method():
                base_pure.add("~" if child.kind == CursorKind.DESTRUCTOR
                              else child.spelling)
            elif child.kind == CursorKind.CXX_BASE_SPECIFIER:
                base = child.type.get_declaration()
                if base and base.is_definition():
                    bases.append(base)
                    stack.append(base)
    abstract = bool(own_pure) or bool(base_pure - own_declared)
    for child in cursor.get_children():
        if child.kind == CursorKind.FIELD_DECL:
            members.append(child)
    default_ctor = False
    copy_declared = copy_bad = False
    move_declared = move_bad = False
    has_any_ctor = False
    for child in cursor.get_children():
        if child.kind != CursorKind.CONSTRUCTOR:
            continue
        has_any_ctor = True
        public = str(child.access_specifier) == "AccessSpecifier.PUBLIC"
        deleted = child.is_deleted_method() or "delete" in _cursor_text(child)
        params = list(child.get_arguments())
        if public and not deleted and (not params or all(has_default(q) for q in params)):
            default_ctor = True
        if child.is_copy_constructor():
            copy_declared = True
            if deleted or not public:
                copy_bad = True
        if child.is_move_constructor():
            move_declared = True
            if deleted or not public:
                move_bad = True
    if not has_any_ctor:
        default_ctor = True
    copyable = not copy_bad and not (move_declared and not copy_declared)
    movable = not move_bad and not (copy_declared and not move_declared)
    # Implicit copy/move/default are deleted if a base/member forbids it
    # (only matters when not user-declared usable).
    def sub_traits(decl):
        if decl is None or not decl.is_definition():
            return None
        if decl.kind not in (CursorKind.CLASS_DECL, CursorKind.STRUCT_DECL):
            return None
        return class_traits(decl, depth + 1)
    if not copy_declared:
        for b in bases:
            bt = sub_traits(b)
            if bt and not bt["copyable"]:
                copyable = False
        for m in members:
            if _member_forbids_copy(m.type.spelling):
                copyable = False
            mt = sub_traits(m.type.get_declaration())
            if mt and not mt["copyable"]:
                copyable = False
    if not move_declared:
        for b in bases:
            bt = sub_traits(b)
            if bt and not bt["movable"]:
                movable = False
        for m in members:
            if "atomic" in m.type.spelling:
                movable = False
            mt = sub_traits(m.type.get_declaration())
            if mt and not mt["movable"]:
                movable = False
    traits = {"abstract": abstract, "default_ctor": default_ctor,
              "copyable": copyable, "movable": movable}
    _traits_memo[key] = traits
    return traits


def finalize_traits(traits):
    """Align the stored per-target traits with std::is_* semantics: an
    abstract class is neither copy-constructible nor default-constructible
    (std::is_copy_constructible_v / is_default_constructible_v are false
    for abstract classes). Applied only where main() stores TRAITS; the
    recursion inside class_traits() keeps the declaration-based view so
    derived classes of an abstract base are judged on their own merits.
    Verified output-neutral by the oracle sweep (ORACLE-SWEEP.md)."""
    t = dict(traits)
    if t.get("abstract"):
        t["copyable"] = False
        t["default_ctor"] = False
    return t


def storage_copyable(cls):
    # RefPtr/Handle storage is always copyable/default-constructible.
    if STORAGE[cls] != cls:
        return True
    t = TRAITS.get(cls, {})
    return bool(t.get("copyable")) and not t.get("abstract")


def determine_storage():
    """Canonical stored type per class: RefPtr/Handle where the C++ API
    uses one, otherwise the value class itself."""
    sdf_handles, refptrs, typedefs = set(), set(), set()
    weakbase_classes = set()
    sharedptr_refptrs = set()
    for root, _dirs, files in os.walk(USD_INC):
        for fn in files:
            if not fn.endswith(".h"):
                continue
            text = open(os.path.join(root, fn), encoding="utf-8",
                        errors="ignore").read()
            sdf_handles.update(re.findall(r"SDF_DECLARE_HANDLES\((\w+)\)", text))
            refptrs.update(re.findall(
                r"TF_DECLARE_(?:WEAK_AND_)?REF_PTRS\((\w+)\)", text))
            typedefs.update(re.findall(
                r"(?:typedef|using)\s+[^;=]*?\b((?:Usd|Sdf)\w*(?:RefPtr|Handle))\b\s*(?:=|;)",
                text))
            weakbase_classes.update(re.findall(
                r"class\s+(\w+)\s*(?::[^\{]*?\bTf(?:Weak|Ref)Base\b)",
                text, re.S))
            sharedptr_refptrs.update(re.findall(
                r"(?:using|typedef)\s+(?:std::shared_ptr<[^>]+>\s+)?(\w+RefPtr)\s*(?:=\s*std::shared_ptr|;)",
                text))
    for cls in TARGETS:
        if cls in sdf_handles and cls != "SdfLayer":
            STORAGE[cls] = cls + "Handle"
        elif (cls in refptrs or cls + "RefPtr" in typedefs) \
                and (cls in weakbase_classes
                     or cls + "RefPtr" in sharedptr_refptrs):
            STORAGE[cls] = cls + "RefPtr"
        elif cls + "Handle" in typedefs:
            STORAGE[cls] = cls + "Handle"
        else:
            STORAGE[cls] = cls


# --------------------------------------------------------------------
# Type classification.
# info dict: cs, kind, cpp (canonical C++ spelling for decode),
#            elem/key/val (sub-infos), cls (target class), wr/rd names.
# Returns None if not marshalable; reason via classify_reason().
# --------------------------------------------------------------------
SCALARS = {
    # spelling base -> (cs type, cpp decode type, writer, reader)
    "bool": ("bool", "bool", "WriteBool", "ReadBool"),
    "char": ("char", "char", "WriteChar", "ReadChar"),
    "signed char": ("sbyte", "int8_t", "WriteSByte", "ReadSByte"),
    "unsigned char": ("byte", "uint8_t", "WriteByte", "ReadByte"),
    "short": ("short", "int16_t", "WriteShort", "ReadShort"),
    "unsigned short": ("ushort", "uint16_t", "WriteUShort", "ReadUShort"),
    "int": ("int", "int32_t", "WriteInt", "ReadInt"),
    "unsigned int": ("uint", "uint32_t", "WriteUInt", "ReadUInt"),
    "long": ("long", "int64_t", "WriteLong", "ReadLong"),
    "unsigned long": ("ulong", "uint64_t", "WriteULong", "ReadULong"),
    "long long": ("long", "int64_t", "WriteLong", "ReadLong"),
    "unsigned long long": ("ulong", "uint64_t", "WriteULong", "ReadULong"),
    "int8_t": ("sbyte", "int8_t", "WriteSByte", "ReadSByte"),
    "uint8_t": ("byte", "uint8_t", "WriteByte", "ReadByte"),
    "int16_t": ("short", "int16_t", "WriteShort", "ReadShort"),
    "uint16_t": ("ushort", "uint16_t", "WriteUShort", "ReadUShort"),
    "int32_t": ("int", "int32_t", "WriteInt", "ReadInt"),
    "uint32_t": ("uint", "uint32_t", "WriteUInt", "ReadUInt"),
    "int64_t": ("long", "int64_t", "WriteLong", "ReadLong"),
    "uint64_t": ("ulong", "uint64_t", "WriteULong", "ReadULong"),
    "size_t": ("ulong", "uint64_t", "WriteULong", "ReadULong"),
    "ptrdiff_t": ("long", "int64_t", "WriteLong", "ReadLong"),
    "float": ("float", "float", "WriteFloat", "ReadFloat"),
    "double": ("double", "double", "WriteDouble", "ReadDouble"),
    "GfHalf": ("float", "GfHalf", "WriteFloat", "ReadFloat"),
}

GF_TYPES = {
    # cpp -> (cs struct, writer, reader)
    "GfVec2f": ("Vec2f", "WriteVec2f", "ReadVec2f"),
    "GfVec3f": ("Vec3f", "WriteVec3f", "ReadVec3f"),
    "GfVec4f": ("Vec4f", "WriteVec4f", "ReadVec4f"),
    "GfVec2d": ("Vec2d", "WriteVec2d", "ReadVec2d"),
    "GfVec3d": ("Vec3d", "WriteVec3d", "ReadVec3d"),
    "GfVec4d": ("Vec4d", "WriteVec4d", "ReadVec4d"),
    "GfVec2i": ("Vec2i", "WriteVec2i", "ReadVec2i"),
    "GfVec3i": ("Vec3i", "WriteVec3i", "ReadVec3i"),
    "GfVec4i": ("Vec4i", "WriteVec4i", "ReadVec4i"),
    "GfVec2h": ("Vec2h", "WriteVec2h", "ReadVec2h"),
    "GfVec3h": ("Vec3h", "WriteVec3h", "ReadVec3h"),
    "GfVec4h": ("Vec4h", "WriteVec4h", "ReadVec4h"),
    "GfMatrix2d": ("Matrix2d", "WriteMatrix2d", "ReadMatrix2d"),
    "GfMatrix3d": ("Matrix3d", "WriteMatrix3d", "ReadMatrix3d"),
    "GfMatrix4d": ("Matrix4d", "WriteMatrix4d", "ReadMatrix4d"),
    "GfMatrix2f": ("Matrix2f", "WriteMatrix2f", "ReadMatrix2f"),
    "GfMatrix3f": ("Matrix3f", "WriteMatrix3f", "ReadMatrix3f"),
    "GfMatrix4f": ("Matrix4f", "WriteMatrix4f", "ReadMatrix4f"),
    "GfQuatf": ("Quatf", "WriteQuatf", "ReadQuatf"),
    "GfQuatd": ("Quatd", "WriteQuatd", "ReadQuatd"),
    "GfQuath": ("Quath", "WriteQuath", "ReadQuath"),
    "GfRange1f": ("Range1f", "WriteRange1f", "ReadRange1f"),
    "GfRange1d": ("Range1d", "WriteRange1d", "ReadRange1d"),
    "GfRange2f": ("Range2f", "WriteRange2f", "ReadRange2f"),
    "GfRange2d": ("Range2d", "WriteRange2d", "ReadRange2d"),
    "GfRange3f": ("Range3f", "WriteRange3f", "ReadRange3f"),
    "GfRange3d": ("Range3d", "WriteRange3d", "ReadRange3d"),
    "GfRay": ("Ray", "WriteRay", "ReadRay"),
    "GfBBox3d": ("BBox3d", "WriteBBox3d", "ReadBBox3d"),
    "GfInterval": ("Interval", "WriteInterval", "ReadInterval"),
    "PurposeInfo": ("PurposeInfo", "WritePurposeInfo", "ReadPurposeInfo"),
}


def resolve_typedef(ctype):
    """Follow typedef/alias declarations to the underlying type.
    Returns (type, was_typedef_name or None)."""
    seen = 0
    name = None
    while seen < 8:
        decl = ctype.get_declaration()
        if decl is not None and decl.kind in (
                CursorKind.TYPEDEF_DECL, CursorKind.TYPE_ALIAS_DECL):
            name = decl.spelling
            ctype = decl.underlying_typedef_type
            seen += 1
            continue
        break
    return ctype, name


def is_enum(ctype):
    decl = ctype.get_declaration()
    return decl is not None and decl.kind == CursorKind.ENUM_DECL


def handle_candidate(bn):
    """Target class for a type base name, stripping RefPtr/Handle/etc."""
    if bn in TARGETS:
        return bn
    for suffix in ("ConstRefPtr", "ConstPtr", "RefPtr", "WeakPtr",
                   "Handle", "Ptr"):
        if bn.endswith(suffix) and bn[: -len(suffix)] in TARGETS:
            return bn[: -len(suffix)]
    return None


def classify(ctype, depth=0):
    """Classify a clang Type (already stripped of ref/pointer by caller
    for the top level; nested types come from spelling parse)."""
    if depth > 6:
        return None
    spelling = ctype.spelling.strip()
    return classify_spelling(spelling, ctype, depth)


def classify_spelling(spelling, ctype=None, depth=0):
    s = spelling.strip()
    s = re.sub(r"^(const\s+)", "", s)
    s = re.sub(r"^(class|struct|enum)\s+", "", s)
    s = re.sub(r"\s+const$", "", s)
    s = s.rstrip("& ").strip()
    if not s or s == "void":
        return None
    if "*" in s:
        return None
    # function types / callbacks
    if "(" in s:
        return None

    if base_name(s).endswith(("ConstPtr", "ConstRefPtr", "ConstHandle")):
        return None
    # Resolve typedef via clang when available (top level only).
    if ctype is not None:
        resolved, td_name = resolve_typedef(ctype)
        if td_name is not None:
            rs = resolved.spelling.strip()
            # Keep handle/refptr typedefs as handle types (storage form),
            # expand everything else (vectors, maps, scalars, ...).
            bn = base_name(s)
            cls = handle_candidate(bn)
            if cls and (bn.endswith("Handle") or bn.endswith("RefPtr")
                        or bn.endswith("WeakPtr") or bn.endswith("Ptr")):
                return handle_info(cls, s)
            if rs != s:
                return classify_spelling(rs, None, depth + 1)

    bn = base_name(s)

    if ctype is not None and is_enum(ctype):
        decl = ctype.get_declaration()
        parent = decl.semantic_parent if decl else None
        if parent is not None and parent.kind in (
                CursorKind.CLASS_DECL, CursorKind.STRUCT_DECL):
            cpp = f"{parent.spelling}::{decl.spelling}"
        else:
            cpp = s
        return {"cs": "int", "kind": "enum", "cpp": cpp}
    if bn in SCALARS and "<" not in s:
        cs, cpp, wr, rd = SCALARS[bn]
        return {"cs": cs, "kind": "scalar", "cpp": cpp, "wr": wr, "rd": rd}
    if bn == "string" or "basic_string" in s:
        return {"cs": "string", "kind": "string", "cpp": "std::string",
                "wr": "WriteString", "rd": "ReadString"}
    if bn == "TfToken":
        return {"cs": "string", "kind": "token", "cpp": "TfToken",
                "wr": "WriteToken", "rd": "ReadToken"}
    if bn == "SdfPath":
        return {"cs": "string", "kind": "path", "cpp": "SdfPath",
                "wr": "WritePath", "rd": "ReadPath"}
    if bn == "SdfAssetPath":
        return {"cs": "UsdAssetPath", "kind": "assetpath",
                "cpp": "SdfAssetPath", "wr": "WriteAssetPath",
                "rd": "ReadAssetPath"}
    if bn == "UsdTimeCode":
        return {"cs": "UsdTimeCode", "kind": "timecode",
                "cpp": "UsdTimeCode", "wr": "WriteTimeCode",
                "rd": "ReadTimeCode"}
    if bn == "VtValueRef":
        return {"cs": "object?", "kind": "value", "cpp": "VtValue",
                "wr": "WriteValue", "rd": "ReadValue", "valueref": True}
    if bn == "VtValue":
        return {"cs": "object?", "kind": "value", "cpp": "VtValue",
                "wr": "WriteValue", "rd": "ReadValue"}
    if bn == "VtDictionary":
        return {"cs": "Dictionary<string, object?>", "kind": "dict",
                "cpp": "VtDictionary", "wr": "WriteDict", "rd": "ReadDict"}
    if bn in GF_TYPES:
        cs, wr, rd = GF_TYPES[bn]
        cpp = "UsdGeomImageable::PurposeInfo" if bn == "PurposeInfo" else bn
        return {"cs": cs, "kind": "gf", "cpp": cpp, "wr": wr, "rd": rd}
    if bn == "UsdPrimRange":
        return {"cs": "IReadOnlyList<UsdPrim>", "kind": "primrange",
                "cpp": "UsdPrimRange"}

    # Templates
    m = re.match(r"(?:std::)?(vector|set|unordered_set)<\s*(.+)>$", s)
    if m:
        elem = classify_spelling(split_template_args(m.group(2))[0],
                                 None, depth + 1)
        if elem is None:
            return None
        if elem["kind"] == "handle" and not storage_copyable(elem["cls"]):
            return None
        cpp = normalize_cpp(s if s.startswith("std::") else f"std::{s}")
        register_decode_spec(cpp, m.group(1), elem)
        return {"cs": f"IReadOnlyList<{elem['cs']}>", "kind": "list",
                "cpp": cpp, "elem": elem}
    m = re.match(r"VtArray<\s*(.+)>$", s)
    if m:
        elem = classify_spelling(m.group(1), None, depth + 1)
        if elem is None:
            return None
        if elem["kind"] == "handle" and not storage_copyable(elem["cls"]):
            return None
        cpp = f"VtArray<{elem['cpp']}>"
        register_decode_spec(cpp, "vtarray", elem)
        return {"cs": f"IReadOnlyList<{elem['cs']}>", "kind": "list",
                "cpp": cpp, "elem": elem}
    m = re.match(r"(?:std::)?(map|unordered_map)<\s*(.+)>$", s)
    if m:
        kv = split_template_args(m.group(2))
        if len(kv) < 2:
            return None
        k = classify_spelling(kv[0], None, depth + 1)
        v = classify_spelling(kv[1], None, depth + 1)
        if k is None or v is None or k["kind"] not in (
                "string", "token", "path", "scalar", "enum"):
            return None
        cpp = normalize_cpp(s if s.startswith("std::") else f"std::{s}")
        register_decode_spec(cpp, m.group(1), (k, v))
        return {"cs": f"Dictionary<{k['cs']}, {v['cs']}>", "kind": "map",
                "cpp": cpp, "key": k, "val": v}
    m = re.match(r"(?:std::)?pair<\s*(.+)>$", s)
    if m:
        ab = split_template_args(m.group(1))
        if len(ab) != 2:
            return None
        a = classify_spelling(ab[0], None, depth + 1)
        b = classify_spelling(ab[1], None, depth + 1)
        if a is None or b is None:
            return None
        cpp = f"std::pair<{a['cpp']}, {b['cpp']}>"
        register_decode_spec(cpp, "pair", (a, b))
        return {"cs": f"({a['cs']}, {b['cs']})", "kind": "pair",
                "cpp": cpp, "key": a, "val": b}
    m = re.match(r"(?:std::)?optional<\s*(.+)>$", s)
    if m:
        elem = classify_spelling(m.group(1), None, depth + 1)
        if elem is None or elem["kind"] in ("list", "map", "pair", "dict"):
            return None
        cpp = f"std::optional<{elem['cpp']}>"
        register_decode_spec(cpp, "optional", elem)
        cs = elem["cs"] if elem["cs"].endswith("?") else elem["cs"] + "?"
        return {"cs": cs, "kind": "optional", "cpp": cpp, "elem": elem}
    m = re.match(r"(?:TfRefPtr|TfWeakPtr|SdfHandle|std::shared_ptr)<\s*(.+)>$", s)
    if m:
        inner = m.group(1).strip()
        if inner.startswith("const "):
            return None  # const refptr: cannot store as mutable storage
        cls = handle_candidate(base_name(inner))
        if cls:
            return handle_info(cls, s)
        return None

    # *Vector / *Set / *Array typedef spellings that clang didn't resolve
    # (nested template arguments): map known element names.
    for suffix, tmpl in (("Vector", "std::vector"), ("Set", "std::set")):
        if bn.endswith(suffix) and len(bn) > len(suffix):
            elem_bn = bn[: -len(suffix)]
            elem = classify_spelling(elem_bn, None, depth + 1)
            if elem is not None:
                cpp = f"{tmpl}<{elem['cpp']}>"
                register_decode_spec(cpp, tmpl.split("::")[-1], elem)
                return {"cs": f"IReadOnlyList<{elem['cs']}>", "kind": "list",
                        "cpp": cpp, "elem": elem}
    if bn.startswith("Vt") and bn.endswith("Array"):
        elem_bn = bn[2: -len("Array")]
        elem_map = {"Bool": "bool", "Int": "int", "Int64": "int64_t",
                    "UInt": "unsigned int", "UInt64": "uint64_t",
                    "Float": "float", "Double": "double", "Half": "GfHalf",
                    "String": "std::string", "Token": "TfToken",
                    "Vec2f": "GfVec2f", "Vec3f": "GfVec3f", "Vec4f": "GfVec4f",
                    "Vec2d": "GfVec2d", "Vec3d": "GfVec3d", "Vec4d": "GfVec4d",
                    "Vec2i": "GfVec2i", "Vec3i": "GfVec3i", "Vec4i": "GfVec4i",
                    "Vec2h": "GfVec2h", "Vec3h": "GfVec3h", "Vec4h": "GfVec4h",
                    "Matrix2d": "GfMatrix2d", "Matrix3d": "GfMatrix3d",
                    "Matrix4d": "GfMatrix4d", "Matrix2f": "GfMatrix2f",
                    "Matrix3f": "GfMatrix3f", "Matrix4f": "GfMatrix4f",
                    "Quatf": "GfQuatf", "Quatd": "GfQuatd", "Quath": "GfQuath",
                    "Range1f": "GfRange1f", "Range1d": "GfRange1d",
                    "Range2f": "GfRange2f", "Range2d": "GfRange2d",
                    "Range3f": "GfRange3f", "Range3d": "GfRange3d"}
        if elem_bn in elem_map:
            elem = classify_spelling(elem_map[elem_bn], None, depth + 1)
            cpp = f"VtArray<{elem['cpp']}>"
            register_decode_spec(cpp, "vtarray", elem)
            return {"cs": f"IReadOnlyList<{elem['cs']}>", "kind": "list",
                    "cpp": cpp, "elem": elem}
        return None

    cls = handle_candidate(bn)
    if cls:
        # Plain class name (value or refbase). If storage is RefPtr/Handle
        # but the type is the bare class, a by-value/ref parameter cannot
        # be satisfied from storage -> not marshalable in that form.
        if bn == cls and STORAGE[cls] != cls:
            return None
        return handle_info(cls, s)
    return None


VT_ARRAY_TYPEDEFS = {
    "VtBoolArray": "VtArray<bool>", "VtIntArray": "VtArray<int>",
    "VtInt64Array": "VtArray<int64_t>", "VtUIntArray": "VtArray<unsigned int>",
    "VtUInt64Array": "VtArray<uint64_t>", "VtFloatArray": "VtArray<float>",
    "VtDoubleArray": "VtArray<double>", "VtHalfArray": "VtArray<GfHalf>",
    "VtStringArray": "VtArray<std::string>", "VtTokenArray": "VtArray<TfToken>",
    "VtVec2fArray": "VtArray<GfVec2f>", "VtVec3fArray": "VtArray<GfVec3f>",
    "VtVec4fArray": "VtArray<GfVec4f>", "VtVec2dArray": "VtArray<GfVec2d>",
    "VtVec3dArray": "VtArray<GfVec3d>", "VtVec4dArray": "VtArray<GfVec4d>",
    "VtVec2iArray": "VtArray<GfVec2i>", "VtVec3iArray": "VtArray<GfVec3i>",
    "VtVec4iArray": "VtArray<GfVec4i>", "VtVec2hArray": "VtArray<GfVec2h>",
    "VtVec3hArray": "VtArray<GfVec3h>", "VtVec4hArray": "VtArray<GfVec4h>",
    "VtMatrix2dArray": "VtArray<GfMatrix2d>",
    "VtMatrix3dArray": "VtArray<GfMatrix3d>",
    "VtMatrix4dArray": "VtArray<GfMatrix4d>",
    "VtMatrix2fArray": "VtArray<GfMatrix2f>",
    "VtMatrix3fArray": "VtArray<GfMatrix3f>",
    "VtMatrix4fArray": "VtArray<GfMatrix4f>",
    "VtQuatfArray": "VtArray<GfQuatf>", "VtQuatdArray": "VtArray<GfQuatd>",
    "VtQuathArray": "VtArray<GfQuath>", "VtRange1fArray": "VtArray<GfRange1f>",
    "VtRange1dArray": "VtArray<GfRange1d>",
    "VtRange2fArray": "VtArray<GfRange2f>",
    "VtRange2dArray": "VtArray<GfRange2d>",
    "VtRange3fArray": "VtArray<GfRange3f>",
    "VtRange3dArray": "VtArray<GfRange3d>",
}


def normalize_cpp(s):
    s = re.sub(r"pxrInternal_v0_\d+_\d+__pxrReserved__::", "", s)
    s = re.sub(r"\b(class|struct|enum)\s+", "", s)
    for td, real in VT_ARRAY_TYPEDEFS.items():
        s = re.sub(r"\b" + td + r"\b", real, s)
    return s.strip()


def handle_info(cls, spelling):
    bn = base_name(spelling)
    if bn == cls:
        cpp = cls
    elif "<" in spelling:
        cpp = re.sub(r"pxrInternal_v0_\d+_\d+__pxrReserved__::", "",
                     spelling.strip())
    else:
        cpp = bn
    if STORAGE[cls] == cls + "RefPtr" and cpp == cls + "Ptr":
        cpp = cls + "WeakPtr"
    HANDLE_SPECS.add((cpp, cls))
    return {"cs": cls, "kind": "handle", "cpp": cpp, "cls": cls,
            "spelling": spelling}


def register_decode_spec(cpp, container, sub):
    if cpp in DECODE_SPECS:
        return
    if container in ("vector", "set", "unordered_set"):
        impl = f"decodeListImpl<{cpp}, {sub['cpp']}>(r)"
    elif container == "vtarray":
        impl = f"decodeVtArrayImpl<{sub['cpp']}>(r)"
    elif container in ("map", "unordered_map"):
        impl = f"decodeMapImpl<{cpp}, {sub[0]['cpp']}, {sub[1]['cpp']}>(r)"
    elif container == "pair":
        impl = f"decodePairImpl<{sub[0]['cpp']}, {sub[1]['cpp']}>(r)"
    elif container == "optional":
        impl = f"decodeOptionalImpl<{sub['cpp']}>(r)"
    else:
        return
    DECODE_SPECS[cpp] = impl


# --------------------------------------------------------------------
# C# write/read expression generation
# --------------------------------------------------------------------
def cs_write(info, var, depth=0):
    k = info["kind"]
    if k in ("scalar", "string", "token", "path", "assetpath",
             "timecode", "gf"):
        return f"__w.{info['wr']}({var})"
    if k == "enum":
        return f"__w.WriteLong({var})"
    if k == "value":
        return f"__w.WriteValue({var})"
    if k == "dict":
        return f"__w.WriteDict({var})"
    if k == "handle":
        return f"__w.WriteHandle({var})"
    if k == "list":
        e = f"__e{depth}"
        return (f"__w.WriteList({var}, {e} => "
                f"{cs_write(info['elem'], e, depth + 1)})")
    if k == "map":
        kk, vv = f"__k{depth}", f"__v{depth}"
        return (f"__w.WriteMap({var}, {kk} => "
                f"{cs_write(info['key'], kk, depth + 1)}, "
                f"{vv} => {cs_write(info['val'], vv, depth + 1)})")
    if k == "pair":
        a, b = f"__a{depth}", f"__b{depth}"
        return (f"__w.WritePair({var}, {a} => "
                f"{cs_write(info['key'], a, depth + 1)}, "
                f"{b} => {cs_write(info['val'], b, depth + 1)})")
    if k == "optional":
        e = f"__e{depth}"
        return (f"__w.WriteOptional({var}, {e} => "
                f"{cs_write(info['elem'], e, depth + 1)})")
    raise AssertionError(k)


def cs_read(info, depth=0):
    k = info["kind"]
    if k in ("scalar", "string", "token", "path", "assetpath",
             "timecode", "gf"):
        return f"__r.{info['rd']}()"
    if k == "enum":
        return "__r.ReadInt()"
    if k == "value":
        return "__r.ReadValue()"
    if k == "dict":
        return "__r.ReadDict()"
    if k == "handle":
        return f"new {info['cls']}(__r.ReadHandle())"
    if k == "list":
        return f"__r.ReadList(() => {cs_read(info['elem'], depth + 1)})"
    if k == "map":
        return (f"__r.ReadMap(() => {cs_read(info['key'], depth + 1)}, "
                f"() => {cs_read(info['val'], depth + 1)})")
    if k == "pair":
        return (f"__r.ReadPair(() => {cs_read(info['key'], depth + 1)}, "
                f"() => {cs_read(info['val'], depth + 1)})")
    if k == "optional":
        return f"__r.ReadOptional(() => {cs_read(info['elem'], depth + 1)})"
    if k == "primrange":
        return "__r.ReadList(() => new UsdPrim(__r.ReadHandle()))"
    raise AssertionError(k)


def cpp_decode_expr(info):
    if info["kind"] == "enum":
        return f"({info['cpp']})decodeAs<int64_t>(r)"
    return f"decodeAs<{info['cpp']}>(r)"


def cpp_encode_stmt(info, var, move_ok=True):
    """Statement(s) encoding `var` (C++ value) into Writer w."""
    k = info["kind"]
    if k == "handle" and info.get("ptr_return"):
        cls = info["cls"]
        return (f'if ({var}) encodeHandleShared(w, '
                f'std::make_shared<{cls}>(*{var}), "{cls}"); '
                f'else {{ w.u8(THandle); w.pod<int32_t>(0); }}')
    if k == "handle":
        cls = info["cls"]
        storage = STORAGE[cls]
        if info["cpp"] != cls and storage != cls:
            return f"encodeAs(w, {var});"
        nullable = "true" if storage != cls else "false"
        expr = f"std::move({var})" if move_ok else var
        return (f'encodeHandle<{storage}, {nullable}>'
                f'(w, {storage}({expr}), "{cls}");')
    if k == "enum":
        return f"encodeAs(w, (int64_t){var});"
    if k == "primrange":
        return ("{ std::vector<UsdPrim> _prims; "
                f"for (const UsdPrim& _p : {var}) _prims.push_back(_p); "
                "encodeAs(w, _prims); }")
    if k == "optional" and info["elem"]["kind"] == "handle":
        cls = info["elem"]["cls"]
        storage = STORAGE[cls]
        nullable = "true" if storage != cls else "false"
        return (f"if ({var}) encodeHandle<{storage}, {nullable}>"
                f"(w, {storage}(*{var}), \"{cls}\"); "
                "else w.u8(TNone);")
    return f"encodeAs(w, {var});"


# --------------------------------------------------------------------
# Parameter analysis
# --------------------------------------------------------------------
class Param:
    pass


def local_cpp_for(info, spelling):
    exact = normalize_cpp(spelling.replace("const ", "").strip())
    exact = {"long": "int64_t", "unsigned long": "uint64_t",
             "long long": "int64_t",
             "unsigned long long": "uint64_t"}.get(exact, exact)
    if exact in SCALARS or exact == info["cpp"] or "::" in exact \
            or "<" in exact or base_name(exact) in TARGETS \
            or handle_candidate(base_name(exact)):
        return exact
    return info["cpp"]


def analyze_param(parm, i):
    """Returns Param or None (with reason in .reason via tuple)."""
    p = Param()
    p.name = arg_name(parm, i)
    p.mode = "in"           # in | out | inout
    p.pass_expr = None      # filled later with local var name
    t = parm.type
    spelling = t.spelling.strip()

    # Strip reference
    is_ref = t.kind in (TypeKind.LVALUEREFERENCE, TypeKind.RVALUEREFERENCE)
    is_rvalue = t.kind == TypeKind.RVALUEREFERENCE
    inner = t.get_pointee() if is_ref else t
    is_const = "const" in spelling.split("&")[0].split("*")[0]

    if inner.kind == TypeKind.POINTER:
        pointee = inner.get_pointee()
        pspelling = pointee.spelling.strip()
        if base_name(pspelling) == "char":
            if "const" in spelling:
                p.info = {"cs": "string", "kind": "string",
                          "cpp": "std::string", "wr": "WriteString",
                          "rd": "ReadString"}
                p.mode = "in"
                p.pass_kind = "cstr"
                return p
            return None, "char* 引数"
        if base_name(pspelling) == "void":
            return None, "void* 引数"
        info = classify(pointee)
        if info is None:
            return None, f"引数未対応: {base_name(pspelling)}*"
        p.info = info
        p.local_cpp = local_cpp_for(info, pspelling)
        if "const" in spelling:
            p.mode = "in"
            p.pass_kind = "ptr_in"
        else:
            p.mode = "out"
            p.pass_kind = "ptr_out"
        return p

    info = classify(inner)
    if info is None:
        return None, f"引数未対応: {base_name(spelling)}"
    if info["kind"] == "primrange":
        return None, "引数未対応: UsdPrimRange"
    p.info = info
    p.local_cpp = local_cpp_for(info, inner.spelling)
    if is_ref and not is_const and not is_rvalue:
        p.mode = "inout"
        p.pass_kind = "ref"
    elif is_rvalue:
        p.mode = "in"
        p.pass_kind = "move"
    else:
        p.mode = "in"
        p.pass_kind = "value"
    return p


def analyze_return(cursor):
    t = cursor.result_type
    spelling = t.spelling.strip()
    if spelling == "void":
        return {"cs": "void", "kind": "void", "cpp": "void"}, None
    if t.kind == TypeKind.POINTER:
        pointee = t.get_pointee()
        if base_name(pointee.spelling) == "char" and "const" in spelling:
            return {"cs": "string", "kind": "string", "cpp": "std::string",
                    "wr": "WriteString", "rd": "ReadString",
                    "cstr_return": True}, None
        cls = handle_candidate(base_name(pointee.spelling))
        if cls and STORAGE[cls] == cls and storage_copyable(cls):
            info = handle_info(cls, spelling)
            info["ptr_return"] = True
            return info, None
        return None, f"戻り値未対応: {base_name(spelling)}*"
    if t.kind == TypeKind.RVALUEREFERENCE:
        return None, "戻り値未対応: &&"
    inner = t.get_pointee() if t.kind == TypeKind.LVALUEREFERENCE else t
    info = classify(inner)
    if info is None:
        return None, f"戻り値未対応: {base_name(spelling)}"
    if t.kind == TypeKind.LVALUEREFERENCE and info["kind"] == "handle" \
            and not storage_copyable(info["cls"]):
        return None, f"戻り値未対応: {info['cls']}&(コピー不可)"
    if info["kind"] == "handle" and TRAITS.get(info["cls"], {}).get("abstract") \
            and STORAGE[info["cls"]] == info["cls"]:
        return None, f"戻り値未対応: {info['cls']}(抽象)"
    return info, None


# --------------------------------------------------------------------
# Emission
# --------------------------------------------------------------------
def emit_method(cls, cursor, params, export_name, is_ctor,
                trim_defaults=True):
    """Returns (shim_code, cs_code) or (None, reason)."""
    name = cls if is_ctor else cursor.spelling
    is_static = (not is_ctor) and cursor.is_static_method()

    # Trim trailing defaulted params (C++ defaults apply). The caller
    # also emits an untrimmed variant when defaults exist, so e.g.
    # UsdGeomCube() and UsdGeomCube(UsdPrim) both exist in C#.
    trimmed = list(params)
    if trim_defaults:
        while trimmed and has_default(trimmed[-1]):
            trimmed.pop()

    analyzed = []
    for i, parm in enumerate(trimmed):
        res = analyze_param(parm, i)
        if isinstance(res, tuple):
            return None, res[1]
        analyzed.append(res)

    if is_ctor:
        ret = {"cs": cls, "kind": "handle", "cpp": STORAGE[cls], "cls": cls}
    else:
        ret, reason = analyze_return(cursor)
        if ret is None:
            return None, reason

    # ---- shim ----
    lines = []
    lines.append(f'extern "C" EMSCRIPTEN_KEEPALIVE int {export_name}'
                 "(int self, const uint8_t* in, int inLen, "
                 "uint8_t* out, int outCap) {")
    lines.append("    try {")
    lines.append("        Reader r{in, (size_t)inLen};")
    call_args = []
    out_params = []
    for i, p in enumerate(analyzed):
        local = f"a{i}"
        if p.mode == "out":
            # default-construct local of the exact pointee type
            lines.append(f"        {p.local_cpp} {local}{{}};")
            call_args.append(f"&{local}")
            out_params.append((p, local))
        elif p.info["kind"] == "handle" and p.pass_kind in ("value", "ref", "move", "ptr_in"):
            hcls = p.info["cls"]
            hstorage = STORAGE[hcls]
            if p.pass_kind == "ptr_in" and hstorage != hcls:
                return None, f"引数未対応: {hcls}*"
            lines.append(f"        int {local}h = r.handle();")
            if hstorage != hcls or TRAITS.get(hcls, {}).get("default_ctor"):
                lines.append(
                    f"        auto {local}p = {local}h == 0 ? "
                    f"std::make_shared<{hstorage}>() : "
                    f'getHandle<{hstorage}>({local}h, "{hcls}");')
            else:
                lines.append(
                    f'        auto {local}p = getHandle<{hstorage}>({local}h, "{hcls}");')
            lines.append(
                f'        if (!{local}p) throw std::runtime_error('
                f'"bad/stale handle for {hcls}");')
            if p.pass_kind == "ptr_in":
                if p.local_cpp != hcls:
                    return None, f"引数未対応: {p.local_cpp}*"
                call_args.append(f"{local}p.get()")
            elif p.pass_kind == "move":
                call_args.append(f"std::move(*{local}p)")
            elif p.mode == "inout":
                lines.append(f"        {p.local_cpp} {local} = {p.local_cpp}(*{local}p);")
                call_args.append(local)
            elif p.info["cpp"] == hstorage:
                call_args.append(f"*{local}p")
            else:
                call_args.append(f"{p.info['cpp']}(*{local}p)")
            if p.mode == "inout":
                out_params.append((p, local))
        else:
            if p.mode == "inout":
                lines.append(f"        {p.local_cpp} {local} = {cpp_decode_expr(p.info)};")
            else:
                lines.append(f"        auto {local} = {cpp_decode_expr(p.info)};")
            if p.info.get("valueref"):
                call_args.append(f"VtValueRef({local})")
            elif p.pass_kind == "cstr":
                call_args.append(f"{local}.c_str()")
            elif p.pass_kind == "ptr_in":
                call_args.append(f"&{local}")
            elif p.pass_kind == "move":
                call_args.append(f"std::move({local})")
            else:
                call_args.append(local)
            if p.mode == "inout":
                out_params.append((p, local))
    args_str = ", ".join(call_args)
    storage = STORAGE[cls]
    parent = cursor.semantic_parent
    decl_cls = parent.spelling if parent is not None else cls
    # Value-storage handle results are constructed directly on the heap
    # (prvalue elision) so non-copyable/non-movable classes still work.
    heap_result = (ret["kind"] == "handle" and not ret.get("ptr_return")
                   and STORAGE[ret["cls"]] == ret["cls"]
                   and ret["cpp"] == ret["cls"])
    if is_ctor:
        if heap_result:
            lines.append(f"        auto resultPtr = std::make_shared<{cls}>({args_str});")
        else:
            lines.append(f"        auto result = {cls}({args_str});")
    elif is_static:
        if ret["kind"] == "void":
            lines.append(f"        {decl_cls}::{name}({args_str});")
        elif heap_result:
            lines.append(f"        auto resultPtr = std::make_shared<{ret['cls']}>({decl_cls}::{name}({args_str}));")
        else:
            lines.append(f"        auto result = {decl_cls}::{name}({args_str});")
    else:
        lines.append(f'        auto selfObj = getHandle<{storage}>(self, "{cls}");')
        lines.append(f'        if (!selfObj) return fail("bad/stale handle for {cls}");')
        deref = "(*selfObj)" if storage != cls else "selfObj"
        qual = f"{decl_cls}::" if decl_cls != cls else ""
        if ret["kind"] == "void":
            lines.append(f"        {deref}->{qual}{name}({args_str});")
        elif heap_result:
            lines.append(f"        auto resultPtr = std::make_shared<{ret['cls']}>({deref}->{qual}{name}({args_str}));")
        else:
            lines.append(f"        auto result = {deref}->{qual}{name}({args_str});")
    lines.append("        Writer w;")
    if ret["kind"] == "void":
        lines.append("        w.u8(TNone);")
    elif ret.get("cstr_return"):
        lines.append("        encodeAs(w, (const char*)result);")
    elif ret.get("valueref"):
        lines.append("        encodeAs(w, VtValue(result));")
    elif heap_result:
        lines.append(f'        encodeHandleShared(w, resultPtr, "{ret["cls"]}");')
    else:
        lines.append(f"        {cpp_encode_stmt(ret, 'result')}")
    for p, local in out_params:
        lines.append(f"        {cpp_encode_stmt(p.info, local, move_ok=(p.mode == 'out'))}")
    lines.append("        return finish(w, out, outCap);")
    lines.append("    } catch (const std::exception& e) {")
    lines.append("        return fail(e.what());")
    lines.append("    } catch (...) {")
    lines.append(f'        return fail("unknown C++ exception in {cls}.{name}");')
    lines.append("    }")
    lines.append("}")
    shim = "\n".join(lines)

    # ---- C# ----
    cs_params = []
    for p in analyzed:
        if p.mode == "out":
            cs_params.append(f"out {p.info['cs']} {p.name}")
        elif p.mode == "inout":
            cs_params.append(f"ref {p.info['cs']} {p.name}")
        else:
            cs_params.append(f"{p.info['cs']} {p.name}")
    body = []
    body.append("lock (UsdRuntime.Gate)")
    body.append("{")
    if not is_static and not is_ctor:
        if name == "IsValid":
            body.append("    if (Handle == 0) return false;")
        body.append("    ThrowIfDisposed();")
    body.append("    var __w = new WireWriter();")
    for p in analyzed:
        if p.mode != "out":
            body.append(f"    {cs_write(p.info, p.name)};")
    self_expr = "0" if (is_static or is_ctor) else "Handle"
    body.append(f'    var __r = UsdRuntime.Call("{export_name}", {self_expr}, __w.ToArray());')
    if is_ctor:
        body.append("    SetHandle(__r.ReadHandle());")
    elif ret["kind"] == "void":
        body.append("    __r.ReadNone();")
    else:
        body.append(f"    var __result = {cs_read(ret)};")
    for p, _local in out_params:
        body.append(f"    {p.name} = {cs_read(p.info)};")
    if not is_ctor and ret["kind"] != "void":
        body.append("    return __result;")
    body.append("}")
    indent = "        "
    body_str = "\n".join(indent + l if l else l for l in body)
    if is_ctor:
        cs = (f"    public {cls}({', '.join(cs_params)})\n    {{\n"
              f"{body_str}\n    }}")
    else:
        static_kw = "static " if is_static else ""
        if name == "IsValid" and not is_static:
            static_kw = "new "
        cs = (f"    public {static_kw}{ret['cs']} {name}"
              f"({', '.join(cs_params)})\n    {{\n{body_str}\n    }}")
    return (shim, cs), None


def cs_signature(cs_code):
    first = cs_code.split("\n")[0]
    m = re.search(r"(\w+)\((.*)\)$", first.strip())
    if not m:
        return first
    params = m.group(2)
    types = []
    if params.strip():
        for part in split_template_args(params):
            part = part.strip()
            types.append(part.rsplit(" ", 1)[0])
    return (m.group(1), tuple(types))


def main():
    header_index = build_header_index()
    targets, not_found = discover_targets(header_index)
    TARGETS.update(targets)
    determine_storage()
    print(f"targets: {len(TARGETS)} (python-only/no-header: {len(not_found)})")

    os.makedirs(OUT_DIR, exist_ok=True)
    umbrella_path = os.path.join(OUT_DIR, "umbrella.h")
    headers = sorted({h for h, _m, _p in TARGETS.values()})
    with open(umbrella_path, "w", encoding="utf-8") as f:
        for h in headers:
            f.write(f'#include "{os.path.relpath(h, USD_INC)}"\n')
    if os.environ.get("GEN_FRONTEND") == "clangsharp":
        # ClangSharp hybrid front-end: the extractor (extractor/) parses
        # the TU and emits a JSON model; gen_model presents it through
        # the cindex surface, so everything below is unchanged. Traits
        # come from the model (first-class IsAbstract/IsDeleted there).
        import gen_model
        # The extractor uses its bundled clang resource dir for builtin
        # headers; clang_args()' gcc builtin -I (needed by the cindex
        # path) would shadow it and produce 8 builtin-redefinition
        # diagnostics, so it is dropped here (model verified identical).
        model_path = gen_model.run_extractor(
            umbrella_path, sorted(TARGETS),
            [a for a in clang_args() if a != f"-I{CLANG_INC}"], OUT_DIR)
        class_defs = gen_model.load_class_defs(model_path, set(TARGETS))
        print(f"class defs: {len(class_defs)}/{len(TARGETS)} (clangsharp)")
        for _cls, _cur in class_defs.items():
            TRAITS[_cls] = finalize_traits(_cur.traits)
    else:
        tu = Index.create().parse(umbrella_path, args=clang_args(),
                                  options=TranslationUnit.PARSE_SKIP_FUNCTION_BODIES)
        class_defs = collect_class_defs(tu, set(TARGETS))
        print(f"class defs: {len(class_defs)}/{len(TARGETS)}")
        for _cls, _cur in class_defs.items():
            TRAITS[_cls] = finalize_traits(class_traits(_cur))

    shim_parts = []
    cs_parts = []
    per_class = {}
    export_index = Counter()

    for cls in sorted(TARGETS):
        cursor = class_defs.get(cls)
        if cursor is None:
            EXCLUDED["クラス定義が見つからない"] += 1
            per_class[cls] = {"methods": 0, "generated": 0}
            continue
        raw_methods, raw_ctors = collect_members(cursor)
        emitted_cs = []
        seen_sigs = set()
        n_gen = 0

        # constructors (value-storage classes only)
        for c_cursor, c_params in raw_ctors:
            COVERAGE["ctors_total"] += 1
            if TRAITS.get(cls, {}).get("abstract"):
                EXCLUDED["コンストラクタ(抽象クラス)"] += 1
                continue
            if STORAGE[cls] != cls:
                EXCLUDED["コンストラクタ(RefPtr/Handle型)"] += 1
                continue
            variants = [True, False] if c_params and has_default(c_params[-1]) else [True]
            emitted_any = False
            last_reason = None
            for trim in variants:
                export_name = f"usdgen_{cls}_ctor_{export_index[cls]}"
                res, reason = emit_method(cls, c_cursor, c_params,
                                          export_name, is_ctor=True,
                                          trim_defaults=trim)
                if res is None:
                    last_reason = reason
                    continue
                sig = cs_signature(res[1])
                if sig in seen_sigs:
                    last_reason = "重複署名(C#)"
                    continue
                seen_sigs.add(sig)
                shim_parts.append(res[0])
                emitted_cs.append(res[1])
                export_index[cls] += 1
                emitted_any = True
            if emitted_any:
                n_gen += 1
                COVERAGE["ctors_generated"] += 1
            else:
                EXCLUDED[last_reason] += 1

        for m_cursor, m_params in raw_methods:
            COVERAGE["methods_total"] += 1
            variants = [True, False] if m_params and has_default(m_params[-1]) else [True]
            emitted_any = False
            last_reason = None
            for trim in variants:
                export_name = (f"usdgen_{cls}_{m_cursor.spelling}_"
                               f"{export_index[cls]}")
                res, reason = emit_method(cls, m_cursor, m_params,
                                          export_name, is_ctor=False,
                                          trim_defaults=trim)
                if res is None:
                    last_reason = reason
                    continue
                sig = cs_signature(res[1])
                if sig in seen_sigs:
                    last_reason = "重複署名(C#)"
                    continue
                seen_sigs.add(sig)
                shim_parts.append(res[0])
                emitted_cs.append(res[1])
                export_index[cls] += 1
                emitted_any = True
            if emitted_any:
                n_gen += 1
                COVERAGE["methods_generated"] += 1
            else:
                EXCLUDED[last_reason] += 1

        per_class[cls] = {"methods": len(raw_methods),
                          "ctors": len(raw_ctors), "generated": n_gen}
        cs_parts.append(
            f"/// <summary>Generated wrapper for C++ {cls} "
            f"(storage: {STORAGE[cls]}).</summary>\n"
            f"public sealed partial class {cls} : UsdHandleObject\n{{\n"
            f"    internal {cls}(int handle) : base(handle) {{ }}\n"
            + "\n".join(emitted_cs) + "\n}\n")

    # ---- shim file ----
    shim_header = """// shim_generated.cpp - GENERATED by gen_fullapi.py. Do not edit.
// One C ABI export per method/ctor; see shim_common.h for the protocol.
#include "shim_common.h"
#include <emscripten/emscripten.h>
#include "umbrella.h"

"""
    # per-type encode/decode overloads (variant spellings included)
    overloads = []
    for cpp_type, cls in sorted(HANDLE_SPECS):
        storage = STORAGE[cls]
        if cpp_type == cls and not storage_copyable(cls):
            continue
        if cpp_type != cls or storage != cls or TRAITS.get(cls, {}).get("default_ctor"):
            zero = f"    if (h == 0) return {cpp_type}();\n"
        else:
            zero = ""
        ret = f"    return {cpp_type}(*p);\n"
        overloads.append(
            f"template <> inline {cpp_type} decodeAs<{cpp_type}>(Reader& r) {{\n"
            f"    int h = r.handle();\n"
            f"{zero}"
            f'    auto p = getHandle<{storage}>(h, "{cls}");\n'
            f'    if (!p) throw std::runtime_error("bad/stale handle for {cls}");\n'
            f"{ret}}}")
        nullable = "true" if storage != cls else "false"
        overloads.append(
            f"inline void encodeAs(Writer& w, const {cpp_type}& v) {{\n"
            f'    encodeHandle<{storage}, {nullable}>(w, {storage}(v), "{cls}");\n}}')
    overloads.append(
        "inline void encodeAs(Writer& w, const UsdGeomImageable::PurposeInfo& v) {\n"
        "    w.u8(TPurposeInfo); w.str(v.purpose.GetString());\n"
        "    w.u8(v.isInheritable ? 1 : 0);\n}")
    overloads.append(
        "template <> inline UsdGeomImageable::PurposeInfo "
        "decodeAs<UsdGeomImageable::PurposeInfo>(Reader& r) {\n"
        "    if (r.u8() != TPurposeInfo) "
        "throw std::runtime_error(\"wire: purpose tag\");\n"
        "    std::string p = r.str(); bool inh = r.u8() != 0;\n"
        "    return UsdGeomImageable::PurposeInfo(TfToken(p), inh);\n}")
    for cpp, impl in sorted(DECODE_SPECS.items()):
        overloads.append(
            f"template <> inline {cpp} decodeAs<{cpp}>(Reader& r) {{\n"
            f"    return {impl};\n}}")

    with open(os.path.join(OUT_DIR, "shim_generated.cpp"), "w",
              encoding="utf-8") as f:
        f.write(shim_header)
        f.write("\n".join(overloads))
        f.write("\n\n")
        f.write("\n\n".join(shim_parts))
        f.write("\n")

    with open(os.path.join(OUT_DIR, "Generated.cs"), "w",
              encoding="utf-8") as f:
        f.write("// Generated.cs - GENERATED by gen_fullapi.py. Do not edit.\n"
                "// Typed C# wrappers for OpenUSD C++ API (WASM-backed).\n"
                "namespace UsdWasmSharp;\n\n")
        f.write("\n".join(cs_parts))

    coverage = {
        "classes": len(TARGETS),
        "methods_total": COVERAGE["methods_total"],
        "methods_generated": COVERAGE["methods_generated"],
        "ctors_total": COVERAGE["ctors_total"],
        "ctors_generated": COVERAGE["ctors_generated"],
        "excluded_by_reason": dict(EXCLUDED.most_common()),
        "per_class": per_class,
        "storage": {c: STORAGE[c] for c in sorted(STORAGE)
                    if STORAGE[c] != c},
    }
    with open(os.path.join(OUT_DIR, "coverage.json"), "w",
              encoding="utf-8") as f:
        json.dump(coverage, f, ensure_ascii=False, indent=1)

    mt, mg = COVERAGE["methods_total"], COVERAGE["methods_generated"]
    print(f"methods: {mg}/{mt} = {mg / max(mt,1):.1%}")
    print(f"ctors: {COVERAGE['ctors_generated']}/{COVERAGE['ctors_total']}")
    print("excluded by reason:")
    for reason, cnt in EXCLUDED.most_common(20):
        print(f"    {cnt:5d}  {reason}")
    print(f"exports: {sum(export_index.values())}")
    print(f"out: {OUT_DIR}")


if __name__ == "__main__":
    main()
