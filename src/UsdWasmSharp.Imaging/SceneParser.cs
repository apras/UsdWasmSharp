// SceneParser: native summary JSON + raw geometry buffers ->
// ExtractedScene. Hand-written on purpose: the JSON ABI is the
// hand-written side of the imaging contract, while the records it
// fills are generated from tools/imaging-model.json.
using System.Text.Json;

namespace UsdWasmSharp.Imaging;

internal static class SceneParser
{
    internal static ExtractedScene Parse(JsonElement root,
                                         ImagingInstance instance)
    {
        var meshes = new List<ExtractedMesh>();
        int mi = 0;
        foreach (var m in Arr(root, "meshes"))
        {
            int numPoints = Int(m, "numPoints");
            int numNormals = Int(m, "numNormals");
            int numIndices = Int(m, "numIndices");
            int numFaces = Int(m, "numFaces");
            meshes.Add(new ExtractedMesh(
                Path: Str(m, "path"),
                MaterialPath: Str(m, "material"),
                Points: instance.Points(mi, numPoints),
                Normals: instance.Normals(mi, numNormals),
                NormalsInterpolation: Str(m, "normalsInterpolation"),
                FaceVertexCounts: instance.FaceCounts(mi, numFaces),
                FaceVertexIndices: instance.Indices(mi, numIndices),
                Orientation: Str(m, "orientation"),
                BoundsMin: Doubles(m, "bboxMin"),
                BoundsMax: Doubles(m, "bboxMax"),
                WorldTransform: Doubles(m, "transform"),
                Primvars: Primvars(m, "primvars"),
                InstancerPath: Str(m, "instancer"),
                InstanceIndices: Ints(m, "instanceIndices"),
                InstancePrimvars: Primvars(m, "instancePrimvars"),
                InstanceWorldTransforms: Arr(m, "instanceWorldTransforms")
                    .Select(DoublesRaw).ToList()));
            mi++;
        }

        var materials = new List<ExtractedMaterial>();
        foreach (var m in Arr(root, "materials"))
        {
            var networks = new Dictionary<string, ExtractedMaterialNetwork>();
            if (m.TryGetProperty("networks", out var nets) &&
                nets.ValueKind == JsonValueKind.Object)
            {
                foreach (var ctx in nets.EnumerateObject())
                {
                    var nodes = new List<ExtractedMaterialNode>();
                    foreach (var n in Arr(ctx.Value, "nodes"))
                    {
                        nodes.Add(new ExtractedMaterialNode(
                            Path: Str(n, "path"),
                            Identifier: Str(n, "identifier"),
                            Parameters: ParamDict(n, "params")));
                    }
                    networks[ctx.Name] = new ExtractedMaterialNetwork(nodes);
                }
            }
            materials.Add(new ExtractedMaterial(Str(m, "path"), networks));
        }

        var cameras = new List<ExtractedCamera>();
        foreach (var c in Arr(root, "cameras"))
        {
            cameras.Add(new ExtractedCamera(
                Path: Str(c, "path"),
                WorldTransform: Doubles(c, "transform"),
                Projection: Doubles(c, "projection"),
                FocalLength: Dbl(c, "focalLength"),
                HorizontalAperture: Dbl(c, "horizontalAperture"),
                VerticalAperture: Dbl(c, "verticalAperture"),
                FocusDistance: Dbl(c, "focusDistance"),
                FStop: Dbl(c, "fStop")));
        }

        var lights = new List<ExtractedLight>();
        foreach (var l in Arr(root, "lights"))
        {
            lights.Add(new ExtractedLight(
                Path: Str(l, "path"),
                Type: Str(l, "type"),
                WorldTransform: Doubles(l, "transform"),
                Parameters: ParamDict(l, "params")));
        }

        var unsupported = new List<UnsupportedPrim>();
        foreach (var u in Arr(root, "unsupported"))
        {
            unsupported.Add(new UnsupportedPrim(
                Str(u, "path"), Str(u, "type"), Str(u, "reason")));
        }

        return new ExtractedScene(
            RprimCount: Int(root, "rprimCount"),
            SprimCount: Int(root, "sprimCount"),
            Meshes: meshes,
            Materials: materials,
            Cameras: cameras,
            Lights: lights,
            Unsupported: unsupported);
    }

    private static List<ExtractedPrimvar> Primvars(JsonElement parent,
                                                   string name)
    {
        var outp = new List<ExtractedPrimvar>();
        foreach (var p in Arr(parent, name))
        {
            JsonElement? values = null;
            if (p.TryGetProperty("values", out var v) &&
                v.ValueKind != JsonValueKind.Null)
                values = v.Clone();
            string? reason = null;
            if (p.TryGetProperty("unsupportedReason", out var r) &&
                r.ValueKind == JsonValueKind.String)
                reason = r.GetString();
            outp.Add(new ExtractedPrimvar(
                Name: Str(p, "name"),
                Interpolation: Str(p, "interpolation"),
                Role: Str(p, "role"),
                TypeName: Str(p, "typeName"),
                ElementSize: Int(p, "elementSize"),
                Indexed: p.TryGetProperty("indexed", out var ix) &&
                         ix.ValueKind == JsonValueKind.True,
                Indices: Ints(p, "indices"),
                Values: values,
                UnsupportedReason: reason));
        }
        return outp;
    }

    private static Dictionary<string, JsonElement> ParamDict(
        JsonElement parent, string name)
    {
        var outp = new Dictionary<string, JsonElement>();
        if (parent.TryGetProperty(name, out var o) &&
            o.ValueKind == JsonValueKind.Object)
        {
            foreach (var kv in o.EnumerateObject())
                outp[kv.Name] = kv.Value.Clone();
        }
        return outp;
    }

    private static IEnumerable<JsonElement> Arr(JsonElement parent, string name)
    {
        if (parent.TryGetProperty(name, out var a) &&
            a.ValueKind == JsonValueKind.Array)
            return a.EnumerateArray().ToList();
        return Enumerable.Empty<JsonElement>();
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? "" : "";

    private static int Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetInt32() : 0;

    private static double Dbl(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetDouble() : 0;

    private static double[] Doubles(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? DoublesRaw(v) : Array.Empty<double>();

    private static double[] DoublesRaw(JsonElement v) =>
        v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Select(x => x.GetDouble()).ToArray()
            : Array.Empty<double>();

    private static int[] Ints(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Select(x => x.GetInt32()).ToArray()
            : Array.Empty<int>();
}
