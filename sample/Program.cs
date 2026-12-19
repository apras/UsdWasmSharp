// Minimal sample: typed C# over OpenUSD running in WebAssembly.
// The module (usd_fullapi.wasm) is copied next to this program by
// Sample.csproj when present in ../native/; Usd.Initialize() finds it
// automatically and caches the compiled module per user.
using UsdWasmSharp;

string scenePath = args.Length > 0
    ? args[0]
    : Path.Combine(AppContext.BaseDirectory, "data", "test.usdc");

Usd.Initialize();
Console.WriteLine(
    $"module: {UsdRuntime.ResolvedModulePath} " +
    $"(load {UsdRuntime.ModuleLoadMs} ms, cache used: {UsdRuntime.UsedModuleCache})");

using var stage = UsdStage.OpenBuffer(File.ReadAllBytes(scenePath), "usdc");
foreach (UsdPrim prim in stage.Traverse())
{
    using (prim)
        Console.WriteLine($"prim {prim.GetPath()} type={prim.GetTypeName()}");
}

using var cubePrim = stage.GetPrimAtPath("/World/Cube");
using var cube = new UsdGeomCube(cubePrim);
using var sizeAttr = cube.GetSizeAttr();
if (sizeAttr.Get(out object? size))
    Console.WriteLine($"Cube size = {size}");

UsdRuntime.Shutdown();
