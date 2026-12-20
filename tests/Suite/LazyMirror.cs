// Lazy (on-demand) mirror tests: the Initialize-time mirror of the
// data directory can be restricted to the files a stage needs to
// OPEN (root layers / sublayers), and payload subtrees are copied
// in mid-session with UsdRuntime.SyncFile / SyncDirectory — the
// file-staging counterpart of USD's own payload model.
//
// Fixtures: fixtures/lazy-mirror/tree/
//   root.usda        /Root with two payload prims and a sphere:
//                       /Root/Thing  payload -> sub/payload.usda
//                       /Root/Other  payload -> alt/alt.usda
//                       /Root/Ball   (plain sphere, no payload)
//   sub/payload.usda  /Payload { custom double myVal = 3.5, Cube }
//   alt/alt.usda      /AltPayload { custom double altVal = 7.0,
//                                   AltCube }
//   mirror_init.txt   staged as _mirror_init.txt by the manifest
//                     phase (lists root.usda only)
//
// Each phase stages its OWN preopen directory under work/ (the
// shared suite preopen must not gain a _mirror_init.txt — it would
// gate every other phase's init mirror) and runs its own
// Initialize/Shutdown cycle, like CustomSchema.
//
// Behaviors pinned here (all first proven in the LAZY-MIRROR-SPIKE
// against the real Moana island tree, 3.1 GB total):
//  - a Load whose payload file is not mirrored yet does NOT throw:
//    USD logs a warning and no payload content is composed
//    (IsLoaded() reports the stage's load state, not composition
//    success — a failed payload still reads as loaded, so the
//    checks below observe content, never IsLoaded);
//  - after SyncFile, a bare Load retry still does not load: the
//    failed load is cached in the prim index. Unload -> Load (the
//    sequence UsdStage.LoadOnDemand composes) is what takes effect;
//  - the init manifest gate applies ONLY to the init mirror:
//    SyncDirectory must copy files the manifest left out (a gate
//    leak into copy-in walks returns 0 files — regression pin);
//  - with no manifest and no InitialMirrorFiles, Initialize
//    mirrors the whole tree, exactly as before this feature.
using UsdWasmSharp;

namespace UsdWasmSharp.Tests;

internal static class LazyMirror
{
    private const string FixtureTree = "fixtures/lazy-mirror/tree";
    private const string FixtureManifest =
        "fixtures/lazy-mirror/mirror_init.txt";

    private static readonly string[] SkeletonPaths =
        { "/Root", "/Root/Thing", "/Root/Other", "/Root/Ball" };

    // ------------------------------------------------------------ phases

    /// <summary>Init set declared data-side via _mirror_init.txt:
    /// only root.usda is mirrored at Initialize.</summary>
    internal static void RunManifestPhase(string wasm, string? cache)
    {
        const string area = "lazy-mirror-manifest";
        string dataDir = StageTree("lazymirror-manifest", true);
        UsdRuntime.Initialize(new UsdOptions
            { WasmPath = wasm, DataDirectory = dataDir, ModuleCachePath = cache });
        try
        {
            void Check(bool cond, string label, string detail = "") =>
                Program.Check(area, label, cond, detail);

            // Gate-scope regression pin: "alt" is NOT in the init
            // manifest, yet copy-in must fetch it. If the manifest
            // gate leaked into copy-in walks this returns 0.
            int altFiles = UsdRuntime.SyncDirectory("alt");
            Check(altFiles == 1,
                  "SyncDirectory copies files the init manifest left out",
                  $"copied={altFiles}");

            using (var stage = UsdStage.Open("/data/root.usda", UsdStageInitialLoadSet.LoadNone))
            {
                Check(PrimPaths(stage).SetEquals(SkeletonPaths),
                      "LoadNone opens the skeleton from the init set only");

                // Missing payload: no exception, and no payload content
                // is composed. (IsLoaded() is not the observable here:
                // it reports the stage's load state, and a payload that
                // failed to open still reads as loaded — content is.)
                using (var miss = stage.Load("/Root/Thing", UsdLoadPolicy.UsdLoadWithDescendants))
                    Check(miss.IsValid(),
                          "Load with unmirrored payload returns the prim, no throw");
                Check(ReadDouble(stage, "/Root/Thing", "myVal") == null,
                      "unmirrored payload composes no content");
                Check(PrimPaths(stage).Count == SkeletonPaths.Length,
                      "failed Load adds no prims");

                // The composed helper: Sync -> Unload -> Load. ("alt"
                // was already synced above; the helper re-syncs, which
                // is an idempotent re-copy.)
                using (var other = stage.LoadOnDemand("/Root/Other", "alt"))
                    Check(other.IsLoaded(),
                          "LoadOnDemand loads the copied-in payload");
                Check(PrimPaths(stage).Contains("/Root/Other/AltCube"),
                      "payload content appears after LoadOnDemand");
                Check(ReadDouble(stage, "/Root/Other", "altVal") == 7.0,
                      "payload attribute resolves through composition");

                // Copy-in of the second payload, then the pinned quirk:
                // a bare Load retry does NOT revisit the file...
                Check(UsdRuntime.SyncFile("sub/payload.usda") == 0,
                      "SyncFile copies one payload file");
                using (var retry = stage.Load("/Root/Thing", UsdLoadPolicy.UsdLoadWithDescendants))
                    Check(retry.IsValid(),
                          "bare Load retry returns the prim");
                Check(!PrimPaths(stage).Contains("/Root/Thing/Cube") &&
                      ReadDouble(stage, "/Root/Thing", "myVal") == null,
                      "bare Load retry after SyncFile still composes nothing (cached miss)");
                // ...until an Unload clears the cached miss.
                stage.Unload("/Root/Thing");
                using (var thing = stage.Load("/Root/Thing", UsdLoadPolicy.UsdLoadWithDescendants))
                    Check(thing.IsLoaded(),
                          "Unload -> Load loads the copied-in payload");
                Check(PrimPaths(stage).Contains("/Root/Thing/Cube"),
                      "second payload content appears");
                Check(ReadDouble(stage, "/Root/Thing", "myVal") == 3.5,
                      "second payload attribute resolves");

            }

            CheckNoLeaks(area);
        }
        finally
        {
            UsdRuntime.Shutdown();
        }
    }

    /// <summary>Init set declared in code via
    /// UsdOptions.InitialMirrorFiles, plus write-back integrity for
    /// a copied-in file (edit -> Save -> SyncDataDir).</summary>
    internal static void RunOptionsPhase(string wasm, string? cache)
    {
        const string area = "lazy-mirror-options";
        string dataDir = StageTree("lazymirror-options", false);
        Usd.Initialize(new UsdOptions
        {
            WasmPath = wasm,
            DataDirectory = dataDir,
            ModuleCachePath = cache,
            InitialMirrorFiles = new[] { "root.usda" },
        });
        try
        {
            void Check(bool cond, string label, string detail = "") =>
                Program.Check(area, label, cond, detail);

            using (var stage = UsdStage.Open("/data/root.usda", UsdStageInitialLoadSet.LoadNone))
            {
                Check(PrimPaths(stage).SetEquals(SkeletonPaths),
                      "LoadNone opens the skeleton from the options init set");

                using (var miss = stage.Load("/Root/Thing", UsdLoadPolicy.UsdLoadWithDescendants))
                    Check(miss.IsValid() &&
                          ReadDouble(stage, "/Root/Thing", "myVal") == null,
                          "Load with unmirrored payload composes nothing, no throw");

                using (var thing = stage.LoadOnDemand("/Root/Thing", "sub"))
                    Check(thing.IsLoaded(),
                          "LoadOnDemand loads after options-gated init");
                Check(ReadDouble(stage, "/Root/Thing", "myVal") == 3.5,
                      "payload attribute resolves");

                // Write-back integrity: the copied-in file behaves
                // exactly like an init-mirrored one. No changes yet ->
                // SyncDataDir writes nothing.
                Check(UsdRuntime.SyncDataDir() == 0,
                      "SyncDataDir writes nothing before any edit");
                string hostPayload =
                    Path.Combine(dataDir, "sub", "payload.usda");
                using (var pstage = UsdStage.Open("/data/sub/payload.usda", UsdStageInitialLoadSet.LoadAll))
                {
                    using var prim = pstage.GetPrimAtPath("/Payload");
                    using var attr = prim.GetAttribute("myVal");
                    // The edit must change the file SIZE: SyncDataDir's
                    // write-back detection is size-based (pre-existing
                    // semantics for all mirrored files), so a value with
                    // more digits is used — a same-length edit (e.g.
                    // 3.5 -> 9.25 in USD's canonical save) would be
                    // indistinguishable from no edit.
                    Check(attr.Set(123456.789), "edit copied-in payload layer");
                    pstage.Save();
                }
                Check(UsdRuntime.SyncDataDir() == 1,
                      "SyncDataDir writes back the edited copied-in file");
                Check(File.ReadAllText(hostPayload).Contains("123456"),
                      "host file received the edit");

            }

            CheckNoLeaks(area);
        }
        finally
        {
            UsdRuntime.Shutdown();
        }
    }

    /// <summary>Control phase: no manifest file, no options — the
    /// init mirror copies the whole tree and payloads load
    /// immediately, exactly as before this feature existed.</summary>
    internal static void RunDefaultPhase(string wasm, string? cache)
    {
        const string area = "lazy-mirror-default";
        string dataDir = StageTree("lazymirror-default", false);
        UsdRuntime.Initialize(new UsdOptions
            { WasmPath = wasm, DataDirectory = dataDir, ModuleCachePath = cache });
        try
        {
            void Check(bool cond, string label, string detail = "") =>
                Program.Check(area, label, cond, detail);

            using (var stage = UsdStage.Open("/data/root.usda", UsdStageInitialLoadSet.LoadNone))
            {
                using var thing = stage.Load("/Root/Thing", UsdLoadPolicy.UsdLoadWithDescendants);
                Check(thing.IsLoaded(),
                      "default init mirror: payload loads with no Sync calls");
                Check(PrimPaths(stage).Contains("/Root/Thing/Cube"),
                      "default init mirror: payload content present");
                Check(ReadDouble(stage, "/Root/Thing", "myVal") == 3.5,
                      "default init mirror: payload attribute resolves");

            }

            CheckNoLeaks(area);
        }
        finally
        {
            UsdRuntime.Shutdown();
        }
    }

    /// <summary>InitialMirrorFiles = empty list: nothing is
    /// mirrored at init; files arrive purely via Sync calls.</summary>
    internal static void RunEmptyPhase(string wasm, string? cache)
    {
        const string area = "lazy-mirror-empty";
        string dataDir = StageTree("lazymirror-empty", false);
        Usd.Initialize(new UsdOptions
        {
            WasmPath = wasm,
            DataDirectory = dataDir,
            ModuleCachePath = cache,
            InitialMirrorFiles = Array.Empty<string>(),
        });
        try
        {
            void Check(bool cond, string label, string detail = "") =>
                Program.Check(area, label, cond, detail);

            // Open of a file that was never mirrored does not throw
            // at the Open call: USD logs an error, the shim yields a
            // null stage handle, and the returned stage object is
            // unusable — its first real use throws UsdException.
            // (The library's pre-existing failed-open behavior,
            // unchanged by lazy mirroring.)
            using (var dead = UsdStage.Open("/data/root.usda", UsdStageInitialLoadSet.LoadNone))
                Program.CheckThrows<UsdException>(area,
                    "Open of an unmirrored file yields an unusable stage",
                    () =>
                    {
                        foreach (var p in dead.TraverseAll())
                            using (p) { }
                    });

            Check(UsdRuntime.SyncFile("root.usda") == 0,
                  "SyncFile brings the root layer in");
            using (var stage = UsdStage.Open("/data/root.usda", UsdStageInitialLoadSet.LoadNone))
            {
                Check(PrimPaths(stage).SetEquals(SkeletonPaths),
                      "stage opens after SyncFile");
                using var miss = stage.Load("/Root/Thing", UsdLoadPolicy.UsdLoadWithDescendants);
                Check(miss.IsValid() &&
                      ReadDouble(stage, "/Root/Thing", "myVal") == null,
                      "payload still unmirrored composes nothing");

            }

            CheckNoLeaks(area);
        }
        finally
        {
            UsdRuntime.Shutdown();
        }
    }

    // ------------------------------------------------------------ helpers

    /// <summary>Copy the fixture tree into a private preopen dir
    /// for one phase (optionally with the init manifest staged as
    /// _mirror_init.txt) and return the host path.</summary>
    private static string StageTree(string phaseDir, bool withManifest)
    {
        string dest = Path.Combine(Program.WorkDir, phaseDir);
        if (Directory.Exists(dest)) Directory.Delete(dest, true);
        CopyDir(FixtureTree, dest);
        if (withManifest)
            File.Copy(FixtureManifest,
                      Path.Combine(dest, "_mirror_init.txt"));
        return dest;
    }

    private static void CopyDir(string src, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (string dir in Directory.GetDirectories(src, "*",
                     SearchOption.AllDirectories))
            Directory.CreateDirectory(
                Path.Combine(dest, Path.GetRelativePath(src, dir)));
        foreach (string file in Directory.GetFiles(src, "*",
                     SearchOption.AllDirectories))
            File.Copy(file,
                Path.Combine(dest, Path.GetRelativePath(src, file)));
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
        // Two full GC/finalizer cycles: TraverseAll's enumerator ->
        // range -> handle chain needs the second cycle to release,
        // so a single Collect + Wait can still observe live=1-2
        // for handles that are merely awaiting finalization.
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
