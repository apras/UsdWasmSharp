// Stage cache tests: cache-bound opens on UsdStageCache (the
// generated cache class plus the hand-written Open / OpenWasi /
// OpenBuffer overloads that bind it in the shim -- UsdStageCacheContext
// is not generatable, so without the overloads a generated cache
// could never be populated by an open).
//
// Fixtures: fixtures/stage-cache/
//   scene.usda         /World { Cube(size=2), Sphere, Group/InnerCube }
//   payload_root.usda  /PayloadRoot { Thing (payload), Ball }
//   sub/payload.usda   /Payload { PayloadCube }
//   big.usda           generated at staging time (3,000 cubes)
//
// The phase Initialize mirrors only payload_root.usda,
// sub/payload.usda and big.usda (InitialMirrorFiles): scene.usda is
// deliberately left out, so its OpenWasi goes through the raw-WASI
// fallback (read bytes -> content-addressed /tmp copy), while the
// payload tree resolves against the /data mirror.
//
// Behaviors pinned here (first measured in HOT-AND-CACHE-SPIKE
// against museum / Moana coral on the production module):
//  - a repeat open of the same request returns the SAME stage: the
//    cache does not grow and Contains accepts every wrapper. The
//    distinguisher against a merely layer-sharing fresh stage is
//    stage-level load state: a LoadAll re-open of a stage first
//    opened LoadNone still composes no payload, because the load
//    set is not part of cache matching (USD semantics);
//  - edits through one wrapper are visible through another;
//  - Erase / Clear drop the cache's entries without invalidating
//    stages already handed out;
//  - disposing a handed-out wrapper does not poison the cache: the
//    next open hands out a fresh wrapper for the same stage;
//  - caches are per-runtime-instance: pool leases cannot share one,
//    and using another lease's cache throws.
using System.Diagnostics;
using System.Text;
using UsdWasmSharp;

namespace UsdWasmSharp.Tests;

internal static class StageCache
{
    private const string FixtureTree = "fixtures/stage-cache";
    private const int ScenePrims = 5;

    // ------------------------------------------------------------ phases

    internal static void RunPhase(string wasm, string? cachePath)
    {
        const string area = "stage-cache";
        string dataDir = StageTree("stagecache", withBig: true);
        UsdRuntime.Initialize(new UsdOptions
        {
            WasmPath = wasm, DataDirectory = dataDir,
            ModuleCachePath = cachePath,
            InitialMirrorFiles = new[]
            {
                "payload_root.usda", "sub/payload.usda", "big.usda",
            },
        });
        try
        {
            void Check(bool cond, string label, string detail = "") =>
                Program.Check(area, label, cond, detail);

            using var cache = new UsdStageCache();
            Check((long)cache.Size() == 0 && cache.IsEmpty(),
                  "new cache is empty");

            // -- basic hit behavior (raw-WASI fallback resolution)
            using var s1 = cache.OpenWasi("scene.usda");
            Check(CountPrims(s1) == ScenePrims,
                  "first OpenWasi opens the scene");
            Check((long)cache.Size() == 1,
                  "cache holds one stage after first open");
            using var s2 = cache.OpenWasi("scene.usda");
            Check((long)cache.Size() == 1,
                  "repeat OpenWasi does not grow the cache (same stage)");
            Check(cache.Contains(s1) && cache.Contains(s2),
                  "Contains accepts both wrappers of the cached stage");

            // -- edits through one wrapper are visible through another
            using (var prim = s1.GetPrimAtPath("/World/Cube"))
            using (var attr = prim.GetAttribute("size"))
                Check(attr.Set(9.5), "edit size through first wrapper");
            using (var prim = s2.GetPrimAtPath("/World/Cube"))
            using (var attr = prim.GetAttribute("size"))
            {
                bool got = attr.Get(out object? v);
                Check(got && v is double d && d == 9.5,
                      "edit is visible through the second wrapper",
                      $"got={v}");
            }

            // -- disposing a handed-out wrapper does not poison the cache
            s2.Dispose();
            using var s3 = cache.OpenWasi("scene.usda");
            Check((long)cache.Size() == 1 && CountPrims(s3) == ScenePrims,
                  "open after wrapper disposal returns the same stage");

            // -- load state is stage state: the distinguisher
            using var p1 = cache.OpenWasi(
                "payload_root.usda", UsdStageInitialLoadSet.LoadNone);
            Check(!PrimPaths(p1).Contains("/PayloadRoot/Thing/PayloadCube"),
                  "LoadNone first open composes no payload content");
            Check((long)cache.Size() == 2,
                  "cache holds the payload stage as a second entry");
            using var p2 = cache.OpenWasi(
                "payload_root.usda", UsdStageInitialLoadSet.LoadAll);
            Check((long)cache.Size() == 2 &&
                  !PrimPaths(p2).Contains("/PayloadRoot/Thing/PayloadCube"),
                  "LoadAll re-open hits the cache: load set is not " +
                  "part of matching, payload still unloaded");
            using (var fresh = UsdStage.Open(
                       "/data/payload_root.usda",
                       UsdStageInitialLoadSet.LoadAll))
            {
                Check(PrimPaths(fresh).Contains(
                          "/PayloadRoot/Thing/PayloadCube"),
                      "contrast: a fresh LoadAll open composes the payload");
                Check(!cache.Contains(fresh),
                      "the fresh stage is not in the cache");
                Check(!cache.Erase(fresh),
                      "Erase of a non-cached stage returns false");
            }

            // -- guest-path open joins the same cache entry
            using var g1 = cache.Open("/data/payload_root.usda");
            Check((long)cache.Size() == 2 && cache.Contains(g1),
                  "guest-path Open of the mirrored file hits the " +
                  "same cache entry as OpenWasi");

            // -- OpenBuffer: identical bytes hit
            byte[] bytes = Encoding.UTF8.GetBytes(
                "#usda 1.0\n\ndef Xform \"Buf\"\n{\n" +
                "    def Cube \"Only\"\n    {\n" +
                "        double size = 1.0\n    }\n}\n");
            using var b1 = cache.OpenBuffer(bytes, "usda");
            using var b2 = cache.OpenBuffer(bytes, "usda");
            Check((long)cache.Size() == 3 && cache.Contains(b2) &&
                  CountPrims(b1) == 2 && CountPrims(b2) == 2,
                  "repeat OpenBuffer of identical bytes hits the cache");

            // -- Erase: entry drops, handed-out stage stays usable
            Check(cache.Erase(b1), "Erase of a cached stage returns true");
            Check((long)cache.Size() == 2 && CountPrims(b1) == 2,
                  "erased stage stays usable through its own handle");
            using var b3 = cache.OpenBuffer(bytes, "usda");
            Check((long)cache.Size() == 3,
                  "open after Erase manufactures a fresh entry");

            // -- Clear: entries drop, handed-out stages stay usable
            cache.Clear();
            Check((long)cache.Size() == 0 && cache.IsEmpty(),
                  "Clear empties the cache");
            Check(CountPrims(s1) == ScenePrims,
                  "handed-out stage stays usable after Clear");

            // -- cache disposal: handed-out stages survive it
            var cache2 = new UsdStageCache();
            var t1 = cache2.OpenWasi("scene.usda");
            cache2.Dispose();
            Check(CountPrims(t1) == ScenePrims,
                  "stage handed out before cache disposal stays usable");
            t1.Dispose();
            Program.CheckThrows<ObjectDisposedException>(
                area, "open through a disposed cache throws",
                () => cache2.OpenWasi("scene.usda"));

            PerfCheck(area, cache);
        }
        finally
        {
            UsdRuntime.Shutdown();
        }
    }

    /// <summary>Per-instance isolation: two pool leases hold
    /// distinct caches; a cache used under a foreign lease
    /// throws.</summary>
    internal static void RunPoolPhase(string wasm, string? cachePath)
    {
        const string area = "stage-cache-pool";
        string dataDir = StageTree("stagecache-pool", withBig: false);
        UsdRuntime.Initialize(new UsdOptions
            { WasmPath = wasm, DataDirectory = dataDir, ModuleCachePath = cachePath });
        try
        {
            void Check(bool cond, string label, string detail = "") =>
                Program.Check(area, label, cond, detail);

            using var pool = UsdRuntimePool.Create(
                2, new UsdRuntimePoolOptions { DataDirectory = dataDir });
            using var readyA = new ManualResetEventSlim();
            using var doneB = new ManualResetEventSlim();
            UsdStageCache? cacheA = null;
            Exception? errA = null, errB = null;
            // Results are collected inside the leases and checked on
            // this thread after Join (Program.Check is not
            // thread-safe).
            bool aHolds = false, bStartsEmpty = false, bHolds = false,
                 bThrew = false;

            // Two concurrent leases => two distinct instances.
            var threadA = new Thread(() =>
            {
                try
                {
                    pool.Run(() =>
                    {
                        cacheA = new UsdStageCache();
                        using var s = cacheA.OpenWasi("scene.usda");
                        aHolds = (long)cacheA.Size() == 1 &&
                                 CountPrims(s) == ScenePrims;
                        readyA.Set();
                        // Keep the lease (and cacheA) alive while
                        // lease B probes it.
                        doneB.Wait(TimeSpan.FromSeconds(120));
                        cacheA.Dispose();
                        cacheA = null;
                    });
                }
                catch (Exception e) { errA = e; readyA.Set(); }
            });
            var threadB = new Thread(() =>
            {
                try
                {
                    pool.Run(() =>
                    {
                        readyA.Wait(TimeSpan.FromSeconds(120));
                        using var own = new UsdStageCache();
                        bStartsEmpty = (long)own.Size() == 0;
                        using var s = own.OpenWasi("scene.usda");
                        bHolds = (long)own.Size() == 1;
                        try
                        {
                            using var x = cacheA!.OpenWasi("scene.usda");
                        }
                        catch (InvalidOperationException) { bThrew = true; }
                        doneB.Set();
                    });
                }
                catch (Exception e) { errB = e; doneB.Set(); }
            });
            threadA.Start();
            threadB.Start();
            threadA.Join();
            threadB.Join();
            Check(errA == null && errB == null,
                  "pool leases completed without errors",
                  $"A={errA?.Message} B={errB?.Message}");
            Check(aHolds, "lease A cache holds its own stage");
            Check(bStartsEmpty,
                  "lease B starts with an empty cache " +
                  "(caches are not shared across instances)");
            Check(bHolds, "lease B cache holds its own stage");
            Check(bThrew,
                  "using lease A's cache inside lease B throws");
        }
        finally
        {
            UsdRuntime.Shutdown();
        }
    }

    // ------------------------------------------------------------ perf

    // Repeat opens through the cache vs fresh opens of a generated
    // 3,000-prim scene. The spike measured 30--270x on real scenes;
    // the bar here is deliberately loose (worst cached repeat must
    // beat the average fresh open by 4x) so the check is stable
    // under CI load while still pinning the effect's existence.
    private static void PerfCheck(string area, UsdStageCache cache)
    {
        void Check(bool cond, string label, string detail = "") =>
            Program.Check(area, label, cond, detail);

        double FreshOpenMs()
        {
            var sw = Stopwatch.StartNew();
            using var s = UsdStage.Open("/data/big.usda");
            int n = CountPrims(s);
            sw.Stop();
            Check(n == 3001, "fresh open counts the big scene",
                  $"n={n}");
            return sw.Elapsed.TotalMilliseconds;
        }

        double freshAvg = (FreshOpenMs() + FreshOpenMs() +
                           FreshOpenMs()) / 3.0;

        using var first = cache.Open("/data/big.usda");
        Check(CountPrims(first) == 3001,
              "first cached open counts the big scene");
        double worstRepeat = 0;
        for (int i = 0; i < 5; i++)
        {
            var sw = Stopwatch.StartNew();
            using var s = cache.Open("/data/big.usda");
            int n = CountPrims(s);
            sw.Stop();
            Check(n == 3001, "cached repeat counts the big scene",
                  $"n={n}");
            worstRepeat = Math.Max(worstRepeat, sw.Elapsed.TotalMilliseconds);
        }
        Check(worstRepeat * 4 < freshAvg,
              "cached repeat opens beat fresh opens by >4x",
              $"worstRepeat={worstRepeat:F1} ms freshAvg={freshAvg:F1} ms");
    }

    // ------------------------------------------------------------ helpers

    private static int CountPrims(UsdStage stage)
    {
        int n = 0;
        foreach (var prim in stage.Traverse())
        {
            using (prim) n++;
        }
        return n;
    }

    private static HashSet<string> PrimPaths(UsdStage stage)
    {
        var paths = new HashSet<string>();
        foreach (var prim in stage.TraverseAll())
        {
            using (prim)
                paths.Add(prim.GetPath());
        }
        return paths;
    }

    private static string StageTree(string phaseDir, bool withBig)
    {
        string dest = Path.Combine(Program.WorkDir, phaseDir);
        if (Directory.Exists(dest)) Directory.Delete(dest, true);
        CopyDir(FixtureTree, dest);
        if (withBig)
        {
            var sb = new StringBuilder();
            sb.Append("#usda 1.0\n\ndef Xform \"World\"\n{\n");
            for (int i = 0; i < 3000; i++)
                sb.Append($"    def Cube \"C{i}\"\n    {{\n" +
                          "        double size = 1.0\n    }\n");
            sb.Append("}\n");
            File.WriteAllText(Path.Combine(dest, "big.usda"),
                              sb.ToString());
        }
        return dest;
    }

    private static void CopyDir(string src, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (string f in Directory.GetFiles(src))
            File.Copy(f, Path.Combine(dest, Path.GetFileName(f)));
        foreach (string d in Directory.GetDirectories(src))
            CopyDir(d, Path.Combine(dest, Path.GetFileName(d)));
    }
}
