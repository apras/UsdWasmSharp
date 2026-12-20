// Custom-schema (codeless plugin) tests: hand-authored schema
// definitions (plugInfo.json + resources/generatedSchema.usda, the
// artifacts usdGenSchema emits) must resolve through the generated
// C# API once the plugin directory is registered via
// UsdOptions.PluginPaths, and must stay unresolvable without it.
//
// Fixtures: fixtures/custom-schema/plugins/MySchemas/
//   MyWidget     concrete typed prim (TfType MyLibWidget):
//                size: double = 2.5, mode: uniform token = "standard"
//   MyTaggingAPI single-apply API schema (TfType MyLibTaggingAPI):
//                tag: uniform token = "untagged", tagWeight: double = 0.5
// run_tests.sh copies fixtures/ into the WASI preopen, so the plugin
// directory is at guest /data/fixtures/custom-schema/plugins/MySchemas.
//
// Expectations are the recorded native ground truth (Python pxr,
// usd-core 26.11, oracle_custom_schema.py in the verification
// workspace): with PXR_PLUGINPATH_NAME pointed at the plugin
// directory, pxr passes 33/33 checks (registry resolution, fallback
// values, ApplyAPI, USDA/USDC round-trips); without it, 17/17
// negative-control checks (type names still author/save/reload, but
// no prim definitions, no fallbacks, ApplyAPI fails). The two phases
// below assert the same outcomes through UsdWasmSharp, including the
// exported USDA text matching the native export.
using UsdWasmSharp;

namespace UsdWasmSharp.Tests;

internal static class CustomSchema
{
    private const string PluginRel =
        "fixtures/custom-schema/plugins/MySchemas";
    private const string OutUsda = "work/cs-custom-schema.usda";
    private const string OutUsdc = "work/cs-custom-schema.usdc";

    /// <summary>Run one phase in its own Initialize/Shutdown cycle:
    /// expectRegistered=false initializes without PluginPaths (the
    /// plugin files sit in the data directory but are not
    /// registered); true passes PluginPaths and expects full schema
    /// resolution.</summary>
    internal static void RunPhase(string wasm, string dataDir,
                                  string? cache, bool expectRegistered)
    {
        string area = expectRegistered
            ? "custom-schema" : "custom-schema-unregistered";
        if (expectRegistered)
        {
            Usd.Initialize(new UsdOptions
            {
                WasmPath = wasm,
                DataDirectory = dataDir,
                ModuleCachePath = cache,
                PluginPaths = new[] { PluginRel },
            });
        }
        else
        {
            UsdRuntime.Initialize(new UsdOptions
            { WasmPath = wasm, DataDirectory = dataDir, ModuleCachePath = cache });
        }
        try
        {
            RunChecks(area, dataDir, expectRegistered);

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

    private static void RunChecks(string area, string dataDir,
                                  bool expectReg)
    {
        void Check(bool cond, string label, string detail = "") =>
            Program.Check(area, label, cond, detail);

        // ------------------------------------------------ registry
        Check(UsdSchemaRegistry.IsConcrete("MyWidget") == expectReg,
              $"IsConcrete(\"MyWidget\") == {expectReg}");
        Check(UsdSchemaRegistry.IsAppliedAPISchema("MyTaggingAPI")
                  == expectReg,
              $"IsAppliedAPISchema(\"MyTaggingAPI\") == {expectReg}");
        var kind = UsdSchemaRegistry.GetSchemaKind("MyWidget");
        Check((kind != UsdSchemaKind.Invalid) == expectReg,
              "GetSchemaKind(\"MyWidget\") non-Invalid iff registered",
              $"raw={kind}");
        if (expectReg)
            Check(kind == UsdSchemaKind.ConcreteTyped,
                  "GetSchemaKind(\"MyWidget\") == ConcreteTyped " +
                  "(matches native)", $"raw={kind}");

        // ------------------------------------------------ authoring
        using (var stage = UsdStage.CreateInMemory())
        {
            using var prim = stage.DefinePrim("/Widget", "MyWidget");
            Check(prim.IsValid(), "DefinePrim(\"/Widget\", \"MyWidget\")");
            Check(prim.GetTypeName() == "MyWidget",
                  "prim.GetTypeName() == \"MyWidget\"",
                  prim.GetTypeName());

            var props = prim.GetPropertyNames();
            Check(props.Contains("size") == expectReg
                      && props.Contains("mode") == expectReg,
                  "schema properties (size, mode) present iff " +
                  "registered",
                  $"[{string.Join(", ", props)}]");

            using var size = prim.GetAttribute("size");
            if (expectReg)
            {
                Check(size.IsValid(),
                      "GetAttribute(\"size\") valid via prim definition");
                Check(size.Get(out object? fb) && fb is double d
                          && d == 2.5,
                      "size fallback resolves == 2.5");
                using var mode = prim.GetAttribute("mode");
                Check(mode.Get(out object? mv) && mv is UsdToken mt
                          && mt.Value == "standard",
                      "mode fallback resolves == \"standard\"");
                size.Set(4.25);
                Check(size.Get(out object? sv) && sv is double sd
                          && sd == 4.25,
                      "size after Set == 4.25");
            }
            else
            {
                Check(!size.IsValid(),
                      "unregistered: GetAttribute(\"size\") invalid " +
                      "(no prim definition)");
                using var doubleType =
                    SdfValueTypeName.FromToken("double");
                using var created =
                    prim.CreateAttribute("size", doubleType, false);
                Check(created.IsValid(),
                      "unregistered: CreateAttribute(\"size\") works");
                Check(!created.Get(out object? _),
                      "unregistered: no fallback before authoring");
                created.Set(4.25);
                Check(created.Get(out object? cv) && cv is double cd
                          && cd == 4.25,
                      "unregistered: authored size round-trips == 4.25");
            }

            bool applied = prim.ApplyAPI("MyTaggingAPI");
            Check(applied == expectReg,
                  $"ApplyAPI(\"MyTaggingAPI\") == {expectReg}");
            if (expectReg)
            {
                Check(prim.HasAPI("MyTaggingAPI"),
                      "HasAPI(\"MyTaggingAPI\") after apply");
                using var tag = prim.GetAttribute("tag");
                Check(tag.IsValid(),
                      "GetAttribute(\"tag\") valid via API definition");
                Check(tag.Get(out object? tv) && tv is UsdToken tt
                          && tt.Value == "untagged",
                      "tag fallback resolves == \"untagged\"");
                tag.Set((object)new UsdToken("hero"));
                Check(tag.Get(out object? tv2) && tv2 is UsdToken tt2
                          && tt2.Value == "hero",
                      "tag after Set == \"hero\"");
                var propsAfter = prim.GetPropertyNames();
                Check(propsAfter.Contains("tag")
                          && propsAfter.Contains("tagWeight"),
                      "API properties (tag, tagWeight) present after " +
                      "apply",
                      $"[{string.Join(", ", propsAfter)}]");
            }

            Check(stage.Export("/data/" + OutUsda),
                  "stage.Export USDA");
            using var rootLayer = stage.GetRootLayer();
            Check(rootLayer.Export("/data/" + OutUsdc),
                  "rootLayer.Export USDC");
        }
        int synced = UsdRuntime.SyncDataDir();
        Check(synced >= 1, "SyncDataDir wrote the exports",
              $"synced={synced}");

        if (expectReg)
        {
            // The written-back USDA must match the native pxr export
            // of the same operations (recorded ground truth).
            string usdaPath = Path.Combine(dataDir, OutUsda);
            string text = File.ReadAllText(usdaPath);
            Check(text.Contains("def MyWidget \"Widget\""),
                  "exported USDA: def MyWidget \"Widget\"");
            Check(text.Contains("apiSchemas = [\"MyTaggingAPI\"]"),
                  "exported USDA: apiSchemas = [\"MyTaggingAPI\"]");
            Check(text.Contains("double size = 4.25"),
                  "exported USDA: double size = 4.25");
            Check(text.Contains("uniform token tag = \"hero\""),
                  "exported USDA: uniform token tag = \"hero\"");
        }

        // ------------------------------------------------ reload
        foreach (string file in new[] { OutUsda, OutUsdc })
        {
            using var stage = UsdStage.OpenWasi(file);
            using var prim = stage.GetPrimAtPath("/Widget");
            Check(prim.IsValid() && prim.GetTypeName() == "MyWidget",
                  $"reload {file}: type name intact");
            using var size = prim.GetAttribute("size");
            Check(size.Get(out object? v) && v is double dv
                      && dv == 4.25,
                  $"reload {file}: size == 4.25");
            if (expectReg)
            {
                using var tag = prim.GetAttribute("tag");
                Check(tag.Get(out object? v2) && v2 is UsdToken t2
                          && t2.Value == "hero",
                      $"reload {file}: tag == \"hero\"");
                using var mode = prim.GetAttribute("mode");
                Check(mode.Get(out object? v3) && v3 is UsdToken t3
                          && t3.Value == "standard",
                      $"reload {file}: mode fallback still resolves");
            }
        }
    }
}
