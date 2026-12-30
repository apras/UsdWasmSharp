// Tests for the JSON-backed model surface (port of
// tools/tests/test_gen_model.py).
using System.Text.Json;
using Xunit;

public class GenModelTests
{
    static Model MakeModel()
    {
        const string json = """ { "records": { "usr-prim": { "name": "UsdPrim", "isStruct": false, "file": "prim.h", "traits": {"abstract": false}, "bases": [], "ctors": [{ "access": "PUBLIC", "isCopy": false, "isMove": false, "isDeleted": false, "params": [{"name": "p", "hasDefault": true, "type": {"spelling": "int", "kind": "other"}}] }], "methods": [{ "name": "GetPath", "access": "PUBLIC", "destructor": false, "isStatic": false, "isPureVirtual": false, "isDeleted": false, "resultType": {"spelling": "SdfPath", "kind": "other"}, "params": [] }], "fields": [{"type": {"spelling": "int", "kind": "other"}}] } }, "targets": {"UsdPrim": "usr-prim"} } """;
        using JsonDocument doc = JsonDocument.Parse(json);
        return new Model(doc.RootElement.Clone());
    }

    static ModelType TypeOf(string json, Model model)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        return new ModelType(doc.RootElement.Clone(), model);
    }

    [Fact]
    public void JsonTypeBasics()
    {
        Model model = MakeModel();
        ModelType t = TypeOf(
            """{"spelling": "const int &", "kind": "lvalue_ref", "pointee": {"spelling": "int", "kind": "other"}}""",
            model);
        Assert.Equal("const int &", t.Spelling);
        Assert.Equal(ModelTypeKind.LValueReference, t.Kind);
        Assert.Equal("int", t.GetPointee().Spelling);
        var empty = new ModelType(null, model);
        Assert.Equal("", empty.Spelling);
        Assert.Equal(ModelTypeKind.Unexposed, empty.Kind);
    }

    [Fact]
    public void JsonTypeDeclarationClass()
    {
        Model model = MakeModel();
        ModelType t = TypeOf(
            """{"spelling": "UsdPrim", "kind": "other", "decl": {"kind": "class", "usr": "usr-prim"}}""",
            model);
        DeclView? decl = t.GetDeclaration();
        Assert.IsType<RecordCursor>(decl);
        Assert.Equal("UsdPrim", decl!.Spelling);
        ModelType t2 = TypeOf(
            """{"spelling": "int", "kind": "other"}""", model);
        Assert.Null(t2.GetDeclaration());
    }

    [Fact]
    public void JsonDeclTypedef()
    {
        Model model = MakeModel();
        using JsonDocument doc = JsonDocument.Parse(
            """{"kind": "typedef", "spelling": "MyInt", "isDefinition": true, "parentKind": "class", "parentSpelling": "Foo", "underlying": {"spelling": "int", "kind": "other"}}""");
        var d = new PlainDecl(doc.RootElement.Clone(), model);
        Assert.Equal(CKind.TypedefDecl, d.Kind);
        Assert.Equal("MyInt", d.Spelling);
        Assert.Equal("int", d.UnderlyingTypedefType.Spelling);
        Assert.Equal(CKind.ClassDecl, d.SemanticParent.Kind);
        Assert.Equal("Foo", d.SemanticParent.Spelling);
        Assert.True(d.IsDefinition());
    }

    [Fact]
    public void JsonParamDefaultChildren()
    {
        Model model = MakeModel();
        using JsonDocument doc1 = JsonDocument.Parse(
            """{"name": "x", "hasDefault": true, "type": {"spelling": "int", "kind": "other"}}""");
        var withDefault = new ModelParam(doc1.RootElement.Clone(), model);
        Assert.Equal("x", withDefault.Spelling);
        var children = withDefault.GetChildren();
        Assert.Single(children);
        Assert.Equal("UNEXPOSED_EXPR", children[0].KindName);
        using JsonDocument doc2 = JsonDocument.Parse(
            """{"name": "y", "type": {"spelling": "int", "kind": "other"}}""");
        var plain = new ModelParam(doc2.RootElement.Clone(), model);
        Assert.Empty(plain.GetChildren());
    }

    [Fact]
    public void CursorChildrenAndTraits()
    {
        Model model = MakeModel();
        RecordCursor cur = model.CursorForUsr("usr-prim")!;
        Assert.Equal("UsdPrim", cur.Spelling);
        Assert.Equal(CKind.ClassDecl, cur.Kind);
        Assert.True(cur.IsDefinition());
        Assert.False(cur.Traits.Abstract);
        Assert.Equal("prim.h", cur.LocationFile);
        List<Child> children = cur.GetChildren();
        Assert.Equal(3, children.Count);
        Assert.IsType<CtorChild>(children[0]);
        Assert.IsType<MethodChild>(children[1]);
        Assert.IsType<FieldChild>(children[2]);
        var method = (MethodChild)children[1];
        Assert.Equal("GetPath", method.Spelling);
        Assert.Equal(Access.Public, method.AccessSpecifier);
        Assert.Equal("SdfPath", method.ResultType.Spelling);
        Assert.False(method.IsStaticMethod());
        // cached: same object on the second lookup
        Assert.Same(cur, model.CursorForUsr("usr-prim"));
        Assert.Null(model.CursorForUsr("usr-missing"));
        Assert.Null(model.CursorForUsr(null));
    }

    [Fact]
    public void LoadClassDefs()
    {
        const string json = """ { "records": { "u1": {"name": "UsdPrim", "isStruct": false, "file": "p.h", "traits": {}, "bases": [], "ctors": [], "methods": [], "fields": []} }, "targets": {"UsdPrim": "u1", "UsdStage": "u2"} } """;
        string path = Path.Combine(Path.GetTempPath(),
            $"model-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, json);
            Dictionary<string, RecordCursor> found =
                Model.LoadClassDefs(path,
                    new HashSet<string> { "UsdPrim", "UsdStage" });
            Assert.Equal(new[] { "UsdPrim" }, found.Keys.ToArray());
            Assert.Equal("UsdPrim", found["UsdPrim"].Spelling);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
