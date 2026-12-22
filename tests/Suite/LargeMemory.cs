// Large-memory (Route A) tests: the module is linked with
// -sMAXIMUM_MEMORY=4294967296, raising the linear-memory ceiling
// from the wasm32 default of 2 GiB to the full 4 GiB, and the C#
// runtime zero-extends guest addresses (UsdRuntime.MemSpan) so
// addresses at or above 2 GiB work host-side.
//
// This phase stages its own data directory whose TOTAL size is
// ~2.5 GiB — a small scene plus five 500 MiB ballast files that
// nothing references. Under the old 2 GiB ceiling, Initialize's
// full mirror of that tree trapped in usd_init (bad_alloc while
// mirroring); the scene itself is tiny, so a successful open +
// traversal proves the raised ceiling end to end. The ballast
// files are created sparse (SetLength only): the host side stays
// small on disk, while the guest mirror still has to hold every
// byte, which is exactly the resource being tested.
//
// Peak host RSS for this phase is ~3.7 GiB (2.5 GiB mirrored plus
// the stage working set and the Wasmtime/.NET host share), so it
// wants a machine with several GiB free; it runs its own
// Initialize/Shutdown cycle like the other staged phases.
using UsdWasmSharp;

namespace UsdWasmSharp.Tests;

internal static class LargeMemory
{
    private const long BallastBytes = 500L * 1024 * 1024;
    private const int BallastFiles = 5;

    private const string Scene = """
        #usda 1.0
        (
            defaultPrim = "World"
        )

        def Xform "World"
        {
            def Cube "A"
            {
            }

            def Cube "B"
            {
            }

            def Sphere "C"
            {
            }
        }
        """;

    internal static void RunPhase(string wasm, string? cache)
    {
        const string area = "large-memory";
        string dataDir = Path.Combine(Program.WorkDir, "large-memory");
        if (Directory.Exists(dataDir))
            Directory.Delete(dataDir, true);
        Directory.CreateDirectory(dataDir);
        try
        {
            File.WriteAllText(Path.Combine(dataDir, "scene.usda"), Scene);
            for (int i = 0; i < BallastFiles; i++)
            {
                string p = Path.Combine(dataDir, $"ballast{i}.bin");
                using var fs = new FileStream(
                    p, FileMode.Create, FileAccess.Write);
                fs.SetLength(BallastBytes);  // sparse: zeros, no writes
            }
            long total = new DirectoryInfo(dataDir)
                .EnumerateFiles().Sum(f => f.Length);
            Program.Check(area, "staged tree totals over 2 GiB",
                          total > 2L * 1024 * 1024 * 1024,
                          $"total={total}");

            UsdRuntime.Initialize(new UsdOptions
            {
                WasmPath = wasm,
                DataDirectory = dataDir,
                ModuleCachePath = cache,
            });
            try
            {
                void Check(bool cond, string label, string detail = "") =>
                    Program.Check(area, label, cond, detail);

                // Reaching here at all is the headline result: with
                // a 2 GiB ceiling the Initialize above traps while
                // mirroring the ~2.5 GiB tree.
                using var stage = UsdStage.Open("/data/scene.usda");
                int prims = 0, cubes = 0;
                foreach (var prim in stage.Traverse())
                {
                    using (prim)
                    {
                        prims++;
                        if (prim.GetTypeName() == "Cube") cubes++;
                    }
                }
                Check(prims == 4,
                      "scene opens and traverses past a 2 GiB mirror",
                      $"prims={prims}");
                Check(cubes == 2, "typed prims resolve", $"cubes={cubes}");
            }
            finally { UsdRuntime.Shutdown(); }
        }
        finally
        {
            if (Directory.Exists(dataDir))
                Directory.Delete(dataDir, true);
        }
    }
}
