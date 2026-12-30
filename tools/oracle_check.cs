// oracle_check.cs - Traits oracle regression check for gen_fullapi.cs.
//
// File-based C# program: run with
//   dotnet run tools/oracle_check.cs [--regen-check DIR] [--report JSON]
// (usually via tools/run_oracle_check.sh, which supplies the env
// defaults; scripts/generate-bindings.sh also runs it as a gate on
// every regeneration).
//
// Standing regression check (see ORACLE-SWEEP.md). For every generated
// target class it compares the generator's traits judgements (abstract
// / default_ctor / copyable / movable, after Gen.FinalizeTraits,
// exactly as GenFullApi.Run stores them) against a g++ oracle: a
// generated TU that evaluates std::is_abstract_v /
// is_default_constructible_v / is_copy_constructible_v /
// is_move_constructible_v over the generator's own umbrella header.
//
// How the generator traits are obtained: this check never re-derives
// them. It copies tools/gen_fullapi.cs (+ targets.txt) into a temp
// dir, patches the copy at the traits-storage statement (the marker
// below must match gen_fullapi.cs verbatim) so the copy additionally
// dumps Gen.Traits to $ORACLE_TRAITS_DUMP, and runs the copy. The
// dumped rows are the generator's stored judgements by construction.
// (The retired Python check imported gen_fullapi.py and re-ran its
// discovery + finalize_traits; the parse front-end is the generator's
// own ClangSharp extractor either way, so the judgements compared here
// are the same ones.)
//
// Allowlist (documented, intentional):
//   * movable, generator=False / oracle=True: DEFINITION DIFFERENCE.
//     std::is_move_constructible_v is also true when only a copy ctor
//     can accept an rvalue; the generator's "movable" means a usable
//     move ctor is declared. "movable" is not consumed anywhere by the
//     emitters (verified in ORACLE-SWEEP.md), so this direction is
//     harmless. The opposite direction (generator=True / oracle=False)
//     FAILS.
// Every other mismatch fails the check (exit 1).
//
// Modes:
//   (default)        traits sweep only.
//   --regen-check D  additionally: regenerate with traits replaced by
//                    the oracle values for ALL classes (a second
//                    patched temp copy of the generator, driven by
//                    $ORACLE_TRAITS_JSON) and require Generated.cs /
//                    shim_generated.cpp / coverage.json to be
//                    byte-identical to directory D. This proves
//                    today's mismatches have zero effect on the
//                    generated output.
//
// Env: USD_INC, TBB_INC (same defaults as scripts/generate-bindings.sh:
// USD_INC defaults to <repo>/.deps/openusd-install/include, TBB_INC to
// USD_INC). No Python and no pxr are involved anywhere in this check.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

#if !ORACLE_NO_ENTRY
return OracleCheck.Run(args);
#endif

/// <summary>One class's traits row (abstract/default_ctor/copyable/movable).</summary>
public sealed class OracleTraitRow
{
    public bool Abstract, DefaultCtor, Copyable, Movable;

    /// <summary>Value of one trait by its snake_case name.</summary>
    public bool Get(string trait) => trait switch
    {
        "abstract" => Abstract,
        "default_ctor" => DefaultCtor,
        "copyable" => Copyable,
        "movable" => Movable,
        _ => throw new ArgumentOutOfRangeException(nameof(trait), trait),
    };

    /// <summary>Parse a row from a {"abstract": bool, ...} JSON object.</summary>
    public static OracleTraitRow FromJson(JsonElement node)
    {
        bool Get(string key) =>
            node.ValueKind == JsonValueKind.Object &&
            node.TryGetProperty(key, out JsonElement v) &&
            v.ValueKind == JsonValueKind.True;
        return new OracleTraitRow
        {
            Abstract = Get("abstract"),
            DefaultCtor = Get("default_ctor"),
            Copyable = Get("copyable"),
            Movable = Get("movable"),
        };
    }

}

/// <summary>One generator/oracle traits mismatch.</summary>
public sealed class OracleMismatch
{
    public required string Class { get; init; }
    public required string Trait { get; init; }
    public required bool Generator { get; init; }
    public required bool Oracle { get; init; }
    public string? Reason { get; init; }
}

/// <summary>Process entry point and check orchestration.</summary>
public static class OracleCheck
{
    /// <summary>Trait names, in g++ oracle print order.</summary>
    public static readonly string[] Traits =
        { "abstract", "default_ctor", "copyable", "movable" };

    /// <summary>Directory containing this source file (tools/).</summary>
    public static string ScriptDir([CallerFilePath] string path = "") =>
        Path.GetDirectoryName(path)!;

    /// <summary>Run the traits sweep (and optionally the regen check).</summary>
    public static int Run(string[] args)
    {
        string? regenDir = null;
        string? reportPath = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--regen-check" && i + 1 < args.Length)
                regenDir = args[++i];
            else if (args[i] == "--report" && i + 1 < args.Length)
                reportPath = args[++i];
            else
            {
                Console.Error.WriteLine(
                    "usage: oracle_check.cs [--regen-check DIR] " +
                    "[--report JSON]");
                return 2;
            }
        }

        string toolsDir = ScriptDir();
        string repoRoot = Path.GetDirectoryName(toolsDir)!;
        string usdInc = Environment.GetEnvironmentVariable("USD_INC")
            ?? Path.Combine(repoRoot, ".deps", "openusd-install", "include");
        string tbbInc = Environment.GetEnvironmentVariable("TBB_INC")
            ?? usdInc;
        foreach ((string name, string dir) in
                 new[] { ("USD_INC", usdInc), ("TBB_INC", tbbInc) })
        {
            if (!Directory.Exists(dir))
            {
                Console.Error.WriteLine(
                    $"{name} is not a directory: {dir} (set {name}; " +
                    "same env as the generator)");
                return 1;
            }
        }
        var childEnv = new Dictionary<string, string>
        {
            ["USD_INC"] = usdInc,
            ["TBB_INC"] = tbbInc,
        };
        // The generator defaults the extractor to tools/extractor and
        // honours a caller's GEN_EXTRACTOR_DIR; mirror that (the
        // extractor's clang-resource dir is provisioned per checkout
        // and not tracked in git).
        if (Environment.GetEnvironmentVariable("GEN_EXTRACTOR_DIR")
                == null)
            childEnv["GEN_EXTRACTOR_DIR"] =
                Path.Combine(toolsDir, "extractor");

        string staging = Path.Combine(Path.GetTempPath(),
            "oracle-check-" + Path.GetRandomFileName());
        Directory.CreateDirectory(staging);
        bool ok = false;
        try
        {
            ok = RunCore(staging, toolsDir, childEnv,
                         regenDir, reportPath);
        }
        finally
        {
            if (ok)
            {
                try { Directory.Delete(staging, recursive: true); }
                catch (IOException) { /* temp litter is harmless */ }
            }
            else
            {
                Console.Error.WriteLine($"staging kept at: {staging}");
            }
        }
        return ok ? 0 : 1;
    }

    static bool RunCore(string staging, string toolsDir,
                        Dictionary<string, string> childEnv,
                        string? regenDir, string? reportPath)
    {
        // 1. Generator traits: run a patched temp copy of the generator
        //    that dumps Gen.Traits (post-finalize, as stored).
        string outDir = Path.Combine(staging, "out");
        string dumpPath = Path.Combine(staging, "gen_traits.json");
        var genEnv = new Dictionary<string, string>(childEnv)
        {
            ["OUT_DIR"] = outDir,
            ["ORACLE_TRAITS_DUMP"] = dumpPath,
        };
        if (!RunPatchedGenerator(staging, toolsDir, genEnv))
            return false;
        Dictionary<string, OracleTraitRow> rows = ReadTraitsJson(dumpPath);

        int targets, diagnostics;
        List<string> allTargets;
        using (JsonDocument model = JsonDocument.Parse(
                   File.ReadAllText(Path.Combine(outDir, "model.json"))))
        {
            targets = model.RootElement.GetProperty("targets")
                        .EnumerateObject().Count();
            diagnostics = model.RootElement.GetProperty("diagnostics")
                            .GetArrayLength();
            allTargets = model.RootElement.GetProperty("targets")
                           .EnumerateObject().Select(p => p.Name)
                           .ToList();
        }

        // 2. g++ oracle over the generator's own umbrella header.
        List<string> classes = rows.Keys
            .OrderBy(c => c, StringComparer.Ordinal).ToList();
        Dictionary<string, OracleTraitRow> oracle =
            BuildOracle(classes, outDir, childEnv);
        if (oracle.Count == 0 && classes.Count > 0)
            return false;

        // 3. Compare and report.
        (List<OracleMismatch> failures, List<OracleMismatch> allowed) =
            CompareTraits(rows, oracle, classes);
        PrintReport(targets, rows.Count, diagnostics, failures, allowed);
        bool ok = failures.Count == 0;

        if (regenDir != null)
        {
            bool rok = RegenCheck(staging, toolsDir, childEnv,
                                  oracle, regenDir, out string detail);
            Console.WriteLine($"regen-check: {detail}");
            ok = ok && rok;
        }
        if (reportPath != null)
        {
            File.WriteAllText(reportPath,
                OracleJson.BuildReport(failures, allowed,
                                       allTargets, rows, oracle),
                new UTF8Encoding(false));
        }
        Console.WriteLine($"ORACLE CHECK: {(ok ? "PASS" : "FAIL")}");
        return ok;
    }

    // ------------------------------------------------------------------
    // Comparison (unit-tested in tools/GenTests).
    // ------------------------------------------------------------------

    /// <summary>
    /// Return the allowlist reason for a mismatch, or null if it fails.
    /// </summary>
    public static string? Allowlisted(string cls, string trait,
                                      bool genV, bool oraV)
    {
        if (trait == "movable" && genV is false && oraV is true)
            return "movable definition difference (is_move_constructible "
                + "includes copy-ctor fallback; generator movable is "
                + "unused)";
        return null;
    }

    /// <summary>
    /// Split generator/oracle mismatches into failures and allowlisted.
    /// </summary>
    public static (List<OracleMismatch> Failures,
                   List<OracleMismatch> Allowed) CompareTraits(
        IReadOnlyDictionary<string, OracleTraitRow> rows,
        IReadOnlyDictionary<string, OracleTraitRow> oracle,
        IReadOnlyList<string> classes)
    {
        var failures = new List<OracleMismatch>();
        var allowed = new List<OracleMismatch>();
        foreach (string cls in classes)
        {
            foreach (string t in Traits)
            {
                bool g = rows[cls].Get(t);
                bool o = oracle[cls].Get(t);
                if (g == o) continue;
                string? reason = Allowlisted(cls, t, g, o);
                var entry = new OracleMismatch
                {
                    Class = cls, Trait = t,
                    Generator = g, Oracle = o, Reason = reason,
                };
                (reason != null ? allowed : failures).Add(entry);
            }
        }
        return (failures, allowed);
    }

    static void PrintReport(int targets, int defs, int diagnostics,
                            List<OracleMismatch> failures,
                            List<OracleMismatch> allowed)
    {
        Console.WriteLine(
            $"targets {targets}, defs {defs}, TU diagnostics {diagnostics}");
        Console.WriteLine(
            $"mismatches: {failures.Count} failing, " +
            $"{allowed.Count} allowlisted");
        foreach (OracleMismatch e in failures)
            Console.WriteLine(
                $"  FAIL {e.Class} {e.Trait}: " +
                $"generator={e.Generator} oracle={e.Oracle}");
        foreach (OracleMismatch e in allowed.Take(5))
            Console.WriteLine(
                $"  allow {e.Class} {e.Trait} - {e.Reason}");
        if (allowed.Count > 5)
            Console.WriteLine(
                $"  allow ... and {allowed.Count - 5} more (same rule)");
    }

    // ------------------------------------------------------------------
    // g++ oracle.
    // ------------------------------------------------------------------

    /// <summary>
    /// Build and run the g++ type-traits oracle over the umbrella
    /// header in umbrellaDir (the generator's staging OUT_DIR).
    /// Returns an empty dictionary on build failure (error printed).
    /// </summary>
    static Dictionary<string, OracleTraitRow> BuildOracle(
        List<string> classes, string umbrellaDir,
        IReadOnlyDictionary<string, string> env)
    {
        var lines = new List<string>
        {
            "#include \"umbrella.h\"",
            "#include <cstdio>",
            "#include <type_traits>",
            "template <typename T> static void row(const char* name) {",
            "    std::printf(\"%s %d %d %d %d\\n\", name,",
            "        (int)std::is_abstract_v<T>,",
            "        (int)std::is_default_constructible_v<T>,",
            "        (int)std::is_copy_constructible_v<T>,",
            "        (int)std::is_move_constructible_v<T>);",
            "}",
            "int main() {",
        };
        foreach (string cls in classes)
            lines.Add($"    row<pxr::{cls}>(\"{cls}\");");
        lines.Add("    return 0;");
        lines.Add("}");
        string src = Path.Combine(umbrellaDir, "oracle.cpp");
        File.WriteAllText(src, string.Join("\n", lines) + "\n",
                          new UTF8Encoding(false));
        string exe = Path.Combine(umbrellaDir, "oracle");
        var cmd = new List<string>
        {
            "-std=c++17", "-O0", "-w",
            "-ffunction-sections", "-fdata-sections",
            "-I", umbrellaDir,
            "-I", env["USD_INC"], "-I", env["TBB_INC"],
            src, "-Wl,--gc-sections", "-o", exe,
        };
        (int code, string _, string err) = RunProcess("g++", cmd, env);
        if (code != 0)
        {
            Console.Error.WriteLine(
                $"oracle build failed:\n{ Tail(err, 4000)}");
            return new Dictionary<string, OracleTraitRow>();
        }
        (int rcode, string outText, string _) = RunProcess(exe, [], env);
        if (rcode != 0)
        {
            Console.Error.WriteLine("oracle run failed");
            return new Dictionary<string, OracleTraitRow>();
        }
        var oracle = new Dictionary<string, OracleTraitRow>();
        foreach (string line in outText.Split('\n',
                     StringSplitOptions.RemoveEmptyEntries))
        {
            string[] p = line.Split(' ',
                StringSplitOptions.RemoveEmptyEntries);
            oracle[p[0]] = new OracleTraitRow
            {
                Abstract = p[1] == "1",
                DefaultCtor = p[2] == "1",
                Copyable = p[3] == "1",
                Movable = p[4] == "1",
            };
        }
        return oracle;
    }

    // ------------------------------------------------------------------
    // Regen check: oracle-substituted regeneration must be
    // byte-identical to the reference directory.
    // ------------------------------------------------------------------

    static bool RegenCheck(string staging, string toolsDir,
                           Dictionary<string, string> childEnv,
                           Dictionary<string, OracleTraitRow> oracle,
                           string refDir, out string detail)
    {
        string traitsJson = Path.Combine(staging, "oracle_traits.json");
        WriteTraitsJson(traitsJson, oracle);
        string outDir = Path.Combine(staging, "regen-out");
        var genEnv = new Dictionary<string, string>(childEnv)
        {
            ["OUT_DIR"] = outDir,
            ["ORACLE_TRAITS_JSON"] = traitsJson,
        };
        if (!RunPatchedGenerator(staging, toolsDir, genEnv))
        {
            detail = "oracle-substituted regeneration failed to run";
            return false;
        }
        bool ok = true;
        var parts = new List<string>();
        foreach (string name in
                 new[] { "Generated.cs", "shim_generated.cpp",
                         "coverage.json" })
        {
            byte[] a = File.ReadAllBytes(Path.Combine(outDir, name));
            byte[] b = File.ReadAllBytes(Path.Combine(refDir, name));
            bool same = a.AsSpan().SequenceEqual(b);
            ok = ok && same;
            parts.Add($"{name}: {(same ? "IDENTICAL" : "DIFFERS")}");
        }
        detail = string.Join("; ", parts);
        return ok;
    }

    // ------------------------------------------------------------------
    // Patched temp copy of the generator.
    // ------------------------------------------------------------------

    // The traits-storage statement in tools/gen_fullapi.cs (Main). The
    // patch anchors on this verbatim text, exactly as the Python check
    // anchored on the generator's traits storage line; if the generator
    // changes the line, this check fails loudly instead of drifting.
    const string Marker =
        "        foreach ((string cls, RecordCursor cur) in classDefs)\n" +
        "            Gen.Traits[cls] = Gen.FinalizeTraits(cur.Traits);";

    const string MarkerPatched =
        "        foreach ((string cls, RecordCursor cur) in classDefs)\n" +
        "        {\n" +
        "            Gen.Traits[cls] = Gen.FinalizeTraits(cur.Traits);\n" +
        "            OracleTraitsHook.ApplyOverride(cls);\n" +
        "        }\n" +
        "        OracleTraitsHook.DumpStoredTraits();";

    // Appended to the temp copy only; the checked-in generator never
    // contains this code. Inert unless the ORACLE_TRAITS_* env vars
    // point it at a JSON file.
    const string HookSource = """

        // ---------------------------------------------------------------------
        // Injected by tools/oracle_check.cs into this temp copy of the
        // generator (the checked-in generator never contains this code):
        //   * ORACLE_TRAITS_JSON set: after finalize, replace the stored
        //     traits of each listed class with the given row (used by
        //     oracle_check --regen-check with the g++ oracle's values).
        //   * ORACLE_TRAITS_DUMP set: after the storage loop, write the
        //     stored traits (exactly as Run finalized them) as JSON, so
        //     the sweep compares the generator's real judgements.
        // ---------------------------------------------------------------------
        static class OracleTraitsHook
        {
            static Dictionary<string, Traits>? _overrides;

            public static void ApplyOverride(string cls)
            {
                _overrides ??= LoadOverrides();
                if (_overrides.TryGetValue(cls, out Traits? t))
                    Gen.Traits[cls] = t;
            }

            public static void DumpStoredTraits()
            {
                string? path = Environment.GetEnvironmentVariable(
                    "ORACLE_TRAITS_DUMP");
                if (path == null) return;
                var sb = new System.Text.StringBuilder();
                sb.Append("{\n");
                bool first = true;
                foreach (string cls in Gen.Traits.Keys.OrderBy(
                             k => k, StringComparer.Ordinal))
                {
                    Traits t = Gen.Traits[cls];
                    if (!first) sb.Append(",\n");
                    first = false;
                    sb.Append("  \"").Append(cls).Append("\": {")
                      .Append("\"abstract\": ")
                      .Append(t.Abstract ? "true" : "false")
                      .Append(", \"default_ctor\": ")
                      .Append(t.DefaultCtor ? "true" : "false")
                      .Append(", \"copyable\": ")
                      .Append(t.Copyable ? "true" : "false")
                      .Append(", \"movable\": ")
                      .Append(t.Movable ? "true" : "false")
                      .Append('}');
                }
                sb.Append("\n}\n");
                File.WriteAllText(path, sb.ToString(),
                                  new System.Text.UTF8Encoding(false));
            }

            static Dictionary<string, Traits> LoadOverrides()
            {
                var map = new Dictionary<string, Traits>();
                string? path = Environment.GetEnvironmentVariable(
                    "ORACLE_TRAITS_JSON");
                if (path == null) return map;
                using System.Text.Json.JsonDocument doc =
                    System.Text.Json.JsonDocument.Parse(
                        File.ReadAllText(path));
                foreach (System.Text.Json.JsonProperty prop in
                         doc.RootElement.EnumerateObject())
                {
                    System.Text.Json.JsonElement r = prop.Value;
                    bool Get(string k) =>
                        r.TryGetProperty(k, out System.Text.Json.JsonElement v) &&
                        v.ValueKind == System.Text.Json.JsonValueKind.True;
                    map[prop.Name] = new Traits
                    {
                        Abstract = Get("abstract"),
                        DefaultCtor = Get("default_ctor"),
                        Copyable = Get("copyable"),
                        Movable = Get("movable"),
                    };
                }
                return map;
            }
        }
        """;

    /// <summary>
    /// Copy tools/gen_fullapi.cs (+ targets.txt) into a fresh temp dir,
    /// apply the traits hook patch, and run the copy with the given env
    /// (OUT_DIR and ORACLE_TRAITS_* are set by the caller). Returns
    /// false (with output tails printed) when the run fails.
    /// </summary>
    static bool RunPatchedGenerator(string staging, string toolsDir,
                                    Dictionary<string, string> env)
    {
        string copyDir = Path.Combine(staging,
            "gen-copy-" + Path.GetRandomFileName());
        Directory.CreateDirectory(copyDir);
        string src = File.ReadAllText(
            Path.Combine(toolsDir, "gen_fullapi.cs"));
        int at = src.IndexOf(Marker, StringComparison.Ordinal);
        if (at < 0 || at != src.LastIndexOf(Marker,
                        StringComparison.Ordinal))
        {
            Console.Error.WriteLine(
                "oracle_check: traits storage statement not found " +
                "(exactly once) in gen_fullapi.cs; the patch anchor " +
                "must be updated to match the generator");
            return false;
        }
        src = src.Replace(Marker, MarkerPatched) + HookSource;
        string copyPath = Path.Combine(copyDir, "gen_fullapi.cs");
        File.WriteAllText(copyPath, src, new UTF8Encoding(false));
        File.Copy(Path.Combine(toolsDir, "targets.txt"),
                  Path.Combine(copyDir, "targets.txt"));
        (int code, string outText, string errText) =
            RunProcess(ResolveDotnet(), new[] { "run", copyPath }, env);
        if (code != 0)
        {
            Console.Error.WriteLine(
                $"patched generator run failed:\n{Tail(outText, 2000)}" +
                $"\n{Tail(errText, 4000)}");
            return false;
        }
        return true;
    }

    // ------------------------------------------------------------------
    // Small helpers.
    // ------------------------------------------------------------------

    static Dictionary<string, OracleTraitRow> ReadTraitsJson(string path)
    {
        var rows = new Dictionary<string, OracleTraitRow>();
        using JsonDocument doc = JsonDocument.Parse(
            File.ReadAllText(path));
        foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            rows[prop.Name] = OracleTraitRow.FromJson(prop.Value);
        return rows;
    }

    static void WriteTraitsJson(
        string path, IReadOnlyDictionary<string, OracleTraitRow> rows)
    {
        File.WriteAllText(path, OracleJson.BuildTraits(rows),
                          new UTF8Encoding(false));
    }

    static string ResolveDotnet()
    {
        string perUser = Path.Combine(
            Environment.GetFolderPath(
                Environment.SpecialFolder.UserProfile),
            ".dotnet", "dotnet");
        return File.Exists(perUser) ? perUser : "dotnet";
    }

    static string Tail(string s, int max) =>
        s.Length <= max ? s : s[^max..];

    static (int Code, string Out, string Err) RunProcess(
        string file, IEnumerable<string> args,
        IReadOnlyDictionary<string, string>? env = null)
    {
        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string a in args) psi.ArgumentList.Add(a);
        if (env != null)
            foreach ((string k, string v) in env)
                psi.Environment[k] = v;
        using Process p = Process.Start(psi)!;
        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        return (p.ExitCode, outTask.Result, errTask.Result);
    }
}

/// <summary>
/// Minimal hand-rolled JSON writer for this check's two outputs (the
/// oracle traits map and the --report document): fixed shapes, no
/// reflection-based serialization (same spirit as the generator's
/// PyJson writer).
/// </summary>
public static class OracleJson
{
    static string Str(string s)
    {
        var sb = new StringBuilder();
        sb.Append('"');
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < ' ') sb.Append($"\\u{(int)c:x4}");
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    static string Bool(bool b) => b ? "true" : "false";

    static string Row(OracleTraitRow r) =>
        "{\"abstract\": " + Bool(r.Abstract) +
        ", \"default_ctor\": " + Bool(r.DefaultCtor) +
        ", \"copyable\": " + Bool(r.Copyable) +
        ", \"movable\": " + Bool(r.Movable) + "}";

    static string Entry(OracleMismatch e)
    {
        string s = "{\"class\": " + Str(e.Class) +
            ", \"trait\": " + Str(e.Trait) +
            ", \"generator\": " + Bool(e.Generator) +
            ", \"oracle\": " + Bool(e.Oracle);
        if (e.Reason != null) s += ", \"reason\": " + Str(e.Reason);
        return s + "}";
    }

    static void AppendRowMap(StringBuilder sb,
        IEnumerable<string> keys,
        Func<string, OracleTraitRow?> get, string indent)
    {
        bool first = true;
        foreach (string key in keys)
        {
            if (!first) sb.Append(",\n");
            first = false;
            sb.Append(indent).Append(Str(key)).Append(": ");
            OracleTraitRow? r = get(key);
            sb.Append(r == null ? "null" : Row(r));
        }
    }

    /// <summary>The {class: traits} map consumed by the regen hook.</summary>
    public static string BuildTraits(
        IReadOnlyDictionary<string, OracleTraitRow> rows)
    {
        var sb = new StringBuilder();
        sb.Append("{\n");
        AppendRowMap(sb,
            rows.Keys.OrderBy(k => k, StringComparer.Ordinal),
            k => rows[k], " ");
        sb.Append("\n}\n");
        return sb.ToString();
    }

    /// <summary>The --report document (failures/allowlisted/rows).</summary>
    public static string BuildReport(
        List<OracleMismatch> failures, List<OracleMismatch> allowed,
        List<string> allTargets,
        IReadOnlyDictionary<string, OracleTraitRow> rows,
        IReadOnlyDictionary<string, OracleTraitRow> oracle)
    {
        var sb = new StringBuilder();
        sb.Append("{\n \"failures\": [");
        for (int i = 0; i < failures.Count; i++)
            sb.Append(i == 0 ? "\n  " : ",\n  ").Append(Entry(failures[i]));
        sb.Append(failures.Count == 0 ? "],\n" : "\n ],\n");
        sb.Append(" \"allowlisted\": [");
        for (int i = 0; i < allowed.Count; i++)
            sb.Append(i == 0 ? "\n  " : ",\n  ").Append(Entry(allowed[i]));
        sb.Append(allowed.Count == 0 ? "],\n" : "\n ],\n");
        sb.Append(" \"generator\": {\n");
        AppendRowMap(sb, allTargets,
            c => rows.TryGetValue(c, out OracleTraitRow? r) ? r : null,
            "  ");
        sb.Append("\n },\n \"oracle\": {\n");
        AppendRowMap(sb,
            oracle.Keys.OrderBy(k => k, StringComparer.Ordinal),
            k => oracle[k], "  ");
        sb.Append("\n }\n}\n");
        return sb.ToString();
    }
}
