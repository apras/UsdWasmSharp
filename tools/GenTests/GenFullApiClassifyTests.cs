// Pure-logic tests for the generator's type classification and
// emitters (port of tools/tests/test_gen_fullapi_classify.py).
using Xunit;

public class GenFullApiClassifyTests
{
    public GenFullApiClassifyTests() => Gen.ResetRegistries();

    static Info Info(string? kind, string? cpp = null, string? cs = null,
                     string? wr = null, string? rd = null) => new()
    {
        Kind = kind, Cpp = cpp, Cs = cs, Wr = wr, Rd = rd,
    };

    [Fact]
    public void BaseName()
    {
        Assert.Equal("UsdPrim", Gen.BaseName("const pxr::UsdPrim &"));
        Assert.Equal("vector", Gen.BaseName("std::vector<int>"));
        Assert.Equal("TfToken", Gen.BaseName("  TfToken  "));
        Assert.Equal("char", Gen.BaseName("const char *"));
    }

    [Fact]
    public void SplitTemplateArgs()
    {
        Assert.Equal(new[] { "int", "double" },
                     Gen.SplitTemplateArgs("int, double"));
        Assert.Equal(new[] { "std::vector<int>", "double" },
                     Gen.SplitTemplateArgs("std::vector<int>, double"));
        Assert.Empty(Gen.SplitTemplateArgs(""));
        Assert.Equal(new[] { "std::pair<int, float>" },
                     Gen.SplitTemplateArgs("std::pair<int, float>"));
    }

    [Fact]
    public void NormalizeCpp()
    {
        Assert.Equal("UsdPrim", Gen.NormalizeCpp("class UsdPrim"));
        Assert.Equal("UsdPrim", Gen.NormalizeCpp(
            "pxrInternal_v0_26_11__pxrReserved__::UsdPrim"));
        Assert.Equal("VtArray<int>", Gen.NormalizeCpp("VtIntArray"));
        Assert.Equal("std::vector<VtArray<TfToken>>",
                     Gen.NormalizeCpp("std::vector<VtTokenArray>"));
    }

    [Fact]
    public void FinalizeTraitsAbstract()
    {
        var src = new Traits
        {
            Abstract = true, DefaultCtor = true,
            Copyable = true, Movable = true,
        };
        Traits out_ = Gen.FinalizeTraits(src);
        Assert.True(out_.Abstract);
        Assert.False(out_.DefaultCtor);
        Assert.False(out_.Copyable);
        Assert.True(out_.Movable);
        // input must not be mutated
        Assert.True(src.Copyable);
    }

    [Fact]
    public void FinalizeTraitsConcrete()
    {
        var src = new Traits
        {
            Abstract = false, DefaultCtor = true,
            Copyable = true, Movable = false,
        };
        Traits out_ = Gen.FinalizeTraits(src);
        Assert.False(out_.Abstract);
        Assert.True(out_.DefaultCtor);
        Assert.True(out_.Copyable);
        Assert.False(out_.Movable);
    }

    [Fact]
    public void ArgName()
    {
        Assert.Equal("radius", Gen.ArgName("radius", 0));
        Assert.Equal("arg3", Gen.ArgName("", 3));
        Assert.Equal("arg1", Gen.ArgName("9bad", 1));
        Assert.Equal("@event", Gen.ArgName("event", 0));
    }

    [Fact]
    public void HasDefaultKindNames()
    {
        Assert.True(Gen.IsDefaultKindName("UNEXPOSED_EXPR"));
        Assert.True(Gen.IsDefaultKindName("INTEGER_LITERAL"));
        Assert.True(Gen.IsDefaultKindName("DECL_REF_EXPR"));
        Assert.False(Gen.IsDefaultKindName("NAMESPACE"));
    }

    [Fact]
    public void MemberForbidsCopy()
    {
        Assert.True(Gen.MemberForbidsCopy("std::unique_ptr<Foo>"));
        Assert.True(Gen.MemberForbidsCopy("std::atomic<int>"));
        Assert.False(Gen.MemberForbidsCopy("std::string"));
    }

    [Fact]
    public void ClassifyScalarAndString()
    {
        Info info = Gen.ClassifySpelling("int")!;
        Assert.Equal("scalar", info.Kind);
        Assert.Equal("int", info.Cs);
        Assert.Equal("int32_t", info.Cpp);
        info = Gen.ClassifySpelling("const std::string &")!;
        Assert.Equal("string", info.Kind);
        Assert.Equal("std::string", info.Cpp);
        info = Gen.ClassifySpelling("TfToken")!;
        Assert.Equal("token", info.Kind);
        info = Gen.ClassifySpelling("SdfPath")!;
        Assert.Equal("path", info.Kind);
        info = Gen.ClassifySpelling("GfVec3d")!;
        Assert.Equal("gf", info.Kind);
        Assert.Equal("Vec3d", info.Cs);
        info = Gen.ClassifySpelling("double")!;
        Assert.Equal("double", info.Cs);
    }

    [Fact]
    public void ClassifyRejects()
    {
        Assert.Null(Gen.ClassifySpelling("void"));
        Assert.Null(Gen.ClassifySpelling(""));
        Assert.Null(Gen.ClassifySpelling("Foo *"));
        Assert.Null(Gen.ClassifySpelling("std::function<void()>"));
        Assert.Null(Gen.ClassifySpelling("SomeClassConstPtr"));
        Assert.Null(Gen.ClassifySpelling("UnknownClass"));
    }

    [Fact]
    public void ClassifyContainers()
    {
        Info info = Gen.ClassifySpelling("std::vector<double>")!;
        Assert.Equal("list", info.Kind);
        Assert.Equal("std::vector<double>", info.Cpp);
        Assert.Equal("IReadOnlyList<double>", info.Cs);
        Assert.Equal("decodeListImpl<std::vector<double>, double>(r)",
                     Gen.DecodeSpecs["std::vector<double>"]);

        info = Gen.ClassifySpelling("VtArray<int>")!;
        Assert.Equal("list", info.Kind);
        Assert.Equal("VtArray<int32_t>", info.Cpp);

        info = Gen.ClassifySpelling("VtIntArray")!;
        Assert.Equal("list", info.Kind);
        Assert.Equal("VtArray<int32_t>", info.Cpp);

        info = Gen.ClassifySpelling("std::map<std::string, int>")!;
        Assert.Equal("map", info.Kind);
        Assert.Equal("Dictionary<string, int>", info.Cs);

        info = Gen.ClassifySpelling("std::pair<int, double>")!;
        Assert.Equal("pair", info.Kind);
        Assert.Equal("(int, double)", info.Cs);

        info = Gen.ClassifySpelling("std::optional<int>")!;
        Assert.Equal("optional", info.Kind);
        Assert.Equal("int?", info.Cs);

        // nested containers recurse
        info = Gen.ClassifySpelling("std::vector<std::vector<int>>")!;
        Assert.Equal("list", info.Kind);
        Assert.Equal("list", info.Elem!.Kind);

        // bad element type -> not marshalable
        Assert.Null(Gen.ClassifySpelling("std::vector<UnknownClass>"));
        // map keys are restricted to string/token/path/scalar/enum
        Assert.NotNull(Gen.ClassifySpelling("std::map<TfToken, int>"));
        Assert.Null(Gen.ClassifySpelling("std::map<std::vector<int>, int>"));
    }

    [Fact]
    public void ClassifyHandleForms()
    {
        Gen.Targets["UsdPrim"] = "prim.h";
        Gen.Storage["UsdPrim"] = "UsdPrim";
        Gen.Traits["UsdPrim"] = new Traits
        {
            Abstract = false, DefaultCtor = true,
            Copyable = true, Movable = true,
        };
        Info info = Gen.ClassifySpelling("UsdPrim")!;
        Assert.Equal("handle", info.Kind);
        Assert.Equal("UsdPrim", info.Cls);
        Assert.Contains(("UsdPrim", "UsdPrim"), Gen.HandleSpecs);

        // RefPtr storage: the bare class is not marshalable, TfRefPtr is.
        Gen.Storage["UsdPrim"] = "UsdPrimRefPtr";
        Assert.Null(Gen.ClassifySpelling("UsdPrim"));
        info = Gen.ClassifySpelling("TfRefPtr<UsdPrim>")!;
        Assert.Equal("handle", info.Kind);
        // const refptr is rejected
        Assert.Null(Gen.ClassifySpelling("TfRefPtr<const UsdPrim>"));
    }

    [Fact]
    public void HandleCandidate()
    {
        Gen.Targets["UsdStage"] = "stage.h";
        Assert.Equal("UsdStage", Gen.HandleCandidate("UsdStage"));
        Assert.Equal("UsdStage", Gen.HandleCandidate("UsdStageRefPtr"));
        Assert.Equal("UsdStage", Gen.HandleCandidate("UsdStageHandle"));
        Assert.Equal("UsdStage", Gen.HandleCandidate("UsdStagePtr"));
        Assert.Null(Gen.HandleCandidate("GfVec3d"));
    }

    [Fact]
    public void StorageCopyable()
    {
        Gen.Storage["A"] = "ARefPtr";
        Assert.True(Gen.StorageCopyable("A"));
        Gen.Storage["B"] = "B";
        Gen.Traits["B"] = new Traits
        {
            Abstract = false, DefaultCtor = true,
            Copyable = true, Movable = true,
        };
        Assert.True(Gen.StorageCopyable("B"));
        Gen.Traits["B"] = new Traits
        {
            Abstract = true, DefaultCtor = false,
            Copyable = false, Movable = false,
        };
        Assert.False(Gen.StorageCopyable("B"));
    }

    [Fact]
    public void RegisterDecodeSpecIdempotent()
    {
        var elem = Info(null, cpp: "int32_t");
        Gen.RegisterDecodeSpec("std::vector<int32_t>", "vector", elem);
        string first = Gen.DecodeSpecs["std::vector<int32_t>"];
        Gen.RegisterDecodeSpec("std::vector<int32_t>", "vector",
                               Info(null, cpp: "double"));
        Assert.Equal(first, Gen.DecodeSpecs["std::vector<int32_t>"]);
        Gen.RegisterDecodeSpec("X", "bogus-container", elem);
        Assert.False(Gen.DecodeSpecs.ContainsKey("X"));
    }

    [Fact]
    public void CsWriteReadFragments()
    {
        Info scalar = Info("scalar", wr: "WriteInt", rd: "ReadInt");
        Assert.Equal("__w.WriteInt(x)", Gen.CsWrite(scalar, "x"));
        Assert.Equal("__r.ReadInt()", Gen.CsRead(scalar));
        Info lst = Info("list");
        lst.Elem = scalar;
        Assert.Equal("__w.WriteList(xs, __e0 => __w.WriteInt(__e0))",
                     Gen.CsWrite(lst, "xs"));
        Assert.Equal("__r.ReadList(() => __r.ReadInt())",
                     Gen.CsRead(lst));
        Info nested = Info("list");
        nested.Elem = lst;
        Assert.Contains("__e1", Gen.CsWrite(nested, "xss"));
        Info enumInfo = Info("enum", cpp: "SomeEnum");
        Assert.Equal("__w.WriteLong(e)", Gen.CsWrite(enumInfo, "e"));
        Assert.Equal("__r.ReadInt()", Gen.CsRead(enumInfo));
        Info handle = Info("handle");
        handle.Cls = "UsdPrim";
        Assert.Equal("__w.WriteHandle(p)", Gen.CsWrite(handle, "p"));
        Assert.Equal("new UsdPrim(__r.ReadHandle())",
                     Gen.CsRead(handle));
        Info opt = Info("optional");
        opt.Elem = scalar;
        Assert.Equal("__r.ReadOptional(() => __r.ReadInt())",
                     Gen.CsRead(opt));
        Assert.Throws<InvalidOperationException>(
            () => Gen.CsWrite(Info("bogus"), "x"));
    }

    [Fact]
    public void CppEncodeStmtFragments()
    {
        Assert.Equal("encodeAs(w, (int64_t)v);",
                     Gen.CppEncodeStmt(Info("enum", cpp: "E"), "v"));
        Assert.Equal("encodeAs(w, v);",
                     Gen.CppEncodeStmt(Info("scalar", cpp: "int32_t"),
                                       "v"));
        string pr = Gen.CppEncodeStmt(Info("primrange",
                                           cpp: "UsdPrimRange"), "v");
        Assert.Contains("_prims", pr);
        Assert.Contains("encodeAs(w, _prims)", pr);
        Assert.Equal("(E)decodeAs<int64_t>(r)",
                     Gen.CppDecodeExpr(Info("enum", cpp: "E")));
        Assert.Equal("decodeAs<int32_t>(r)",
                     Gen.CppDecodeExpr(Info("scalar", cpp: "int32_t")));
    }

    [Fact]
    public void CppEncodeHandleStmt()
    {
        Gen.Storage["UsdPrim"] = "UsdPrim";
        Info info = Info("handle", cpp: "UsdPrim");
        info.Cls = "UsdPrim";
        Assert.Equal(
            "encodeHandle<UsdPrim, false>(w, " +
            "UsdPrim(std::move(result)), \"UsdPrim\");",
            Gen.CppEncodeStmt(info, "result"));
        Assert.Equal(
            "encodeHandle<UsdPrim, false>(w, UsdPrim(result), " +
            "\"UsdPrim\");",
            Gen.CppEncodeStmt(info, "result", moveOk: false));
    }

    [Fact]
    public void CsSignature()
    {
        const string code =
            "    public double GetRadius(double scale, int mode)\n" +
            "    {\n    }";
        Assert.Equal(((object)("GetRadius", "double\x1fint")),
                     Gen.CsSignature(code));
        const string ctor = "    public UsdPrim()\n    {\n    }";
        Assert.Equal(((object)("UsdPrim", "")), Gen.CsSignature(ctor));
        Assert.Equal("no parens here", Gen.CsSignature("no parens here"));
    }

    [Fact]
    public void LocalCppFor()
    {
        Assert.Equal("int64_t",
                     Gen.LocalCppFor(Info(null, cpp: "int64_t"), "long"));
        Assert.Equal("uint64_t",
                     Gen.LocalCppFor(Info(null, cpp: "int64_t"),
                                     "unsigned long"));
        Assert.Equal("double",
                     Gen.LocalCppFor(Info(null, cpp: "double"),
                                     "double"));
    }
}
