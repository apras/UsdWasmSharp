// Phase 2 of the Suite (see run_tests.sh): after the main test
// assembly has run, oracle.py verify-csharp reads the files the C#
// side authored (cs-authored.usda/usdc, the seeded random scene) and
// records what pxr sees in them (work/py-verify.json). This project
// diffs those observations against the C# side's own observations
// (work/cs-results.json, written by the main assembly) using the same
// DifferentialCompare code as the in-process comparisons.
//
// It is a separate project because the comparison can only run after
// the oracle step, which itself needs the main run's output files.
// Configuration: USDWASM_SUITE_WORK (default "work").
using System.Text.Json;
using Xunit;

namespace UsdWasmSharp.Tests;

public sealed class AuthoredVerifyTests
{
    [Fact]
    public void CSharpAuthoredExportsMatchOracle()
    {
        string work = Environment.GetEnvironmentVariable(
                          "USDWASM_SUITE_WORK") is { Length: > 0 } w
                      ? w : "work";
        string csPath = Path.Combine(work, "cs-results.json");
        string verifyPath = Path.Combine(work, "py-verify.json");
        Assert.True(File.Exists(csPath),
            $"C# results not found: {csPath} (run the Suite first)");
        Assert.True(File.Exists(verifyPath),
            $"oracle verify results not found: {verifyPath} " +
            "(run oracle.py verify-csharp first)");

        using var csDoc = JsonDocument.Parse(File.ReadAllText(csPath));
        using var verifyDoc = JsonDocument.Parse(
            File.ReadAllText(verifyPath));
        var cmp = DifferentialCompare.CompareVerify(
            csDoc.RootElement, verifyDoc.RootElement);
        Console.WriteLine(
            $"verify differential leaf comparisons: {cmp.Leaves}");
        if (cmp.Mismatches.Count > 0)
        {
            var lines = cmp.Mismatches.Take(100).ToList();
            if (cmp.Mismatches.Count > 100)
                lines.Add($"... and {cmp.Mismatches.Count - 100} more");
            Assert.Fail("differential mismatches in 'verify':\n" +
                        string.Join("\n", lines));
        }
    }
}
