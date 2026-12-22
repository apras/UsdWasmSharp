// UsdWasmSharp test runner (self-contained console runner; no test
// framework dependency so it restores/runs anywhere the library does).
//
// Two kinds of checks:
//  1. Differential observations: this runner performs operations through
//     the typed C# API and records canonical JSON observations; oracle.py
//     performs the equivalent operations through Python pxr and
//     compare.py diffs the two. See run_tests.sh.
//  2. Direct assertions: error paths, fuzz-lite round-trips, handle
//     lifecycle — checked here, PASS/FAIL per case, nonzero exit on any
//     failure.
using System.Collections;
using System.Diagnostics;
using System.Text.Json;
using UsdWasmSharp;

namespace UsdWasmSharp.Tests;

internal static class Program
{
    internal static string WorkDir = "";
    internal static readonly Dictionary<string, object?> Obs = new();
    private static readonly Dictionary<string, (int Pass, int Fail)> Areas = new();
    private static int _failures;

    private static int Main(string[] args)
    {
        string wasm = Arg(args, "--wasm") ?? "../../native/usd_fullapi.wasm";
        string dataDir = Arg(args, "--data") ?? "work/preopen";
        string? cache = Arg(args, "--cache");
        string outJson = Arg(args, "--out") ?? "work/cs-results.json";
        WorkDir = Arg(args, "--work") ?? "work";
        Directory.CreateDirectory(WorkDir);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outJson))!);

        var sw = Stopwatch.StartNew();
        UsdRuntime.Initialize(new UsdOptions
        { WasmPath = wasm, DataDirectory = dataDir, ModuleCachePath = cache });
        Console.WriteLine($"module load: {UsdRuntime.ModuleLoadMs} ms " +
                          $"(cache used: {UsdRuntime.UsedModuleCache})");
        try
        {
            Area("existing", Differential.Existing);
            Area("values", Differential.Values);
            Area("schemas", Differential.Schemas);
            Area("sdf", Differential.Sdf);
            Area("composition", Differential.Composition);
            Area("time", Differential.Time);
            Area("relationships", Differential.Relationships);
            Area("roundtrip", Differential.Roundtrip);
            string? assetsManifest = Arg(args, "--assets-manifest");
            if (assetsManifest != null)
                Area("assets", () => Assets.Run(assetsManifest));
            Area("errors", ErrorAndFuzz.Errors);
            Area("fuzz", ErrorAndFuzz.Fuzz);
            Area("random-scene", ErrorAndFuzz.RandomScene);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            int live = UsdRuntime.LiveHandleCount;
            Check("lifecycle", "no leaked handles after dispose-all", live == 0,
                  $"live={live}");
        }
        finally
        {
            File.WriteAllText(outJson, JsonSerializer.Serialize(Obs,
                new JsonSerializerOptions { WriteIndented = true }));
            UsdRuntime.Shutdown();
        }

        // Custom-schema (codeless plugin) checks need their own
        // Initialize cycles — without PluginPaths (plugin files are
        // present in the data directory but unregistered) and with
        // PluginPaths (full schema resolution) — so they run here,
        // after the main runtime has been shut down. Direct
        // assertions only; no differential observations.
        Area("custom-schema-unregistered",
             () => CustomSchema.RunPhase(wasm, dataDir, cache, false));
        Area("custom-schema",
             () => CustomSchema.RunPhase(wasm, dataDir, cache, true));

        // Lazy-mirror checks likewise need their own Initialize
        // cycles (init mirror set via _mirror_init.txt, via
        // UsdOptions.InitialMirrorFiles, unrestricted, and empty),
        // each against its own staged preopen directory. Direct
        // assertions only; no differential observations.
        Area("lazy-mirror-manifest",
             () => LazyMirror.RunManifestPhase(wasm, cache));
        Area("lazy-mirror-manifest-ignored",
             () => LazyMirror.RunManifestIgnoredPhase(wasm, cache));
        Area("lazy-mirror-closure",
             () => LazyMirror.RunClosurePhase(wasm, cache));
        Area("lazy-mirror-options",
             () => LazyMirror.RunOptionsPhase(wasm, cache));
        Area("lazy-mirror-default",
             () => LazyMirror.RunDefaultPhase(wasm, cache));
        Area("lazy-mirror-empty",
             () => LazyMirror.RunEmptyPhase(wasm, cache));

        // Stage-cache checks likewise run their own Initialize
        // cycles (a staged fixture tree with a selective init
        // mirror, and a two-instance pool for the isolation
        // checks). Direct assertions only.
        Area("stage-cache",
             () => StageCache.RunPhase(wasm, cache));
        Area("stage-cache-pool",
             () => StageCache.RunPoolPhase(wasm, cache));

        // MaterialX checks (usdMtlx file format, embedded stdlib,
        // user libraries via the typed option / the raw env var /
        // xi:include, merge precedence, option plumbing): own
        // Initialize cycles, direct assertions.
        Area("materialx-options",
             () => MaterialX.RunOptionsPhase(wasm, dataDir));
        Area("materialx-baseline",
             () => MaterialX.RunBaselinePhase(wasm, dataDir, cache));
        Area("materialx-userlib",
             () => MaterialX.RunUserLibPhase(wasm, dataDir, cache));
        Area("materialx-env-raw",
             () => MaterialX.RunEnvRawPhase(wasm, dataDir, cache));
        Area("materialx-merge",
             () => MaterialX.RunMergePhase(wasm, dataDir, cache));
        Area("materialx-include",
             () => MaterialX.RunIncludePhase(wasm, dataDir, cache));
        Area("materialx-reference",
             () => MaterialX.RunReferencePhase(wasm, dataDir, cache));

        // API-contract checks (trap contract + timecode codec):
        // own Initialize cycles, direct assertions.
        Area("trap-contract",
             () => ApiContract.RunTrapPhase(wasm, dataDir, cache));
        Area("timecode",
             () => ApiContract.RunTimecodePhase(wasm, dataDir, cache));

        // Large-memory checks (Route A, 4 GiB ceiling): own
        // Initialize cycle against a staged ~2.5 GiB tree whose
        // mirror alone exceeds the old 2 GiB ceiling. Direct
        // assertions only.
        // Host file access (Route C): own Initialize cycle against
        // a staged tree served through the HostFs backend — no
        // mirror, on-demand reads, write-through. Direct
        // assertions only.
        Area("host-file-access",
             () => HostFileAccess.RunPhase(wasm, cache));

        Area("large-memory",
             () => LargeMemory.RunPhase(wasm, cache));

        Console.WriteLine("---- summary ----");
        foreach (var (area, (pass, fail)) in Areas)
            Console.WriteLine($"{area}: PASS {pass} / FAIL {fail}");
        Console.WriteLine($"total failures: {_failures}, " +
                          $"elapsed {sw.ElapsedMilliseconds} ms");
        return _failures == 0 ? 0 : 1;
    }

    private static string? Arg(string[] args, string name)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    internal static void Area(string name, Action body)
    {
        try { body(); }
        catch (Exception e)
        {
            Check(name, "area completed without exception", false,
                  $"{e.GetType().Name}: {e.Message}");
        }
    }

    internal static void Check(string area, string name, bool cond,
                               string detail = "")
    {
        Areas.TryGetValue(area, out var c);
        if (cond) { Areas[area] = (c.Pass + 1, c.Fail); }
        else
        {
            Areas[area] = (c.Pass, c.Fail + 1);
            _failures++;
        }
        Console.WriteLine($"{(cond ? "PASS" : "FAIL")} [{area}] {name}" +
                          (cond || detail == "" ? "" : $" -- {detail}"));
    }

    internal static void CheckThrows<T>(string area, string name, Action body)
        where T : Exception
    {
        try
        {
            body();
            Check(area, name, false, "no exception thrown");
        }
        catch (T) { Check(area, name, true); }
        catch (Exception e)
        {
            Check(area, name, false,
                  $"wrong exception {e.GetType().Name}: {e.Message}");
        }
    }

    // ------------------------------------------------ canonical observations
    internal static Dictionary<string, object?> Dict(
        params (string Key, object? Value)[] entries)
    {
        var d = new Dictionary<string, object?>();
        foreach (var (k, v) in entries) d[k] = v;
        return d;
    }

    /// <summary>Canonical JSON-able form of a VtValue-ish object.
    /// Mirrors oracle.py canon().</summary>
    internal static object? Canon(object? v)
    {
        switch (v)
        {
            case null: return null;
            case bool or string or int or long or uint or ulong
                 or float or double:
                return v;
            case UsdToken t: return Dict(("$token", t.Value));
            case SdfPath p: return Dict(("$path", p.Value));
            case UsdAssetPath a: return Dict(("$asset", a.Value));
            case UsdUnknownValue u: return Dict(("$unknown", u.TypeName));
            case Vec2f x: return new object?[] { x.X, x.Y };
            case Vec3f x: return new object?[] { x.X, x.Y, x.Z };
            case Vec4f x: return new object?[] { x.X, x.Y, x.Z, x.W };
            case Vec2d x: return new object?[] { x.X, x.Y };
            case Vec3d x: return new object?[] { x.X, x.Y, x.Z };
            case Vec4d x: return new object?[] { x.X, x.Y, x.Z, x.W };
            case Vec2i x: return new object?[] { x.X, x.Y };
            case Vec3i x: return new object?[] { x.X, x.Y, x.Z };
            case Vec4i x: return new object?[] { x.X, x.Y, x.Z, x.W };
            case Vec2h x: return new object?[] { x.X, x.Y };
            case Vec3h x: return new object?[] { x.X, x.Y, x.Z };
            case Vec4h x: return new object?[] { x.X, x.Y, x.Z, x.W };
            case Quatf q: return new object?[]
                { q.Real, q.Imaginary.X, q.Imaginary.Y, q.Imaginary.Z };
            case Quatd q: return new object?[]
                { q.Real, q.Imaginary.X, q.Imaginary.Y, q.Imaginary.Z };
            case Quath q: return new object?[]
                { q.Real, q.Imaginary.X, q.Imaginary.Y, q.Imaginary.Z };
            case Matrix2d m: return m.Elements.Select(e => (object?)e).ToArray();
            case Matrix3d m: return m.Elements.Select(e => (object?)e).ToArray();
            case Matrix4d m: return m.Elements.Select(e => (object?)e).ToArray();
            case Matrix2f m: return m.Elements.Select(e => (object?)e).ToArray();
            case Matrix3f m: return m.Elements.Select(e => (object?)e).ToArray();
            case Matrix4f m: return m.Elements.Select(e => (object?)e).ToArray();
            case Range1f r: return new object?[] { r.Min, r.Max };
            case Range1d r: return new object?[] { r.Min, r.Max };
            case Range2f r: return new object?[] { Canon(r.Min), Canon(r.Max) };
            case Range2d r: return new object?[] { Canon(r.Min), Canon(r.Max) };
            case Range3f r: return new object?[] { Canon(r.Min), Canon(r.Max) };
            case Range3d r: return new object?[] { Canon(r.Min), Canon(r.Max) };
            case IDictionary dict:
            {
                var d = new Dictionary<string, object?>();
                foreach (DictionaryEntry e in dict)
                    d[Convert.ToString(e.Key)!] = Canon(e.Value);
                return d;
            }
            case IEnumerable seq:
                return seq.Cast<object?>().Select(Canon).ToArray();
            default:
                return Dict(("$unhandled", v.GetType().Name));
        }
    }

    /// <summary>{"type": token, "value": canonical} for an attribute.</summary>
    internal static Dictionary<string, object?> AttrObs(UsdAttribute attr)
    {
        using var typeName = attr.GetTypeName();
        bool has = attr.Get(out object? value);
        return Dict(("type", typeName.GetAsToken()),
                    ("value", has ? Canon(value) : null));
    }

    internal static Dictionary<string, object?> AttrObsAt(
        UsdAttribute attr, double time)
    {
        using var typeName = attr.GetTypeName();
        bool has = attr.Get(out object? value, new UsdTimeCode(time));
        return Dict(("type", typeName.GetAsToken()),
                    ("value", has ? Canon(value) : null));
    }

    internal static void DisposeAll<T>(IEnumerable<T> items)
        where T : IDisposable
    {
        foreach (var item in items) item.Dispose();
    }
}
