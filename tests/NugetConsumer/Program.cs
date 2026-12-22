// NuGet consumer proof (tests/NugetConsumer): zero path configuration.
// No WasmPath, no environment variables: Usd.Initialize() and
// ImagingRuntime.Initialize() must find the brotli modules bundled
// in the packages (runtimes/any/native/*.wasm.br in the app output).
using UsdWasmSharp;
using UsdWasmSharp.Imaging;

int failures = 0;
void Check(bool cond, string label)
{
    Console.WriteLine($"{(cond ? "PASS" : "FAIL")}: {label}");
    if (!cond) failures++;
}

string scenePath = args[0];

// ---- core package ----
Usd.Initialize();
Console.WriteLine($"core ResolvedModulePath: {UsdRuntime.ResolvedModulePath}");
Check(UsdRuntime.ResolvedModulePath != null &&
      UsdRuntime.ResolvedModulePath.Contains("brotli-modules"),
      "core module materialized from the bundled .wasm.br");

using (var stage = UsdStage.OpenBuffer(File.ReadAllBytes(scenePath), "usdc"))
{
    var paths = new List<string>();
    foreach (UsdPrim prim in stage.Traverse())
    {
        using (prim) paths.Add(prim.GetPath());
    }
    Console.WriteLine($"prims: {string.Join(", ", paths)}");
    Check(paths.Contains("/World/Cube"), "scene contains /World/Cube");

    using var cubePrim = stage.GetPrimAtPath("/World/Cube");
    using var cube = new UsdGeomCube(cubePrim);
    using var sizeAttr = cube.GetSizeAttr();
    Check(sizeAttr.Get(out object? size) && Convert.ToDouble(size) == 2.0,
          "UsdGeomCube.GetSizeAttr() == 2");
}
UsdRuntime.Shutdown();

// ---- imaging package ----
ImagingRuntime.Initialize();
Console.WriteLine($"imaging ResolvedModulePath: {ImagingRuntime.ResolvedModulePath}");
Check(ImagingRuntime.ResolvedModulePath != null &&
      ImagingRuntime.ResolvedModulePath.Contains("brotli-modules"),
      "imaging module materialized from the bundled .wasm.br");
var scene = ImagingStage.Open(scenePath).Extract();
Console.WriteLine($"imaging meshes: {scene.Meshes.Count}");
Check(scene.Meshes.Count > 0, "imaging extracted at least one mesh");
ImagingRuntime.Shutdown();

Console.WriteLine(failures == 0 ? "CONSUMER PROOF PASSED" : $"CONSUMER PROOF FAILED ({failures})");
return failures == 0 ? 0 : 1;
