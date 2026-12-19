// Error-path and fuzz-lite tests (direct assertions, no pxr oracle).
using System.Text.Json;
using UsdWasmSharp;

namespace UsdWasmSharp.Tests;

internal static class ErrorAndFuzz
{
    private static Dictionary<string, object?> D(
        params (string, object?)[] e) => Program.Dict(e);

    private static UsdAttribute CreateAttr(UsdPrim prim, string name,
                                          string typeToken)
    {
        using var typeName = SdfValueTypeName.FromToken(typeToken);
        return prim.CreateAttribute(name, typeName, false);
    }

    private static bool StageStillWorks()
    {
        using var stage = UsdStage.CreateInMemory();
        using var cube = UsdGeomCube.Define(stage, "/World/Cube");
        using var size = cube.CreateSizeAttr();
        return size.Set(2.0) && size.Get<double>() == 2.0;
    }

    internal static void Errors()
    {
        var obs = D();
        // Stale handle / double dispose.
        using (var stage = UsdStage.CreateInMemory())
        {
            var prim = stage.DefinePrim("/World/X", "Xform");
            prim.Dispose();
            prim.Dispose(); // must be a no-op
            Program.Check("errors", "double Dispose is a no-op", true);
            Program.CheckThrows<ObjectDisposedException>(
                "errors", "stale prim use throws ObjectDisposedException",
                () => prim.GetPath());
        }
        var deadStage = UsdStage.CreateInMemory();
        deadStage.Dispose();
        Program.CheckThrows<ObjectDisposedException>(
            "errors", "disposed stage use throws",
            () => deadStage.TraverseAll());

        using (var stage = UsdStage.CreateInMemory())
        {
            using var missing = stage.GetPrimAtPath("/Nope/Nothing");
            Program.Check("errors", "missing prim IsValid()==false",
                          !missing.IsValid());
            using var prim = stage.DefinePrim("/World/X", "Xform");
            using var missingAttr = prim.GetAttribute("nope");
            Program.Check("errors", "missing attr IsValid()==false",
                          !missingAttr.IsValid());
            bool getOk = missingAttr.Get(out object? mv);
            Program.Check("errors", "missing attr Get returns false",
                          !getOk && mv is null, $"getOk={getOk} value={mv}");
            Program.Check("errors", "missing attr HasValue()==false",
                          !missingAttr.HasValue());

            // Wrong-type Set: clean failure, value unchanged.
            using var score = CreateAttr(prim, "score", "double");
            score.Set(1.5);
            bool wrongOk;
            try { wrongOk = score.Set(new UsdToken("nope")); }
            catch (UsdException) { wrongOk = false; }
            Program.Check("errors", "wrong-type Set fails cleanly", !wrongOk);
            Program.Check("errors", "value unchanged after wrong-type Set",
                          score.Get<double>() == 1.5);

            // Invalid relationship target: clean failure or exception.
            using var rel = prim.CreateRelationship("bad");
            bool relOk;
            try { relOk = rel.AddTarget("!!not a path!!"); }
            catch (UsdException) { relOk = false; }
            obs["invalidRelTargetAccepted"] = relOk;
            Program.Check("errors", "invalid rel target handled cleanly",
                          StageStillWorks());
        }

        // C++ exception containment: clean C# UsdException, process and
        // runtime survive, subsequent calls work.
        Program.CheckThrows<UsdException>(
            "errors", "unknown Sdf type token throws UsdException",
            () => SdfValueTypeName.FromToken("definitelyNotAType").Dispose());
        Program.Check("errors", "runtime works after type-token exception",
                      StageStillWorks());
        Program.CheckThrows<UsdException>(
            "errors", "garbage buffer open throws UsdException",
            () => UsdStage.OpenBuffer(
                new byte[] { 1, 2, 3, 4, 5 }, "usdc").Dispose());
        Program.Check("errors", "runtime works after garbage open",
                      StageStillWorks());
        using (var stage = UsdStage.CreateInMemory())
        {
            bool threw = false;
            try
            {
                using var bad = stage.DefinePrim("!!not a path!!", "Xform");
                obs["invalidDefinePrimValid"] = bad.IsValid();
            }
            catch (UsdException) { threw = true; }
            obs["invalidDefinePrimThrew"] = threw;
            Program.Check("errors", "invalid DefinePrim path handled",
                          StageStillWorks());
        }
        Program.CheckThrows<UsdException>(
            "errors", "missing WASI file throws UsdException",
            () => UsdStage.OpenWasi("data/does-not-exist.usdc").Dispose());
        Program.Check("errors", "runtime works after missing file",
                      StageStillWorks());

        // Half / uchar degradation (fixtures/types.usda).
        using (var stage = UsdStage.OpenWasi("fixtures/types.usda"))
        {
            using var prim = stage.GetPrimAtPath("/Types");
            using var half = prim.GetAttribute("halfVal");
            half.Get(out object? halfValue);
            obs["halfValue"] = Program.Canon(halfValue);
            obs["halfValueClrType"] = halfValue?.GetType().Name;
            Program.Check("errors", "half attr reads as float 1.5",
                halfValue is float f && f == 1.5f,
                $"got {halfValue} ({halfValue?.GetType().Name})");
            using var uchar = prim.GetAttribute("ucharVal");
            bool uok = uchar.Get(out object? ucharValue);
            obs["ucharGetOk"] = uok;
            obs["ucharValue"] = Program.Canon(ucharValue);
            obs["ucharValueClrType"] = ucharValue?.GetType().Name;
            Program.Check("errors",
                "uchar attr degrades cleanly (unknown or numeric)",
                uok && (ucharValue is UsdUnknownValue ||
                        ucharValue is not null),
                $"ok={uok} value={ucharValue}");
            using var half3 = prim.GetAttribute("half3Val");
            half3.Get(out object? half3Value);
            obs["half3Value"] = Program.Canon(half3Value);
            Program.Check("errors", "half3 attr reads as Vec3h",
                half3Value is Vec3h, $"got {half3Value}");
        }
        Program.Obs["errors"] = obs;
    }

    // ------------------------------------------------------------------ fuzz
    private static string CanonJson(object? v) =>
        JsonSerializer.Serialize(Program.Canon(v));

    internal static void Fuzz()
    {
        var rng = new Random(20261219);
        using var stage = UsdStage.CreateInMemory();
        using var prim = stage.DefinePrim("/Fuzz", "Xform");

        var cases = new (string Type, Func<object?> Gen)[]
        {
            ("bool", () => rng.Next(2) == 0),
            ("int", () => rng.Next(int.MinValue, int.MaxValue)),
            ("int64", () => rng.NextInt64()),
            ("uint", () => (uint)rng.NextInt64(0, uint.MaxValue)),
            ("uint64", () => (ulong)rng.NextInt64()),
            ("float", () => (float)(rng.NextDouble() * 2000 - 1000)),
            ("double", () => rng.NextDouble() * 2e6 - 1e6),
            ("string", () => RandomString(rng)),
            ("token", () => new UsdToken("tok_" + rng.Next(100000))),
            ("float3", () => new Vec3f(Rf(rng), Rf(rng), Rf(rng))),
            ("double3", () => new Vec3d(Rd(rng), Rd(rng), Rd(rng))),
            ("int3", () => new Vec3i(rng.Next(-1000, 1000),
                                     rng.Next(-1000, 1000),
                                     rng.Next(-1000, 1000))),
            ("matrix4d", () => new Matrix4d(
                Enumerable.Range(0, 16).Select(_ => Rd(rng)).ToArray())),
            ("quatd", () => new Quatd(Rd(rng),
                new Vec3d(Rd(rng), Rd(rng), Rd(rng)))),
            ("int[]", () => Enumerable.Range(0, rng.Next(0, 20))
                .Select(_ => rng.Next(-10000, 10000)).ToArray()),
            ("double[]", () => Enumerable.Range(0, rng.Next(0, 20))
                .Select(_ => Rd(rng)).ToArray()),
            ("token[]", () => Enumerable.Range(0, rng.Next(0, 10))
                .Select(_ => new UsdToken("t" + rng.Next(1000))).ToArray()),
            ("float3[]", () => Enumerable.Range(0, rng.Next(0, 20))
                .Select(_ => new Vec3f(Rf(rng), Rf(rng), Rf(rng)))
                .ToArray()),
            ("string[]", () => Enumerable.Range(0, rng.Next(0, 10))
                .Select(_ => RandomString(rng)).ToArray()),
        };

        const int iterationsPerType = 40;
        foreach (var (type, gen) in cases)
        {
            using var attr = CreateAttr(prim, "fuzz_" +
                type.Replace("[", "").Replace("]", "Array"), type);
            int bad = 0;
            string firstBad = "";
            for (int i = 0; i < iterationsPerType; i++)
            {
                object? value = gen();
                object? back = null;
                if (!attr.Set(value) || !attr.Get(out back) ||
                    CanonJson(back) != CanonJson(value))
                {
                    bad++;
                    if (firstBad == "")
                        firstBad = $"in={CanonJson(value)} " +
                                   $"out={CanonJson(back)}";
                }
            }
            Program.Check("fuzz",
                $"{type} round-trip x{iterationsPerType} exact",
                bad == 0, $"{bad} bad; {firstBad}");
        }
    }

    private static float Rf(Random rng) => (float)(rng.NextDouble() * 200 - 100);
    private static double Rd(Random rng) => rng.NextDouble() * 200 - 100;

    private static string RandomString(Random rng)
    {
        const string alphabet = "abcXYZ 09_-.☃éあ";
        int len = rng.Next(0, 40);
        return new string(Enumerable.Range(0, len)
            .Select(_ => alphabet[rng.Next(alphabet.Length)]).ToArray());
    }

    // ----------------------------------------------------------- random scene
    internal static void RandomScene()
    {
        var rng = new Random(424242);
        const int primCount = 200;
        double checksum = 0;
        int attrCount = 0;
        double firstScore = 0, lastScore = 0;
        string usda;
        using (var stage = UsdStage.CreateInMemory())
        {
            using var root = stage.DefinePrim("/Random", "Xform");
            for (int i = 0; i < primCount; i++)
            {
                using var prim = stage.DefinePrim(
                    $"/Random/Prim{i}", i % 3 == 0 ? "Cube" : "Xform");
                double score = Math.Round(rng.NextDouble() * 1000, 6);
                if (i == 0) firstScore = score;
                if (i == primCount - 1) lastScore = score;
                checksum += score + i;
                using (var index = CreateAttr(prim, "index", "int"))
                { index.Set(i); attrCount++; }
                using (var scoreAttr = CreateAttr(prim, "score", "double"))
                { scoreAttr.Set(score); attrCount++; }
                using (var label = CreateAttr(prim, "label", "token"))
                { label.Set(new UsdToken("prim_" + i)); attrCount++; }
                using (var points = CreateAttr(prim, "points", "float3[]"))
                {
                    points.Set(new[]
                    {
                        new Vec3f(i, i + 0.5f, -i),
                        new Vec3f(-i, 0, i * 0.25f),
                    });
                    attrCount++;
                }
            }
            Program.Check("random-scene", "export random scene",
                stage.ExportToString(out usda));
        }
        File.WriteAllText(Path.Combine(Program.WorkDir, "cs-random.usda"),
                          usda);

        // Reopen and verify checksum through the typed API.
        double verify = 0;
        int verifyPrims = 0;
        using (var stage = UsdStage.OpenBuffer(
                   System.Text.Encoding.UTF8.GetBytes(usda), "usda"))
        {
            foreach (UsdPrim prim in stage.TraverseAll())
            {
                using (prim)
                {
                    if (!prim.GetPath().StartsWith("/Random/Prim")) continue;
                    verifyPrims++;
                    using var index = prim.GetAttribute("index");
                    using var score = prim.GetAttribute("score");
                    verify += index.Get<int>() + score.Get<double>();
                }
            }
        }
        Program.Check("random-scene", "reopened prim count",
                      verifyPrims == primCount, $"got {verifyPrims}");
        Program.Check("random-scene", "reopened checksum exact",
                      Math.Abs(verify - checksum) < 1e-6,
                      $"{verify} vs {checksum}");
        // Observation shape mirrors oracle.py verify-csharp exactly:
        // attrCount = sum of GetAttributes() over /Random children
        // (includes schema attributes), samples are attr observations.
        long totalAttrs = 0;
        Dictionary<string, object?>? first = null, last = null;
        using (var stage = UsdStage.OpenBuffer(
                   System.Text.Encoding.UTF8.GetBytes(usda), "usda"))
        {
            // Generated API has no GetChildren (range return excluded);
            // filter TraverseAll by path depth instead.
            var children = stage.TraverseAll()
                .Where(p => p.GetPath().StartsWith("/Random/") &&
                            !p.GetPath()["/Random/".Length..].Contains('/'))
                .ToList();
            children.Sort((a, b) =>
                string.CompareOrdinal(a.GetPath(), b.GetPath()));
            foreach (UsdPrim child in children)
            {
                var attrs = child.GetAttributes();
                totalAttrs += attrs.Count;
                foreach (UsdAttribute a in attrs) a.Dispose();
            }
            Dictionary<string, object?> Sample(UsdPrim p)
            {
                using var score = p.GetAttribute("score");
                using var index = p.GetAttribute("index");
                return D(("path", p.GetPath()),
                         ("score", Program.AttrObs(score)),
                         ("index", Program.AttrObs(index)));
            }
            first = Sample(children[0]);
            last = Sample(children[^1]);
            foreach (UsdPrim child in children) child.Dispose();
        }
        Program.Obs["random"] = D(
            ("primCount", primCount), ("attrCount", totalAttrs),
            ("checksum", checksum), ("first", first), ("last", last));
    }
}
