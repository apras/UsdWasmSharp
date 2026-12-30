// xUnit v3 test cases for the UsdWasmSharp suite. The check bodies
// live in the area files (Differential.cs, ErrorAndFuzz.cs, Assets.cs,
// CustomSchema.cs, LazyMirror.cs, StageCache.cs, MaterialX.cs,
// ApiContract.cs, HostFileAccess.cs, LargeMemory.cs) and record their
// per-check results through Program.Check; each [Fact] below runs one
// area — in the historical runner's order, enforced by
// PriorityOrderer, because the areas share one process-global runtime
// and a fixed Initialize/Shutdown choreography — and fails if any of
// the area's checks failed.
//
// The differential areas additionally diff their recorded observations
// against the pxr oracle output (oracle.py prepare, staged by
// run_tests.sh) in-process via DifferentialCompare. The one
// comparison that cannot happen here — pxr verifying the files this
// assembly authored — runs afterwards in the AuthoredVerify test
// project, once oracle.py verify-csharp has produced py-verify.json.
using System.Text.Json;
using UsdWasmSharp;
using Xunit;
using Xunit.Sdk;
using Xunit.v3;

[assembly: CollectionBehavior(DisableTestParallelization = true)]
[assembly: TestCaseOrderer(typeof(UsdWasmSharp.Tests.PriorityOrderer))]

namespace UsdWasmSharp.Tests;

/// <summary>Orders test cases by their "Priority" trait
/// ([Trait("Priority", "10")]); unmarked cases sort first (0).</summary>
public sealed class PriorityOrderer : ITestCaseOrderer
{
    public IReadOnlyCollection<TTestCase> OrderTestCases<TTestCase>(
        IReadOnlyCollection<TTestCase> testCases) where TTestCase : ITestCase
    {
        var cases = testCases.ToList();
        cases.Sort((a, b) =>
        {
            int pa = Priority(a), pb = Priority(b);
            return pa != pb ? pa.CompareTo(pb)
                 : string.CompareOrdinal(a.TestCaseDisplayName,
                                         b.TestCaseDisplayName);
        });
        return cases;
    }

    private static int Priority(ITestCase testCase) =>
        testCase.Traits.TryGetValue("Priority", out var values) &&
        int.TryParse(values.FirstOrDefault(), out int p)
            ? p : 0;
}

/// <summary>Base class: runs an area body through Program.Area and
/// fails the test if the body recorded any failed check.</summary>
public abstract class SuiteTestBase
{
    protected static void RunArea(string name, Action body)
    {
        Program.EnsureContext();
        int before = Program.FailureSnapshot;
        Program.Area(name, body);
        AssertNoNewFailures(before, name);
    }

    /// <summary>Area running against the shared main runtime
    /// (initialized on first use).</summary>
    protected static void RunMainArea(string name, Action body)
    {
        Program.EnsureMainRuntime();
        RunArea(name, body);
    }

    /// <summary>Phase area owning its Initialize/Shutdown cycles; the
    /// shared runtime must be down when it starts.</summary>
    protected static void RunPhase(string name, Action body)
    {
        Program.EnsureContext();
        Program.ShutdownRuntime();
        RunArea(name, body);
    }

    protected static void AssertNoNewFailures(int before, string name)
    {
        if (Program.FailureSnapshot != before)
            Assert.Fail($"checks failed in area '{name}':\n" +
                        Program.FailuresSince(before));
    }

    // ------------------------------------------------ differential diff
    private static JsonDocument? _pyDoc;

    /// <summary>The oracle's observations (oracle.py prepare output),
    /// or null when unavailable in a bare `dotnet test` dev run.</summary>
    protected static JsonElement? PyResults()
    {
        Program.EnsureContext();
        if (!File.Exists(Program.PyResultsPath))
        {
            if (Program.RequireOracle)
                Assert.Fail("oracle results not found: " +
                    $"{Program.PyResultsPath} (run via run_tests.sh)");
            return null;
        }
        _pyDoc ??= JsonDocument.Parse(
            File.ReadAllText(Program.PyResultsPath));
        return _pyDoc.RootElement;
    }

    protected static JsonElement CsResults() =>
        JsonSerializer.SerializeToElement(Program.Obs);

    /// <summary>Diff one observation area against the oracle and fail
    /// the test on any mismatch.</summary>
    protected static void CompareKey(string key)
    {
        if (PyResults() is not { } py) return;
        var cmp = DifferentialCompare.CompareKey(CsResults(), py, key);
        ReportCompare(key, cmp);
    }

    protected static void CompareRoundtrip()
    {
        if (PyResults() is not { } py) return;
        var cmp = DifferentialCompare.CompareRoundtrip(CsResults(), py);
        ReportCompare("roundtrip", cmp);
    }

    protected static void CompareAssets()
    {
        Program.EnsureContext();
        if (Program.AssetPyPath == null)
        {
            if (Program.RequireOracle)
                Assert.Fail("asset oracle results not found " +
                            "(run via run_tests.sh)");
            return;
        }
        using var doc = JsonDocument.Parse(
            File.ReadAllText(Program.AssetPyPath));
        var cmp = DifferentialCompare.CompareAssets(
            CsResults(), doc.RootElement);
        ReportCompare("assets", cmp);
    }

    private static void ReportCompare(string label, Comparer cmp)
    {
        Program.DifferentialLeaves += cmp.Leaves;
        Program.DifferentialSkipped += cmp.Skipped;
        if (cmp.Mismatches.Count > 0)
        {
            var lines = cmp.Mismatches.Take(100).ToList();
            if (cmp.Mismatches.Count > 100)
                lines.Add($"... and {cmp.Mismatches.Count - 100} more");
            Assert.Fail($"differential mismatches in '{label}':\n" +
                        string.Join("\n", lines));
        }
    }
}

[Collection("Suite")]
public sealed class DifferentialTests : SuiteTestBase
{
    [Fact, Trait("Priority", "10")]
    public void Existing()
    {
        RunMainArea("existing", Differential.Existing);
        CompareKey("existing");
    }

    [Fact, Trait("Priority", "20")]
    public void Values()
    {
        RunMainArea("values", Differential.Values);
        CompareKey("values");
    }

    [Fact, Trait("Priority", "30")]
    public void Schemas()
    {
        RunMainArea("schemas", Differential.Schemas);
        CompareKey("schemas");
    }

    [Fact, Trait("Priority", "40")]
    public void Sdf()
    {
        RunMainArea("sdf", Differential.Sdf);
        CompareKey("sdf");
    }

    [Fact, Trait("Priority", "50")]
    public void Composition()
    {
        RunMainArea("composition", Differential.Composition);
        CompareKey("composition");
    }

    [Fact, Trait("Priority", "60")]
    public void Time()
    {
        RunMainArea("time", Differential.Time);
        CompareKey("time");
    }

    [Fact, Trait("Priority", "70")]
    public void Relationships()
    {
        RunMainArea("relationships", Differential.Relationships);
        CompareKey("relationships");
    }

    [Fact, Trait("Priority", "80")]
    public void Roundtrip()
    {
        RunMainArea("roundtrip", Differential.Roundtrip);
        CompareRoundtrip();
    }

    [Fact, Trait("Priority", "90")]
    public void Assets()
    {
        Program.EnsureContext();
        if (Program.AssetsManifest == null)
            Assert.Skip("OSS assets not staged (SKIP_ASSETS=1)");
        RunMainArea("assets",
            () => global::UsdWasmSharp.Tests.Assets.Run(
                      Program.AssetsManifest));
        CompareAssets();
    }

    [Fact, Trait("Priority", "100")]
    public void Errors() => RunMainArea("errors", ErrorAndFuzz.Errors);

    [Fact, Trait("Priority", "110")]
    public void Fuzz() => RunMainArea("fuzz", ErrorAndFuzz.Fuzz);

    [Fact, Trait("Priority", "120")]
    public void RandomScene() =>
        RunMainArea("random-scene", ErrorAndFuzz.RandomScene);

    /// <summary>Leak check + results hand-off, mirroring the old
    /// runner's finally block: the observations are written out and
    /// the main runtime is shut down even when checks failed.</summary>
    [Fact, Trait("Priority", "130")]
    public void Lifecycle()
    {
        Program.EnsureMainRuntime();
        int before = Program.FailureSnapshot;
        try
        {
            Program.Area("lifecycle", () =>
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                int live = UsdRuntime.LiveHandleCount;
                Program.Check("lifecycle",
                    "no leaked handles after dispose-all", live == 0,
                    $"live={live}");
            });
            AssertNoNewFailures(before, "lifecycle");
        }
        finally
        {
            Program.WriteResults();
            Program.ShutdownRuntime();
        }
    }
}

[Collection("Suite")]
public sealed class PhaseTests : SuiteTestBase
{
    // Custom-schema (codeless plugin) phases: without PluginPaths
    // (plugin files present but unregistered), then with PluginPaths.
    [Fact, Trait("Priority", "210")]
    public void CustomSchemaUnregistered() =>
        RunPhase("custom-schema-unregistered",
            () => global::UsdWasmSharp.Tests.CustomSchema.RunPhase(Program.WasmPath, Program.DataDir,
                                        Program.CachePath, false));

    [Fact, Trait("Priority", "220")]
    public void CustomSchema() =>
        RunPhase("custom-schema",
            () => global::UsdWasmSharp.Tests.CustomSchema.RunPhase(Program.WasmPath, Program.DataDir,
                                        Program.CachePath, true));

    // Lazy-mirror phases: init mirror via manifest / options /
    // unrestricted / empty, each against its own staged preopen.
    [Fact, Trait("Priority", "230")]
    public void LazyMirrorManifest() =>
        RunPhase("lazy-mirror-manifest",
            () => LazyMirror.RunManifestPhase(Program.WasmPath,
                                              Program.CachePath));

    [Fact, Trait("Priority", "240")]
    public void LazyMirrorManifestIgnored() =>
        RunPhase("lazy-mirror-manifest-ignored",
            () => LazyMirror.RunManifestIgnoredPhase(Program.WasmPath,
                                                     Program.CachePath));

    [Fact, Trait("Priority", "250")]
    public void LazyMirrorClosure() =>
        RunPhase("lazy-mirror-closure",
            () => LazyMirror.RunClosurePhase(Program.WasmPath,
                                             Program.CachePath));

    [Fact, Trait("Priority", "260")]
    public void LazyMirrorOptions() =>
        RunPhase("lazy-mirror-options",
            () => LazyMirror.RunOptionsPhase(Program.WasmPath,
                                             Program.CachePath));

    [Fact, Trait("Priority", "270")]
    public void LazyMirrorDefault() =>
        RunPhase("lazy-mirror-default",
            () => LazyMirror.RunDefaultPhase(Program.WasmPath,
                                             Program.CachePath));

    [Fact, Trait("Priority", "280")]
    public void LazyMirrorEmpty() =>
        RunPhase("lazy-mirror-empty",
            () => LazyMirror.RunEmptyPhase(Program.WasmPath,
                                           Program.CachePath));

    // Stage-cache phases: staged fixture tree with a selective init
    // mirror, and a two-instance pool for the isolation checks.
    [Fact, Trait("Priority", "290")]
    public void StageCache() =>
        RunPhase("stage-cache",
            () => global::UsdWasmSharp.Tests.StageCache.RunPhase(Program.WasmPath, Program.CachePath));

    [Fact, Trait("Priority", "300")]
    public void StageCachePool() =>
        RunPhase("stage-cache-pool",
            () => global::UsdWasmSharp.Tests.StageCache.RunPoolPhase(Program.WasmPath,
                                          Program.CachePath));

    // MaterialX phases (usdMtlx file format, embedded stdlib, user
    // libraries via the typed option / the raw env var / xi:include,
    // merge precedence, option plumbing).
    [Fact, Trait("Priority", "310")]
    public void MaterialXOptions() =>
        RunPhase("materialx-options",
            () => MaterialX.RunOptionsPhase(Program.WasmPath,
                                            Program.DataDir));

    [Fact, Trait("Priority", "320")]
    public void MaterialXBaseline() =>
        RunPhase("materialx-baseline",
            () => MaterialX.RunBaselinePhase(Program.WasmPath,
                                             Program.DataDir,
                                             Program.CachePath));

    [Fact, Trait("Priority", "330")]
    public void MaterialXUserLib() =>
        RunPhase("materialx-userlib",
            () => MaterialX.RunUserLibPhase(Program.WasmPath,
                                            Program.DataDir,
                                            Program.CachePath));

    [Fact, Trait("Priority", "340")]
    public void MaterialXEnvRaw() =>
        RunPhase("materialx-env-raw",
            () => MaterialX.RunEnvRawPhase(Program.WasmPath,
                                           Program.DataDir,
                                           Program.CachePath));

    [Fact, Trait("Priority", "350")]
    public void MaterialXMerge() =>
        RunPhase("materialx-merge",
            () => MaterialX.RunMergePhase(Program.WasmPath,
                                          Program.DataDir,
                                          Program.CachePath));

    [Fact, Trait("Priority", "360")]
    public void MaterialXInclude() =>
        RunPhase("materialx-include",
            () => MaterialX.RunIncludePhase(Program.WasmPath,
                                            Program.DataDir,
                                            Program.CachePath));

    [Fact, Trait("Priority", "370")]
    public void MaterialXReference() =>
        RunPhase("materialx-reference",
            () => MaterialX.RunReferencePhase(Program.WasmPath,
                                              Program.DataDir,
                                              Program.CachePath));

    // API-contract phases (trap contract + timecode codec).
    [Fact, Trait("Priority", "380")]
    public void TrapContract() =>
        RunPhase("trap-contract",
            () => ApiContract.RunTrapPhase(Program.WasmPath,
                                           Program.DataDir,
                                           Program.CachePath));

    [Fact, Trait("Priority", "390")]
    public void Timecode() =>
        RunPhase("timecode",
            () => ApiContract.RunTimecodePhase(Program.WasmPath,
                                               Program.DataDir,
                                               Program.CachePath));

    // Host file access (Route C): staged tree served through the
    // HostFs backend — no mirror, on-demand reads, write-through.
    [Fact, Trait("Priority", "400")]
    public void HostFileAccess() =>
        RunPhase("host-file-access",
            () => global::UsdWasmSharp.Tests.HostFileAccess.RunPhase(Program.WasmPath,
                                          Program.CachePath));

    // Large memory (Route A, 4 GiB ceiling): staged ~2.5 GiB tree
    // whose mirror alone exceeds the old 2 GiB ceiling.
    [Fact, Trait("Priority", "410")]
    public void LargeMemory() =>
        RunPhase("large-memory",
            () => global::UsdWasmSharp.Tests.LargeMemory.RunPhase(Program.WasmPath,
                                       Program.CachePath));

    /// <summary>Informational: the per-area PASS/FAIL table and the
    /// differential totals, in the old runner's format.</summary>
    [Fact, Trait("Priority", "900")]
    public void Summary() => Program.PrintSummary();
}
