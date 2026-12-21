// MaterialX tests: the core module ships with MaterialX support
// (usdMtlx file format + the full embedded standard library), so
// .mtlx documents open directly, and users can add their own
// MaterialX libraries (custom nodedefs) from outside the module.
//
// Fixtures: fixtures/materialx/
//   userlib/chikuwa_lib.mtlx   custom library: nodedef
//                              ND_chikuwa_tintmix (+ nodegraph impl)
//   docs/test-custom.mtlx      document using a Tint1 node of the
//                              custom type, WITHOUT the library
//   docs/ref-custom.usda       USDA referencing test-custom.mtlx
//   include/test-include.mtlx  same document, but the library is
//                              pulled in with xi:include (a copy of
//                              the library sits next to it)
//   include/chikuwa_lib.mtlx   the xi:include target
//   ref/materials.mtlx         stdlib-only MaterialX document
//   ref/scene.usda             USDA referencing materials.mtlx
//   emptylib/                  directory with no .mtlx files
// run_tests.sh copies fixtures/ into the WASI preopen, so the
// library directory is at guest /data/fixtures/materialx/userlib.
//
// The observable success signal is the translated Tint1 Shader
// prim's info:id: with the library visible it is
// ND_chikuwa_tintmix; without it the prim is still created but
// carries no id (the reader warns "Unable to find the nodedef"
// and the node's output never binds — the material silently
// degrades). Both outcomes are asserted below. Expectations were
// recorded against the MaterialX-enabled module in the project
// verification workspace (MATERIALX-USER-LIBRARY.md).
using UsdWasmSharp;

namespace UsdWasmSharp.Tests;

internal static class MaterialX
{
    private const string UserLibRel = "fixtures/materialx/userlib";
    private const string EmptyLibRel = "fixtures/materialx/emptylib";
    private const string CustomDoc =
        "fixtures/materialx/docs/test-custom.mtlx";
    private const string CustomRef =
        "fixtures/materialx/docs/ref-custom.usda";
    private const string IncludeDoc =
        "fixtures/materialx/include/test-include.mtlx";
    private const string RefScene =
        "fixtures/materialx/ref/scene.usda";
    private const string CustomId = "ND_chikuwa_tintmix";

    // ---------------------------------------------------------------
    // Option plumbing: invalid MaterialXLibraryPaths entries are
    // rejected by Initialize before the module is even loaded, so
    // these checks share one area and never initialize successfully.
    // ---------------------------------------------------------------
    internal static void RunOptionsPhase(string wasm, string dataDir)
    {
        const string area = "materialx-options";
        void Check(bool cond, string label, string detail = "") =>
            Program.Check(area, label, cond, detail);

        Program.CheckThrows<InvalidOperationException>(area,
            "MaterialXLibraryPaths without DataDirectory throws",
            () => UsdRuntime.Initialize(new UsdOptions
            {
                WasmPath = wasm,
                MaterialXLibraryPaths = new[] { UserLibRel },
            }));
        Program.CheckThrows<DirectoryNotFoundException>(area,
            "missing library directory throws",
            () => UsdRuntime.Initialize(new UsdOptions
            {
                WasmPath = wasm,
                DataDirectory = dataDir,
                MaterialXLibraryPaths =
                    new[] { "fixtures/materialx/no-such-dir" },
            }));
        Program.CheckThrows<FileNotFoundException>(area,
            "library directory without .mtlx files throws",
            () => UsdRuntime.Initialize(new UsdOptions
            {
                WasmPath = wasm,
                DataDirectory = dataDir,
                MaterialXLibraryPaths = new[] { EmptyLibRel },
            }));
        Program.CheckThrows<ArgumentException>(area,
            "empty library path entry throws",
            () => UsdRuntime.Initialize(new UsdOptions
            {
                WasmPath = wasm,
                DataDirectory = dataDir,
                MaterialXLibraryPaths = new[] { "" },
            }));
        Check(!UsdRuntime.IsInitialized,
              "runtime stays uninitialized after rejected options");
    }

    // ---------------------------------------------------------------
    // Baseline: no library registered — the custom node degrades.
    // ---------------------------------------------------------------
    internal static void RunBaselinePhase(string wasm, string dataDir,
                                          string? cache)
    {
        WithRuntime("materialx-baseline", wasm, dataDir, cache, null,
            area =>
            {
                using var stage = UsdStage.OpenWasi(CustomDoc);
                string? id = FindShaderId(stage, "Tint1", out bool found);
                Program.Check(area, "Tint1 shader prim is created",
                              found);
                Program.Check(area,
                    "custom node has no id without the library " +
                    "(degrades like native)",
                    string.IsNullOrEmpty(id), $"id={id}");
            });
    }

    // ---------------------------------------------------------------
    // Typed option: MaterialXLibraryPaths makes the library
    // visible, for a direct .mtlx open and through a USDA
    // reference into the .mtlx.
    // ---------------------------------------------------------------
    internal static void RunUserLibPhase(string wasm, string dataDir,
                                         string? cache)
    {
        WithRuntime("materialx-userlib", wasm, dataDir, cache,
            options => options.MaterialXLibraryPaths =
                new[] { UserLibRel },
            area =>
            {
                using (var stage = UsdStage.OpenWasi(CustomDoc))
                {
                    string? id = FindShaderId(stage, "Tint1",
                                              out bool found);
                    Program.Check(area, "Tint1 shader prim is created",
                                  found);
                    Program.Check(area,
                        "custom node resolves via " +
                        "MaterialXLibraryPaths",
                        id == CustomId, $"id={id}");
                }
                using (var stage = UsdStage.OpenWasi(CustomRef))
                {
                    string? id = FindShaderId(stage, "Tint1",
                                              out bool found);
                    Program.Check(area,
                        "Tint1 shader prim is created through the " +
                        "USDA reference", found);
                    Program.Check(area,
                        "custom node resolves through the USDA " +
                        "reference", id == CustomId, $"id={id}");
                }
            });
    }

    // ---------------------------------------------------------------
    // Raw route: the upstream environment variable set directly
    // through EnvironmentVariables (guest paths), no typed option.
    // ---------------------------------------------------------------
    internal static void RunEnvRawPhase(string wasm, string dataDir,
                                        string? cache)
    {
        WithRuntime("materialx-env-raw", wasm, dataDir, cache,
            options => options.EnvironmentVariables =
                new Dictionary<string, string>
                {
                    ["PXR_MTLX_PLUGIN_SEARCH_PATHS"] =
                        "/data/" + UserLibRel,
                },
            area =>
            {
                using var stage = UsdStage.OpenWasi(CustomDoc);
                string? id = FindShaderId(stage, "Tint1", out bool found);
                Program.Check(area, "Tint1 shader prim is created",
                              found);
                Program.Check(area,
                    "custom node resolves via raw " +
                    "PXR_MTLX_PLUGIN_SEARCH_PATHS",
                    id == CustomId, $"id={id}");
            });
    }

    // ---------------------------------------------------------------
    // Merge precedence: MaterialXLibraryPaths and a raw
    // PXR_MTLX_PLUGIN_SEARCH_PATHS are merged (option first), so
    // a raw value pointing at an empty directory does NOT shadow
    // the typed option's libraries.
    // ---------------------------------------------------------------
    internal static void RunMergePhase(string wasm, string dataDir,
                                       string? cache)
    {
        WithRuntime("materialx-merge", wasm, dataDir, cache,
            options =>
            {
                options.MaterialXLibraryPaths = new[] { UserLibRel };
                options.EnvironmentVariables =
                    new Dictionary<string, string>
                    {
                        ["PXR_MTLX_PLUGIN_SEARCH_PATHS"] =
                            "/data/" + EmptyLibRel,
                    };
            },
            area =>
            {
                using var stage = UsdStage.OpenWasi(CustomDoc);
                string? id = FindShaderId(stage, "Tint1", out bool found);
                Program.Check(area, "Tint1 shader prim is created",
                              found);
                Program.Check(area,
                    "typed option still resolves when the raw env " +
                    "var names an empty directory (merged, not " +
                    "shadowed)", id == CustomId, $"id={id}");
            });
    }

    // ---------------------------------------------------------------
    // xi:include: a library bundled with the document itself
    // needs no option and no environment variable.
    // ---------------------------------------------------------------
    internal static void RunIncludePhase(string wasm, string dataDir,
                                         string? cache)
    {
        WithRuntime("materialx-include", wasm, dataDir, cache, null,
            area =>
            {
                using var stage = UsdStage.OpenWasi(IncludeDoc);
                string? id = FindShaderId(stage, "Tint1", out bool found);
                Program.Check(area, "Tint1 shader prim is created",
                              found);
                Program.Check(area,
                    "custom node resolves via xi:include",
                    id == CustomId, $"id={id}");
            });
    }

    // ---------------------------------------------------------------
    // A USDA referencing a .mtlx layer resolves (with a module
    // lacking usdMtlx this open fails with "Cannot determine
    // file format").
    // ---------------------------------------------------------------
    internal static void RunReferencePhase(string wasm, string dataDir,
                                           string? cache)
    {
        WithRuntime("materialx-reference", wasm, dataDir, cache, null,
            area =>
            {
                using var stage = UsdStage.OpenWasi(RefScene);
                using var prim = stage.GetPrimAtPath("/RefMaterial");
                Program.Check(area, "referenced .mtlx prim resolves",
                              prim.IsValid());
                Program.Check(area,
                    "referenced prim has type Material",
                    prim.GetTypeName() == "Material",
                    prim.GetTypeName());
            });
    }

    // ---------------------------------------------------------------
    private static void WithRuntime(string area, string wasm,
        string dataDir, string? cache, Action<UsdOptions>? configure,
        Action<string> body)
    {
        var options = new UsdOptions
        {
            WasmPath = wasm,
            DataDirectory = dataDir,
            ModuleCachePath = cache,
        };
        configure?.Invoke(options);
        UsdRuntime.Initialize(options);
        try
        {
            body(area);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            int live = UsdRuntime.LiveHandleCount;
            Program.Check(area, "no leaked handles", live == 0,
                          $"live={live}");
        }
        finally
        {
            UsdRuntime.Shutdown();
        }
    }

    /// <summary>The info:id of the Shader prim named
    /// <paramref name="primName"/> ("" when the prim carries no
    /// id, null when no such prim exists — see
    /// <paramref name="found"/>).</summary>
    private static string? FindShaderId(UsdStage stage, string primName,
                                        out bool found)
    {
        found = false;
        foreach (UsdPrim prim in stage.TraverseAll())
        {
            using (prim)
            {
                if (prim.GetTypeName() != "Shader") continue;
                string path = Str(prim.GetPath());
                if (!path.EndsWith("/" + primName,
                                   StringComparison.Ordinal))
                    continue;
                found = true;
                try
                {
                    var shader = new UsdShadeShader(prim);
                    using var idAttr = shader.GetIdAttr();
                    return Str(idAttr.Get<UsdToken>());
                }
                catch (Exception)
                {
                    return "";
                }
            }
        }
        return null;
    }

    private static string Str(object? v) =>
        v is UsdToken t ? t.Value : (v?.ToString() ?? "");
}
