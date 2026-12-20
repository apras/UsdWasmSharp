// UsdWasmSharp.Imaging tests: extraction vs pxr ground truth.
//
// Usage: ImagingTests <module.wasm> <dataDir> <cachePath> <workDir>
//   dataDir: scene.usdc/truth.json + teapot.usdc/teapot_truth.json
//   workDir: instancing.usdc/instancing_truth.json (make_instancing.py)
//
// The scene suite ports the imaging spike's 58-check verification to
// the public API and extends it (primvars, instancing, unsupported
// reporting, error path). Exit code is non-zero on any failure.
using System.Text.Json;
using UsdWasmSharp.Imaging;

string wasm = args[0], dataDir = args[1], cache = args[2], workDir = args[3];

int checks = 0, failures = 0;
void Check(bool ok, string what)
{
    checks++;
    if (!ok) { failures++; Console.WriteLine($"  FAIL: {what}"); }
}
bool Near(double a, double b, double tol) => Math.Abs(a - b) <= tol;
bool VecNear(IReadOnlyList<double> a, JsonElement b, double tol)
{
    if (a.Count != b.GetArrayLength()) return false;
    for (int i = 0; i < a.Count; i++)
        if (!Near(a[i], b[i].GetDouble(), tol)) return false;
    return true;
}
double[] Arr(JsonElement e) =>
    e.EnumerateArray().Select(x => x.GetDouble()).ToArray();

ImagingRuntime.Initialize(new ImagingOptions
{
    WasmPath = wasm,
    ModuleCachePath = cache,
});

try
{
    // ------------------------------------------------------------ scene
    Console.WriteLine("== scene (spike suite, public API) ==");
    using (var truthDoc = JsonDocument.Parse(
               File.ReadAllText(Path.Combine(dataDir, "truth.json"))))
    {
        var truth = truthDoc.RootElement;
        var scene = ImagingStage.Open(
            Path.Combine(dataDir, "scene.usdc")).Extract();

        var tm = truth.GetProperty("meshes").EnumerateArray().ToList();
        Check(scene.Meshes.Count == tm.Count,
              $"mesh count {scene.Meshes.Count} == {tm.Count}");
        foreach (var t in tm)
        {
            string path = t.GetProperty("path").GetString()!;
            var m = scene.Meshes.FirstOrDefault(x => x.Path == path);
            Check(m != null, $"{path} present");
            if (m == null) continue;
            Check(m.Points.Length == t.GetProperty("numPoints").GetInt32(),
                  $"{path} numPoints");
            Check(m.FaceVertexCounts.Length ==
                  t.GetProperty("numFaces").GetInt32(), $"{path} numFaces");
            Check(m.FaceVertexIndices.Length ==
                  t.GetProperty("numIndices").GetInt32(), $"{path} numIndices");
            Check(m.Normals.Length ==
                  t.GetProperty("normalsCount").GetInt32(),
                  $"{path} normalsCount");
            Check(m.NormalsInterpolation ==
                  t.GetProperty("normalsInterpolation").GetString(),
                  $"{path} normalsInterpolation");
            Check(VecNear(m.BoundsMin, t.GetProperty("localBBoxMin"), 1e-5),
                  $"{path} bboxMin");
            Check(VecNear(m.BoundsMax, t.GetProperty("localBBoxMax"), 1e-5),
                  $"{path} bboxMax");
            Check(VecNear(m.WorldTransform,
                          t.GetProperty("worldTransform"), 1e-6),
                  $"{path} worldTransform");
            Check(m.MaterialPath == t.GetProperty("material").GetString(),
                  $"{path} material binding");
            var ps = t.GetProperty("pointsSum").EnumerateArray()
                      .Select(x => x.GetDouble()).ToArray();
            Check(Near(m.Points.Sum(p => (double)p.X), ps[0], 1e-3) &&
                  Near(m.Points.Sum(p => (double)p.Y), ps[1], 1e-3) &&
                  Near(m.Points.Sum(p => (double)p.Z), ps[2], 1e-3),
                  $"{path} points checksum");
            Check(m.FaceVertexIndices.Sum() ==
                  t.GetProperty("indicesSum").GetInt64(),
                  $"{path} indices checksum");
            Check(m.FaceVertexCounts.Sum() ==
                  t.GetProperty("faceCountsSum").GetInt64(),
                  $"{path} faceCounts checksum");
        }

        var tmat = truth.GetProperty("materials").EnumerateArray().ToList();
        Check(scene.Materials.Count == tmat.Count,
              $"material count {scene.Materials.Count} == {tmat.Count}");
        foreach (var t in tmat)
        {
            string path = t.GetProperty("path").GetString()!;
            var mat = scene.FindMaterial(path);
            Check(mat != null, $"{path} material present");
            var ps = mat?.PreviewSurface();
            Check(ps != null, $"{path} has UsdPreviewSurface node");
            if (ps == null) continue;
            var tp = t.GetProperty("params");
            Check(ps.DiffuseColor != null &&
                  VecNear(ps.DiffuseColor, tp.GetProperty("diffuseColor"),
                          1e-6),
                  $"{path} diffuseColor");
            Check(ps.Roughness.HasValue &&
                  Near(ps.Roughness.Value,
                       tp.GetProperty("roughness").GetDouble(), 1e-6),
                  $"{path} roughness");
            Check(ps.Metallic.HasValue &&
                  Near(ps.Metallic.Value,
                       tp.GetProperty("metallic").GetDouble(), 1e-6),
                  $"{path} metallic");
        }

        var tcam = truth.GetProperty("cameras").EnumerateArray().ToList();
        Check(scene.Cameras.Count == tcam.Count,
              $"camera count {scene.Cameras.Count} == {tcam.Count}");
        foreach (var t in tcam)
        {
            string path = t.GetProperty("path").GetString()!;
            var c = scene.Cameras.FirstOrDefault(x => x.Path == path);
            Check(c != null, $"{path} camera present");
            if (c == null) continue;
            Check(Near(c.FocalLengthMillimeters,
                       t.GetProperty("focalLength").GetDouble(), 1e-3),
                  $"{path} focalLength");
            Check(Near(c.HorizontalApertureMillimeters,
                       t.GetProperty("horizontalAperture").GetDouble(), 1e-3),
                  $"{path} horizontalAperture");
            Check(Near(c.VerticalApertureMillimeters,
                       t.GetProperty("verticalAperture").GetDouble(), 1e-3),
                  $"{path} verticalAperture");
            Check(Near(c.FocusDistance,
                       t.GetProperty("focusDistance").GetDouble(), 1e-4),
                  $"{path} focusDistance");
            Check(Near(c.FStop, t.GetProperty("fStop").GetDouble(), 1e-4),
                  $"{path} fStop");
            Check(VecNear(c.WorldTransform,
                          t.GetProperty("worldTransform"), 1e-6),
                  $"{path} camera transform");
            Check(VecNear(c.Projection, t.GetProperty("projection"), 1e-3),
                  $"{path} projection");
        }

        var tlight = truth.GetProperty("lights").EnumerateArray().ToList();
        Check(scene.Lights.Count == tlight.Count,
              $"light count {scene.Lights.Count} == {tlight.Count}");
        foreach (var t in tlight)
        {
            string path = t.GetProperty("path").GetString()!;
            var l = scene.Lights.FirstOrDefault(x => x.Path == path);
            Check(l != null, $"{path} light present");
            if (l == null) continue;
            // Hydra typeId is the camelCase form of the schema name
            // (distantLight vs DistantLight in the pxr truth).
            Check(string.Equals(l.Type, t.GetProperty("type").GetString(),
                                StringComparison.OrdinalIgnoreCase),
                  $"{path} light type ({l.Type})");
            Check(l.Parameters.TryGetValue("intensity", out var inten) &&
                  Near(inten.GetDouble(),
                       t.GetProperty("intensity").GetDouble(), 1e-3),
                  $"{path} intensity");
            Check(l.Parameters.TryGetValue("color", out var col) &&
                  VecNear(Arr(col), t.GetProperty("color"), 1e-6),
                  $"{path} color");
            if (t.TryGetProperty("angle", out var ang))
                Check(l.Parameters.TryGetValue("angle", out var a2) &&
                      Near(a2.GetDouble(), ang.GetDouble(), 1e-4),
                      $"{path} angle");
            if (t.TryGetProperty("radius", out var rad))
                Check(l.Parameters.TryGetValue("radius", out var r2) &&
                      Near(r2.GetDouble(), rad.GetDouble(), 1e-4),
                      $"{path} radius");
            Check(VecNear(l.WorldTransform,
                          t.GetProperty("worldTransform"), 1e-6),
                  $"{path} light transform");
        }
        Console.WriteLine($"scene checks so far: {checks}, failures: {failures}");
    }

    // --------------------------------------- repeated extraction (same
    // process, same instance: teardown order regression check)
    {
        var again = ImagingStage.Open(
            Path.Combine(dataDir, "scene.usdc")).Extract();
        Check(again.Meshes.Count == 2 && again.Lights.Count == 2,
              "second extraction in the same process works");
    }

    // ------------------------------------------------------------ teapot
    Console.WriteLine("== teapot (usd-wg CC0, flattened) ==");
    using (var truthDoc = JsonDocument.Parse(
               File.ReadAllText(Path.Combine(dataDir, "teapot_truth.json"))))
    {
        var truth = truthDoc.RootElement;
        var t = truth.GetProperty("meshes")[0];
        var scene = ImagingStage.Open(
            Path.Combine(dataDir, "teapot.usdc")).Extract();
        Check(scene.Meshes.Count == 1, "teapot mesh count == 1");
        var m = scene.Meshes[0];
        Check(m.Points.Length == t.GetProperty("numPoints").GetInt32(),
              "teapot numPoints");
        Check(m.FaceVertexIndices.Sum() ==
              t.GetProperty("indicesSum").GetInt64(), "teapot indices checksum");
        Check(m.FaceVertexCounts.Sum() ==
              t.GetProperty("faceCountsSum").GetInt64(),
              "teapot faceCounts checksum");
        var ps = t.GetProperty("pointsSum").EnumerateArray()
                  .Select(x => x.GetDouble()).ToArray();
        Check(Near(m.Points.Sum(p => (double)p.X), ps[0], 1e-2) &&
              Near(m.Points.Sum(p => (double)p.Y), ps[1], 1e-2) &&
              Near(m.Points.Sum(p => (double)p.Z), ps[2], 1e-2),
              "teapot points checksum");
        Check(VecNear(m.BoundsMin, t.GetProperty("localBBoxMin"), 1e-5),
              "teapot bboxMin");
        Check(VecNear(m.BoundsMax, t.GetProperty("localBBoxMax"), 1e-5),
              "teapot bboxMax");
        Check(m.MaterialPath == t.GetProperty("material").GetString(),
              "teapot material binding");
        // Hydra semantics, documented in IMAGING-SPIKE.md: only *bound*
        // materials are populated (truth lists 2 authored materials).
        Check(scene.Materials.Count == 1 &&
              scene.Materials[0].Path == m.MaterialPath,
              "teapot: only the bound material is populated");
        Check(m.Normals.Length == 0,
              "teapot: no authored normals -> none extracted");
    }

    // ------------------------------------------------------- instancing
    Console.WriteLine("== instancing + primvars + unsupported ==");
    using (var truthDoc = JsonDocument.Parse(
               File.ReadAllText(Path.Combine(workDir,
                                             "instancing_truth.json"))))
    {
        var truth = truthDoc.RootElement;
        var scene = ImagingStage.Open(
            Path.Combine(workDir, "instancing.usdc")).Extract();
        string meshPath = truth.GetProperty("meshPath").GetString()!;
        string instancerPath = truth.GetProperty("instancerPath").GetString()!;
        // Hydra represents an instanced prototype as its own rprim
        // under an instancer-scoped id (e.g. /World/Copies/proto0_Box_id0);
        // the plain prototype prim is extracted separately, uninstanced.
        var plain = scene.Meshes.FirstOrDefault(x => x.Path == meshPath);
        Check(plain != null && plain.InstancerPath == "",
              $"{meshPath} prototype also extracted uninstanced");
        var m = scene.Meshes.FirstOrDefault(
            x => x.InstancerPath == instancerPath);
        Check(m != null, $"instanced rprim for {instancerPath} present");
        if (m != null)
        {
            var wantIdx = truth.GetProperty("instanceIndices")
                .EnumerateArray().Select(x => x.GetInt32()).ToArray();
            Check(m.InstanceIndices.SequenceEqual(wantIdx),
                  $"instance indices [{string.Join(",", m.InstanceIndices)}]");
            var wantXf = truth.GetProperty("instanceWorldTransforms");
            Check(m.InstanceWorldTransforms.Count == wantXf.GetArrayLength(),
                  $"instance world transform count " +
                  $"{m.InstanceWorldTransforms.Count}");
            for (int i = 0; i < Math.Min(m.InstanceWorldTransforms.Count,
                                         wantXf.GetArrayLength()); i++)
                Check(VecNear(m.InstanceWorldTransforms[i], wantXf[i], 1e-6),
                      $"instance world transform [{i}]");
            var trans = m.InstancePrimvars.FirstOrDefault(
                p => p.Name == "hydra:instanceTranslations");
            Check(trans != null && trans.Values.HasValue,
                  "instanceTranslations primvar captured");
            if (trans?.Values is { } tv)
            {
                var wantT = truth.GetProperty("instanceTranslations");
                Check(tv.GetArrayLength() == wantT.GetArrayLength() &&
                      Enumerable.Range(0, tv.GetArrayLength()).All(i =>
                          VecNear(Arr(tv[i]), wantT[i], 1e-6)),
                      "instanceTranslations values");
            }
            var temp = m.Primvars.FirstOrDefault(p => p.Name == "temperature");
            Check(temp != null, "temperature primvar present");
            if (temp != null)
            {
                var tt = truth.GetProperty("temperature");
                Check(temp.Interpolation ==
                      tt.GetProperty("interpolation").GetString(),
                      "temperature interpolation");
                // TypeName is the Vt/Hydra type name (VtArray<float>),
                // not the Sdf type name (float[]) in the truth file.
                Check(temp.TypeName.Contains("float"),
                      $"temperature typeName ({temp.TypeName})");
                Check(temp.Values.HasValue &&
                      VecNear(Arr(temp.Values.Value),
                              tt.GetProperty("values"), 1e-6),
                      "temperature values");
            }
            var dc = m.Primvars.FirstOrDefault(p => p.Name == "displayColor");
            Check(dc != null && dc.Interpolation == "constant" &&
                  dc.Values.HasValue,
                  "displayColor constant primvar captured");
        }
        foreach (var u in truth.GetProperty("unsupported").EnumerateArray())
        {
            string path = u.GetProperty("path").GetString()!;
            string type = u.GetProperty("type").GetString()!;
            Check(scene.Unsupported.Any(x => x.Path == path &&
                                             x.TypeName == type &&
                                             x.Reason.Length > 0),
                  $"unsupported reported: {path} ({type})");
        }
    }

    // ---------------------------------------------------------- errors
    Console.WriteLine("== error path ==");
    try
    {
        ImagingStage.OpenBytes(new byte[] { 1, 2, 3 }, "usdc").Extract();
        Check(false, "garbage bytes must throw");
    }
    catch (ImagingException)
    {
        Check(true, "garbage bytes throw ImagingException");
    }
}
finally
{
    ImagingRuntime.Shutdown();
}

Console.WriteLine($"== {checks - failures}/{checks} checks passed ==");
return failures == 0 ? 0 : 1;
