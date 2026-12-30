// Pure-logic tests for the traits oracle check's comparison helpers
// (port of tools/tests/test_oracle_check.py).
using Xunit;

public class OracleCheckTests
{
    static OracleTraitRow Row(bool a, bool d, bool c, bool m) => new()
    {
        Abstract = a, DefaultCtor = d, Copyable = c, Movable = m,
    };

    [Fact]
    public void AllowlistedMovableRule()
    {
        string? reason = OracleCheck.Allowlisted(
            "UsdPrim", "movable", false, true);
        Assert.NotNull(reason);
        Assert.Contains("definition difference", reason);
        // the opposite direction fails (not allowlisted)
        Assert.Null(OracleCheck.Allowlisted(
            "UsdPrim", "movable", true, false));
        // other traits are never allowlisted
        Assert.Null(OracleCheck.Allowlisted(
            "UsdPrim", "copyable", false, true));
        Assert.Null(OracleCheck.Allowlisted(
            "UsdPrim", "abstract", true, false));
    }

    [Fact]
    public void CompareTraitsSplit()
    {
        var rows = new Dictionary<string, OracleTraitRow>
        {
            ["A"] = Row(false, true, true, false),
            ["B"] = Row(false, true, false, true),
        };
        var oracle = new Dictionary<string, OracleTraitRow>
        {
            ["A"] = Row(false, true, true, true),
            ["B"] = Row(false, true, true, true),
        };
        var (failures, allowed) = OracleCheck.CompareTraits(
            rows, oracle, new[] { "A", "B" });
        Assert.Single(allowed);
        Assert.Equal("A", allowed[0].Class);
        Assert.Equal("movable", allowed[0].Trait);
        Assert.NotNull(allowed[0].Reason);
        Assert.Single(failures);
        Assert.Equal("B", failures[0].Class);
        Assert.Equal("copyable", failures[0].Trait);
    }
}
