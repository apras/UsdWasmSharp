// Shared state and helpers for the UsdWasmSharp test suite (xUnit v3;
// the test cases live in SuiteTests.cs). Two kinds of checks:
//  1. Differential observations: the tests perform operations through
//     the typed C# API and record canonical JSON observations in Obs;
//     oracle.py performs the equivalent operations through Python pxr,
//     and the tests diff the two in-process (DifferentialCompare.cs).
//     See run_tests.sh for the orchestration (oracle prepare -> this
//     assembly -> oracle verify of the C#-authored exports -> the
//     AuthoredVerify test project).
//  2. Direct assertions: error paths, fuzz-lite round-trips, handle
//     lifecycle — recorded per check via Check() and attributed to the
//     running xUnit test by SuiteTestBase (a test fails if any of its
//     checks failed).
//
// Run configuration comes from the environment (run_tests.sh exports
// absolute paths; the defaults mirror the historical runner's):
//   USDWASM_SUITE_WASM            module path
//   USDWASM_SUITE_DATA            staged preopen dir (data + fixtures)
//   USDWASM_SUITE_WORK            work dir (results, staged phases)
//   USDWASM_SUITE_CACHE           serialized-module cache path
//   USDWASM_SUITE_PY_RESULTS      oracle.py prepare output
//   USDWASM_SUITE_ASSETS_MANIFEST guest manifest for the OSS assets
//   USDWASM_SUITE_ASSET_PY        asset_oracle.py output
//   USDWASM_SUITE_REQUIRE_ORACLE  "1" = missing oracle data is a failure
//                                 (run_tests.sh sets it; a bare
//                                 `dotnet test` dev run skips the
//                                 differential comparisons instead)
using System.Collections;
using System.Text.Json;
using UsdWasmSharp;

namespace UsdWasmSharp.Tests;

internal static class Program
{
    internal static string WorkDir = "";
    internal static readonly Dictionary<string, object?> Obs = new();
    private static readonly Dictionary<string, (int Pass, int Fail)> Areas = new();
    private static readonly List<string> FailLines = new();
    private static int _failures;

    // ------------------------------------------------------------ context
    internal static string WasmPath { get; private set; } = "";
    internal static string DataDir { get; private set; } = "";
    internal static string? CachePath { get; private set; }
    internal static string PyResultsPath { get; private set; } = "";
    internal static string? AssetsManifest { get; private set; }
    internal static string? AssetPyPath { get; private set; }
    internal static bool RequireOracle { get; private set; }
    private static bool _contextReady;

    internal static void EnsureContext()
    {
        if (_contextReady) return;
        _contextReady = true;
        WasmPath = Env("USDWASM_SUITE_WASM") ?? "../../native/usd_fullapi.wasm";
        WorkDir = Env("USDWASM_SUITE_WORK") ?? "work";
        DataDir = Env("USDWASM_SUITE_DATA") ?? "work/preopen";
        CachePath = Env("USDWASM_SUITE_CACHE") ??
            Path.Combine(WorkDir,
                $"module-{Path.GetFileNameWithoutExtension(WasmPath)}.cwasm");
        PyResultsPath = Env("USDWASM_SUITE_PY_RESULTS") ??
                        Path.Combine(WorkDir, "py-results.json");
        AssetsManifest = Env("USDWASM_SUITE_ASSETS_MANIFEST");
        AssetPyPath = Env("USDWASM_SUITE_ASSET_PY") ??
                      Path.Combine(WorkDir, "asset-py.json");
        if (!File.Exists(AssetPyPath)) AssetPyPath = null;
        RequireOracle = Env("USDWASM_SUITE_REQUIRE_ORACLE") == "1";
        Directory.CreateDirectory(WorkDir);

        // The phase areas address their fixtures CWD-relatively
        // ("fixtures/..."), as they did under the console runner,
        // whose working directory was the Suite directory. The xUnit
        // host's working directory is the build output dir instead,
        // so restore the invariant: the parent of the (absolute)
        // work dir is the Suite directory.
        if (Path.IsPathFullyQualified(WorkDir))
            Directory.SetCurrentDirectory(
                Path.GetFullPath(Path.Combine(WorkDir, "..")));
    }

    private static string? Env(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } v
            ? v : null;

    // ------------------------------------------------- main runtime cycle
    /// <summary>Initialize the shared runtime the differential areas
    /// run against (once; later calls are no-ops while it is up).</summary>
    internal static void EnsureMainRuntime()
    {
        EnsureContext();
        if (UsdRuntime.IsInitialized) return;
        UsdRuntime.Initialize(new UsdOptions
        { WasmPath = WasmPath, DataDirectory = DataDir, ModuleCachePath = CachePath });
        Console.WriteLine($"module load: {UsdRuntime.ModuleLoadMs} ms " +
                          $"(cache used: {UsdRuntime.UsedModuleCache})");
    }

    /// <summary>Shut the runtime down if it is up. The phase areas own
    /// their Initialize cycles and expect the runtime to be down.</summary>
    internal static void ShutdownRuntime()
    {
        if (UsdRuntime.IsInitialized) UsdRuntime.Shutdown();
    }

    /// <summary>Serialize the recorded observations for the oracle
    /// verify phase (consumed by the AuthoredVerify test project).</summary>
    internal static void WriteResults()
    {
        EnsureContext();
        File.WriteAllText(Path.Combine(WorkDir, "cs-results.json"),
            JsonSerializer.Serialize(Obs,
                new JsonSerializerOptions { WriteIndented = true }));
    }

    // ------------------------------------------------------- check record
    internal static int FailureSnapshot => _failures;

    /// <summary>The FAIL lines recorded since the given snapshot (a
    /// FailureSnapshot value), for attributing check failures to the
    /// running xUnit test. FailLines holds exactly one line per
    /// failure, so the snapshot indexes straight into it.</summary>
    internal static string FailuresSince(int snapshot) =>
        string.Join("\n", FailLines.Skip(snapshot));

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
        string line = $"{(cond ? "PASS" : "FAIL")} [{area}] {name}" +
                      (cond || detail == "" ? "" : $" -- {detail}");
        if (!cond) FailLines.Add(line);
        Console.WriteLine(line);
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

    // ------------------------------------------------------ summary print
    internal static long DifferentialLeaves;
    internal static long DifferentialSkipped;

    internal static void PrintSummary()
    {
        Console.WriteLine("---- summary ----");
        foreach (var (area, (pass, fail)) in Areas)
            Console.WriteLine($"{area}: PASS {pass} / FAIL {fail}");
        Console.WriteLine($"total failures: {_failures}");
        Console.WriteLine($"differential leaf comparisons: {DifferentialLeaves}");
        if (DifferentialSkipped > 0)
            Console.WriteLine($"known oracle divergences skipped: {DifferentialSkipped} " +
                "(.mtlx-bearing asset aggregates; pxr wheel has " +
                "no usdMtlx - see MTLX_ORACLE_SKIPS)");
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
