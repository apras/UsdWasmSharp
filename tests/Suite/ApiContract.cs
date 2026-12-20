using System.Text;
using UsdWasmSharp;

namespace UsdWasmSharp.Tests;

// API contract checks added by the pre-1.0 fix pass (API-INVENTORY
// items 2 and 6): the trap contract (guest traps surface as
// UsdTrapException, the instance is dead afterwards, shutdown and
// re-initialize still work) and the timecode VtValue codec
// round-trip. Direct assertions only; each phase runs its own
// Initialize/Shutdown cycle after the main runtime is down.
internal static class ApiContract
{
    private static void Init(string wasm, string dataDir, string? cache) =>
        UsdRuntime.Initialize(new UsdOptions
        {
            WasmPath = wasm,
            DataDirectory = dataDir,
            ModuleCachePath = cache,
        });

    // ------------------------------------------------------------ trap contract
    // A USDA layer nested deep enough overflows the guest stack
    // during composition: a genuine WASM trap through the public
    // API (the reserve-cap corruption route was measured to be
    // nondeterministic -- it can surface as a plain UsdException --
    // so it is not used as the trigger here).
    internal static void RunTrapPhase(string wasm, string dataDir, string? cache)
    {
        const string area = "trap-contract";
        void Check(bool cond, string label, string detail = "") =>
            Program.Check(area, label, cond, detail);

        Init(wasm, dataDir, cache);
        try
        {
            const int depth = 30000;
            var sb = new StringBuilder("#usda 1.0\n");
            for (int i = 0; i < depth; i++)
                sb.Append($"def Xform \"N{i}\"\n{{\n");
            for (int i = 0; i < depth; i++)
                sb.Append("}\n");
            byte[] bytes = Encoding.UTF8.GetBytes(sb.ToString());

            Exception? caught = null;
            try
            {
                using var stage = UsdStage.OpenBuffer(bytes, "usda");
                foreach (var p in stage.Traverse()) using (p) { }
            }
            catch (Exception e) { caught = e; }
            Check(caught is UsdTrapException,
                  "guest trap surfaces as UsdTrapException",
                  caught?.GetType().FullName ?? "no exception");
            Check(caught is UsdTrapException te
                      && te.Trap.GetType().FullName == "Wasmtime.TrapException",
                  "original Wasmtime trap kept as inner detail",
                  caught?.ToString() ?? "");

            Exception? after = null;
            try
            {
                using var s2 = UsdStage.CreateInMemory();
            }
            catch (Exception e) { after = e; }
            Check(after is InvalidOperationException,
                  "call after trap fails fast (instance dead)",
                  after?.GetType().FullName ?? "no exception");
        }
        finally
        {
            // Shutdown must proceed on a trapped instance.
            UsdRuntime.Shutdown();
        }

        // Recovery: a fresh Initialize works and the new instance
        // is fully functional.
        Init(wasm, dataDir, cache);
        try
        {
            using var stage = UsdStage.OpenWasi("data/test.usdc");
            int n = 0;
            foreach (var p in stage.Traverse()) { using (p) { n++; } }
            Check(n == 4, "re-initialize after trap works", $"prims={n}");
        }
        finally { UsdRuntime.Shutdown(); }
    }

    // ------------------------------------------------------------ timecode codec
    // Regression pin for the GfTimeCode codec bug: VtValues of USD
    // type "timecode" hold GfTimeCode in C++; the shim keyed its
    // codec on UsdTimeCode, so reads degraded to
    // UsdUnknownValue("GfTimeCode") and writes produced a VtValue
    // whose held type failed the attribute type check (Set=false).
    internal static void RunTimecodePhase(string wasm, string dataDir, string? cache)
    {
        const string area = "timecode";
        void Check(bool cond, string label, string detail = "") =>
            Program.Check(area, label, cond, detail);

        Init(wasm, dataDir, cache);
        try
        {
            const string usda = """
                #usda 1.0
                def Xform "X"
                {
                    custom timecode tc = 3.5
                    custom timecode[] tca = [1, 2.5]
                }
                """;
            using var stage = UsdStage.OpenBuffer(
                Encoding.UTF8.GetBytes(usda), "usda");
            var prim = stage.GetPrimAtPath("/X");

            var tc = prim.GetAttribute("tc");
            bool ok = tc.Get(out object? v);
            Check(ok && v is UsdTimeCode { Value: 3.5 },
                  "timecode read returns UsdTimeCode (not UsdUnknownValue)",
                  v?.ToString() ?? "null");

            var tca = prim.GetAttribute("tca");
            bool okA = tca.Get(out object? va);
            Check(okA && va is UsdTimeCode[] arr && arr.Length == 2
                      && arr[0].Value == 1 && arr[1].Value == 2.5,
                  "timecode[] read returns UsdTimeCode[]",
                  va?.ToString() ?? "null");

            Check(tc.Set(new UsdTimeCode(9.25)),
                  "timecode Set(UsdTimeCode) returns true");
            tc.Get(out object? v2);
            Check(v2 is UsdTimeCode { Value: 9.25 },
                  "timecode scalar round-trips", v2?.ToString() ?? "null");

            Check(tca.Set(new[] { new UsdTimeCode(7), new UsdTimeCode(8) }),
                  "timecode[] Set(UsdTimeCode[]) returns true");
            tca.Get(out object? va2);
            Check(va2 is UsdTimeCode[] arr2 && arr2.Length == 2
                      && arr2[0].Value == 7 && arr2[1].Value == 8,
                  "timecode array round-trips", va2?.ToString() ?? "null");

            bool expOk = stage.ExportToString(out string exported);
            Check(expOk && exported.Contains("9.25"),
                  "exported USDA carries the written timecode",
                  exported.Length > 200 ? exported[..200] : exported);
        }
        finally { UsdRuntime.Shutdown(); }
    }
}
