"""Pure-logic tests for gen_fullapi's type classification and emitters."""
from types import SimpleNamespace

import pytest

import gen_fullapi as gen


def test_base_name():
    assert gen.base_name("const pxr::UsdPrim &") == "UsdPrim"
    assert gen.base_name("std::vector<int>") == "vector"
    assert gen.base_name("  TfToken  ") == "TfToken"
    assert gen.base_name("const char *") == "char"


def test_split_template_args():
    assert gen.split_template_args("int, double") == ["int", "double"]
    assert gen.split_template_args("std::vector<int>, double") == [
        "std::vector<int>", "double"]
    assert gen.split_template_args("") == []
    assert gen.split_template_args("std::pair<int, float>") == [
        "std::pair<int, float>"]


def test_normalize_cpp():
    assert gen.normalize_cpp("class UsdPrim") == "UsdPrim"
    assert gen.normalize_cpp(
        "pxrInternal_v0_26_11__pxrReserved__::UsdPrim") == "UsdPrim"
    assert gen.normalize_cpp("VtIntArray") == "VtArray<int>"
    assert gen.normalize_cpp("std::vector<VtTokenArray>") == \
        "std::vector<VtArray<TfToken>>"


def test_finalize_traits_abstract():
    src = {"abstract": True, "default_ctor": True, "copyable": True,
           "movable": True}
    out = gen.finalize_traits(src)
    assert out == {"abstract": True, "default_ctor": False,
                   "copyable": False, "movable": True}
    # input must not be mutated
    assert src["copyable"] is True


def test_finalize_traits_concrete():
    src = {"abstract": False, "default_ctor": True, "copyable": True,
           "movable": False}
    assert gen.finalize_traits(src) == src


def test_arg_name():
    named = SimpleNamespace(spelling="radius")
    assert gen.arg_name(named, 0) == "radius"
    assert gen.arg_name(SimpleNamespace(spelling=""), 3) == "arg3"
    assert gen.arg_name(SimpleNamespace(spelling="9bad"), 1) == "arg1"
    assert gen.arg_name(SimpleNamespace(spelling="event"), 0) == "@event"


def test_has_default():
    def parm(*kinds):
        return SimpleNamespace(
            get_children=lambda: [SimpleNamespace(
                kind=SimpleNamespace(name=k)) for k in kinds])

    assert gen.has_default(parm("UNEXPOSED_EXPR")) is True
    assert gen.has_default(parm("INTEGER_LITERAL")) is True
    assert gen.has_default(parm("DECL_REF_EXPR")) is True
    assert gen.has_default(parm()) is False
    assert gen.has_default(parm("NAMESPACE")) is False


def test_member_forbids_copy():
    assert gen._member_forbids_copy("std::unique_ptr<Foo>") is True
    assert gen._member_forbids_copy("std::atomic<int>") is True
    assert gen._member_forbids_copy("std::string") is False


def test_classify_scalar_and_string():
    info = gen.classify_spelling("int")
    assert info["kind"] == "scalar" and info["cs"] == "int"
    assert info["cpp"] == "int32_t"
    info = gen.classify_spelling("const std::string &")
    assert info["kind"] == "string" and info["cpp"] == "std::string"
    info = gen.classify_spelling("TfToken")
    assert info["kind"] == "token"
    info = gen.classify_spelling("SdfPath")
    assert info["kind"] == "path"
    info = gen.classify_spelling("GfVec3d")
    assert info["kind"] == "gf" and info["cs"] == "Vec3d"
    info = gen.classify_spelling("double")
    assert info["cs"] == "double"


def test_classify_rejects():
    assert gen.classify_spelling("void") is None
    assert gen.classify_spelling("") is None
    assert gen.classify_spelling("Foo *") is None
    assert gen.classify_spelling("std::function<void()>") is None
    assert gen.classify_spelling("SomeClassConstPtr") is None
    assert gen.classify_spelling("UnknownClass") is None


def test_classify_containers():
    info = gen.classify_spelling("std::vector<double>")
    assert info["kind"] == "list" and info["cpp"] == "std::vector<double>"
    assert info["cs"] == "IReadOnlyList<double>"
    assert gen.DECODE_SPECS["std::vector<double>"] == \
        "decodeListImpl<std::vector<double>, double>(r)"

    info = gen.classify_spelling("VtArray<int>")
    assert info["kind"] == "list" and info["cpp"] == "VtArray<int32_t>"

    info = gen.classify_spelling("VtIntArray")
    assert info["kind"] == "list" and info["cpp"] == "VtArray<int32_t>"

    info = gen.classify_spelling("std::map<std::string, int>")
    assert info["kind"] == "map"
    assert info["cs"] == "Dictionary<string, int>"

    info = gen.classify_spelling("std::pair<int, double>")
    assert info["kind"] == "pair" and info["cs"] == "(int, double)"

    info = gen.classify_spelling("std::optional<int>")
    assert info["kind"] == "optional" and info["cs"] == "int?"

    # nested containers recurse
    info = gen.classify_spelling("std::vector<std::vector<int>>")
    assert info["kind"] == "list" and info["elem"]["kind"] == "list"

    # bad element type -> not marshalable
    assert gen.classify_spelling("std::vector<UnknownClass>") is None
    # map keys are restricted to string/token/path/scalar/enum
    assert gen.classify_spelling("std::map<TfToken, int>") is not None
    assert gen.classify_spelling(
        "std::map<std::vector<int>, int>") is None


def test_classify_handle_forms():
    gen.TARGETS["UsdPrim"] = ("prim.h", "pxr.Usd", "Prim")
    gen.STORAGE["UsdPrim"] = "UsdPrim"
    gen.TRAITS["UsdPrim"] = {"abstract": False, "default_ctor": True,
                             "copyable": True, "movable": True}
    info = gen.classify_spelling("UsdPrim")
    assert info["kind"] == "handle" and info["cls"] == "UsdPrim"
    assert ("UsdPrim", "UsdPrim") in gen.HANDLE_SPECS

    # RefPtr storage: the bare class is not marshalable, TfRefPtr is.
    gen.STORAGE["UsdPrim"] = "UsdPrimRefPtr"
    assert gen.classify_spelling("UsdPrim") is None
    info = gen.classify_spelling("TfRefPtr<UsdPrim>")
    assert info["kind"] == "handle"
    # const refptr is rejected
    assert gen.classify_spelling("TfRefPtr<const UsdPrim>") is None


def test_handle_candidate():
    gen.TARGETS["UsdStage"] = ("stage.h", "pxr.Usd", "Stage")
    assert gen.handle_candidate("UsdStage") == "UsdStage"
    assert gen.handle_candidate("UsdStageRefPtr") == "UsdStage"
    assert gen.handle_candidate("UsdStageHandle") == "UsdStage"
    assert gen.handle_candidate("UsdStagePtr") == "UsdStage"
    assert gen.handle_candidate("GfVec3d") is None


def test_storage_copyable():
    gen.STORAGE["A"] = "ARefPtr"
    assert gen.storage_copyable("A") is True
    gen.STORAGE["B"] = "B"
    gen.TRAITS["B"] = {"abstract": False, "default_ctor": True,
                       "copyable": True, "movable": True}
    assert gen.storage_copyable("B") is True
    gen.TRAITS["B"] = {"abstract": True, "default_ctor": False,
                       "copyable": False, "movable": False}
    assert gen.storage_copyable("B") is False


def test_register_decode_spec_idempotent():
    elem = {"cpp": "int32_t"}
    gen.register_decode_spec("std::vector<int32_t>", "vector", elem)
    first = gen.DECODE_SPECS["std::vector<int32_t>"]
    gen.register_decode_spec("std::vector<int32_t>", "vector",
                             {"cpp": "double"})
    assert gen.DECODE_SPECS["std::vector<int32_t>"] == first
    gen.register_decode_spec("X", "bogus-container", elem)
    assert "X" not in gen.DECODE_SPECS


def test_cs_write_read_fragments():
    scalar = {"kind": "scalar", "wr": "WriteInt", "rd": "ReadInt"}
    assert gen.cs_write(scalar, "x") == "__w.WriteInt(x)"
    assert gen.cs_read(scalar) == "__r.ReadInt()"
    lst = {"kind": "list", "elem": scalar}
    assert gen.cs_write(lst, "xs") == \
        "__w.WriteList(xs, __e0 => __w.WriteInt(__e0))"
    assert gen.cs_read(lst) == "__r.ReadList(() => __r.ReadInt())"
    nested = {"kind": "list", "elem": lst}
    assert "__e1" in gen.cs_write(nested, "xss")
    enum = {"kind": "enum", "cpp": "SomeEnum"}
    assert gen.cs_write(enum, "e") == "__w.WriteLong(e)"
    assert gen.cs_read(enum) == "__r.ReadInt()"
    handle = {"kind": "handle", "cls": "UsdPrim"}
    assert gen.cs_write(handle, "p") == "__w.WriteHandle(p)"
    assert gen.cs_read(handle) == "new UsdPrim(__r.ReadHandle())"
    opt = {"kind": "optional", "elem": scalar}
    assert gen.cs_read(opt) == "__r.ReadOptional(() => __r.ReadInt())"
    with pytest.raises(AssertionError):
        gen.cs_write({"kind": "bogus"}, "x")


def test_cpp_encode_stmt_fragments():
    assert gen.cpp_encode_stmt({"kind": "enum", "cpp": "E"}, "v") == \
        "encodeAs(w, (int64_t)v);"
    assert gen.cpp_encode_stmt({"kind": "scalar", "cpp": "int32_t"},
                               "v") == "encodeAs(w, v);"
    pr = gen.cpp_encode_stmt({"kind": "primrange", "cpp": "UsdPrimRange"},
                             "v")
    assert "_prims" in pr and "encodeAs(w, _prims)" in pr
    assert gen.cpp_decode_expr({"kind": "enum", "cpp": "E"}) == \
        "(E)decodeAs<int64_t>(r)"
    assert gen.cpp_decode_expr({"kind": "scalar", "cpp": "int32_t"}) == \
        "decodeAs<int32_t>(r)"


def test_cpp_encode_handle_stmt():
    gen.STORAGE["UsdPrim"] = "UsdPrim"
    info = {"kind": "handle", "cls": "UsdPrim", "cpp": "UsdPrim"}
    expected = ('encodeHandle<UsdPrim, false>(w, '
                'UsdPrim(std::move(result)), "UsdPrim");')
    assert gen.cpp_encode_stmt(info, "result") == expected
    assert gen.cpp_encode_stmt(info, "result", move_ok=False) == \
        'encodeHandle<UsdPrim, false>(w, UsdPrim(result), "UsdPrim");'


def test_cs_signature():
    code = ("    public double GetRadius(double scale, int mode)\n"
            "    {\n    }")
    assert gen.cs_signature(code) == ("GetRadius", ("double", "int"))
    code = "    public UsdPrim()\n    {\n    }"
    assert gen.cs_signature(code) == ("UsdPrim", ())
    assert gen.cs_signature("no parens here") == "no parens here"


def test_local_cpp_for():
    info = {"cpp": "int64_t"}
    assert gen.local_cpp_for(info, "long") == "int64_t"
    assert gen.local_cpp_for(info, "unsigned long") == "uint64_t"
    info = {"cpp": "double"}
    assert gen.local_cpp_for(info, "double") == "double"
