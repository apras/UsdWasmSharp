// NuGet consumer proof tests (tests/NugetConsumer): zero path
// configuration. No WasmPath, no environment variables for module
// discovery: Usd.Initialize() and ImagingRuntime.Initialize() must
// find the brotli modules bundled in the packages
// (runtimes/any/native/*.wasm.br in the app output).
//
// xUnit v3 port of the former console proof program; the checks and
// labels are unchanged. The scene path comes from
// USDWASM_CONSUMER_SCENE (run_consumer_proof.sh sets it; it is an
// input file, not module configuration).
using UsdWasmSharp;
using UsdWasmSharp.Imaging;
using Xunit;

namespace UsdWasmSharp.Tests.Consumer;

public sealed class ConsumerTests
{
    private static string ScenePath =>
        Environment.GetEnvironmentVariable("USDWASM_CONSUMER_SCENE")
            is { Length: > 0 } p
            ? p
            : throw new InvalidOperationException(
                  "USDWASM_CONSUMER_SCENE is not set " +
                  "(run via run_consumer_proof.sh)");

    [Fact]
    public void CorePackage()
    {
        // ---- core package ----
        Usd.Initialize();
        try
        {
            Console.WriteLine(
                $"core ResolvedModulePath: {UsdRuntime.ResolvedModulePath}");
            Assert.True(UsdRuntime.ResolvedModulePath != null &&
                        UsdRuntime.ResolvedModulePath.Contains("brotli-modules"),
                        "core module materialized from the bundled .wasm.br");

            using (var stage = UsdStage.OpenBuffer(
                       File.ReadAllBytes(ScenePath), "usdc"))
            {
                var paths = new List<string>();
                foreach (UsdPrim prim in stage.Traverse())
                {
                    using (prim) paths.Add(prim.GetPath());
                }
                Console.WriteLine($"prims: {string.Join(", ", paths)}");
                Assert.Contains("/World/Cube", paths);

                using var cubePrim = stage.GetPrimAtPath("/World/Cube");
                using var cube = new UsdGeomCube(cubePrim);
                using var sizeAttr = cube.GetSizeAttr();
                Assert.True(sizeAttr.Get(out object? size) &&
                            Convert.ToDouble(size) == 2.0,
                            "UsdGeomCube.GetSizeAttr() == 2");
            }
        }
        finally
        {
            UsdRuntime.Shutdown();
        }
    }

    [Fact]
    public void ImagingPackage()
    {
        // ---- imaging package ----
        ImagingRuntime.Initialize();
        try
        {
            Console.WriteLine(
                $"imaging ResolvedModulePath: {ImagingRuntime.ResolvedModulePath}");
            Assert.True(ImagingRuntime.ResolvedModulePath != null &&
                        ImagingRuntime.ResolvedModulePath.Contains("brotli-modules"),
                        "imaging module materialized from the bundled .wasm.br");
            var scene = ImagingStage.Open(ScenePath).Extract();
            Console.WriteLine($"imaging meshes: {scene.Meshes.Count}");
            Assert.True(scene.Meshes.Count > 0,
                        "imaging extracted at least one mesh");
        }
        finally
        {
            ImagingRuntime.Shutdown();
        }
    }
}
