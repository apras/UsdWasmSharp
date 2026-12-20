"""Tests for gen_model's JSON-backed cindex surface adapters."""
import json

from clang.cindex import AccessSpecifier, CursorKind, TypeKind

import gen_model


def make_model():
    return gen_model.Model({
        "records": {
            "usr-prim": {
                "name": "UsdPrim", "isStruct": False, "file": "prim.h",
                "traits": {"abstract": False},
                "bases": [],
                "ctors": [{
                    "access": "PUBLIC", "isCopy": False, "isMove": False,
                    "isDeleted": False,
                    "params": [{"name": "p", "hasDefault": True,
                                "type": {"spelling": "int",
                                         "kind": "other"}}],
                }],
                "methods": [{
                    "name": "GetPath", "access": "PUBLIC",
                    "destructor": False, "isStatic": False,
                    "isPureVirtual": False, "isDeleted": False,
                    "resultType": {"spelling": "SdfPath", "kind": "other"},
                    "params": [],
                }],
                "fields": [{"type": {"spelling": "int", "kind": "other"}}],
            },
        },
        "targets": {"UsdPrim": "usr-prim"},
    })


def test_json_type_basics():
    model = make_model()
    t = gen_model.JsonType(
        {"spelling": "const int &", "kind": "lvalue_ref",
         "pointee": {"spelling": "int", "kind": "other"}}, model)
    assert t.spelling == "const int &"
    assert t.kind == TypeKind.LVALUEREFERENCE
    assert t.get_pointee().spelling == "int"
    empty = gen_model.JsonType(None, model)
    assert empty.spelling == "" and empty.kind == TypeKind.UNEXPOSED


def test_json_type_declaration_class():
    model = make_model()
    t = gen_model.JsonType(
        {"spelling": "UsdPrim", "kind": "other",
         "decl": {"kind": "class", "usr": "usr-prim"}}, model)
    decl = t.get_declaration()
    assert isinstance(decl, gen_model.JsonCursor)
    assert decl.spelling == "UsdPrim"
    t2 = gen_model.JsonType({"spelling": "int", "kind": "other"}, model)
    assert t2.get_declaration() is None


def test_json_decl_typedef():
    model = make_model()
    d = gen_model.JsonDecl(
        {"kind": "typedef", "spelling": "MyInt", "isDefinition": True,
         "parentKind": "class", "parentSpelling": "Foo",
         "underlying": {"spelling": "int", "kind": "other"}}, model)
    assert d.kind == CursorKind.TYPEDEF_DECL
    assert d.spelling == "MyInt"
    assert d.underlying_typedef_type.spelling == "int"
    assert d.semantic_parent.kind == CursorKind.CLASS_DECL
    assert d.semantic_parent.spelling == "Foo"
    assert d.is_definition() is True


def test_json_param_default_children():
    model = make_model()
    with_default = gen_model.JsonParam(
        {"name": "x", "hasDefault": True,
         "type": {"spelling": "int", "kind": "other"}}, model)
    assert with_default.spelling == "x"
    children = with_default.get_children()
    assert len(children) == 1
    assert children[0].kind == CursorKind.UNEXPOSED_EXPR
    plain = gen_model.JsonParam(
        {"name": "y", "type": {"spelling": "int", "kind": "other"}},
        model)
    assert plain.get_children() == []


def test_cursor_children_and_traits():
    model = make_model()
    cur = model.cursor_for_usr("usr-prim")
    assert cur.spelling == "UsdPrim"
    assert cur.kind == CursorKind.CLASS_DECL
    assert cur.is_definition() is True
    assert cur.traits == {"abstract": False}
    assert cur.location.file.name == "prim.h"
    kinds = [c.kind for c in cur.get_children()]
    assert kinds == [CursorKind.CONSTRUCTOR, CursorKind.CXX_METHOD,
                     CursorKind.FIELD_DECL]
    method = cur.get_children()[1]
    assert method.spelling == "GetPath"
    assert method.access_specifier == AccessSpecifier.PUBLIC
    assert method.result_type.spelling == "SdfPath"
    assert method.is_static_method() is False
    # cached: same object on the second lookup
    assert model.cursor_for_usr("usr-prim") is cur
    assert model.cursor_for_usr("usr-missing") is None
    assert model.cursor_for_usr(None) is None


def test_load_class_defs(tmp_path):
    data = {
        "records": {
            "u1": {"name": "UsdPrim", "isStruct": False, "file": "p.h",
                   "traits": {}, "bases": [], "ctors": [], "methods": [],
                   "fields": []},
        },
        "targets": {"UsdPrim": "u1", "UsdStage": "u2"},
    }
    path = tmp_path / "model.json"
    path.write_text(json.dumps(data), encoding="utf-8")
    found = gen_model.load_class_defs(str(path), {"UsdPrim", "UsdStage"})
    assert list(found) == ["UsdPrim"]
    assert found["UsdPrim"].spelling == "UsdPrim"
