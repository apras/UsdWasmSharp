// Opt-in stage-cache performance check (NOT part of run_tests.sh):
// re-measures the HOT-AND-CACHE-SPIKE repeated-open numbers on the
// production module with real scenes.
//
// Usage:
//   dotnet run -c Release --project tests/StageCachePerf -- \
//     <wasm> <dataDir> <relativeFile> [repeats]
//
// Examples (asset cache + Moana coral tree on the dev machine):
//   ... ~/.cache/usdwasmsharp-test-assets/assets/usd-museum museum.usda
//   ... ~/usd-wasm-threads2/moana/tree-coral elements/isCoral/element.usda
//
// Prints: fresh-open median, first cached open, cached-repeat
// median/max, prim counts (must match across all opens).
using System.Diagnostics;
using UsdWasmSharp;

string wasm = args[0];
string dataDir = args[1];
string rel = args[2];
int repeats = args.Length > 3 ? int.Parse(args[3]) : 10;
string guest = "/data/" + rel.Replace('\\', '/');

UsdRuntime.Initialize(new UsdOptions
    { WasmPath = wasm, DataDirectory = dataDir });
try
{
    int Count(UsdStage s)
    {
        int n = 0;
        foreach (var p in s.Traverse()) { using (p) n++; }
        return n;
    }

    var fresh = new List<double>();
    int expect = -1;
    for (int i = 0; i < 3; i++)
    {
        var sw = Stopwatch.StartNew();
        using var s = UsdStage.Open(guest);
        int n = Count(s);
        sw.Stop();
        if (expect < 0) expect = n;
        if (n != expect) throw new Exception($"fresh count drift {n} != {expect}");
        fresh.Add(sw.Elapsed.TotalMilliseconds);
    }

    using var cache = new UsdStageCache();
    var swFirst = Stopwatch.StartNew();
    using (var s0 = cache.Open(guest))
    {
        int n = Count(s0);
        swFirst.Stop();
        if (n != expect) throw new Exception($"cached-first count {n} != {expect}");
    }
    var reps = new List<double>();
    for (int i = 0; i < repeats; i++)
    {
        var sw = Stopwatch.StartNew();
        using var s = cache.Open(guest);
        int n = Count(s);
        sw.Stop();
        if (n != expect) throw new Exception($"repeat count drift {n} != {expect}");
        reps.Add(sw.Elapsed.TotalMilliseconds);
    }
    fresh.Sort(); reps.Sort();
    Console.WriteLine($"file={rel} prims={expect} cacheSize={(long)cache.Size()}");
    Console.WriteLine($"fresh open+traverse median: {fresh[fresh.Count / 2]:F1} ms");
    Console.WriteLine($"first cached open+traverse: {swFirst.Elapsed.TotalMilliseconds:F1} ms");
    Console.WriteLine($"cached repeat median: {reps[reps.Count / 2]:F2} ms  max: {reps[^1]:F2} ms");
    Console.WriteLine($"speedup vs fresh median: {fresh[fresh.Count / 2] / reps[reps.Count / 2]:F1}x");
}
finally
{
    UsdRuntime.Shutdown();
}
