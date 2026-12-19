// Real open-source USD assets: generic observations mirrored by
// asset_oracle.py (pxr). Assets are fetched by fetch_assets.py into a
// cache outside the repo; run_tests.sh symlinks the cache into the WASI
// preopen as assets-cache/ and passes a guest manifest.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using UsdWasmSharp;

namespace UsdWasmSharp.Tests;

internal static class Assets
{
    private static Dictionary<string, object?> D(
        params (string, object?)[] e) => Program.Dict(e);

    internal static void Run(string guestManifestPath)
    {
        var obs = D();
        using var doc = JsonDocument.Parse(
            File.ReadAllText(guestManifestPath));
        foreach (var entry in doc.RootElement.EnumerateArray())
        {
            string id = entry.GetProperty("id").GetString()!;
            string guestPath = entry.GetProperty("guestPath").GetString()!;
            try
            {
                obs[id] = ObserveAsset(guestPath);
                Program.Check("assets", $"{id} opens and reads", true);
            }
            catch (Exception e)
            {
                obs[id] = D(("error", $"{e.GetType().Name}: {e.Message}"));
                Program.Check("assets", $"{id} opens and reads", false,
                              e.Message);
            }
        }
        Program.Obs["assets"] = obs;
    }

    private static Dictionary<string, object?> ObserveAsset(string guestPath)
    {
        using var stage = UsdStage.Open("/data/" + guestPath);
        if (!stage.IsValid())
            throw new UsdException("stage invalid after Open");

        var typeHist = new SortedDictionary<string, int>();
        var firstPaths = new List<string>();
        int primCount = 0;
        int compRefs = 0, compPayloads = 0, compVariants = 0,
            compInherits = 0, compSpecializes = 0;
        int attrTotal = 0, attrValued = 0, attrTimeSampled = 0;
        var attrTypeHist = new SortedDictionary<string, int>();
        var representative = new List<(string Path, string Name,
            Dictionary<string, object?> Obs)>();
        (string Path, string Name, string Type, int Length,
            double Checksum)? largest = null;

        foreach (UsdPrim prim in stage.TraverseAll())
        {
            using (prim)
            {
                primCount++;
                string path = prim.GetPath();
                if (firstPaths.Count < 20) firstPaths.Add(path);
                string type = prim.GetTypeName();
                typeHist[type] = typeHist.GetValueOrDefault(type) + 1;
                if (prim.HasAuthoredReferences()) compRefs++;
                if (prim.HasAuthoredPayloads()) compPayloads++;
                if (prim.HasVariantSets()) compVariants++;
                if (prim.HasAuthoredInherits()) compInherits++;
                if (prim.HasAuthoredSpecializes()) compSpecializes++;
                foreach (UsdAttribute attr in prim.GetAttributes())
                {
                    using (attr)
                    {
                        attrTotal++;
                        using var tn = attr.GetTypeName();
                        string token = tn.GetAsToken();
                        attrTypeHist[token] =
                            attrTypeHist.GetValueOrDefault(token) + 1;
                        if (attr.GetNumTimeSamples() > 0) attrTimeSampled++;
                        if (attr.HasValue()) attrValued++;
                        if (!attr.Get(out object? value) || value is null)
                            continue;
                        if (value is Array arr)
                        {
                            string attrName = attr.GetName();
                            if (largest == null ||
                                arr.Length > largest.Value.Length ||
                                (arr.Length == largest.Value.Length &&
                                 (string.CompareOrdinal(path,
                                      largest.Value.Path) < 0 ||
                                  (path == largest.Value.Path &&
                                   string.CompareOrdinal(attrName,
                                       largest.Value.Name) < 0))))
                            {
                                double checksum = IsNumericArray(value)
                                    ? NumericChecksum(value) : arr.Length;
                                largest = (path, attrName, token,
                                           arr.Length, checksum);
                            }
                            if (arr.Length <= 16)
                                representative.Add((path, attr.GetName(),
                                    D(("path", attr.GetPath()),
                                      ("type", token),
                                      ("value", Program.Canon(value)))));
                        }
                        else
                        {
                            representative.Add((path, attr.GetName(),
                                D(("path", attr.GetPath()), ("type", token),
                                  ("value", Program.Canon(value)))));
                        }
                    }
                }
            }
        }
        representative.Sort((a, b) =>
        {
            int c = string.CompareOrdinal(a.Path, b.Path);
            return c != 0 ? c : string.CompareOrdinal(a.Name, b.Name);
        });

        string? defaultPrim = null;
        using (var dp = stage.GetDefaultPrim())
            if (dp.IsValid()) defaultPrim = dp.GetPath();
        object? upAxis = stage.HasAuthoredMetadata("upAxis") &&
                stage.GetMetadata("upAxis", out object? ua)
            ? ua is UsdToken tok ? tok.Value : ua?.ToString() : null;
        object? metersPerUnit =
            stage.HasAuthoredMetadata("metersPerUnit") &&
            stage.GetMetadata("metersPerUnit", out object? mpu)
                ? Convert.ToDouble(mpu) : null;

        int subLayerCount;
        using (var rootLayer = stage.GetRootLayer())
            subLayerCount = (int)rootLayer.GetNumSubLayerPaths();
        // Note: generated API has no UsdStage.GetLayerStack (excluded
        // vector<SdfLayerHandle> return), so no layer-stack observation.

        // Flatten round-trip.
        using var flatLayer = stage.Flatten();
        flatLayer.ExportToString(out string flatText);
        flatText = CanonicalizeFlatten(flatText, "/data/" + guestPath);
        byte[] flatBytes = Encoding.UTF8.GetBytes(flatText);
        string flatSha = Convert.ToHexString(
            SHA256.HashData(flatBytes)).ToLowerInvariant();
        var flatHist = new SortedDictionary<string, int>();
        int flatPrims = 0;
        using (var flatStage = UsdStage.Open(flatLayer))
        {
            foreach (UsdPrim prim in flatStage.TraverseAll())
            {
                using (prim)
                {
                    flatPrims++;
                    string t = prim.GetTypeName();
                    flatHist[t] = flatHist.GetValueOrDefault(t) + 1;
                }
            }
        }

        return D(
            ("primCount", primCount),
            ("typeHistogram", HistObs(typeHist)),
            ("firstPaths", firstPaths.ToArray()),
            ("defaultPrim", defaultPrim),
            ("startTimeCode", stage.GetStartTimeCode()),
            ("endTimeCode", stage.GetEndTimeCode()),
            ("timeCodesPerSecond", stage.GetTimeCodesPerSecond()),
            ("upAxis", upAxis),
            ("metersPerUnit", metersPerUnit),
            ("compositionCounts", D(
                ("references", compRefs), ("payloads", compPayloads),
                ("variantSets", compVariants), ("inherits", compInherits),
                ("specializes", compSpecializes))),
            ("attrStats", D(
                ("total", attrTotal), ("valued", attrValued),
                ("timeSampled", attrTimeSampled),
                ("typeHistogram", HistObs(attrTypeHist)))),
            ("representativeAttrs",
                representative.Take(12).Select(r => (object?)r.Obs)
                    .ToArray()),
            ("largeArraySummary", largest == null ? null : D(
                ("path", largest.Value.Path + "." + largest.Value.Name),
                ("type", largest.Value.Type),
                ("length", largest.Value.Length),
                ("checksum", largest.Value.Checksum))),
            ("rootLayer", D(("subLayerCount", subLayerCount))),
            ("flatten", D(
                ("primCount", flatPrims),
                ("typeHistogram", HistObs(flatHist)),
                ("exportLength", flatText.Length),
                ("exportSha256", flatSha))));
    }

    // Identical to asset_oracle.py flatten canonicalization.
    private static string CanonicalizeFlatten(string export, string rootId)
    {
        export = export.Replace(rootId, "<rootLayer>");
        export = Regex.Replace(export, "@/[^@]*/([^/@]+)@", "@$1@");
        export = Regex.Replace(export, "@anon:0x[0-9a-fA-F]+:",
                               "@anon:ADDR:");
        export = Regex.Replace(export, @"Flattened_Prototype_\d+",
                               "Flattened_Prototype_N");
        var lines = export.Split('\n');
        Array.Sort(lines, StringComparer.Ordinal);
        return string.Join("\n", lines);
    }

    private static bool IsNumericArray(object value)
    {
        if (value is not Array arr) return false;
        Type elem = arr.GetType().GetElementType()!;
        return elem != typeof(string) && elem != typeof(UsdToken) &&
               elem != typeof(UsdAssetPath) && elem != typeof(SdfPath);
    }

    private static Dictionary<string, object?> HistObs(
        SortedDictionary<string, int> hist)
    {
        var d = D();
        foreach (var (k, v) in hist) d[k] = v;
        return d;
    }

    private static double NumericChecksum(object? value)
    {
        switch (value)
        {
            case bool b: return b ? 1 : 0;
            case int or long or uint or ulong or float or double:
                return Convert.ToDouble(value);
            case Vec2f v: return v.X + v.Y;
            case Vec3f v: return v.X + v.Y + v.Z;
            case Vec4f v: return v.X + v.Y + v.Z + v.W;
            case Vec2d v: return v.X + v.Y;
            case Vec3d v: return v.X + v.Y + v.Z;
            case Vec4d v: return v.X + v.Y + v.Z + v.W;
            case Vec2i v: return v.X + v.Y;
            case Vec3i v: return v.X + v.Y + v.Z;
            case Vec4i v: return v.X + v.Y + v.Z + v.W;
            case Vec2h v: return v.X + v.Y;
            case Vec3h v: return v.X + v.Y + v.Z;
            case Vec4h v: return v.X + v.Y + v.Z + v.W;
            case Matrix4d m: return m.Elements.Sum();
            case Matrix3d m: return m.Elements.Sum();
            case Matrix2d m: return m.Elements.Sum();
            case Matrix4f m: return m.Elements.Sum();
            case Matrix3f m: return m.Elements.Sum();
            case Matrix2f m: return m.Elements.Sum();
            case Quatf q: return q.Real + q.Imaginary.X + q.Imaginary.Y +
                                 q.Imaginary.Z;
            case Quatd q: return q.Real + q.Imaginary.X + q.Imaginary.Y +
                                 q.Imaginary.Z;
            case System.Collections.IEnumerable seq:
                double sum = 0;
                foreach (object? item in seq) sum += NumericChecksum(item);
                return sum;
            default: return 0;
        }
    }
}
