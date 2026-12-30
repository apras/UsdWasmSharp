// Verification benchmark: the --bench mode of the former console
// verification program, split out when the checks moved to xUnit
// (tests/Verification). Measurement only — no pass/fail checks.
// Usage: Verification.Bench <module.wasm> <dataDir> [cachePath]
using System.Diagnostics;
using UsdWasmSharp;

string wasmPath = args.Length > 0 ? args[0] : "usd_fullapi.wasm";
string dataDir = args.Length > 1 ? args[1] : "data";
string? cachePath = args.Length > 2 ? args[2] : null;
string bigPath = Path.Combine(dataDir, "big_test.usdc");

UsdRuntime.Initialize(new UsdOptions
    { WasmPath = wasmPath, DataDirectory = dataDir, ModuleCachePath = cachePath });
Console.WriteLine($"module load: {UsdRuntime.ModuleLoadMs} ms " +
                  $"(cache used: {UsdRuntime.UsedModuleCache})");

using var stage = UsdStage.OpenWasi("test.usdc");
using var cubePrim = stage.GetPrimAtPath("/World/Cube");
using var size = cubePrim.GetAttribute("size");
// warmup
for (int i = 0; i < 1000; i++) size.Get(out _);
const int N = 20000;
var sw = Stopwatch.StartNew();
double acc = 0;
for (int i = 0; i < N; i++)
{
    size.Get(out object? v);
    acc += Convert.ToDouble(v);
}
sw.Stop();
Console.WriteLine($"bench micro Get: {sw.Elapsed.TotalNanoseconds / N:F0} ns/call " +
                  $"(acc={acc})");

byte[] bytes = File.ReadAllBytes(bigPath);
using var big = UsdStage.OpenBuffer(bytes, "usdc");
sw.Restart();
var prims = big.TraverseAll();
double sum = 0;
foreach (UsdPrim prim in prims)
{
    using (prim)
    {
        foreach (UsdAttribute attr in prim.GetAttributes())
        {
            using (attr)
            {
                attr.Get(out object? v);
                if (v is double d) sum += d;
            }
        }
    }
}
sw.Stop();
Console.WriteLine($"bench bulk traverse+all-attr-Get: {sw.ElapsedMilliseconds} ms " +
                  $"(prims={prims.Count}, sum={sum})");

UsdRuntime.Shutdown();
return 0;
