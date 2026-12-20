// UsdExtractor — ClangSharp-based parsing front-end for gen_fullapi.py.
//
// Parses the generator's umbrella TU once and emits a JSON model with
// everything the Python emitters consume through the old libclang
// (cindex) cursor/type surface:
//   * target class records (+ records reachable via bases / field types)
//   * flattened-member inputs: methods, ctors, bases, fields with
//     access / static / pure-virtual / deleted flags and param defaults
//   * type nodes: spelling, kind category, pointee, declaration info
//     (typedef/alias chain, enum + semantic parent)
//   * per-class traits (abstract / default_ctor / copyable / movable)
//     computed with first-class semantic APIs (IsAbstract, IsDeleted,
//     ParmVarDecl.HasDefaultArg) instead of the cindex-era hacks
//     (child-kind default detection, source-text "delete" search,
//     pure-virtual name matching). The algorithm's structure mirrors
//     the old class_traits() so values stay comparable; the traits
//     oracle check (oracle_check.py) verifies them against g++.
//
// Usage:
//   UsdExtractor --umbrella U --targets NAMES.txt --out model.json
//                [--resource-dir DIR] -- [clang args...]
// Exit code 0 on success; diagnostics are reported inside the model.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using ClangSharp;
using ClangSharp.Interop;

class UsdExtractor
{
    static CXTranslationUnit Tu;
    static readonly Dictionary<string, List<Dictionary<string, object>>>
        EnumMembersByUsr = new();

    // ---------------- type nodes (Interop CXType level) ----------------
    static Dictionary<string, object> TypeNode(CXType t, int depth)
    {
        var node = new Dictionary<string, object>();
        node["spelling"] = t.ToString();
        string kind = t.kind.ToString(); // e.g. CXType_LValueReference
        node["kind"] = kind.EndsWith("LValueReference") ? "lvalue_ref"
            : kind.EndsWith("RValueReference") ? "rvalue_ref"
            : kind.EndsWith("Pointer") ? "pointer" : "other";
        if (depth < 12 && (node["kind"] as string) != "other")
            node["pointee"] = TypeNode(t.PointeeType, depth + 1);
        else
            node["pointee"] = null;
        node["decl"] = DeclNode(t, depth);
        return node;
    }

    static Dictionary<string, object> DeclNode(CXType t, int depth)
    {
        CXCursor cur = t.Declaration;
        if (cur.kind == CXCursorKind.CXCursor_InvalidFile
            || cur.kind == CXCursorKind.CXCursor_NoDeclFound)
            return null;
        string ck = cur.kind.ToString();
        string mapped =
            ck.EndsWith("TypedefDecl") ? "typedef" :
            ck.EndsWith("TypeAliasDecl") ? "alias" :
            ck.EndsWith("EnumDecl") ? "enum" :
            ck.EndsWith("StructDecl") ? "struct" :
            ck.Contains("Class") ? "class" : "other";
        if (mapped == "other")
            return null;
        var d = new Dictionary<string, object>();
        d["kind"] = mapped;
        d["spelling"] = cur.Spelling.ToString();
        d["usr"] = cur.Usr.ToString();
        d["isDefinition"] = clang.isCursorDefinition(cur) != 0;
        CXCursor parent = cur.SemanticParent;
        if (parent.kind != CXCursorKind.CXCursor_InvalidFile)
        {
            string pk = parent.kind.ToString();
            d["parentKind"] = pk.EndsWith("StructDecl") ? "struct"
                : pk.Contains("Class") ? "class" : "other";
            d["parentSpelling"] = parent.Spelling.ToString();
        }
        else
        {
            d["parentKind"] = "other";
            d["parentSpelling"] = null;
        }
        if ((mapped == "typedef" || mapped == "alias") && depth < 12)
            d["underlying"] = TypeNode(clang.getTypedefDeclUnderlyingType(cur), depth + 1);
        else
            d["underlying"] = null;
        if (mapped == "enum")
            // Enumerators (name + exact value) so the generator can
            // emit real C# enums for USD-visible enum types; values
            // must match the C++ ones because the wire carries the
            // raw integer. Collected in Main (EnumMembersByUsr);
            // null when this decl has no definition in the TU.
            d["members"] = EnumMembersByUsr.TryGetValue(
                cur.Usr.ToString(), out var members) ? members : null;
        else
            d["members"] = null;
        return d;
    }

    // ---------------- records ----------------
    class Rec
    {
        public CXXRecordDecl Decl;
        public string Usr, Name, File;
        public bool IsStruct;
        public List<CXXBaseSpecifier> Bases = new();
        public List<Dictionary<string, object>> BaseNodes = new();
        public List<Dictionary<string, object>> Ctors = new();
        public List<Dictionary<string, object>> Methods = new();
        public List<Dictionary<string, object>> Fields = new();
        public List<Rec> BaseRecs = new();
        public List<(CXType Type, Rec DeclRec)> FieldTypes = new();
    }

    static string AccessOf(Decl d)
    {
        string a = d.Access.ToString();
        if (a.Contains("Public")) return "PUBLIC";
        if (a.Contains("Protected")) return "PROTECTED";
        if (a.Contains("Private")) return "PRIVATE";
        return "NONE";
    }

    static Dictionary<string, object> ParamNode(ParmVarDecl p)
    {
        return new Dictionary<string, object>
        {
            ["name"] = p.Name,
            ["hasDefault"] = p.HasDefaultArg,
            ["type"] = TypeNode(p.Type.Handle, 0),
        };
    }

    static List<Dictionary<string, object>> Params(FunctionDecl f)
        => f.Parameters.Select(p => ParamNode(p)).ToList();

    static IEnumerable<Decl> WalkAll(IDeclContext ctx)
    {
        foreach (var d in ctx.Decls)
        {
            yield return d;
            if (d is IDeclContext sub)
                foreach (var x in WalkAll(sub)) yield return x;
        }
    }

    static Rec BuildRec(CXXRecordDecl rec)
    {
        var r = new Rec { Decl = rec };
        r.Name = rec.Name;
        r.Usr = rec.Handle.Usr.ToString();
        rec.Handle.Location.GetFileLocation(out CXFile file, out _, out _, out _);
        r.File = file.ToString();
        r.IsStruct = rec.Handle.kind.ToString().EndsWith("StructDecl");
        // Implicit special members are located AT the record's own
        // location; user-declared ones have their own source location.
        // (CXCursor.IsImplicit is not usable for this in ClangSharp
        // 23.1.5 - it reports true for user-declared ctors too.)
        rec.Handle.Location.GetFileLocation(out _, out _, out _, out uint recOff);
        foreach (var b in rec.Bases)
        {
            r.Bases.Add(b);
            r.BaseNodes.Add(new Dictionary<string, object>
            {
                ["type"] = TypeNode(b.Type.Handle, 0),
            });
        }
        foreach (var d in rec.Decls)
        {
            if (d is CXXConstructorDecl c)
            {
                c.Handle.Location.GetFileLocation(out _, out _, out _, out uint ctorOff);
                r.Ctors.Add(new Dictionary<string, object>
                {
                    ["access"] = AccessOf(c),
                    ["isCopy"] = c.IsCopyConstructor,
                    ["isMove"] = c.IsMoveConstructor,
                    ["isDefault"] = c.IsDefaultConstructor,
                    ["isImplicit"] = ctorOff == recOff,
                    ["isDeleted"] = c.IsDeleted,
                    ["params"] = Params(c),
                });
            }
            else if (d is CXXDestructorDecl dt)
                r.Methods.Add(new Dictionary<string, object>
                {
                    ["name"] = "~" + rec.Name,
                    ["destructor"] = true,
                    ["access"] = AccessOf(dt),
                    ["isStatic"] = false,
                    ["isPureVirtual"] = dt.IsPureVirtual,
                    ["isDeleted"] = dt.IsDeleted,
                    ["resultType"] = null,
                    ["params"] = new List<Dictionary<string, object>>(),
                });
            else if (d is CXXMethodDecl m)
                r.Methods.Add(new Dictionary<string, object>
                {
                    ["name"] = m.Name,
                    ["destructor"] = false,
                    ["access"] = AccessOf(m),
                    ["isStatic"] = m.IsStatic,
                    ["isPureVirtual"] = m.IsPureVirtual,
                    ["isDeleted"] = m.IsDeleted,
                    ["resultType"] = TypeNode(m.ReturnType.Handle, 0),
                    ["params"] = Params(m),
                });
            else if (d is FieldDecl fd)
            {
                r.Fields.Add(new Dictionary<string, object>
                {
                    ["type"] = TypeNode(fd.Type.Handle, 0),
                });
                r.FieldTypes.Add((fd.Type.Handle, null));
            }
        }
        return r;
    }

    // ---------------- traits (mirrors old class_traits structure) -------
    static readonly string[] NonCopyableTokens = {
        "std::unique_ptr", "std::mutex", "std::recursive_mutex",
        "std::condition_variable", "std::unique_lock", "std::lock_guard",
        "std::scoped_lock", "std::atomic" };

    static bool MemberForbidsCopy(string spelling)
        => NonCopyableTokens.Any(tok => spelling.Contains(tok));

    class Traits { public bool Abstract, DefaultCtor, Copyable, Movable; }

    static readonly Dictionary<string, Traits> TraitsMemo = new();

    static Traits ComputeTraits(Rec r, Dictionary<string, Rec> byUsr, int depth)
    {
        if (TraitsMemo.TryGetValue(r.Usr, out var memo)) return memo;
        if (depth > 8)
            return new Traits { Abstract = false, DefaultCtor = true, Copyable = true, Movable = true };
        var t = new Traits { Abstract = false, DefaultCtor = true, Copyable = true, Movable = true };
        TraitsMemo[r.Usr] = t; // cycle guard (optimistic, like the old code)

        t.Abstract = r.Decl.IsAbstract;

        // Default-ctor rule, robust to implicit-ctor materialization:
        // the old cindex algorithm used "no ctor children at all", but
        // which implicit ctors appear in the AST depends on use. The
        // C++ rule: an implicit default ctor exists iff there are no
        // user-declared ctors (and it is deleted iff a materialized
        // implicit default ctor says so).
        bool defaultCtor = false, copyDeclared = false, copyBad = false;
        bool moveDeclared = false, moveBad = false;
        bool anyUserDeclaredCtor = false, implicitDefaultDeleted = false;
        foreach (var c in r.Ctors)
        {
            bool pub = (string)c["access"] == "PUBLIC";
            bool del = (bool)c["isDeleted"];
            if (!(bool)c["isImplicit"]) anyUserDeclaredCtor = true;
            if ((bool)c["isImplicit"] && (bool)c["isDefault"] && del)
                implicitDefaultDeleted = true;
            var ps = (List<Dictionary<string, object>>)c["params"];
            if (pub && !del && ps.All(p => (bool)p["hasDefault"]))
                defaultCtor = true;
            if ((bool)c["isCopy"])
            {
                copyDeclared = true;
                if (del || !pub) copyBad = true;
            }
            if ((bool)c["isMove"])
            {
                moveDeclared = true;
                if (del || !pub) moveBad = true;
            }
        }
        if (!anyUserDeclaredCtor && !implicitDefaultDeleted)
            defaultCtor = true;
        bool copyable = !copyBad && !(moveDeclared && !copyDeclared);
        bool movable = !moveBad && !(copyDeclared && !moveDeclared);

        Traits Sub(Rec sub) => sub == null ? null : ComputeTraits(sub, byUsr, depth + 1);
        if (!copyDeclared)
        {
            foreach (var b in r.BaseRecs)
            {
                var bt = Sub(b);
                if (bt != null && !bt.Copyable) copyable = false;
            }
            foreach (var (ftype, frec) in r.FieldTypes)
            {
                if (MemberForbidsCopy(ftype.ToString())) copyable = false;
                var mt = Sub(frec);
                if (mt != null && !mt.Copyable) copyable = false;
            }
        }
        if (!moveDeclared)
        {
            foreach (var b in r.BaseRecs)
            {
                var bt = Sub(b);
                if (bt != null && !bt.Movable) movable = false;
            }
            foreach (var (ftype, frec) in r.FieldTypes)
            {
                if (ftype.ToString().Contains("atomic")) movable = false;
                var mt = Sub(frec);
                if (mt != null && !mt.Movable) movable = false;
            }
        }
        t.DefaultCtor = defaultCtor;
        t.Copyable = copyable;
        t.Movable = movable;
        TraitsMemo[r.Usr] = t;
        return t;
    }

    // ---------------- main ----------------
    static int Main(string[] argv)
    {
        string umbrella = null, targetsPath = null, outPath = null, resourceDir = null;
        var clangArgs = new List<string>();
        for (int i = 0; i < argv.Length; i++)
        {
            switch (argv[i])
            {
                case "--umbrella": umbrella = argv[++i]; break;
                case "--targets": targetsPath = argv[++i]; break;
                case "--out": outPath = argv[++i]; break;
                case "--resource-dir": resourceDir = argv[++i]; break;
                case "--": clangArgs.AddRange(argv.Skip(i + 1)); i = argv.Length; break;
                default: clangArgs.Add(argv[i]); break;
            }
        }
        if (umbrella == null || targetsPath == null || outPath == null)
        {
            Console.Error.WriteLine("need --umbrella --targets --out");
            return 2;
        }
        var targets = File.ReadAllLines(targetsPath)
            .Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        var args = new List<string>(clangArgs);
        if (resourceDir != null) { args.Add("-resource-dir"); args.Add(resourceDir); }

        var sw = Stopwatch.StartNew();
        using var index = CXIndex.Create(false, false);
        var err = CXTranslationUnit.TryParse(index, umbrella, args.ToArray(),
            Array.Empty<CXUnsavedFile>(),
            CXTranslationUnit_Flags.CXTranslationUnit_SkipFunctionBodies, out Tu);
        if (err != CXErrorCode.CXError_Success)
        {
            Console.Error.WriteLine("parse failed: " + err);
            return 1;
        }
        var diags = new List<string>();
        for (uint i = 0; i < Tu.NumDiagnostics; i++)
        {
            using var dg = Tu.GetDiagnostic(i);
            diags.Add(dg.Severity + ": " + dg.Spelling);
        }
        var tu = TranslationUnit.GetOrCreate(Tu);
        var all = WalkAll(tu.TranslationUnitDecl).ToList();
        foreach (var ed in all.OfType<EnumDecl>())
        {
            string usr = ed.Handle.Usr.ToString();
            if (!EnumMembersByUsr.ContainsKey(usr))
                EnumMembersByUsr[usr] = ed.Enumerators.Select(e =>
                    new Dictionary<string, object>
                    {
                        ["name"] = e.Name,
                        ["value"] = e.InitVal,
                    }).ToList();
        }

        // All record definitions by USR.
        var byUsr = new Dictionary<string, Rec>();
        foreach (var rec in all.OfType<CXXRecordDecl>())
        {
            if (clang.isCursorDefinition(rec.Handle) == 0) continue;
            string usr = rec.Handle.Usr.ToString();
            if (!byUsr.ContainsKey(usr))
                byUsr[usr] = BuildRec(rec);
        }
        // Wire base / field record links.
        foreach (var r in byUsr.Values)
        {
            foreach (var b in r.Bases)
            {
                var decl = b.Type.Handle.Declaration;
                string usr = decl.kind == CXCursorKind.CXCursor_InvalidFile
                    ? null : decl.Usr.ToString();
                r.BaseRecs.Add(usr != null && byUsr.TryGetValue(usr, out var br) ? br : null);
            }
            for (int i = 0; i < r.FieldTypes.Count; i++)
            {
                var decl = r.FieldTypes[i].Type.Declaration;
                string usr = decl.kind == CXCursorKind.CXCursor_InvalidFile
                    ? null : decl.Usr.ToString();
                r.FieldTypes[i] = (r.FieldTypes[i].Type,
                    usr != null && byUsr.TryGetValue(usr, out var fr) ? fr : null);
            }
        }
        // Reachability: targets -> bases / field records, transitively.
        var targetRecs = new Dictionary<string, Rec>();
        foreach (var name in targets)
        {
            var cands = byUsr.Values.Where(r => r.Name == name).ToList();
            var pick = cands.FirstOrDefault(r => r.Decl.QualifiedName.Contains("pxr"))
                       ?? cands.FirstOrDefault();
            if (pick != null) targetRecs[name] = pick;
        }
        var keep = new HashSet<string>();
        var stack = new Stack<Rec>(targetRecs.Values);
        while (stack.Count > 0)
        {
            var r = stack.Pop();
            if (!keep.Add(r.Usr)) continue;
            foreach (var b in r.BaseRecs) if (b != null) stack.Push(b);
            foreach (var (_, fr) in r.FieldTypes) if (fr != null) stack.Push(fr);
        }
        // Traits for kept records.
        var outRecs = new Dictionary<string, object>();
        foreach (var usr in keep)
        {
            var r = byUsr[usr];
            var t = ComputeTraits(r, byUsr, 0);
            outRecs[usr] = new Dictionary<string, object>
            {
                ["name"] = r.Name,
                ["file"] = r.File,
                ["isStruct"] = r.IsStruct,
                ["bases"] = r.BaseNodes,
                ["ctors"] = r.Ctors,
                ["methods"] = r.Methods,
                ["fields"] = r.Fields,
                ["traits"] = new Dictionary<string, object>
                {
                    ["abstract"] = t.Abstract,
                    ["default_ctor"] = t.DefaultCtor,
                    ["copyable"] = t.Copyable,
                    ["movable"] = t.Movable,
                },
            };
        }
        var root = new Dictionary<string, object>
        {
            ["parseSeconds"] = Math.Round(sw.Elapsed.TotalSeconds, 2),
            ["diagnostics"] = diags,
            ["records"] = outRecs,
            ["targets"] = targetRecs.ToDictionary(kv => kv.Key, kv => (object)kv.Value.Usr),
            ["missingTargets"] = targets.Where(n => !targetRecs.ContainsKey(n)).ToList(),
        };
        File.WriteAllText(outPath, JsonSerializer.Serialize(root));
        Console.WriteLine($"extractor: {targetRecs.Count}/{targets.Count} targets, " +
            $"{keep.Count} records kept, {diags.Count} diagnostics, " +
            $"{sw.Elapsed.TotalSeconds:F1}s");
        return 0;
    }
}
