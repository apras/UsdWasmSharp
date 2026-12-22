// Host-file-access (Route C) tests: UsdOptions.HostFileAccess
// serves the preopen directly through the module's WASMFS HostFs
// backend instead of mirroring it into guest memory at Initialize.
//
// Fixture: fixtures/lazy-mirror/tree (shared with LazyMirror; each
// phase stages its own copy under work/):
//   root.usda        /Root with two payload prims and a sphere
//   sub/payload.usda  /Payload { custom double myVal = 3.5, Cube }
//   alt/alt.usda      /AltPayload { custom double altVal = 7.0 }
//
// Behaviors pinned here:
//  - relative payload references resolve through the backend with
//    no mirror and no copy-in: content composes at first open;
//  - the mirror-era write-back / copy-in entry points are no-ops:
//    SyncDataDir, SyncFile and SyncDirectory all return 0;
//  - guest writes land on the host immediately: an edit + Save is
//    visible in the host file WITHOUT SyncDataDir, and an Export
//    creates the file in the host directory;
//  - HostFileAccess combined with InitialMirrorFiles is rejected
//    at Initialize (there is no mirror to restrict).
using UsdWasmSharp;

namespace UsdWasmSharp.Tests;

internal static class HostFileAccess
{
    private const string FixtureTree = "fixtures/lazy-mirror/tree";

    internal static void RunPhase(string wasm, string? cache)
    {
        const string area = "host-file-access";
        string dataDir = StageTree("hostfileaccess");

        // Validation: the combination is rejected before any
        // runtime instance is created.
        bool rejected = false;
        try
        {
            UsdRuntime.Initialize(new UsdOptions
            {
                WasmPath = wasm,
                DataDirectory = dataDir,
                ModuleCachePath = cache,
                HostFileAccess = true,
                InitialMirrorFiles = new[] { "root.usda" },
            });
        }
        catch (InvalidOperationException)
        {
            rejected = true;
        }
        Program.Check(area,
                      "HostFileAccess + InitialMirrorFiles is rejected",
                      rejected);
        if (!rejected) UsdRuntime.Shutdown();  // do not leak a bad init

        UsdRuntime.Initialize(new UsdOptions
        {
            WasmPath = wasm,
            DataDirectory = dataDir,
            ModuleCachePath = cache,
            HostFileAccess = true,
        });
        try
        {
            void Check(bool cond, string label, string detail = "") =>
                Program.Check(area, label, cond, detail);

            using (var stage = UsdStage.Open(
                       "/data/root.usda", UsdStageInitialLoadSet.LoadAll))
            {
                // Payloads resolve through the backend at first
                // open — no SyncFile/SyncDirectory was (or could
                // be) called.
                Check(PrimPaths(stage).Contains("/Root/Thing/Cube"),
                      "sub payload composes at first open");
                Check(PrimPaths(stage).Contains("/Root/Other/AltCube"),
                      "alt payload composes at first open");
                Check(ReadDouble(stage, "/Root/Thing", "myVal") == 3.5,
                      "sub payload attribute resolves");
                Check(ReadDouble(stage, "/Root/Other", "altVal") == 7.0,
                      "alt payload attribute resolves");

                // Mirror-era entry points are no-ops in this mode.
                Check(UsdRuntime.SyncFile("sub/payload.usda") == 0,
                      "SyncFile is a no-op returning 0");
                Check(UsdRuntime.SyncDirectory("sub") == 0,
                      "SyncDirectory is a no-op returning 0");
                Check(UsdRuntime.SyncDataDir() == 0,
                      "SyncDataDir is a no-op returning 0");

                // Export creates the file directly on the host.
                Check(stage.Export("/data/exported.usda"),
                      "Export to /data succeeds");
            }
            string hostExport = Path.Combine(dataDir, "exported.usda");
            Check(File.Exists(hostExport) &&
                  File.ReadAllText(hostExport).Contains("def Xform \"Root\""),
                  "exported file exists on the host with content");

            // Edit + Save writes through immediately (no
            // SyncDataDir call anywhere in this phase after the
            // no-op check above).
            string hostPayload =
                Path.Combine(dataDir, "sub", "payload.usda");
            using (var pstage = UsdStage.Open(
                       "/data/sub/payload.usda",
                       UsdStageInitialLoadSet.LoadAll))
            {
                using var prim = pstage.GetPrimAtPath("/Payload");
                using var attr = prim.GetAttribute("myVal");
                Check(attr.Set(123456.789), "edit payload layer");
                pstage.Save();
            }
            Check(File.ReadAllText(hostPayload).Contains("123456"),
                  "host file received the edit without SyncDataDir");

            CheckNoLeaks(area);
        }
        finally
        {
            UsdRuntime.Shutdown();
        }
    }

    // ------------------------------------------------------------ helpers

    private static string StageTree(string phaseDir)
    {
        string dest = Path.Combine(Program.WorkDir, phaseDir);
        if (Directory.Exists(dest)) Directory.Delete(dest, true);
        CopyDir(FixtureTree, dest);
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

    private static double? ReadDouble(
        UsdStage stage, string primPath, string attrName)
    {
        using var prim = stage.GetPrimAtPath(primPath);
        using var attr = prim.GetAttribute(attrName);
        return attr.Get(out object? v) && v is double d ? d : null;
    }

    private static void CheckNoLeaks(string area)
    {
        // Same finalizer-cycle pattern as LazyMirror.CheckNoLeaks.
        int live = -1;
        for (int round = 0; round < 3 && live != 0; round++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            live = UsdRuntime.LiveHandleCount;
        }
        Program.Check(area, "no leaked handles", live == 0,
                      $"live={live}");
    }
}
