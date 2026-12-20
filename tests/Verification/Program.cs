// Verification program: written purely against the GENERATED typed
// API (plus UsdStage.OpenBuffer/OpenWasi convenience partials).
// No Wasmtime types, no raw handles, no buffer plumbing.
using System.Diagnostics;
using UsdWasmSharp;

string wasmPath = args.Length > 0 ? args[0] : "usd_fullapi.wasm";
string dataDir = args.Length > 1 ? args[1] : "data";
string? cachePath = args.Length > 2 ? args[2] : null;
bool bench = args.Contains("--bench");

int failures = 0;
void Check(bool cond, string label)
{
    Console.WriteLine($"{(cond ? "PASS" : "FAIL")}: {label}");
    if (!cond) failures++;
}

var swTotal = Stopwatch.StartNew();
UsdRuntime.Initialize(new UsdOptions
    { WasmPath = wasmPath, DataDirectory = dataDir, ModuleCachePath = cachePath });
Console.WriteLine($"module load: {UsdRuntime.ModuleLoadMs} ms " +
                  $"(cache used: {UsdRuntime.UsedModuleCache})");

// ---------------------------------------------------------- read test.usdc
using (var stage = UsdStage.OpenWasi("test.usdc"))
{
    foreach (UsdPrim prim in stage.Traverse())
    {
        using (prim)
            Console.WriteLine($"prim {prim.GetPath()} type={prim.GetTypeName()}");
    }
    using var cubePrim = stage.GetPrimAtPath("/World/Cube");
    using var cube = new UsdGeomCube(cubePrim);
    using var sizeAttr = cube.GetSizeAttr();
    Check(sizeAttr.Get(out object? sizeVal) && Convert.ToDouble(sizeVal) == 2.0,
          "UsdGeomCube.GetSizeAttr() == 2");

    using var spherePrim = stage.GetPrimAtPath("/World/Sphere");
    using var sphere = new UsdGeomSphere(spherePrim);
    using var radiusAttr = sphere.GetRadiusAttr();
    Check(radiusAttr.Get(out object? radiusVal) &&
          Convert.ToDouble(radiusVal) == 1.0,
          "UsdGeomSphere.GetRadiusAttr() == 1");

    // Sdf layer APIs through the generated surface.
    using var rootLayer = stage.GetRootLayer();
    Console.WriteLine($"root layer: {rootLayer.GetIdentifier()}");
    using var pseudoRoot = rootLayer.GetPseudoRoot();
    Check(pseudoRoot.IsValid(), "SdfLayer.GetPseudoRoot() valid");
    using var cubeSpec = rootLayer.GetPrimAtPath("/World/Cube");
    Console.WriteLine($"cube spec: name={cubeSpec.GetName()} " +
                      $"specifier={cubeSpec.GetSpecifier()}");
    Check(cubeSpec.GetName() == "Cube", "SdfPrimSpec.GetName() == Cube");
    var metadata = cubePrim.GetAllMetadata();
    Console.WriteLine($"cube metadata entries: {metadata.Count}");
}

// ------------------------------------------- write path: in-memory stage
using (var stage = UsdStage.CreateInMemory())
{
    using var world = stage.DefinePrim("/World", "Xform");
    using var cube = UsdGeomCube.Define(stage, "/World/Cube");
    using var size = cube.GetSizeAttr();
    Check(size.Set(4.5), "Set size 4.5");
    Check(size.Get(out object? v) && Convert.ToDouble(v) == 4.5,
          "Get size == 4.5");
    Check(size.Get(out object? v2, UsdTimeCode.Default) &&
          Convert.ToDouble(v2) == 4.5, "Get size at Default time == 4.5");

    using var prim = cube.GetPrim();
    using var doubleType = SdfValueTypeName.FromToken("double");
    using var score = prim.CreateAttribute("score", doubleType, false);
    score.Set(3.25);
    Check(score.Get<double>() == 3.25, "custom double attr");

    using var tokenType = SdfValueTypeName.FromToken("token");
    using var label = prim.CreateAttribute("label", tokenType, false);
    label.Set((object)new UsdToken("hello"));
    Check(label.Get<UsdToken>().Value == "hello", "token attr");

    Check(stage.ExportToString(out string usda) && usda.Contains("4.5"),
          "USDA export contains 4.5");
    Console.WriteLine("--- exported USDA (first lines) ---");
    Console.WriteLine(string.Join("\n", usda.Split('\n').Take(12)));
}

// ------------------------------------------------------------- big scene
string bigPath = Path.Combine(dataDir, "big_test.usdc");
if (File.Exists(bigPath))
{
    byte[] bytes = File.ReadAllBytes(bigPath);
    var sw = Stopwatch.StartNew();
    using var stage = UsdStage.OpenBuffer(bytes, "usdc");
    var prims = stage.TraverseAll();
    int cubeCount = 0;
    double sizeSum = 0, scoreSum = 0, pointsXSum = 0;
    int pointCount = 0;
    foreach (UsdPrim prim in prims)
    {
        using (prim)
        {
            if (prim.GetTypeName() == "Cube")
            {
                cubeCount++;
                using var size = prim.GetAttribute("size");
                size.Get(out object? sv);
                sizeSum += Convert.ToDouble(sv);
                using var score = prim.GetAttribute("score");
                score.Get(out object? scv);
                scoreSum += Convert.ToDouble(scv);
            }
            else if (prim.GetTypeName() == "Mesh")
            {
                using var points = prim.GetAttribute("points");
                points.Get(out object? pv);
                var pts = (Vec3f[])pv!;
                pointCount = pts.Length;
                foreach (var p in pts) pointsXSum += p.X;
            }
        }
    }
    sw.Stop();
    Console.WriteLine($"big scene: prims={prims.Count} cubes={cubeCount} " +
                      $"sizeSum={sizeSum} scoreSum={scoreSum} " +
                      $"points={pointCount} pointsXSum={pointsXSum:F3} " +
                      $"in {sw.ElapsedMilliseconds} ms");
    Check(prims.Count == 2002, "big prim count == 2002");
    Check(cubeCount == 2000, "big cube count == 2000");
    Check(Math.Abs(sizeSum - 2900.0) < 1e-6, "big size sum == 2900");
    Check(Math.Abs(scoreSum - 999500.0) < 1e-3, "big score sum == 999500");
    Check(pointCount == 50000, "big points == 50000");
    Check(Math.Abs(pointsXSum - 1249975.0) < 0.01, "big points xsum ~= 1249975");
}

Console.WriteLine($"live handles after dispose-all: {UsdRuntime.LiveHandleCount}");
Check(UsdRuntime.LiveHandleCount == 0, "no leaked handles");


// ------------------------------------------- multi-instance pool
{
    byte[] bigBytes = File.ReadAllBytes(bigPath);
    (int Prims, double SizeSum) PoolJob() => poolRun();
    (int, double) poolRun()
    {
        using var stage = UsdStage.OpenBuffer(bigBytes, "usdc");
        var batch = stage.ReadBatch();
        double sizeSum = 0;
        foreach (var attr in batch.Attributes)
            if (attr.Name == "size" && attr.Value is double d)
                sizeSum += d;
        return (batch.Prims.Count, sizeSum);
    }

    using var pool = UsdRuntimePool.Create(4);
    Console.WriteLine("pool instance startup ms: " +
                      string.Join(",", pool.InstanceStartupMilliseconds));

    // Parallel checksums: 16 independent jobs on 4 instances.
    var results = new (int Prims, double SizeSum)[16];
    Parallel.For(0, results.Length,
                 i => results[i] = pool.Run(PoolJob));
    Check(results.All(r => r.Prims == 2002 &&
                           Math.Abs(r.SizeSum - 2900.0) < 1e-9),
          "pool: 16 parallel big_test checksums identical");

    // RunAsync path.
    var asyncResult = pool.RunAsync(PoolJob).GetAwaiter().GetResult();
    Check(asyncResult.Prims == 2002, "pool: RunAsync checksum");

    // Cross-runtime guard: a stage created in a lease must not be
    // usable outside it (default runtime) or in another lease.
    UsdStage? leaked = null;
    using (var lease = pool.Lease())
    {
        leaked = UsdStage.OpenBuffer(bigBytes, "usdc");
        Check(lease.LiveHandleCount > 0, "pool: lease live handles > 0");
    }
    bool guardThrew = false;
    try { leaked!.ReadBatch(); }
    catch (InvalidOperationException) { guardThrew = true; }
    Check(guardThrew, "pool: cross-runtime handle use throws");
    leaked!.Dispose();  // dispose from foreign context is allowed
    Check(true, "pool: foreign-context Dispose allowed");

    // Default-runtime handle inside a lease is likewise rejected.
    using (var defaultStage = UsdStage.OpenBuffer(bigBytes, "usdc"))
    {
        bool guard2 = false;
        pool.Run(() =>
        {
            try { defaultStage.ReadBatch(); }
            catch (InvalidOperationException) { guard2 = true; }
        });
        Check(guard2, "pool: default handle inside lease throws");
    }

    // Lease exhaustion: TryLease times out, then succeeds after return.
    using var pool1 = UsdRuntimePool.Create(1);
    using (var only = pool1.Lease())
    {
        Check(pool1.TryLease(TimeSpan.FromMilliseconds(50)) == null,
              "pool: TryLease timeout when exhausted");
        // Nested Run on same pool reuses the held instance (no deadlock).
        int nested = pool1.Run(() => 42);
        Check(nested == 42, "pool: nested Run reuses lease");
    }
    using (var again = pool1.TryLease(TimeSpan.FromSeconds(5)))
        Check(again != null, "pool: TryLease after return");

    // Shutdown is refused while pools are alive.
    bool shutdownThrew = false;
    try { UsdRuntime.Shutdown(); }
    catch (InvalidOperationException) { shutdownThrew = true; }
    Check(shutdownThrew, "pool: Shutdown refused while pool alive");
    Check(UsdRuntime.IsInitialized,
          "pool: still initialized after refused Shutdown");
}
Check(UsdRuntime.LiveHandleCount == 0,
      "pool: default runtime handles still 0 after pool tests");

// ------------------------------------------------------------- benchmark
if (bench)
{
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
}

Console.WriteLine($"total: {swTotal.ElapsedMilliseconds} ms, failures={failures}");
UsdRuntime.Shutdown();
return failures == 0 ? 0 : 1;
