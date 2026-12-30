// gen_fullapi.cs - Full-API generator for the typed C# layer over
// OpenUSD WASM. File-based C# program: run with
//   dotnet run tools/gen_fullapi.cs
// (usually via scripts/generate-bindings.sh).
//
// This is the C# port of the former gen_fullapi.py + gen_model.py.
// From the OpenUSD C++ headers (parsed by the ClangSharp extractor in
// tools/extractor, whose JSON model this program consumes) it emits:
//   (a) shim_generated.cpp - one C ABI export per method/ctor, each
//       with try/catch containment (see shim_common.h)
//   (b) Generated.cs - typed C# classes (lock inside each method,
//       IDisposable handles, no Wasmtime types in the public surface)
//   (c) coverage.json - generated/excluded counts with reasons
//
// Target classes come from tools/targets.txt (the frozen pxr-module
// discovery; see that file's header). Only the ClangSharp model
// front-end is supported: the legacy libclang (cindex) front-end and
// its declaration-based traits recursion were Python-only and are
// retired -- traits come from the extractor, as they already did by
// default. The generated file headers still say "gen_fullapi.py":
// the emitted bytes are unchanged from the Python generator's output
// (byte-identical regeneration is the regression gate), and the
// header text is part of those bytes.
//
// Env: USD_INC, TBB_INC, OUT_DIR (default <tools>/generated),
// GEN_FRONTEND (clangsharp; anything else is an error),
// GEN_LIBSTDCXX_INC, GEN_EXTRACTOR_DIR, GEN_RESOURCE_DIR.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

#if !GEN_NO_ENTRY
return GenFullApi.Run(args);
#endif

/// <summary>Process entry point and environment handling.</summary>
static class GenFullApi
{
    /// <summary>Directory containing this source file (tools/).</summary>
    public static string ScriptDir([CallerFilePath] string path = "") =>
        Path.GetDirectoryName(path)!;

    /// <summary>Run the full generation (discovery, parse, emit, write).</summary>
    public static int Run(string[] args)
    {
        string usdInc = Environment.GetEnvironmentVariable("USD_INC") ?? "";
        string tbbInc = Environment.GetEnvironmentVariable("TBB_INC") ?? "";
        if (usdInc.Length == 0 || tbbInc.Length == 0)
        {
            Console.Error.WriteLine("set USD_INC / TBB_INC");
            return 1;
        }
        Gen.UsdInc = usdInc;
        Gen.TbbInc = tbbInc;
        Gen.ClangInc = Environment.GetEnvironmentVariable("CLANG_INC") ?? "";
        string outDir = Environment.GetEnvironmentVariable("OUT_DIR")
            ?? Path.Combine(ScriptDir(), "generated");
        Gen.OutDir = outDir;

        Gen.Targets.Clear();
        foreach ((string cls, string header) in LoadTargets(
                     Path.Combine(ScriptDir(), "targets.txt")))
            Gen.Targets[cls] = header;
        Gen.DetermineStorage();
        Console.WriteLine($"targets: {Gen.Targets.Count}");

        Directory.CreateDirectory(outDir);
        string umbrellaPath = Path.Combine(outDir, "umbrella.h");
        var headers = Gen.Targets.Values.Distinct().OrderBy(
            h => h, StringComparer.Ordinal).ToList();
        var umb = new StringBuilder();
        foreach (string h in headers)
            umb.Append($"#include \"{Gen.RelPath(h, usdInc)}\"\n");
        File.WriteAllText(umbrellaPath, umb.ToString(),
                          new UTF8Encoding(false));

        string frontend = Environment.GetEnvironmentVariable(
            "GEN_FRONTEND") ?? "clangsharp";
        if (frontend != "clangsharp")
        {
            Console.Error.WriteLine(
                "GEN_FRONTEND=cindex is retired: the legacy libclang " +
                "front-end was Python-only. Use the default clangsharp.");
            return 1;
        }
        string modelPath = Model.RunExtractor(
            umbrellaPath, Gen.Targets.Keys.OrderBy(
                k => k, StringComparer.Ordinal).ToList(),
            Gen.ClangArgs().Where(a => a != "-I" + Gen.ClangInc).ToList(),
            outDir, ScriptDir());
        Dictionary<string, RecordCursor> classDefs =
            Model.LoadClassDefs(modelPath, new HashSet<string>(
                Gen.Targets.Keys));
        Console.WriteLine(
            $"class defs: {classDefs.Count}/{Gen.Targets.Count} (clangsharp)");
        foreach ((string cls, RecordCursor cur) in classDefs)
            Gen.Traits[cls] = Gen.FinalizeTraits(cur.Traits);

        (List<string> shimParts, List<string> csParts,
         Dictionary<string, Gen.PerClass> perClass,
         Dictionary<string, int> exportIndex) =
            Gen.EmitAllClasses(classDefs);
        Gen.WriteOutputs(shimParts, csParts, perClass, exportIndex);
        return 0;
    }

    /// <summary>Load the frozen target-class manifest (tools/targets.txt).</summary>
    static List<(string, string)> LoadTargets(string path)
    {
        var list = new List<(string, string)>();
        foreach (string raw in File.ReadAllLines(path))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("#")) continue;
            string[] parts = line.Split('\t');
            list.Add((parts[0], Path.Combine(Gen.UsdInc, parts[1])));
        }
        return list;
    }
}

// ---------------------------------------------------------------------
// Model layer: the extractor's JSON model presented through the same
// surface the generator logic consumes (port of gen_model.py).
// ---------------------------------------------------------------------

/// <summary>Type category, mirroring the cindex TypeKind subset used.</summary>
enum ModelTypeKind { LValueReference, RValueReference, Pointer, Unexposed }

/// <summary>Declaration/cursor kind subset used by the generator.</summary>
enum CKind
{
    Ctor, Method, Destructor, BaseSpecifier, FieldDecl, ClassDecl,
    StructDecl, TypedefDecl, TypeAliasDecl, EnumDecl, UnexposedDecl,
    Namespace, UnexposedExpr,
}

/// <summary>Access specifier (model strings PUBLIC/PROTECTED/PRIVATE/NONE).</summary>
enum Access { Public, Protected, Private, Invalid }

/// <summary>A semantic-parent view (kind + spelling).</summary>
sealed class ParentView
{
    public CKind Kind;
    public string? Spelling;
}

/// <summary>Common declaration view (record cursors and plain decls).</summary>
abstract class DeclView
{
    public abstract CKind Kind { get; }
    public abstract string Spelling { get; }
    public virtual bool IsDefinition() => false;
    public virtual ParentView? SemanticParent => null;
}

/// <summary>A fake child cursor, answering HasDefault() via its kind name.</summary>
sealed class FakeChild
{
    public string KindName = "";
}

/// <summary>A function parameter view (type + name + default flag).</summary>
sealed class ModelParam
{
    readonly JsonElement _node;
    readonly Model _model;

    public ModelParam(JsonElement node, Model model)
    {
        _node = node;
        _model = model;
        Type = new ModelType(
            node.TryGetProperty("type", out JsonElement t) ? t : null,
            model);
    }

    /// <summary>The parameter type.</summary>
    public ModelType Type { get; }

    /// <summary>The parameter name (may be empty).</summary>
    public string Spelling => _node.TryGetProperty("name", out JsonElement n)
        ? n.GetString() ?? "" : "";

    /// <summary>
    /// Fake child cursors answering Gen.HasDefault(): one UNEXPOSED_EXPR
    /// child when the parameter has a default argument, else none.
    /// </summary>
    public List<FakeChild> GetChildren() =>
        _node.TryGetProperty("hasDefault", out JsonElement d) &&
        d.ValueKind == JsonValueKind.True
            ? new List<FakeChild> { new() { KindName = "UNEXPOSED_EXPR" } }
            : new List<FakeChild>();
}

/// <summary>A cindex Type view backed by one JSON model type node.</summary>
sealed class ModelType
{
    readonly JsonElement? _node;
    readonly Model _model;

    public ModelType(JsonElement? node, Model model)
    {
        _node = node;
        _model = model;
    }

    /// <summary>The type spelling exactly as written in the header.</summary>
    public string Spelling => _node is JsonElement n &&
        n.TryGetProperty("spelling", out JsonElement s)
            ? s.GetString() ?? "" : "";

    /// <summary>The type category corresponding to the model kind.</summary>
    public ModelTypeKind Kind => _node is JsonElement n &&
        n.TryGetProperty("kind", out JsonElement k)
            ? k.GetString() switch
            {
                "lvalue_ref" => ModelTypeKind.LValueReference,
                "rvalue_ref" => ModelTypeKind.RValueReference,
                "pointer" => ModelTypeKind.Pointer,
                _ => ModelTypeKind.Unexposed,
            }
            : ModelTypeKind.Unexposed;

    /// <summary>The pointee type (for pointer/reference kinds).</summary>
    public ModelType GetPointee() => new(
        _node is JsonElement n &&
        n.TryGetProperty("pointee", out JsonElement p) &&
        p.ValueKind != JsonValueKind.Null ? p : null, _model);

    /// <summary>
    /// The declaration for this type, if any. Class/struct declarations
    /// resolve to the model's class cursor (so traits and members are
    /// available); other declarations return a lightweight DeclView.
    /// </summary>
    public DeclView? GetDeclaration()
    {
        if (_node is not JsonElement n ||
            !n.TryGetProperty("decl", out JsonElement decl) ||
            decl.ValueKind == JsonValueKind.Null)
            return null;
        string kind = decl.TryGetProperty("kind", out JsonElement k)
            ? k.GetString() ?? "other" : "other";
        if (kind is "class" or "struct")
        {
            string? usr = decl.TryGetProperty("usr", out JsonElement u)
                ? u.GetString() : null;
            RecordCursor? cur = _model.CursorForUsr(usr);
            if (cur != null) return cur;
        }
        return new PlainDecl(decl, _model);
    }
}

/// <summary>Typedef/alias/enum declaration view (non-record declarations).</summary>
sealed class PlainDecl : DeclView
{
    readonly JsonElement _node;
    readonly Model _model;

    public PlainDecl(JsonElement node, Model model)
    {
        _node = node;
        _model = model;
    }

    public override CKind Kind =>
        (_node.TryGetProperty("kind", out JsonElement k)
            ? k.GetString() : "other") switch
        {
            "typedef" => CKind.TypedefDecl,
            "alias" => CKind.TypeAliasDecl,
            "enum" => CKind.EnumDecl,
            "class" => CKind.ClassDecl,
            "struct" => CKind.StructDecl,
            _ => CKind.UnexposedDecl,
        };

    public override string Spelling =>
        _node.TryGetProperty("spelling", out JsonElement s)
            ? s.GetString() ?? "" : "";

    /// <summary>
    /// Enumerator (name, value) pairs for enum decls; null when the
    /// model carries no member list for this decl.
    /// </summary>
    public List<(string Name, long Value)>? Enumerators
    {
        get
        {
            if (!_node.TryGetProperty("members", out JsonElement members) ||
                members.ValueKind == JsonValueKind.Null)
                return null;
            var list = new List<(string, long)>();
            foreach (JsonElement m in members.EnumerateArray())
                list.Add((m.GetProperty("name").GetString() ?? "",
                          m.GetProperty("value").GetInt64()));
            return list;
        }
    }

    /// <summary>The type a typedef/alias refers to.</summary>
    public ModelType UnderlyingTypedefType => new(
        _node.TryGetProperty("underlying", out JsonElement u) &&
        u.ValueKind != JsonValueKind.Null ? u : null, _model);

    public override ParentView SemanticParent => new()
    {
        Kind = (_node.TryGetProperty("parentKind", out JsonElement pk)
            ? pk.GetString() : "other") switch
        {
            "class" => CKind.ClassDecl,
            "struct" => CKind.StructDecl,
            _ => CKind.Namespace,
        },
        Spelling = _node.TryGetProperty("parentSpelling",
                                        out JsonElement ps) &&
                   ps.ValueKind != JsonValueKind.Null
            ? ps.GetString() : null,
    };

    public override bool IsDefinition() =>
        _node.TryGetProperty("isDefinition", out JsonElement d) &&
        d.ValueKind == JsonValueKind.True;
}

/// <summary>A child of a class record (base, ctor, method or field).</summary>
abstract class Child
{
    public abstract CKind Kind { get; }
}

/// <summary>A base-class specifier view.</summary>
sealed class BaseChild : Child
{
    public BaseChild(JsonElement node, Model model) =>
        Type = new ModelType(
            node.TryGetProperty("type", out JsonElement t) ? t : null,
            model);

    public override CKind Kind => CKind.BaseSpecifier;

    /// <summary>The base class type.</summary>
    public ModelType Type { get; }
}

/// <summary>A field declaration view.</summary>
sealed class FieldChild : Child
{
    public FieldChild(JsonElement node, Model model) =>
        Type = new ModelType(
            node.TryGetProperty("type", out JsonElement t) ? t : null,
            model);

    public override CKind Kind => CKind.FieldDecl;

    /// <summary>The field type.</summary>
    public ModelType Type { get; }
}

/// <summary>A callable child (method or constructor) of a class record.</summary>
abstract class CallableChild : Child
{
    protected readonly JsonElement Node;
    protected readonly Model Model;
    protected readonly string? ParentName;

    protected CallableChild(JsonElement node, Model model,
                            string? parentName)
    {
        Node = node;
        Model = model;
        ParentName = parentName;
    }

    /// <summary>The declared access (public/protected/private).</summary>
    public Access AccessSpecifier =>
        (Node.TryGetProperty("access", out JsonElement a)
            ? a.GetString() : null) switch
        {
            "PUBLIC" => Access.Public,
            "PROTECTED" => Access.Protected,
            "PRIVATE" => Access.Private,
            _ => Access.Invalid,
        };

    /// <summary>Parent view carrying the owning class name.</summary>
    public abstract ParentView SemanticParent { get; }

    /// <summary>The callable's parameters, in declaration order.</summary>
    public List<ModelParam> GetArguments()
    {
        var list = new List<ModelParam>();
        if (Node.TryGetProperty("params", out JsonElement ps))
            foreach (JsonElement p in ps.EnumerateArray())
                list.Add(new ModelParam(p, Model));
        return list;
    }

    protected bool Flag(string name) =>
        Node.TryGetProperty(name, out JsonElement v) &&
        v.ValueKind == JsonValueKind.True;
}

/// <summary>A C++ method view backed by a model method node.</summary>
sealed class MethodChild : CallableChild
{
    public MethodChild(JsonElement node, Model model, string? parentName)
        : base(node, model, parentName) { }

    public override CKind Kind =>
        Flag("destructor") ? CKind.Destructor : CKind.Method;

    /// <summary>The method name.</summary>
    public string Spelling => Node.TryGetProperty("name",
        out JsonElement n) ? n.GetString() ?? "" : "";

    /// <summary>Parent view carrying the owning class name.</summary>
    public override ParentView SemanticParent => new()
    {
        Kind = CKind.ClassDecl, Spelling = ParentName,
    };

    /// <summary>The return type.</summary>
    public ModelType ResultType => new(
        Node.TryGetProperty("resultType", out JsonElement r) &&
        r.ValueKind != JsonValueKind.Null ? r : null, Model);

    /// <summary>Whether the method is static.</summary>
    public bool IsStaticMethod() => Flag("isStatic");

    /// <summary>Whether the method is pure virtual.</summary>
    public bool IsPureVirtualMethod() => Flag("isPureVirtual");

    /// <summary>Whether the method is declared = delete.</summary>
    public bool IsDeletedMethod() => Flag("isDeleted");
}

/// <summary>A constructor view backed by a model ctor node.</summary>
sealed class CtorChild : CallableChild
{
    public CtorChild(JsonElement node, Model model, string? parentName)
        : base(node, model, parentName) { }

    public override CKind Kind => CKind.Ctor;

    /// <summary>Parent view carrying the owning class name.</summary>
    public override ParentView SemanticParent => new()
    {
        Kind = CKind.ClassDecl, Spelling = ParentName,
    };

    /// <summary>Whether this is a copy constructor.</summary>
    public bool IsCopyConstructor() => Flag("isCopy");

    /// <summary>Whether this is a move constructor.</summary>
    public bool IsMoveConstructor() => Flag("isMove");

    /// <summary>Whether the constructor is declared = delete.</summary>
    public bool IsDeletedMethod() => Flag("isDeleted");
}

/// <summary>Per-class traits (abstract/default_ctor/copyable/movable).</summary>
sealed class Traits
{
    public bool Abstract, DefaultCtor, Copyable, Movable;

    /// <summary>Parse a traits row from a model record's traits object.</summary>
    public static Traits FromJson(JsonElement node)
    {
        bool Get(string key) =>
            node.ValueKind == JsonValueKind.Object &&
            node.TryGetProperty(key, out JsonElement v) &&
            v.ValueKind == JsonValueKind.True;
        return new Traits
        {
            Abstract = Get("abstract"),
            DefaultCtor = Get("default_ctor"),
            Copyable = Get("copyable"),
            Movable = Get("movable"),
        };
    }
}

/// <summary>A class-record definition cursor backed by the JSON model.</summary>
sealed class RecordCursor : DeclView
{
    readonly JsonElement _record;
    readonly Model _model;

    public RecordCursor(JsonElement record, Model model)
    {
        _record = record;
        _model = model;
        Traits = Traits.FromJson(
            record.TryGetProperty("traits", out JsonElement t)
                ? t : default);
    }

    /// <summary>The extractor-computed traits for this class.</summary>
    public Traits Traits { get; }

    public override string Spelling =>
        _record.TryGetProperty("name", out JsonElement n)
            ? n.GetString() ?? "" : "";

    public override CKind Kind =>
        _record.TryGetProperty("isStruct", out JsonElement s) &&
        s.ValueKind == JsonValueKind.True
            ? CKind.StructDecl : CKind.ClassDecl;

    /// <summary>Source file the record was declared in (may be null).</summary>
    public string? LocationFile =>
        _record.TryGetProperty("file", out JsonElement f) &&
        f.ValueKind != JsonValueKind.Null ? f.GetString() : null;

    public override ParentView SemanticParent => new()
    {
        Kind = CKind.Namespace, Spelling = null,
    };

    public override bool IsDefinition() => true;

    /// <summary>Child views in generator order: bases, ctors, methods, fields.</summary>
    public List<Child> GetChildren()
    {
        string name = Spelling;
        var children = new List<Child>();
        void Add<T>(string key, Func<JsonElement, T> make) where T : Child
        {
            if (_record.TryGetProperty(key, out JsonElement arr))
                foreach (JsonElement item in arr.EnumerateArray())
                    children.Add(make(item));
        }
        Add("bases", n => new BaseChild(n, _model));
        Add("ctors", n => new CtorChild(n, _model, name));
        Add("methods", n => new MethodChild(n, _model, name));
        Add("fields", n => new FieldChild(n, _model));
        return children;
    }
}

/// <summary>The extractor's JSON model plus a per-USR cursor cache.</summary>
sealed class Model
{
    readonly JsonElement _data;
    readonly Dictionary<string, RecordCursor> _cursors = new();

    public Model(JsonElement data) => _data = data;

    /// <summary>The (cached) class cursor for a USR, or null.</summary>
    public RecordCursor? CursorForUsr(string? usr)
    {
        if (usr == null) return null;
        if (_cursors.TryGetValue(usr, out RecordCursor? cached))
            return cached;
        if (!_data.GetProperty("records").TryGetProperty(
                usr, out JsonElement record))
            return null;
        var cur = new RecordCursor(record, this);
        _cursors[usr] = cur;
        return cur;
    }

    /// <summary>
    /// Load class cursors for the wanted class names from a model file.
    /// </summary>
    public static Dictionary<string, RecordCursor> LoadClassDefs(
        string modelPath, HashSet<string> wanted)
    {
        using FileStream fs = File.OpenRead(modelPath);
        using JsonDocument doc = JsonDocument.Parse(fs);
        var model = new Model(doc.RootElement.Clone());
        var found = new Dictionary<string, RecordCursor>();
        foreach (JsonProperty target in
                 model._data.GetProperty("targets").EnumerateObject())
        {
            if (!wanted.Contains(target.Name)) continue;
            RecordCursor? cur = model.CursorForUsr(
                target.Value.ValueKind == JsonValueKind.String
                    ? target.Value.GetString() : null);
            if (cur != null) found[target.Name] = cur;
        }
        return found;
    }

    /// <summary>
    /// Build (if needed) and run the ClangSharp extractor; returns the
    /// model JSON path. Extractor dir: GEN_EXTRACTOR_DIR or ./extractor
    /// next to the generator. Resource dir: GEN_RESOURCE_DIR or the
    /// bundled extractor/clang-resource.
    /// </summary>
    public static string RunExtractor(string umbrellaPath,
        List<string> targetNames, List<string> clangArgs, string outDir,
        string scriptDir)
    {
        string extDir = Environment.GetEnvironmentVariable(
            "GEN_EXTRACTOR_DIR") ?? Path.Combine(scriptDir, "extractor");
        string dll = Path.Combine(extDir, "bin", "Release", "net10.0",
                                  "linux-x64", "UsdExtractor.dll");
        string homeDotnet = Path.Combine(
            Environment.GetFolderPath(
                Environment.SpecialFolder.UserProfile),
            ".dotnet", "dotnet");
        string dotnet = File.Exists(homeDotnet) ? homeDotnet : "dotnet";
        if (!File.Exists(dll))
        {
            var build = Run(dotnet, new[]
            {
                "build", "-c", "Release", "--nologo", "-v", "q",
                Path.Combine(extDir, "UsdExtractor.csproj"),
            });
            if (build.Code != 0)
            {
                Console.Error.WriteLine(
                    $"extractor build failed:\n{build.Out}\n{build.Err}");
                Environment.Exit(1);
            }
        }
        string targetsPath = Path.Combine(outDir, "extractor-targets.txt");
        File.WriteAllText(targetsPath,
                          string.Join("\n", targetNames) + "\n",
                          new UTF8Encoding(false));
        string modelPath = Path.Combine(outDir, "model.json");
        var cmd = new List<string>
        {
            dll, "--umbrella", umbrellaPath, "--targets", targetsPath,
            "--out", modelPath,
        };
        string? resourceDir = Environment.GetEnvironmentVariable(
            "GEN_RESOURCE_DIR");
        if (resourceDir == null)
        {
            string bundled = Path.Combine(extDir, "clang-resource",
                "usr", "lib", "llvm-21", "lib", "clang", "21");
            if (Directory.Exists(bundled)) resourceDir = bundled;
        }
        if (resourceDir != null)
        {
            cmd.Add("--resource-dir");
            cmd.Add(resourceDir);
        }
        cmd.Add("--");
        cmd.AddRange(clangArgs);
        var run = Run(dotnet, cmd);
        if (run.Code != 0)
        {
            Console.Error.WriteLine(
                $"extractor failed:\n{run.Out}\n{run.Err}");
            Environment.Exit(1);
        }
        Console.WriteLine(run.Out.Trim());
        return modelPath;
    }

    static (int Code, string Out, string Err) Run(
        string file, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string a in args) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        string outText = p.StandardOutput.ReadToEnd();
        string errText = p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, outText, errText);
    }
}

// ---------------------------------------------------------------------
// Generator (port of gen_fullapi.py). Registries are static and
// resettable so the unit tests can isolate cases (cf. conftest.py).
// ---------------------------------------------------------------------

/// <summary>An insertion-ordered counter (Python collections.Counter).</summary>
sealed class OrderedCounter
{
    readonly Dictionary<string, int> _counts = new();
    readonly List<string> _order = new();

    /// <summary>Count for a key (0 when absent).</summary>
    public int this[string key]
    {
        get => _counts.TryGetValue(key, out int v) ? v : 0;
        set
        {
            if (!_counts.ContainsKey(key)) _order.Add(key);
            _counts[key] = value;
        }
    }

    /// <summary>Increment a key's count by one.</summary>
    public void Inc(string key) => this[key] = this[key] + 1;

    /// <summary>
    /// (key, count) pairs by count descending; ties keep insertion
    /// order (Python Counter.most_common semantics).
    /// </summary>
    public List<KeyValuePair<string, int>> MostCommon() => _order
        .Select(k => new KeyValuePair<string, int>(k, _counts[k]))
        .OrderByDescending(kv => kv.Value).ToList();

    /// <summary>Remove all entries.</summary>
    public void Clear()
    {
        _counts.Clear();
        _order.Clear();
    }
}

/// <summary>
/// A classify() result: Cs/Kind/Cpp plus kind-specific entries
/// (Wr/Rd writer/reader names, Elem/Key/Val sub-infos, Cls for
/// handles). Mirrors the Python info dict; absent keys are null.
/// </summary>
sealed class Info
{
    public string? Cs, Kind, Cpp, Wr, Rd, Cls, Csenum, Spelling;
    public Info? Elem, Key, Val;
    public bool ValueRef, PtrReturn, CstrReturn;
}

/// <summary>A registered C# enum for a C++ enum type.</summary>
sealed class EnumDef
{
    public string Cs = "";
    public List<(string Name, long Value)> Members = new();
}

/// <summary>The generator's static state and logic.</summary>
static partial class Gen
{
    /// <summary>USD include tree (env USD_INC).</summary>
    public static string UsdInc = "";
    /// <summary>oneTBB include tree (env TBB_INC).</summary>
    public static string TbbInc = "";
    /// <summary>Builtin include dir (env CLANG_INC; unused by clangsharp).</summary>
    public static string ClangInc = "";
    /// <summary>Staging output directory (env OUT_DIR).</summary>
    public static string OutDir = "";

    /// <summary>C++ class name -> declaring header (absolute path).</summary>
    public static readonly Dictionary<string, string> Targets = new();
    /// <summary>C++ class name -> traits (extractor values, finalized).</summary>
    public static readonly Dictionary<string, Traits> Traits = new();
    /// <summary>(cpp type spelling, class) needing decode/encode overloads.</summary>
    public static readonly HashSet<(string, string)> HandleSpecs = new();
    /// <summary>C++ class -> canonical storage spelling.</summary>
    public static readonly Dictionary<string, string> Storage = new();
    /// <summary>C++ type spelling -> decodeAs&lt;&gt; impl template.</summary>
    public static readonly Dictionary<string, string> DecodeSpecs = new();
    /// <summary>Coverage counters (methods_total etc.).</summary>
    public static readonly OrderedCounter Coverage = new();
    /// <summary>Exclusion counters by reason.</summary>
    public static readonly OrderedCounter Excluded = new();
    /// <summary>C++ enum (qualified spelling) -> C# enum definition.</summary>
    public static readonly Dictionary<string, EnumDef> EnumDefs = new();
    /// <summary>C# enum name -> C++ spelling.</summary>
    public static readonly Dictionary<string, string> EnumCsNames = new();

    /// <summary>Clear every registry (test isolation).</summary>
    public static void ResetRegistries()
    {
        Targets.Clear();
        Traits.Clear();
        HandleSpecs.Clear();
        Storage.Clear();
        DecodeSpecs.Clear();
        Coverage.Clear();
        Excluded.Clear();
        EnumDefs.Clear();
        EnumCsNames.Clear();
    }

    /// <summary>C# keywords (parameters colliding are @-escaped).</summary>
    public static readonly HashSet<string> CsKeywords = new()
    {
        "abstract", "as", "base", "bool", "break", "byte", "case",
        "catch", "char", "checked", "class", "const", "continue",
        "decimal", "default", "delegate", "do", "double", "else",
        "enum", "event", "explicit", "extern", "false", "finally",
        "fixed", "float", "for", "foreach", "goto", "if", "implicit",
        "in", "int", "interface", "internal", "is", "lock", "long",
        "namespace", "new", "null", "object", "operator", "out",
        "override", "params", "private", "protected", "public",
        "readonly", "ref", "return", "sbyte", "sealed", "short",
        "sizeof", "stackalloc", "static", "string", "struct",
        "switch", "this", "throw", "true", "try", "typeof", "uint",
        "ulong", "unchecked", "unsafe", "ushort", "using", "virtual",
        "void", "volatile", "while",
    };

    // ---------------- small helpers ----------------

    /// <summary>
    /// Reduce a C++ type spelling to its unqualified base name: strips
    /// a leading const, trailing reference/pointer markers and any
    /// template argument list, then drops namespace qualifiers.
    /// </summary>
    public static string BaseName(string spelling)
    {
        string s = spelling.Trim();
        s = Regex.Replace(s, @"^(const\s+)", "");
        s = s.TrimEnd('&', '*', ' ').Trim();
        int lt = s.IndexOf('<');
        if (lt >= 0) s = s[..lt];
        return s.Split(new[] { "::" }, StringSplitOptions.None)[^1].Trim();
    }

    /// <summary>Split a template argument list on top-level commas.</summary>
    public static List<string> SplitTemplateArgs(string inner)
    {
        var parts = new List<string>();
        int depth = 0;
        string cur = "";
        foreach (char ch in inner)
        {
            if (ch == '<') depth += 1;
            else if (ch == '>') depth -= 1;
            if (ch == ',' && depth == 0)
            {
                parts.Add(cur.Trim());
                cur = "";
            }
            else
            {
                cur += ch;
            }
        }
        if (cur.Trim().Length > 0) parts.Add(cur.Trim());
        return parts;
    }

    /// <summary>Relative path of path from baseDir, '/'-separated.</summary>
    public static string RelPath(string path, string baseDir) =>
        Path.GetRelativePath(baseDir, path).Replace(
            Path.DirectorySeparatorChar, '/');

    static List<string> LibstdcxxIncludes()
    {
        string? cppInc = Environment.GetEnvironmentVariable(
            "GEN_LIBSTDCXX_INC");
        if (string.IsNullOrEmpty(cppInc))
            cppInc = Directory.GetDirectories("/usr/include/c++")[0];
        string ver = cppInc.TrimEnd('/').Split('/')[^1];
        return new List<string>
        {
            $"-I{cppInc}",
            $"-I/usr/include/x86_64-linux-gnu/c++/{ver}",
            "-I/usr/include/x86_64-linux-gnu",
        };
    }

    /// <summary>Clang arguments for parsing the umbrella header.</summary>
    public static List<string> ClangArgs()
    {
        var args = new List<string>
        {
            "-x", "c++", "-std=c++17",
            $"-I{ClangInc}", $"-I{UsdInc}", $"-I{TbbInc}",
        };
        args.AddRange(LibstdcxxIncludes());
        return args;
    }

    /// <summary>
    /// Align stored per-target traits with std::is_* semantics: an
    /// abstract class is neither copy-constructible nor
    /// default-constructible. Applied only where Main stores traits;
    /// verified output-neutral by the oracle sweep (ORACLE-SWEEP.md).
    /// </summary>
    public static Traits FinalizeTraits(Traits traits)
    {
        var t = new Traits
        {
            Abstract = traits.Abstract,
            DefaultCtor = traits.DefaultCtor,
            Copyable = traits.Copyable,
            Movable = traits.Movable,
        };
        if (t.Abstract)
        {
            t.Copyable = false;
            t.DefaultCtor = false;
        }
        return t;
    }

    /// <summary>Whether the class's storage form is copyable + default-ctorable.</summary>
    public static bool StorageCopyable(string cls)
    {
        // RefPtr/Handle storage is always copyable/default-constructible.
        if (Storage[cls] != cls) return true;
        Traits t = Traits.GetValueOrDefault(cls) ?? new Traits();
        return t.Copyable && !t.Abstract;
    }

    // Member types that make the implicit copy ctor deleted even
    // though the field-type recursion cannot resolve them (template
    // specializations such as std::unique_ptr<T>). Shared with the
    // extractor's traits computation (same token list).
    static readonly string[] NonCopyableMemberTokens =
    {
        "std::unique_ptr", "std::mutex", "std::recursive_mutex",
        "std::condition_variable", "std::unique_lock", "std::lock_guard",
        "std::scoped_lock", "std::atomic",
    };

    /// <summary>Whether a member type spelling names a non-copyable token.</summary>
    public static bool MemberForbidsCopy(string spelling) =>
        NonCopyableMemberTokens.Any(tok => spelling.Contains(tok));

    // ---------------- storage determination ----------------

    static (HashSet<string>, HashSet<string>, HashSet<string>,
            HashSet<string>, HashSet<string>) ScanStoragePatterns()
    {
        var sdfHandles = new HashSet<string>();
        var refptrs = new HashSet<string>();
        var typedefs = new HashSet<string>();
        var weakbaseClasses = new HashSet<string>();
        var sharedptrRefptrs = new HashSet<string>();
        var patterns = new (Regex Rx, HashSet<string> Into)[]
        {
            (new Regex(@"SDF_DECLARE_HANDLES\((\w+)\)"), sdfHandles),
            (new Regex(@"TF_DECLARE_(?:WEAK_AND_)?REF_PTRS\((\w+)\)"),
             refptrs),
            (new Regex(@"(?:typedef|using)\s+[^;=]*?\b((?:Usd|Sdf)\w*(?:RefPtr|Handle))\b\s*(?:=|;)"),
             typedefs),
            (new Regex(@"class\s+(\w+)\s*(?::[^\{]*?\bTf(?:Weak|Ref)Base\b)",
                       RegexOptions.Singleline), weakbaseClasses),
            (new Regex(@"(?:using|typedef)\s+(?:std::shared_ptr<[^>]+>\s+)?(\w+RefPtr)\s*(?:=\s*std::shared_ptr|;)"),
             sharedptrRefptrs),
        };
        foreach (string path in Directory.EnumerateFiles(
                     UsdInc, "*.h", SearchOption.AllDirectories))
        {
            string text = File.ReadAllText(
                path, new UTF8Encoding(false, false));
            foreach ((Regex rx, HashSet<string> into) in patterns)
                foreach (Match m in rx.Matches(text))
                    into.Add(m.Groups[1].Value);
        }
        return (sdfHandles, refptrs, typedefs, weakbaseClasses,
                sharedptrRefptrs);
    }

    /// <summary>
    /// Fill Storage: canonical stored type per target class (RefPtr /
    /// Handle where the C++ API uses one, otherwise the class itself).
    /// </summary>
    public static void DetermineStorage()
    {
        (HashSet<string> sdfHandles, HashSet<string> refptrs,
         HashSet<string> typedefs, HashSet<string> weakbaseClasses,
         HashSet<string> sharedptrRefptrs) = ScanStoragePatterns();
        foreach (string cls in Targets.Keys)
        {
            if (sdfHandles.Contains(cls) && cls != "SdfLayer")
                Storage[cls] = cls + "Handle";
            else if ((refptrs.Contains(cls) ||
                      typedefs.Contains(cls + "RefPtr")) &&
                     (weakbaseClasses.Contains(cls) ||
                      sharedptrRefptrs.Contains(cls + "RefPtr")))
                Storage[cls] = cls + "RefPtr";
            else if (typedefs.Contains(cls + "Handle"))
                Storage[cls] = cls + "Handle";
            else
                Storage[cls] = cls;
        }
    }
}

// ---------------------------------------------------------------------
// Type classification (inside Gen). Info: Cs, Kind, Cpp, plus
// kind-specific entries (Wr/Rd, Elem/Key/Val sub-infos, Cls).
// Classify returns null when the type is not marshalable.
// ---------------------------------------------------------------------

static partial class Gen
{
    // spelling base -> (cs type, cpp decode type, writer, reader)
    static readonly Dictionary<string, (string, string, string, string)>
        Scalars = new()
    {
        ["bool"] = ("bool", "bool", "WriteBool", "ReadBool"),
        ["char"] = ("char", "char", "WriteChar", "ReadChar"),
        ["signed char"] = ("sbyte", "int8_t", "WriteSByte", "ReadSByte"),
        ["unsigned char"] = ("byte", "uint8_t", "WriteByte", "ReadByte"),
        ["short"] = ("short", "int16_t", "WriteShort", "ReadShort"),
        ["unsigned short"] = ("ushort", "uint16_t", "WriteUShort", "ReadUShort"),
        ["int"] = ("int", "int32_t", "WriteInt", "ReadInt"),
        ["unsigned int"] = ("uint", "uint32_t", "WriteUInt", "ReadUInt"),
        ["long"] = ("long", "int64_t", "WriteLong", "ReadLong"),
        ["unsigned long"] = ("ulong", "uint64_t", "WriteULong", "ReadULong"),
        ["long long"] = ("long", "int64_t", "WriteLong", "ReadLong"),
        ["unsigned long long"] = ("ulong", "uint64_t", "WriteULong", "ReadULong"),
        ["int8_t"] = ("sbyte", "int8_t", "WriteSByte", "ReadSByte"),
        ["uint8_t"] = ("byte", "uint8_t", "WriteByte", "ReadByte"),
        ["int16_t"] = ("short", "int16_t", "WriteShort", "ReadShort"),
        ["uint16_t"] = ("ushort", "uint16_t", "WriteUShort", "ReadUShort"),
        ["int32_t"] = ("int", "int32_t", "WriteInt", "ReadInt"),
        ["uint32_t"] = ("uint", "uint32_t", "WriteUInt", "ReadUInt"),
        ["int64_t"] = ("long", "int64_t", "WriteLong", "ReadLong"),
        ["uint64_t"] = ("ulong", "uint64_t", "WriteULong", "ReadULong"),
        ["size_t"] = ("ulong", "uint64_t", "WriteULong", "ReadULong"),
        ["ptrdiff_t"] = ("long", "int64_t", "WriteLong", "ReadLong"),
        ["float"] = ("float", "float", "WriteFloat", "ReadFloat"),
        ["double"] = ("double", "double", "WriteDouble", "ReadDouble"),
        ["GfHalf"] = ("float", "GfHalf", "WriteFloat", "ReadFloat"),
    };

    // cpp -> (cs struct, writer, reader)
    static readonly Dictionary<string, (string, string, string)>
        GfTypes = new()
    {
        ["GfVec2f"] = ("Vec2f", "WriteVec2f", "ReadVec2f"),
        ["GfVec3f"] = ("Vec3f", "WriteVec3f", "ReadVec3f"),
        ["GfVec4f"] = ("Vec4f", "WriteVec4f", "ReadVec4f"),
        ["GfVec2d"] = ("Vec2d", "WriteVec2d", "ReadVec2d"),
        ["GfVec3d"] = ("Vec3d", "WriteVec3d", "ReadVec3d"),
        ["GfVec4d"] = ("Vec4d", "WriteVec4d", "ReadVec4d"),
        ["GfVec2i"] = ("Vec2i", "WriteVec2i", "ReadVec2i"),
        ["GfVec3i"] = ("Vec3i", "WriteVec3i", "ReadVec3i"),
        ["GfVec4i"] = ("Vec4i", "WriteVec4i", "ReadVec4i"),
        ["GfVec2h"] = ("Vec2h", "WriteVec2h", "ReadVec2h"),
        ["GfVec3h"] = ("Vec3h", "WriteVec3h", "ReadVec3h"),
        ["GfVec4h"] = ("Vec4h", "WriteVec4h", "ReadVec4h"),
        ["GfMatrix2d"] = ("Matrix2d", "WriteMatrix2d", "ReadMatrix2d"),
        ["GfMatrix3d"] = ("Matrix3d", "WriteMatrix3d", "ReadMatrix3d"),
        ["GfMatrix4d"] = ("Matrix4d", "WriteMatrix4d", "ReadMatrix4d"),
        ["GfMatrix2f"] = ("Matrix2f", "WriteMatrix2f", "ReadMatrix2f"),
        ["GfMatrix3f"] = ("Matrix3f", "WriteMatrix3f", "ReadMatrix3f"),
        ["GfMatrix4f"] = ("Matrix4f", "WriteMatrix4f", "ReadMatrix4f"),
        ["GfQuatf"] = ("Quatf", "WriteQuatf", "ReadQuatf"),
        ["GfQuatd"] = ("Quatd", "WriteQuatd", "ReadQuatd"),
        ["GfQuath"] = ("Quath", "WriteQuath", "ReadQuath"),
        ["GfRange1f"] = ("Range1f", "WriteRange1f", "ReadRange1f"),
        ["GfRange1d"] = ("Range1d", "WriteRange1d", "ReadRange1d"),
        ["GfRange2f"] = ("Range2f", "WriteRange2f", "ReadRange2f"),
        ["GfRange2d"] = ("Range2d", "WriteRange2d", "ReadRange2d"),
        ["GfRange3f"] = ("Range3f", "WriteRange3f", "ReadRange3f"),
        ["GfRange3d"] = ("Range3d", "WriteRange3d", "ReadRange3d"),
        ["GfRay"] = ("Ray", "WriteRay", "ReadRay"),
        ["GfBBox3d"] = ("BBox3d", "WriteBBox3d", "ReadBBox3d"),
        ["GfInterval"] = ("Interval", "WriteInterval", "ReadInterval"),
        ["PurposeInfo"] = ("PurposeInfo", "WritePurposeInfo", "ReadPurposeInfo"),
    };

    /// <summary>
    /// Follow typedef/alias declarations to the underlying type.
    /// Returns (type, typedef name or null).
    /// </summary>
    public static (ModelType, string?) ResolveTypedef(ModelType ctype)
    {
        int seen = 0;
        string? name = null;
        while (seen < 8)
        {
            DeclView? decl = ctype.GetDeclaration();
            if (decl is PlainDecl pd &&
                decl.Kind is CKind.TypedefDecl or CKind.TypeAliasDecl)
            {
                name = decl.Spelling;
                ctype = pd.UnderlyingTypedefType;
                seen += 1;
                continue;
            }
            break;
        }
        return (ctype, name);
    }

    /// <summary>Whether the type's declaration is an enum.</summary>
    public static bool IsEnum(ModelType ctype)
    {
        DeclView? decl = ctype.GetDeclaration();
        return decl != null && decl.Kind == CKind.EnumDecl;
    }

    /// <summary>Target class for a type base name, stripping RefPtr/Handle/etc.</summary>
    public static string? HandleCandidate(string bn)
    {
        if (Targets.ContainsKey(bn)) return bn;
        foreach (string suffix in new[]
                 { "ConstRefPtr", "ConstPtr", "RefPtr", "WeakPtr",
                   "Handle", "Ptr" })
        {
            if (bn.EndsWith(suffix) &&
                Targets.ContainsKey(bn[..^suffix.Length]))
                return bn[..^suffix.Length];
        }
        return null;
    }

    /// <summary>
    /// Classify a model Type into a marshalling info, or null. The top
    /// level is already stripped of ref/pointer by the caller; nested
    /// types come from spelling parse (ClassifySpelling).
    /// </summary>
    public static Info? Classify(ModelType ctype, int depth = 0)
    {
        if (depth > 6) return null;
        string spelling = ctype.Spelling.Trim();
        return ClassifySpelling(spelling, ctype, depth);
    }

    // Element spellings for Vt*Array typedef names clang did not resolve.
    static readonly Dictionary<string, string> VtArrayElemMap = new()
    {
        ["Bool"] = "bool", ["Int"] = "int", ["Int64"] = "int64_t",
        ["UInt"] = "unsigned int", ["UInt64"] = "uint64_t",
        ["Float"] = "float", ["Double"] = "double", ["Half"] = "GfHalf",
        ["String"] = "std::string", ["Token"] = "TfToken",
        ["Vec2f"] = "GfVec2f", ["Vec3f"] = "GfVec3f", ["Vec4f"] = "GfVec4f",
        ["Vec2d"] = "GfVec2d", ["Vec3d"] = "GfVec3d", ["Vec4d"] = "GfVec4d",
        ["Vec2i"] = "GfVec2i", ["Vec3i"] = "GfVec3i", ["Vec4i"] = "GfVec4i",
        ["Vec2h"] = "GfVec2h", ["Vec3h"] = "GfVec3h", ["Vec4h"] = "GfVec4h",
        ["Matrix2d"] = "GfMatrix2d", ["Matrix3d"] = "GfMatrix3d",
        ["Matrix4d"] = "GfMatrix4d", ["Matrix2f"] = "GfMatrix2f",
        ["Matrix3f"] = "GfMatrix3f", ["Matrix4f"] = "GfMatrix4f",
        ["Quatf"] = "GfQuatf", ["Quatd"] = "GfQuatd", ["Quath"] = "GfQuath",
        ["Range1f"] = "GfRange1f", ["Range1d"] = "GfRange1d",
        ["Range2f"] = "GfRange2f", ["Range2d"] = "GfRange2d",
        ["Range3f"] = "GfRange3f", ["Range3d"] = "GfRange3d",
    };

    /// <summary>
    /// Classify container/refptr template spellings. Returns
    /// (handled, info): handled is true when the spelling matched a
    /// template form (info is then the classification, or null when
    /// the form is not marshalable); false means "not a template
    /// form -- keep classifying".
    /// </summary>
    static (bool, Info?) ClassifyTemplate(string s, string bn, int depth)
    {
        Match m = Regex.Match(s,
            @"^(?:std::)?(vector|set|unordered_set)<\s*(.+)>$");
        if (m.Success)
        {
            Info? elem = ClassifySpelling(
                SplitTemplateArgs(m.Groups[2].Value)[0], null, depth + 1);
            if (elem == null) return (true, null);
            if (elem.Kind == "handle" && !StorageCopyable(elem.Cls!))
                return (true, null);
            string cpp = NormalizeCpp(
                s.StartsWith("std::") ? s : $"std::{s}");
            RegisterDecodeSpec(cpp, m.Groups[1].Value, elem);
            return (true, new Info
            {
                Cs = $"IReadOnlyList<{elem.Cs}>", Kind = "list",
                Cpp = cpp, Elem = elem,
            });
        }
        m = Regex.Match(s, @"^VtArray<\s*(.+)>$");
        if (m.Success)
        {
            Info? elem = ClassifySpelling(
                m.Groups[1].Value, null, depth + 1);
            if (elem == null) return (true, null);
            if (elem.Kind == "handle" && !StorageCopyable(elem.Cls!))
                return (true, null);
            string cpp = $"VtArray<{elem.Cpp}>";
            RegisterDecodeSpec(cpp, "vtarray", elem);
            return (true, new Info
            {
                Cs = $"IReadOnlyList<{elem.Cs}>", Kind = "list",
                Cpp = cpp, Elem = elem,
            });
        }
        m = Regex.Match(s, @"^(?:std::)?(map|unordered_map)<\s*(.+)>$");
        if (m.Success)
        {
            List<string> kv = SplitTemplateArgs(m.Groups[2].Value);
            if (kv.Count < 2) return (true, null);
            Info? k = ClassifySpelling(kv[0], null, depth + 1);
            Info? v = ClassifySpelling(kv[1], null, depth + 1);
            if (k == null || v == null || k.Kind is not (
                    "string" or "token" or "path" or "scalar" or "enum"))
                return (true, null);
            string cpp = NormalizeCpp(
                s.StartsWith("std::") ? s : $"std::{s}");
            RegisterDecodeSpec(cpp, m.Groups[1].Value, k, v);
            return (true, new Info
            {
                Cs = $"Dictionary<{k.Cs}, {v.Cs}>", Kind = "map",
                Cpp = cpp, Key = k, Val = v,
            });
        }
        m = Regex.Match(s, @"^(?:std::)?pair<\s*(.+)>$");
        if (m.Success)
        {
            List<string> ab = SplitTemplateArgs(m.Groups[1].Value);
            if (ab.Count != 2) return (true, null);
            Info? a = ClassifySpelling(ab[0], null, depth + 1);
            Info? b = ClassifySpelling(ab[1], null, depth + 1);
            if (a == null || b == null) return (true, null);
            string cpp = $"std::pair<{a.Cpp}, {b.Cpp}>";
            RegisterDecodeSpec(cpp, "pair", a, b);
            return (true, new Info
            {
                Cs = $"({a.Cs}, {b.Cs})", Kind = "pair",
                Cpp = cpp, Key = a, Val = b,
            });
        }
        m = Regex.Match(s, @"^(?:std::)?optional<\s*(.+)>$");
        if (m.Success)
        {
            Info? elem = ClassifySpelling(
                m.Groups[1].Value, null, depth + 1);
            if (elem == null || elem.Kind is "list" or "map" or "pair"
                    or "dict")
                return (true, null);
            string cpp = $"std::optional<{elem.Cpp}>";
            RegisterDecodeSpec(cpp, "optional", elem);
            string cs = elem.Cs!.EndsWith("?") ? elem.Cs : elem.Cs + "?";
            return (true, new Info
            {
                Cs = cs, Kind = "optional", Cpp = cpp, Elem = elem,
            });
        }
        m = Regex.Match(s,
            @"^(?:TfRefPtr|TfWeakPtr|SdfHandle|std::shared_ptr)<\s*(.+)>$");
        if (m.Success)
        {
            string inner = m.Groups[1].Value.Trim();
            if (inner.StartsWith("const "))
                // const refptr: cannot store as mutable storage
                return (true, null);
            string? cls = HandleCandidate(BaseName(inner));
            if (cls != null) return (true, HandleInfo(cls, s));
            return (true, null);
        }

        // *Vector / *Set typedef spellings that clang didn't resolve
        // (nested template arguments): map known element names.
        foreach ((string suffix, string tmpl) in new[]
                 { ("Vector", "std::vector"), ("Set", "std::set") })
        {
            if (bn.EndsWith(suffix) && bn.Length > suffix.Length)
            {
                string elemBn = bn[..^suffix.Length];
                Info? elem = ClassifySpelling(elemBn, null, depth + 1);
                if (elem != null)
                {
                    string cpp = $"{tmpl}<{elem.Cpp}>";
                    RegisterDecodeSpec(
                        cpp, tmpl.Split(new[] { "::" },
                                        StringSplitOptions.None)[^1],
                        elem);
                    return (true, new Info
                    {
                        Cs = $"IReadOnlyList<{elem.Cs}>", Kind = "list",
                        Cpp = cpp, Elem = elem,
                    });
                }
            }
        }
        if (bn.StartsWith("Vt") && bn.EndsWith("Array"))
        {
            string elemBn = bn[2..^"Array".Length];
            if (VtArrayElemMap.TryGetValue(elemBn, out string? mapped))
            {
                Info? elem = ClassifySpelling(mapped, null, depth + 1);
                if (elem == null) return (true, null);
                string cpp = $"VtArray<{elem.Cpp}>";
                RegisterDecodeSpec(cpp, "vtarray", elem);
                return (true, new Info
                {
                    Cs = $"IReadOnlyList<{elem.Cs}>", Kind = "list",
                    Cpp = cpp, Elem = elem,
                });
            }
            return (true, null);
        }
        return (false, null);
    }

    /// <summary>
    /// Enumerator (name, value) pairs for an enum declaration, or
    /// null when no member list is available.
    /// </summary>
    static List<(string Name, long Value)>? EnumMembers(DeclView? decl)
    {
        if (decl is PlainDecl pd) return pd.Enumerators;
        if (decl is RecordCursor) return new List<(string, long)>();
        return null;
    }

    /// <summary>
    /// Register a C# enum for a C++ enum decl; return its C# name.
    /// The C# name is the decl spelling, prefixed with the parent
    /// class name for class-scoped enums (UsdStage::InitialLoadSet
    /// -&gt; UsdStageInitialLoadSet). Returns null (caller keeps the
    /// plain int mapping) when the enumerators are unavailable or
    /// the C# name is already taken by a different enum.
    /// </summary>
    static string? RegisterEnum(DeclView decl, string cpp,
                                ParentView? parent)
    {
        if (EnumDefs.TryGetValue(cpp, out EnumDef? existing))
            return existing.Cs;
        List<(string Name, long Value)>? members = EnumMembers(decl);
        if (members == null || members.Count == 0) return null;
        string cs;
        if (parent != null &&
            parent.Kind is CKind.ClassDecl or CKind.StructDecl)
            cs = $"{parent.Spelling}{decl.Spelling}";
        else
            cs = decl.Spelling;
        if (EnumCsNames.TryGetValue(cs, out string? taken) && taken != cpp)
            return null;
        EnumDefs[cpp] = new EnumDef { Cs = cs, Members = members };
        EnumCsNames[cs] = cpp;
        return cs;
    }

    /// <summary>Render one registered C# enum definition.</summary>
    public static string EmitEnum(string cpp)
    {
        EnumDef info = EnumDefs[cpp];
        string underlying = info.Members.All(
            mv => mv.Value >= -2147483648L && mv.Value < 2147483648L)
            ? "int" : "long";
        var lines = new List<string>
        {
            $"/// <summary>Typed form of the C++ enum {cpp}; " +
            "values match the C++ enumerators exactly.</summary>",
            $"public enum {info.Cs} : {underlying}",
            "{",
        };
        foreach ((string name, long value) in info.Members)
        {
            string member = CsKeywords.Contains(name) ? "@" + name : name;
            lines.Add($"    {member} = {value},");
        }
        lines.Add("}");
        return string.Join("\n", lines);
    }

    /// <summary>
    /// Classify an enum type: typed C# enum when registerable; falls
    /// back to the plain int mapping when the enumerators are
    /// unavailable or the C# name is taken.
    /// </summary>
    static Info ClassifyEnum(string s, ModelType ctype)
    {
        DeclView? decl = ctype.GetDeclaration();
        ParentView? parent = decl?.SemanticParent;
        string cpp;
        if (parent != null &&
            parent.Kind is CKind.ClassDecl or CKind.StructDecl)
            cpp = $"{parent.Spelling}::{decl!.Spelling}";
        else
            cpp = s;
        string? csEnum = decl != null
            ? RegisterEnum(decl, cpp, parent) : null;
        if (csEnum != null)
            return new Info
            {
                Cs = csEnum, Kind = "enum", Cpp = cpp, Csenum = csEnum,
            };
        return new Info { Cs = "int", Kind = "enum", Cpp = cpp };
    }

    /// <summary>Classify a type spelling into a marshalling info, or null.</summary>
    public static Info? ClassifySpelling(string spelling,
                                         ModelType? ctype = null,
                                         int depth = 0)
    {
        string s = spelling.Trim();
        s = Regex.Replace(s, @"^(const\s+)", "");
        s = Regex.Replace(s, @"^(class|struct|enum)\s+", "");
        s = Regex.Replace(s, @"\s+const$", "");
        s = s.TrimEnd('&', ' ').Trim();
        if (s.Length == 0 || s == "void") return null;
        if (s.Contains('*')) return null;
        // function types / callbacks
        if (s.Contains('(')) return null;

        if (BaseName(s).EndsWith("ConstPtr") ||
            BaseName(s).EndsWith("ConstRefPtr") ||
            BaseName(s).EndsWith("ConstHandle"))
            return null;
        // Resolve typedef via clang when available (top level only).
        if (ctype != null)
        {
            (ModelType resolved, string? tdName) = ResolveTypedef(ctype);
            if (tdName != null)
            {
                string rs = resolved.Spelling.Trim();
                // Keep handle/refptr typedefs as handle types (storage
                // form), expand everything else (vectors, maps,
                // scalars, ...).
                string bn0 = BaseName(s);
                string? cls0 = HandleCandidate(bn0);
                if (cls0 != null && (bn0.EndsWith("Handle") ||
                        bn0.EndsWith("RefPtr") || bn0.EndsWith("WeakPtr") ||
                        bn0.EndsWith("Ptr")))
                    return HandleInfo(cls0, s);
                if (rs != s)
                    return ClassifySpelling(rs, null, depth + 1);
            }
        }

        string bn = BaseName(s);

        if (ctype != null && IsEnum(ctype))
            return ClassifyEnum(s, ctype);
        if (Scalars.TryGetValue(bn, out var sc) && !s.Contains('<'))
            return new Info
            {
                Cs = sc.Item1, Kind = "scalar", Cpp = sc.Item2,
                Wr = sc.Item3, Rd = sc.Item4,
            };
        if (bn == "string" || s.Contains("basic_string"))
            return new Info
            {
                Cs = "string", Kind = "string", Cpp = "std::string",
                Wr = "WriteString", Rd = "ReadString",
            };
        if (bn == "TfToken")
            return new Info
            {
                Cs = "string", Kind = "token", Cpp = "TfToken",
                Wr = "WriteToken", Rd = "ReadToken",
            };
        if (bn == "SdfPath")
            return new Info
            {
                Cs = "string", Kind = "path", Cpp = "SdfPath",
                Wr = "WritePath", Rd = "ReadPath",
            };
        if (bn == "SdfAssetPath")
            return new Info
            {
                Cs = "UsdAssetPath", Kind = "assetpath",
                Cpp = "SdfAssetPath", Wr = "WriteAssetPath",
                Rd = "ReadAssetPath",
            };
        if (bn == "UsdTimeCode")
            return new Info
            {
                Cs = "UsdTimeCode", Kind = "timecode", Cpp = "UsdTimeCode",
                Wr = "WriteTimeCode", Rd = "ReadTimeCode",
            };
        if (bn == "VtValueRef")
            return new Info
            {
                Cs = "object?", Kind = "value", Cpp = "VtValue",
                Wr = "WriteValue", Rd = "ReadValue", ValueRef = true,
            };
        if (bn == "VtValue")
            return new Info
            {
                Cs = "object?", Kind = "value", Cpp = "VtValue",
                Wr = "WriteValue", Rd = "ReadValue",
            };
        if (bn == "VtDictionary")
            return new Info
            {
                Cs = "Dictionary<string, object?>", Kind = "dict",
                Cpp = "VtDictionary", Wr = "WriteDict", Rd = "ReadDict",
            };
        if (GfTypes.TryGetValue(bn, out var gf))
        {
            string cpp = bn == "PurposeInfo"
                ? "UsdGeomImageable::PurposeInfo" : bn;
            return new Info
            {
                Cs = gf.Item1, Kind = "gf", Cpp = cpp,
                Wr = gf.Item2, Rd = gf.Item3,
            };
        }
        if (bn == "UsdPrimRange")
            return new Info
            {
                Cs = "IReadOnlyList<UsdPrim>", Kind = "primrange",
                Cpp = "UsdPrimRange",
            };

        // Templates
        (bool handled, Info? tinfo) = ClassifyTemplate(s, bn, depth);
        if (handled) return tinfo;

        string? cls = HandleCandidate(bn);
        if (cls != null)
        {
            // Plain class name (value or refbase). If storage is
            // RefPtr/Handle but the type is the bare class, a
            // by-value/ref parameter cannot be satisfied from
            // storage -> not marshalable in that form.
            if (bn == cls && Storage[cls] != cls) return null;
            return HandleInfo(cls, s);
        }
        return null;
    }

    static readonly List<(string, string)> VtArrayTypedefs = new()
    {
        ("VtBoolArray", "VtArray<bool>"),
        ("VtIntArray", "VtArray<int>"),
        ("VtInt64Array", "VtArray<int64_t>"),
        ("VtUIntArray", "VtArray<unsigned int>"),
        ("VtUInt64Array", "VtArray<uint64_t>"),
        ("VtFloatArray", "VtArray<float>"),
        ("VtDoubleArray", "VtArray<double>"),
        ("VtHalfArray", "VtArray<GfHalf>"),
        ("VtStringArray", "VtArray<std::string>"),
        ("VtTokenArray", "VtArray<TfToken>"),
        ("VtVec2fArray", "VtArray<GfVec2f>"),
        ("VtVec3fArray", "VtArray<GfVec3f>"),
        ("VtVec4fArray", "VtArray<GfVec4f>"),
        ("VtVec2dArray", "VtArray<GfVec2d>"),
        ("VtVec3dArray", "VtArray<GfVec3d>"),
        ("VtVec4dArray", "VtArray<GfVec4d>"),
        ("VtVec2iArray", "VtArray<GfVec2i>"),
        ("VtVec3iArray", "VtArray<GfVec3i>"),
        ("VtVec4iArray", "VtArray<GfVec4i>"),
        ("VtVec2hArray", "VtArray<GfVec2h>"),
        ("VtVec3hArray", "VtArray<GfVec3h>"),
        ("VtVec4hArray", "VtArray<GfVec4h>"),
        ("VtMatrix2dArray", "VtArray<GfMatrix2d>"),
        ("VtMatrix3dArray", "VtArray<GfMatrix3d>"),
        ("VtMatrix4dArray", "VtArray<GfMatrix4d>"),
        ("VtMatrix2fArray", "VtArray<GfMatrix2f>"),
        ("VtMatrix3fArray", "VtArray<GfMatrix3f>"),
        ("VtMatrix4fArray", "VtArray<GfMatrix4f>"),
        ("VtQuatfArray", "VtArray<GfQuatf>"),
        ("VtQuatdArray", "VtArray<GfQuatd>"),
        ("VtQuathArray", "VtArray<GfQuath>"),
        ("VtRange1fArray", "VtArray<GfRange1f>"),
        ("VtRange1dArray", "VtArray<GfRange1d>"),
        ("VtRange2fArray", "VtArray<GfRange2f>"),
        ("VtRange2dArray", "VtArray<GfRange2d>"),
        ("VtRange3fArray", "VtArray<GfRange3f>"),
        ("VtRange3dArray", "VtArray<GfRange3d>"),
    };

    /// <summary>
    /// Canonicalize a C++ spelling for the generated shim code: strips
    /// the pxrInternal inline-namespace prefix and class/struct/enum
    /// keywords, and expands Vt*Array typedefs to VtArray&lt;...&gt;.
    /// </summary>
    public static string NormalizeCpp(string s)
    {
        s = Regex.Replace(s,
            @"pxrInternal_v0_\d+_\d+__pxrReserved__::", "");
        s = Regex.Replace(s, @"\b(class|struct|enum)\s+", "");
        foreach ((string td, string real) in VtArrayTypedefs)
            s = Regex.Replace(s, $@"\b{td}\b", _ => real);
        return s.Trim();
    }

    /// <summary>
    /// Build the info for a handle (target-class) type. Also records
    /// the (cpp type, class) pair in HandleSpecs so Main emits the
    /// per-type decode/encode overloads.
    /// </summary>
    public static Info HandleInfo(string cls, string spelling)
    {
        string bn = BaseName(spelling);
        string cpp;
        if (bn == cls)
            cpp = cls;
        else if (spelling.Contains('<'))
            cpp = Regex.Replace(spelling.Trim(),
                @"pxrInternal_v0_\d+_\d+__pxrReserved__::", "");
        else
            cpp = bn;
        if (Storage[cls] == cls + "RefPtr" && cpp == cls + "Ptr")
            cpp = cls + "WeakPtr";
        HandleSpecs.Add((cpp, cls));
        return new Info
        {
            Cs = cls, Kind = "handle", Cpp = cpp, Cls = cls,
            Spelling = spelling,
        };
    }

    /// <summary>
    /// Record the decodeAs&lt;&gt; implementation template for a
    /// container type (element info, or key/value pair for map/pair).
    /// </summary>
    public static void RegisterDecodeSpec(string cpp, string container,
                                          Info sub) =>
        RegisterDecodeSpecCore(cpp, container, sub, null, null);

    /// <summary>Map/pair overload of RegisterDecodeSpec.</summary>
    public static void RegisterDecodeSpec(string cpp, string container,
                                          Info first, Info second) =>
        RegisterDecodeSpecCore(cpp, container, null, first, second);

    static void RegisterDecodeSpecCore(string cpp, string container,
        Info? sub, Info? first, Info? second)
    {
        if (DecodeSpecs.ContainsKey(cpp)) return;
        string impl;
        switch (container)
        {
            case "vector":
            case "set":
            case "unordered_set":
                impl = $"decodeListImpl<{cpp}, {sub!.Cpp}>(r)";
                break;
            case "vtarray":
                impl = $"decodeVtArrayImpl<{sub!.Cpp}>(r)";
                break;
            case "map":
            case "unordered_map":
                impl = $"decodeMapImpl<{cpp}, {first!.Cpp}, {second!.Cpp}>(r)";
                break;
            case "pair":
                impl = $"decodePairImpl<{first!.Cpp}, {second!.Cpp}>(r)";
                break;
            case "optional":
                impl = $"decodeOptionalImpl<{sub!.Cpp}>(r)";
                break;
            default:
                return;
        }
        DecodeSpecs[cpp] = impl;
    }
}

// ---------------------------------------------------------------------
// C# / C++ expression generation, parameter analysis and emission.
// ---------------------------------------------------------------------

/// <summary>
/// One analyzed method parameter: Name (C#, keyword-escaped), Mode
/// ("in"/"out"/"inout"), Info (classify result), LocalCpp (shim-side
/// local type) and PassKind (value/ref/move/cstr/ptr_in/ptr_out).
/// </summary>
sealed class Param
{
    public string Name = "";
    public string Mode = "in";
    public Info Info = new();
    public string LocalCpp = "";
    public string PassKind = "";
}

static partial class Gen
{
    // ---------------- C# write/read expressions ----------------

    /// <summary>C# expression writing a value of this type to the wire writer.</summary>
    public static string CsWrite(Info info, string var, int depth = 0)
    {
        switch (info.Kind)
        {
            case "scalar":
            case "string":
            case "token":
            case "path":
            case "assetpath":
            case "timecode":
            case "gf":
                return $"__w.{info.Wr}({var})";
            case "enum":
                return info.Csenum != null
                    ? $"__w.WriteLong((long){var})"
                    : $"__w.WriteLong({var})";
            case "value":
                return $"__w.WriteValue({var})";
            case "dict":
                return $"__w.WriteDict({var})";
            case "handle":
                return $"__w.WriteHandle({var})";
            case "list":
            {
                string e = $"__e{depth}";
                return $"__w.WriteList({var}, {e} => " +
                       $"{CsWrite(info.Elem!, e, depth + 1)})";
            }
            case "map":
            {
                string kk = $"__k{depth}", vv = $"__v{depth}";
                return $"__w.WriteMap({var}, {kk} => " +
                       $"{CsWrite(info.Key!, kk, depth + 1)}, " +
                       $"{vv} => {CsWrite(info.Val!, vv, depth + 1)})";
            }
            case "pair":
            {
                string a = $"__a{depth}", b = $"__b{depth}";
                return $"__w.WritePair({var}, {a} => " +
                       $"{CsWrite(info.Key!, a, depth + 1)}, " +
                       $"{b} => {CsWrite(info.Val!, b, depth + 1)})";
            }
            case "optional":
            {
                string e = $"__e{depth}";
                return $"__w.WriteOptional({var}, {e} => " +
                       $"{CsWrite(info.Elem!, e, depth + 1)})";
            }
            default:
                throw new InvalidOperationException(
                    $"cs_write: unknown kind {info.Kind}");
        }
    }

    /// <summary>C# expression reading a value of this type from the wire reader.</summary>
    public static string CsRead(Info info, int depth = 0)
    {
        switch (info.Kind)
        {
            case "scalar":
            case "string":
            case "token":
            case "path":
            case "assetpath":
            case "timecode":
            case "gf":
                return $"__r.{info.Rd}()";
            case "enum":
                return info.Csenum != null
                    ? $"({info.Csenum})__r.ReadInt()"
                    : "__r.ReadInt()";
            case "value":
                return "__r.ReadValue()";
            case "dict":
                return "__r.ReadDict()";
            case "handle":
                return $"new {info.Cls}(__r.ReadHandle())";
            case "list":
                return "__r.ReadList(() => " +
                       $"{CsRead(info.Elem!, depth + 1)})";
            case "map":
                return "__r.ReadMap(() => " +
                       $"{CsRead(info.Key!, depth + 1)}, () => " +
                       $"{CsRead(info.Val!, depth + 1)})";
            case "pair":
                return "__r.ReadPair(() => " +
                       $"{CsRead(info.Key!, depth + 1)}, () => " +
                       $"{CsRead(info.Val!, depth + 1)})";
            case "optional":
                return "__r.ReadOptional(() => " +
                       $"{CsRead(info.Elem!, depth + 1)})";
            case "primrange":
                return "__r.ReadList(() => new UsdPrim(__r.ReadHandle()))";
            default:
                throw new InvalidOperationException(
                    $"cs_read: unknown kind {info.Kind}");
        }
    }

    // ---------------- C++ encode/decode expressions ----------------

    /// <summary>C++ expression decoding a value of this type from Reader r.</summary>
    public static string CppDecodeExpr(Info info) =>
        info.Kind == "enum"
            ? $"({info.Cpp})decodeAs<int64_t>(r)"
            : $"decodeAs<{info.Cpp}>(r)";

    static string EncodeHandleStmt(Info info, string var, bool moveOk)
    {
        if (info.PtrReturn)
        {
            string cls0 = info.Cls!;
            return $"if ({var}) encodeHandleShared(w, " +
                   $"std::make_shared<{cls0}>(*{var}), \"{cls0}\"); " +
                   "else { w.u8(THandle); w.pod<int32_t>(0); }";
        }
        string cls = info.Cls!;
        string storage = Storage[cls];
        if (info.Cpp != cls && storage != cls)
            return $"encodeAs(w, {var});";
        string nullable = storage != cls ? "true" : "false";
        string expr = moveOk ? $"std::move({var})" : var;
        return $"encodeHandle<{storage}, {nullable}>" +
               $"(w, {storage}({expr}), \"{cls}\");";
    }

    /// <summary>Statement(s) encoding a C++ value into Writer w.</summary>
    public static string CppEncodeStmt(Info info, string var,
                                       bool moveOk = true)
    {
        switch (info.Kind)
        {
            case "handle":
                return EncodeHandleStmt(info, var, moveOk);
            case "enum":
                return $"encodeAs(w, (int64_t){var});";
            case "primrange":
                return "{ std::vector<UsdPrim> _prims; " +
                       $"for (const UsdPrim& _p : {var}) " +
                       "_prims.push_back(_p); encodeAs(w, _prims); }";
            case "optional" when info.Elem!.Kind == "handle":
            {
                string cls = info.Elem.Cls!;
                string storage = Storage[cls];
                string nullable = storage != cls ? "true" : "false";
                return $"if ({var}) encodeHandle<{storage}, {nullable}>" +
                       $"(w, {storage}(*{var}), \"{cls}\"); " +
                       "else w.u8(TNone);";
            }
            default:
                return $"encodeAs(w, {var});";
        }
    }

    // ---------------- parameter analysis ----------------

    /// <summary>Whether a parameter has a default argument expression.</summary>
    public static bool HasDefault(ModelParam parm) =>
        parm.GetChildren().Any(c => IsDefaultKindName(c.KindName));

    /// <summary>The kind-name predicate behind HasDefault (test surface).</summary>
    public static bool IsDefaultKindName(string n) =>
        n.Contains("EXPR") || n.Contains("LITERAL") ||
        n is "UNARY_OPERATOR" or "BINARY_OPERATOR" or
            "CONDITIONAL_OPERATOR" or "INIT_LIST_EXPR" or
            "PAREN_EXPR" or "ARRAY_SUBSCRIPT_EXPR";

    /// <summary>C# parameter name for a parameter spelling (keyword-escaped).</summary>
    public static string ArgName(string spelling, int i)
    {
        string name = spelling;
        if (name.Length == 0 ||
            !Regex.IsMatch(name, "^[A-Za-z_][A-Za-z0-9_]*$"))
            name = $"arg{i}";
        if (CsKeywords.Contains(name)) name = "@" + name;
        return name;
    }

    /// <summary>Exact C++ local type for a parameter (vs. the canonical decode type).</summary>
    public static string LocalCppFor(Info info, string spelling)
    {
        string exact = NormalizeCpp(
            spelling.Replace("const ", "").Trim());
        exact = exact switch
        {
            "long" => "int64_t",
            "unsigned long" => "uint64_t",
            "long long" => "int64_t",
            "unsigned long long" => "uint64_t",
            _ => exact,
        };
        if (Scalars.ContainsKey(exact) || exact == info.Cpp ||
            exact.Contains("::") || exact.Contains('<') ||
            Targets.ContainsKey(BaseName(exact)) ||
            HandleCandidate(BaseName(exact)) != null)
            return exact;
        return info.Cpp!;
    }

    static (Param?, string?) AnalyzePointerParam(
        ModelParam parm, int i, ModelType inner, string spelling)
    {
        var p = new Param { Name = ArgName(parm.Spelling, i) };
        ModelType pointee = inner.GetPointee();
        string pspelling = pointee.Spelling.Trim();
        if (BaseName(pspelling) == "char")
        {
            if (spelling.Contains("const"))
            {
                p.Info = new Info
                {
                    Cs = "string", Kind = "string", Cpp = "std::string",
                    Wr = "WriteString", Rd = "ReadString",
                };
                p.Mode = "in";
                p.PassKind = "cstr";
                return (p, null);
            }
            return (null, "char* 引数");
        }
        if (BaseName(pspelling) == "void")
            return (null, "void* 引数");
        Info? info = Classify(pointee);
        if (info == null)
            return (null, $"引数未対応: {BaseName(pspelling)}*");
        p.Info = info;
        p.LocalCpp = LocalCppFor(info, pspelling);
        if (spelling.Contains("const"))
        {
            p.Mode = "in";
            p.PassKind = "ptr_in";
        }
        else
        {
            p.Mode = "out";
            p.PassKind = "ptr_out";
        }
        return (p, null);
    }

    /// <summary>
    /// Analyze one parameter. Returns (param, null) or (null, reason)
    /// when the parameter type is not marshalable.
    /// </summary>
    public static (Param?, string?) AnalyzeParam(ModelParam parm, int i)
    {
        ModelType t = parm.Type;
        string spelling = t.Spelling.Trim();

        // Strip reference
        bool isRef = t.Kind is ModelTypeKind.LValueReference
            or ModelTypeKind.RValueReference;
        bool isRvalue = t.Kind == ModelTypeKind.RValueReference;
        ModelType inner = isRef ? t.GetPointee() : t;
        string head = spelling.Split('&')[0].Split('*')[0];
        bool isConst = head.Contains("const");

        if (inner.Kind == ModelTypeKind.Pointer)
            return AnalyzePointerParam(parm, i, inner, spelling);

        var p = new Param { Name = ArgName(parm.Spelling, i), Mode = "in" };
        Info? info = Classify(inner);
        if (info == null)
            return (null, $"引数未対応: {BaseName(spelling)}");
        if (info.Kind == "primrange")
            return (null, "引数未対応: UsdPrimRange");
        p.Info = info;
        p.LocalCpp = LocalCppFor(info, inner.Spelling);
        if (isRef && !isConst && !isRvalue)
        {
            p.Mode = "inout";
            p.PassKind = "ref";
        }
        else if (isRvalue)
        {
            p.Mode = "in";
            p.PassKind = "move";
        }
        else
        {
            p.Mode = "in";
            p.PassKind = "value";
        }
        return (p, null);
    }

    /// <summary>
    /// Analyze a method's return type. Returns (info, null) or
    /// (null, reason) when the return type is not marshalable.
    /// </summary>
    public static (Info?, string?) AnalyzeReturn(MethodChild cursor)
    {
        ModelType t = cursor.ResultType;
        string spelling = t.Spelling.Trim();
        if (spelling == "void")
            return (new Info { Cs = "void", Kind = "void", Cpp = "void" },
                    null);
        if (t.Kind == ModelTypeKind.Pointer)
        {
            ModelType pointee = t.GetPointee();
            if (BaseName(pointee.Spelling) == "char" &&
                spelling.Contains("const"))
                return (new Info
                {
                    Cs = "string", Kind = "string", Cpp = "std::string",
                    Wr = "WriteString", Rd = "ReadString",
                    CstrReturn = true,
                }, null);
            string? cls = HandleCandidate(BaseName(pointee.Spelling));
            if (cls != null && Storage[cls] == cls &&
                StorageCopyable(cls))
            {
                Info info = HandleInfo(cls, spelling);
                info.PtrReturn = true;
                return (info, null);
            }
            return (null, $"戻り値未対応: {BaseName(spelling)}*");
        }
        if (t.Kind == ModelTypeKind.RValueReference)
            return (null, "戻り値未対応: &&");
        ModelType inner = t.Kind == ModelTypeKind.LValueReference
            ? t.GetPointee() : t;
        Info? info2 = Classify(inner);
        if (info2 == null)
            return (null, $"戻り値未対応: {BaseName(spelling)}");
        if (t.Kind == ModelTypeKind.LValueReference &&
            info2.Kind == "handle" && !StorageCopyable(info2.Cls!))
            return (null, $"戻り値未対応: {info2.Cls}&(コピー不可)");
        if (info2.Kind == "handle" &&
            (Traits.GetValueOrDefault(info2.Cls!)?.Abstract ?? false) &&
            Storage[info2.Cls!] == info2.Cls)
            return (null, $"戻り値未対応: {info2.Cls}(抽象)");
        return (info2, null);
    }

    // ---------------- member collection ----------------

    /// <summary>
    /// Collects public methods/ctors of a class and its bases.
    /// Methods are flattened (derived class first) and deduped by
    /// (name, parameter type spellings); ctors only from the class
    /// itself.
    /// </summary>
    sealed class MemberCollector
    {
        readonly Dictionary<(string, string),
            (MethodChild, List<ModelParam>)> _methods = new();
        readonly List<(string, string)> _methodOrder = new();
        readonly Dictionary<string,
            (CtorChild, List<ModelParam>)> _ctors = new();
        readonly List<string> _ctorOrder = new();

        static string KeyOf(List<ModelParam> ps) =>
            string.Join("\x1f", ps.Select(p => p.Type.Spelling));

        void Add(RecordCursor cur, bool own = false)
        {
            foreach (Child child in cur.GetChildren())
            {
                if (child is MethodChild mc &&
                    mc.Kind == CKind.Method)
                {
                    if (mc.AccessSpecifier != Access.Public) continue;
                    string name = mc.Spelling;
                    if (name.Length == 0 ||
                        name.StartsWith("operator") ||
                        name.StartsWith("~"))
                        continue;
                    List<ModelParam> parms = mc.GetArguments();
                    (string, string) key = (name, KeyOf(parms));
                    if (!_methods.ContainsKey(key))
                    {
                        _methods[key] = (mc, parms);
                        _methodOrder.Add(key);
                    }
                }
                else if (child is CtorChild cc && own)
                {
                    if (cc.AccessSpecifier != Access.Public) continue;
                    if (cc.IsCopyConstructor() || cc.IsMoveConstructor())
                        continue;
                    List<ModelParam> parms = cc.GetArguments();
                    string key = KeyOf(parms);
                    if (!_ctors.ContainsKey(key))
                    {
                        _ctors[key] = (cc, parms);
                        _ctorOrder.Add(key);
                    }
                }
            }
        }

        public void Walk(RecordCursor cur, bool own = false)
        {
            Add(cur, own);
            foreach (Child child in cur.GetChildren())
            {
                if (child is BaseChild bc)
                {
                    DeclView? baseDecl = bc.Type.GetDeclaration();
                    if (baseDecl is RecordCursor rc &&
                        rc.IsDefinition())
                        Walk(rc);
                }
            }
        }

        public (List<(MethodChild, List<ModelParam>)>,
                List<(CtorChild, List<ModelParam>)>) Result() =>
            (_methodOrder.Select(k => _methods[k]).ToList(),
             _ctorOrder.Select(k => _ctors[k]).ToList());
    }

    /// <summary>Public methods/ctors, derived class first (flattened, deduped).</summary>
    public static (List<(MethodChild, List<ModelParam>)>,
                   List<(CtorChild, List<ModelParam>)>)
        CollectMembers(RecordCursor classCursor)
    {
        var collector = new MemberCollector();
        collector.Walk(classCursor, own: true);
        return collector.Result();
    }

    // ---------------- shim / C# emission ----------------

    static string? EmitParamShim(List<string> lines,
        List<string> callArgs, List<(Param, string)> outParams,
        Param p, string local)
    {
        if (p.Mode == "out")
        {
            // default-construct local of the exact pointee type
            lines.Add($"        {p.LocalCpp} {local}{{}};");
            callArgs.Add($"&{local}");
            outParams.Add((p, local));
            return null;
        }
        if (p.Info.Kind == "handle" &&
            p.PassKind is "value" or "ref" or "move" or "ptr_in")
        {
            string hcls = p.Info.Cls!;
            string hstorage = Storage[hcls];
            if (p.PassKind == "ptr_in" && hstorage != hcls)
                return $"引数未対応: {hcls}*";
            lines.Add($"        int {local}h = r.handle();");
            if (hstorage != hcls ||
                (Traits.GetValueOrDefault(hcls)?.DefaultCtor ?? false))
                lines.Add(
                    $"        auto {local}p = {local}h == 0 ? " +
                    $"std::make_shared<{hstorage}>() : " +
                    $"getHandle<{hstorage}>({local}h, \"{hcls}\");");
            else
                lines.Add(
                    $"        auto {local}p = " +
                    $"getHandle<{hstorage}>({local}h, \"{hcls}\");");
            lines.Add(
                $"        if (!{local}p) throw std::runtime_error(" +
                $"\"bad/stale handle for {hcls}\");");
            if (p.PassKind == "ptr_in")
            {
                if (p.LocalCpp != hcls)
                    return $"引数未対応: {p.LocalCpp}*";
                callArgs.Add($"{local}p.get()");
            }
            else if (p.PassKind == "move")
            {
                callArgs.Add($"std::move(*{local}p)");
            }
            else if (p.Mode == "inout")
            {
                lines.Add(
                    $"        {p.LocalCpp} {local} = " +
                    $"{p.LocalCpp}(*{local}p);");
                callArgs.Add(local);
            }
            else if (p.Info.Cpp == hstorage)
            {
                callArgs.Add($"*{local}p");
            }
            else
            {
                callArgs.Add($"{p.Info.Cpp}(*{local}p)");
            }
            if (p.Mode == "inout") outParams.Add((p, local));
            return null;
        }
        if (p.Mode == "inout")
            lines.Add(
                $"        {p.LocalCpp} {local} = " +
                $"{CppDecodeExpr(p.Info)};");
        else
            lines.Add($"        auto {local} = {CppDecodeExpr(p.Info)};");
        if (p.Info.ValueRef)
            callArgs.Add($"VtValueRef({local})");
        else if (p.PassKind == "cstr")
            callArgs.Add($"{local}.c_str()");
        else if (p.PassKind == "ptr_in")
            callArgs.Add($"&{local}");
        else if (p.PassKind == "move")
            callArgs.Add($"std::move({local})");
        else
            callArgs.Add(local);
        if (p.Mode == "inout") outParams.Add((p, local));
        return null;
    }

    static void EmitInvocation(List<string> lines, string cls,
        string name, Info ret, bool isCtor, bool isStatic,
        string declCls, string storage, string argsStr,
        bool heapResult)
    {
        if (isCtor)
        {
            lines.Add(heapResult
                ? $"        auto resultPtr = std::make_shared<{cls}>({argsStr});"
                : $"        auto result = {cls}({argsStr});");
        }
        else if (isStatic)
        {
            if (ret.Kind == "void")
                lines.Add($"        {declCls}::{name}({argsStr});");
            else if (heapResult)
                lines.Add(
                    $"        auto resultPtr = " +
                    $"std::make_shared<{ret.Cls}>({declCls}::{name}({argsStr}));");
            else
                lines.Add(
                    $"        auto result = {declCls}::{name}({argsStr});");
        }
        else
        {
            lines.Add(
                $"        auto selfObj = getHandle<{storage}>(self, \"{cls}\");");
            lines.Add(
                $"        if (!selfObj) return fail(\"bad/stale handle for {cls}\");");
            string deref = storage != cls ? "(*selfObj)" : "selfObj";
            string qual = declCls != cls ? $"{declCls}::" : "";
            if (ret.Kind == "void")
                lines.Add($"        {deref}->{qual}{name}({argsStr});");
            else if (heapResult)
                lines.Add(
                    $"        auto resultPtr = " +
                    $"std::make_shared<{ret.Cls}>({deref}->{qual}{name}({argsStr}));");
            else
                lines.Add(
                    $"        auto result = {deref}->{qual}{name}({argsStr});");
        }
    }

    static void EmitResultEncoding(List<string> lines, Info ret,
                                   bool heapResult)
    {
        lines.Add("        Writer w;");
        if (ret.Kind == "void")
            lines.Add("        w.u8(TNone);");
        else if (ret.CstrReturn)
            lines.Add("        encodeAs(w, (const char*)result);");
        else if (ret.ValueRef)
            lines.Add("        encodeAs(w, VtValue(result));");
        else if (heapResult)
            lines.Add(
                $"        encodeHandleShared(w, resultPtr, \"{ret.Cls}\");");
        else
            lines.Add($"        {CppEncodeStmt(ret, "result")}");
    }

    /// <summary>
    /// Build the shim export body for one method/ctor. Returns
    /// ((code, outParams), null) or (null, reason).
    /// </summary>
    static ((string, List<(Param, string)>)?, string?) BuildShim(
        string cls, CallableChild cursor, List<Param> analyzed,
        Info ret, bool isCtor, bool isStatic, string exportName)
    {
        string name = isCtor ? cls
            : ((MethodChild)cursor).Spelling;
        var lines = new List<string>
        {
            $"extern \"C\" EMSCRIPTEN_KEEPALIVE int {exportName}" +
            "(int self, const uint8_t* in, int inLen, " +
            "uint8_t* out, int outCap) {",
            "    try {",
            "        Reader r{in, (size_t)inLen};",
        };
        var callArgs = new List<string>();
        var outParams = new List<(Param, string)>();
        for (int i = 0; i < analyzed.Count; i++)
        {
            string? reason = EmitParamShim(
                lines, callArgs, outParams, analyzed[i], $"a{i}");
            if (reason != null) return (null, reason);
        }
        string argsStr = string.Join(", ", callArgs);
        string storage = Storage[cls];
        ParentView parent = cursor.SemanticParent;
        string declCls = parent.Spelling ?? cls;
        // Value-storage handle results are constructed directly on
        // the heap (prvalue elision) so non-copyable/non-movable
        // classes still work.
        bool heapResult = ret.Kind == "handle" && !ret.PtrReturn &&
            Storage[ret.Cls!] == ret.Cls && ret.Cpp == ret.Cls;
        EmitInvocation(lines, cls, name, ret, isCtor, isStatic,
                       declCls, storage, argsStr, heapResult);
        EmitResultEncoding(lines, ret, heapResult);
        foreach ((Param p, string local) in outParams)
            lines.Add(
                $"        {CppEncodeStmt(p.Info, local, moveOk: p.Mode == "out")}");
        lines.Add("        return finish(w, out, outCap);");
        lines.Add("    } catch (const std::exception& e) {");
        lines.Add("        return fail(e.what());");
        lines.Add("    } catch (...) {");
        lines.Add(
            $"        return fail(\"unknown C++ exception in {cls}.{name}\");");
        lines.Add("    }");
        lines.Add("}");
        return ((string.Join("\n", lines), outParams), null);
    }

    /// <summary>Build the C# method/ctor text for one method/ctor.</summary>
    static string BuildCs(string cls, string name, List<Param> analyzed,
        Info ret, bool isCtor, bool isStatic, string exportName,
        List<(Param, string)> outParams)
    {
        var csParams = new List<string>();
        foreach (Param p in analyzed)
        {
            if (p.Mode == "out")
                csParams.Add($"out {p.Info.Cs} {p.Name}");
            else if (p.Mode == "inout")
                csParams.Add($"ref {p.Info.Cs} {p.Name}");
            else
                csParams.Add($"{p.Info.Cs} {p.Name}");
        }
        var body = new List<string>
        {
            "lock (UsdRuntime.Gate)",
            "{",
        };
        if (!isStatic && !isCtor)
        {
            if (name == "IsValid")
                body.Add("    if (Handle == 0) return false;");
            body.Add("    ThrowIfDisposed();");
        }
        body.Add("    var __w = new WireWriter();");
        foreach (Param p in analyzed)
            if (p.Mode != "out")
                body.Add($"    {CsWrite(p.Info, p.Name)};");
        string selfExpr = isStatic || isCtor ? "0" : "Handle";
        body.Add(
            $"    var __r = UsdRuntime.Call(\"{exportName}\", " +
            $"{selfExpr}, __w.ToArray());");
        if (isCtor)
            body.Add("    SetHandle(__r.ReadHandle());");
        else if (ret.Kind == "void")
            body.Add("    __r.ReadNone();");
        else
            body.Add($"    var __result = {CsRead(ret)};");
        foreach ((Param p, string _) in outParams)
            body.Add($"    {p.Name} = {CsRead(p.Info)};");
        if (!isCtor && ret.Kind != "void")
            body.Add("    return __result;");
        body.Add("}");
        string indent = "        ";
        string bodyStr = string.Join("\n", body.Select(
            line => line.Length > 0 ? indent + line : line));
        string joined = string.Join(", ", csParams);
        if (isCtor)
            return $"    public {cls}({joined})\n    {{\n" +
                   $"{bodyStr}\n    }}";
        string staticKw = isStatic ? "static " : "";
        if (name == "IsValid" && !isStatic) staticKw = "new ";
        return $"    public {staticKw}{ret.Cs} {name}({joined})\n" +
               $"    {{\n{bodyStr}\n    }}";
    }

    /// <summary>
    /// Emit one method/ctor as a (shim, C#) pair. Trailing defaulted
    /// parameters are trimmed (the C++ defaults apply); the caller
    /// also emits an untrimmed variant when defaults exist.
    /// Returns ((shim, cs), null) or (null, reason).
    /// </summary>
    public static ((string, string)?, string?) EmitMethod(
        string cls, CallableChild cursor, List<ModelParam> parms,
        string exportName, bool isCtor, bool trimDefaults = true)
    {
        string name = isCtor ? cls : ((MethodChild)cursor).Spelling;
        bool isStatic = !isCtor && ((MethodChild)cursor).IsStaticMethod();

        var trimmed = new List<ModelParam>(parms);
        if (trimDefaults)
            while (trimmed.Count > 0 && HasDefault(trimmed[^1]))
                trimmed.RemoveAt(trimmed.Count - 1);

        var analyzed = new List<Param>();
        for (int i = 0; i < trimmed.Count; i++)
        {
            (Param? p, string? reason) = AnalyzeParam(trimmed[i], i);
            if (p == null) return (null, reason);
            analyzed.Add(p);
        }

        Info ret;
        if (isCtor)
        {
            ret = new Info
            {
                Cs = cls, Kind = "handle", Cpp = Storage[cls],
                Cls = cls,
            };
        }
        else
        {
            (Info? rinfo, string? rreason) =
                AnalyzeReturn((MethodChild)cursor);
            if (rinfo == null) return (null, rreason);
            ret = rinfo;
        }

        ((string, List<(Param, string)>)? shimRes, string? shimReason) =
            BuildShim(cls, cursor, analyzed, ret, isCtor, isStatic,
                      exportName);
        if (shimRes == null) return (null, shimReason);
        (string shim, List<(Param, string)> outParams) = shimRes.Value;
        string cs = BuildCs(cls, name, analyzed, ret, isCtor,
                            isStatic, exportName, outParams);
        return ((shim, cs), null);
    }

    /// <summary>Dedup key for a generated C# method: (name, parameter types).</summary>
    public static object CsSignature(string csCode)
    {
        string first = csCode.Split('\n')[0];
        Match m = Regex.Match(first.Trim(), @"(\w+)\((.*)\)$");
        if (!m.Success) return first;
        string parms = m.Groups[2].Value;
        var types = new List<string>();
        if (parms.Trim().Length > 0)
        {
            foreach (string part in SplitTemplateArgs(parms))
            {
                string stripped = part.Trim();
                int idx = stripped.LastIndexOf(' ');
                types.Add(idx >= 0 ? stripped[..idx] : stripped);
            }
        }
        return (m.Groups[1].Value, string.Join("\x1f", types));
    }
}

// ---------------------------------------------------------------------
// Class emission, overload assembly, coverage reporting.
// ---------------------------------------------------------------------

static partial class Gen
{
    /// <summary>Per-class coverage entry (methods / ctors / generated).</summary>
    public sealed class PerClass
    {
        public int Methods;
        public int? Ctors;  // absent for classes with no definition
        public int Generated;
    }

    /// <summary>
    /// Emit all ctors/methods of one class. Appends shim code to
    /// shimParts and updates the global Coverage/Excluded counters.
    /// Returns (csClassBlock, generated, methodCount, ctorCount).
    /// </summary>
    public static (string, int, int, int) EmitClass(
        string cls, RecordCursor cursor,
        Dictionary<string, int> exportIndex, List<string> shimParts)
    {
        (List<(MethodChild, List<ModelParam>)> rawMethods,
         List<(CtorChild, List<ModelParam>)> rawCtors) =
            CollectMembers(cursor);
        var emittedCs = new List<string>();
        var seenSigs = new HashSet<object>();
        int nGen = 0;

        // constructors (value-storage classes only)
        foreach ((CtorChild cCursor, List<ModelParam> cParams)
                 in rawCtors)
        {
            Coverage.Inc("ctors_total");
            if (Traits.GetValueOrDefault(cls)?.Abstract ?? false)
            {
                Excluded.Inc("コンストラクタ(抽象クラス)");
                continue;
            }
            if (Storage[cls] != cls)
            {
                Excluded.Inc("コンストラクタ(RefPtr/Handle型)");
                continue;
            }
            var variants = cParams.Count > 0 && HasDefault(cParams[^1])
                ? new[] { true, false } : new[] { true };
            bool emittedAny = false;
            string? lastReason = null;
            foreach (bool trim in variants)
            {
                string exportName =
                    $"usdgen_{cls}_ctor_{exportIndex.GetValueOrDefault(cls)}";
                ((string, string)? res, string? reason) = EmitMethod(
                    cls, cCursor, cParams, exportName, isCtor: true,
                    trimDefaults: trim);
                if (res == null)
                {
                    lastReason = reason;
                    continue;
                }
                object sig = CsSignature(res.Value.Item2);
                if (seenSigs.Contains(sig))
                {
                    lastReason = "重複署名(C#)";
                    continue;
                }
                seenSigs.Add(sig);
                shimParts.Add(res.Value.Item1);
                emittedCs.Add(res.Value.Item2);
                exportIndex[cls] =
                    exportIndex.GetValueOrDefault(cls) + 1;
                emittedAny = true;
            }
            if (emittedAny)
            {
                nGen++;
                Coverage.Inc("ctors_generated");
            }
            else
                Excluded.Inc(lastReason!);
        }

        foreach ((MethodChild mCursor, List<ModelParam> mParams)
                 in rawMethods)
        {
            Coverage.Inc("methods_total");
            var variants = mParams.Count > 0 && HasDefault(mParams[^1])
                ? new[] { true, false } : new[] { true };
            bool emittedAny = false;
            string? lastReason = null;
            foreach (bool trim in variants)
            {
                string exportName =
                    $"usdgen_{cls}_{mCursor.Spelling}_" +
                    $"{exportIndex.GetValueOrDefault(cls)}";
                ((string, string)? res, string? reason) = EmitMethod(
                    cls, mCursor, mParams, exportName, isCtor: false,
                    trimDefaults: trim);
                if (res == null)
                {
                    lastReason = reason;
                    continue;
                }
                object sig = CsSignature(res.Value.Item2);
                if (seenSigs.Contains(sig))
                {
                    lastReason = "重複署名(C#)";
                    continue;
                }
                seenSigs.Add(sig);
                shimParts.Add(res.Value.Item1);
                emittedCs.Add(res.Value.Item2);
                exportIndex[cls] =
                    exportIndex.GetValueOrDefault(cls) + 1;
                emittedAny = true;
            }
            if (emittedAny)
            {
                nGen++;
                Coverage.Inc("methods_generated");
            }
            else
                Excluded.Inc(lastReason!);
        }

        string csBlock =
            $"/// <summary>Generated wrapper for C++ {cls} " +
            $"(storage: {Storage[cls]}).</summary>\n" +
            $"public sealed partial class {cls} : UsdHandleObject\n{{\n" +
            $"    internal {cls}(int handle) : base(handle) {{ }}\n" +
            string.Join("\n", emittedCs) + "\n}\n";
        return (csBlock, nGen, rawMethods.Count, rawCtors.Count);
    }

    /// <summary>
    /// Emit every target class. Returns (shimParts, csParts,
    /// perClass, exportIndex).
    /// </summary>
    public static (List<string>, List<string>,
                   Dictionary<string, PerClass>,
                   Dictionary<string, int>)
        EmitAllClasses(Dictionary<string, RecordCursor> classDefs)
    {
        var shimParts = new List<string>();
        var csParts = new List<string>();
        var perClass = new Dictionary<string, PerClass>();
        var exportIndex = new Dictionary<string, int>();

        foreach (string cls in Targets.Keys.OrderBy(
                     k => k, StringComparer.Ordinal))
        {
            if (!classDefs.TryGetValue(cls, out RecordCursor? cursor))
            {
                Excluded.Inc("クラス定義が見つからない");
                perClass[cls] = new PerClass
                {
                    Methods = 0, Ctors = null, Generated = 0,
                };
                continue;
            }
            (string csBlock, int nGen, int nMethods, int nCtors) =
                EmitClass(cls, cursor, exportIndex, shimParts);
            perClass[cls] = new PerClass
            {
                Methods = nMethods, Ctors = nCtors, Generated = nGen,
            };
            csParts.Add(csBlock);
        }
        return (shimParts, csParts, perClass, exportIndex);
    }

    /// <summary>Per-type encode/decode overloads for the shim (variant spellings).</summary>
    public static List<string> BuildOverloads()
    {
        var overloads = new List<string>();
        var specs = HandleSpecs.ToList();
        specs.Sort((a, b) =>
        {
            int c = string.CompareOrdinal(a.Item1, b.Item1);
            return c != 0 ? c : string.CompareOrdinal(a.Item2, b.Item2);
        });
        foreach ((string cppType, string cls) in specs)
        {
            string storage = Storage[cls];
            if (cppType == cls && !StorageCopyable(cls)) continue;
            string zero = "";
            if (cppType != cls || storage != cls ||
                (Traits.GetValueOrDefault(cls)?.DefaultCtor ?? false))
                zero = $"    if (h == 0) return {cppType}();\n";
            overloads.Add(
                $"template <> inline {cppType} decodeAs<{cppType}>(Reader& r) {{\n" +
                $"    int h = r.handle();\n{zero}" +
                $"    auto p = getHandle<{storage}>(h, \"{cls}\");\n" +
                $"    if (!p) throw std::runtime_error(\"bad/stale handle for {cls}\");\n" +
                $"    return {cppType}(*p);\n}}");
            string nullable = storage != cls ? "true" : "false";
            overloads.Add(
                $"inline void encodeAs(Writer& w, const {cppType}& v) {{\n" +
                $"    encodeHandle<{storage}, {nullable}>(w, {storage}(v), \"{cls}\");\n}}");
        }
        overloads.Add(
            "inline void encodeAs(Writer& w, const UsdGeomImageable::PurposeInfo& v) {\n" +
            "    w.u8(TPurposeInfo); w.str(v.purpose.GetString());\n" +
            "    w.u8(v.isInheritable ? 1 : 0);\n}");
        overloads.Add(
            "template <> inline UsdGeomImageable::PurposeInfo decodeAs<UsdGeomImageable::PurposeInfo>(Reader& r) {\n" +
            "    if (r.u8() != TPurposeInfo) throw std::runtime_error(\"wire: purpose tag\");\n" +
            "    std::string p = r.str(); bool inh = r.u8() != 0;\n" +
            "    return UsdGeomImageable::PurposeInfo(TfToken(p), inh);\n}");
        foreach (var kv in DecodeSpecs.OrderBy(
                     kv => kv.Key, StringComparer.Ordinal))
            overloads.Add(
                $"template <> inline {kv.Key} decodeAs<{kv.Key}>(Reader& r) {{\n" +
                $"    return {kv.Value};\n}}");
        return overloads;
    }

    /// <summary>Write shim_generated.cpp / Generated.cs / coverage.json + summary.</summary>
    public static void WriteOutputs(List<string> shimParts,
        List<string> csParts, Dictionary<string, PerClass> perClass,
        Dictionary<string, int> exportIndex)
    {
        const string shimHeader =
            "// shim_generated.cpp - GENERATED by gen_fullapi.py. Do not edit.\n" +
            "// One C ABI export per method/ctor; see shim_common.h for the protocol.\n" +
            "#include \"shim_common.h\"\n" +
            "#include <emscripten/emscripten.h>\n" +
            "#include \"umbrella.h\"\n\n";
        List<string> overloads = BuildOverloads();
        string shim = shimHeader + string.Join("\n", overloads) +
            "\n\n" + string.Join("\n\n", shimParts) + "\n";

        var csb = new StringBuilder();
        csb.Append("// Generated.cs - GENERATED by gen_fullapi.py. Do not edit.\n" +
                   "// Typed C# wrappers for OpenUSD C++ API (WASM-backed).\n" +
                   "namespace UsdWasmSharp;\n\n");
        csb.Append(string.Join("\n", csParts));
        if (EnumDefs.Count > 0)
        {
            csb.Append("\n\n// ---- typed enums for USD C++ enum types " +
                       "(wire format stays the raw integer) ----\n");
            csb.Append(string.Join("\n\n", EnumDefs.Keys.OrderBy(
                k => k, StringComparer.Ordinal)
                .Select(cpp => EmitEnum(cpp))));
        }
        string cs = csb.ToString();

        var perClassJson = new List<KeyValuePair<string, object>>();
        foreach ((string cls, PerClass pc) in perClass)
        {
            var entry = new List<KeyValuePair<string, object>>
            {
                new("methods", pc.Methods),
            };
            if (pc.Ctors != null)
                entry.Add(new("ctors", pc.Ctors.Value));
            entry.Add(new("generated", pc.Generated));
            perClassJson.Add(new(cls, entry));
        }
        var storageJson = new List<KeyValuePair<string, object>>();
        foreach (string c in Storage.Keys.OrderBy(
                     k => k, StringComparer.Ordinal))
            if (Storage[c] != c)
                storageJson.Add(new(c, Storage[c]));
        var enumsJson = new List<KeyValuePair<string, object>>();
        foreach (string cpp in EnumDefs.Keys.OrderBy(
                     k => k, StringComparer.Ordinal))
            enumsJson.Add(new(cpp, EnumDefs[cpp].Cs));

        var coverage = new List<KeyValuePair<string, object>>
        {
            new("classes", Targets.Count),
            new("methods_total", Coverage["methods_total"]),
            new("methods_generated", Coverage["methods_generated"]),
            new("ctors_total", Coverage["ctors_total"]),
            new("ctors_generated", Coverage["ctors_generated"]),
            new("excluded_by_reason", Excluded.MostCommon()),
            new("per_class", perClassJson),
            new("storage", storageJson),
            new("enums", enumsJson),
        };

        Directory.CreateDirectory(OutDir);
        File.WriteAllText(Path.Combine(OutDir, "shim_generated.cpp"),
                          shim, Utf8NoBom);
        File.WriteAllText(Path.Combine(OutDir, "Generated.cs"), cs,
                          Utf8NoBom);
        File.WriteAllText(Path.Combine(OutDir, "coverage.json"),
                          PyJson.Dump(coverage), Utf8NoBom);

        int mt = Coverage["methods_total"];
        int mg = Coverage["methods_generated"];
        double pct = mg * 100.0 / Math.Max(mt, 1);
        string pctStr = Math.Round(pct, 1, MidpointRounding.ToEven)
            .ToString("0.0", CultureInfo.InvariantCulture) + "%";
        Console.WriteLine($"methods: {mg}/{mt} = {pctStr}");
        Console.WriteLine(
            $"ctors: {Coverage["ctors_generated"]}/{Coverage["ctors_total"]}");
        Console.WriteLine("excluded by reason:");
        foreach (var kv in Excluded.MostCommon().Take(20))
            Console.WriteLine($"    {kv.Value,5}  {kv.Key}");
        Console.WriteLine($"exports: {exportIndex.Values.Sum()}");
        Console.WriteLine($"out: {OutDir}");
    }

    static readonly Encoding Utf8NoBom =
        new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
}

/// <summary>
/// Minimal JSON writer matching Python's json.dump(indent=1,
/// ensure_ascii=False): 1-space indent units, ": " separators, no
/// trailing newline, non-ASCII characters written literally.
/// Values are List&lt;KeyValuePair&lt;string, object&gt;&gt; (object),
/// List&lt;object&gt; (array), string, int/long, bool or null.
/// </summary>
static class PyJson
{
    public static string Dump(object value)
    {
        var sb = new StringBuilder();
        Write(sb, value, 0);
        return sb.ToString();
    }

    static void Write(StringBuilder sb, object? value, int level)
    {
        switch (value)
        {
            case null:
                sb.Append("null");
                break;
            case bool b:
                sb.Append(b ? "true" : "false");
                break;
            case int i:
                sb.Append(i.ToString(CultureInfo.InvariantCulture));
                break;
            case long l:
                sb.Append(l.ToString(CultureInfo.InvariantCulture));
                break;
            case string s:
                WriteString(sb, s);
                break;
            case List<KeyValuePair<string, object>> obj:
                WriteObject(sb, obj, level);
                break;
            case List<KeyValuePair<string, int>> counts:
                WriteObject(sb, counts.Select(kv =>
                    new KeyValuePair<string, object>(kv.Key, kv.Value))
                    .ToList(), level);
                break;
            case List<object> arr:
                WriteArray(sb, arr, level);
                break;
            default:
                throw new InvalidOperationException(
                    $"PyJson: unsupported value {value.GetType()}");
        }
    }

    static void WriteObject(StringBuilder sb,
        List<KeyValuePair<string, object>> obj, int level)
    {
        if (obj.Count == 0)
        {
            sb.Append("{}");
            return;
        }
        string pad = new(' ', level + 1);
        string closePad = new(' ', level);
        sb.Append("{\n");
        for (int i = 0; i < obj.Count; i++)
        {
            if (i > 0) sb.Append(",\n");
            sb.Append(pad);
            WriteString(sb, obj[i].Key);
            sb.Append(": ");
            Write(sb, obj[i].Value, level + 1);
        }
        sb.Append('\n').Append(closePad).Append('}');
    }

    static void WriteArray(StringBuilder sb, List<object> arr,
                             int level)
    {
        if (arr.Count == 0)
        {
            sb.Append("[]");
            return;
        }
        string pad = new(' ', level + 1);
        string closePad = new(' ', level);
        sb.Append("[\n");
        for (int i = 0; i < arr.Count; i++)
        {
            if (i > 0) sb.Append(",\n");
            sb.Append(pad);
            Write(sb, arr[i], level + 1);
        }
        sb.Append('\n').Append(closePad).Append(']');
    }

    static void WriteString(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (char ch in s)
        {
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                default:
                    if (ch < 0x20)
                        sb.Append($"\\u{(int)ch:x4}");
                    else
                        sb.Append(ch);
                    break;
            }
        }
        sb.Append('"');
    }
}
