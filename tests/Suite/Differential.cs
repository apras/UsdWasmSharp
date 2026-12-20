// Differential observations: equivalent operations are performed by
// oracle.py through Python pxr; compare.py diffs the canonical JSON.
// Observation schema and authored values mirror oracle.py exactly.
using UsdWasmSharp;

namespace UsdWasmSharp.Tests;

internal static class Differential
{
    private static Dictionary<string, object?> D(
        params (string, object?)[] e) => Program.Dict(e);

    private static void SetAttr(UsdAttribute attr, object? value, string area)
    {
        bool ok = attr.Set(value);
        Program.Check(area, $"Set {attr.GetPath()}", ok);
    }

    private static UsdAttribute CreateAttr(UsdPrim prim, string name,
                                          string typeToken)
    {
        using var typeName = SdfValueTypeName.FromToken(typeToken);
        return prim.CreateAttribute(name, typeName, false);
    }

    private static Dictionary<string, object?> NamedAttrObs(
        UsdStage stage, string primPath, string attrName)
    {
        using var prim = stage.GetPrimAtPath(primPath);
        using var attr = prim.GetAttribute(attrName);
        return Program.AttrObs(attr);
    }

    private static object?[] TargetsObs(UsdRelationship rel)
    {
        rel.GetTargets(out var targets);
        return targets.Select(t => (object?)D(("$path", t))).ToArray();
    }

    // ------------------------------------------------------------- existing
    internal static void Existing()
    {
        var obs = D();
        using (var stage = UsdStage.OpenWasi("data/test.usdc"))
        {
            var prims = new List<object?>();
            var attrs = D();
            foreach (UsdPrim prim in stage.TraverseAll())
            {
                using (prim)
                {
                    string path = prim.GetPath();
                    prims.Add(new object?[] { path, prim.GetTypeName() });
                    var primAttrs = D();
                    foreach (UsdAttribute attr in prim.GetAttributes())
                    {
                        using (attr)
                            primAttrs[attr.GetName()] = Program.AttrObs(attr);
                    }
                    attrs[path] = primAttrs;
                }
            }
            obs["prims"] = prims.ToArray();
            obs["attrs"] = attrs;
            obs["cubeSize"] = NamedAttrObs(stage, "/World/Cube", "size");
            obs["sphereRadius"] =
                NamedAttrObs(stage, "/World/Sphere", "radius");
        }

        using (var stage = UsdStage.OpenWasi("data/big_test.usdc"))
        {
            var prims = stage.TraverseAll();
            int cubes = 0, points = 0;
            double sizeSum = 0, scoreSum = 0, pointsXSum = 0;
            string[]? attrNames = null;
            foreach (UsdPrim prim in prims)
            {
                using (prim)
                {
                    if (prim.GetTypeName() == "Cube")
                    {
                        cubes++;
                        if (attrNames == null)
                        {
                            var names = new List<string>();
                            foreach (UsdAttribute a in prim.GetAttributes())
                            {
                                using (a) names.Add(a.GetName());
                            }
                            names.Sort(StringComparer.Ordinal);
                            attrNames = names.ToArray();
                        }
                        using var size = prim.GetAttribute("size");
                        sizeSum += size.Get<double>();
                        using var score = prim.GetAttribute("score");
                        scoreSum += score.Get<double>();
                    }
                    using var pts = prim.GetAttribute("points");
                    if (pts.IsValid() && points == 0 &&
                        pts.Get(out object? pv) && pv is Vec3f[] arr)
                    {
                        points = arr.Length;
                        foreach (var p in arr) pointsXSum += p.X;
                    }
                }
            }
            obs["big"] = D(
                ("prims", prims.Count), ("cubes", cubes),
                ("sizeSum", sizeSum), ("scoreSum", scoreSum),
                ("points", points), ("pointsXSum", pointsXSum),
                ("attrNamesSample", attrNames));
        }
        Program.Obs["existing"] = obs;
    }

    // --------------------------------------------------------------- values
    internal static void Values()
    {
        var large = new Vec3f[50000];
        for (int i = 0; i < large.Length; i++)
            large[i] = new Vec3f(i % 1000, i % 100, i % 10);
        var matrix = new Matrix4d(
            Enumerable.Range(0, 16).Select(i => i * 0.5).ToArray());
        var matrix2 = new Matrix4d(new double[]
            { 1, 0, 0, 0, 0, 2, 0, 0, 0, 0, 3, 0, 10, 20, 30, 1 });
        var cases = new (string Name, string Type, object? Value)[]
        {
            ("boolVal", "bool", true),
            ("intVal", "int", -123456),
            ("int64Val", "int64", -5000000000L),
            ("uintVal", "uint", 4000000000u),
            ("uint64Val", "uint64", 12000000000000000000UL),
            ("floatVal", "float", 1.25f),
            ("doubleVal", "double", -9876.5),
            ("stringVal", "string", "hello\nworld ☃"),
            ("tokenVal", "token", new UsdToken("tokenValue")),
            ("assetVal", "asset", new UsdAssetPath("./textures/example.png")),
            ("vec2f", "float2", new Vec2f(1.5f, -2.5f)),
            ("vec3f", "float3", new Vec3f(1.5f, -2.5f, 3.25f)),
            ("vec4f", "float4", new Vec4f(1.5f, -2.5f, 3.25f, -4.75f)),
            ("vec2d", "double2", new Vec2d(100000.125, -200000.25)),
            ("vec3d", "double3", new Vec3d(1.125, -2.25, 3.375)),
            ("vec4d", "double4", new Vec4d(1.125, -2.25, 3.375, -4.5)),
            ("vec2i", "int2", new Vec2i(10, -20)),
            ("vec3i", "int3", new Vec3i(10, -20, 30)),
            ("vec4i", "int4", new Vec4i(10, -20, 30, -40)),
            ("matrix4d", "matrix4d", matrix),
            ("quatf", "quatf",
                new Quatf(0.5f, new Vec3f(0.5f, 0.5f, 0.5f))),
            ("quatd", "quatd", new Quatd(0.25, new Vec3d(0.5, -0.5, 0.75))),
            ("boolArray", "bool[]", new[] { true, false, true }),
            ("intArray", "int[]", new[] { 1, -2, 3 }),
            ("int64Array", "int64[]", new[] { 5000000000L, -6000000000L }),
            ("uintArray", "uint[]", new[] { 4000000000u, 5u }),
            ("uint64Array", "uint64[]",
                new[] { 12000000000000000000UL, 7UL }),
            ("floatArray", "float[]", new[] { 1.25f, -2.5f }),
            ("doubleArray", "double[]", new[] { 1.125, -9876.5 }),
            ("stringArray", "string[]", new[] { "a", "b\nc" }),
            ("tokenArray", "token[]",
                new[] { new UsdToken("alpha"), new UsdToken("beta") }),
            ("assetArray", "asset[]", new[]
                { new UsdAssetPath("./a.png"), new UsdAssetPath("./b.exr") }),
            ("vec3fArray", "float3[]", new[]
                { new Vec3f(1, 2, 3), new Vec3f(-4, 5.5f, 6) }),
            ("vec3dArray", "double3[]", new[]
                { new Vec3d(1.125, 2.25, 3.375),
                  new Vec3d(-4.5, 5.625, 6.75) }),
            ("vec3iArray", "int3[]", new[]
                { new Vec3i(1, 2, 3), new Vec3i(-4, 5, 6) }),
            ("matrix4dArray", "matrix4d[]", new[] { matrix, matrix2 }),
            ("emptyIntArray", "int[]", Array.Empty<int>()),
            ("emptyTokenArray", "token[]", Array.Empty<UsdToken>()),
            ("largeVec3fArray", "float3[]", large),
        };

        var obs = D();
        using var stage = UsdStage.CreateInMemory();
        using var prim = stage.DefinePrim("/Values", "Scope");
        foreach (var (name, type, value) in cases)
        {
            using var attr = CreateAttr(prim, name, type);
            SetAttr(attr, value, "values");
            if (name == "largeVec3fArray")
            {
                attr.Get(out object? v);
                var arr = (Vec3f[])v!;
                double xSum = 0;
                foreach (var p in arr) xSum += p.X;
                using var tn = attr.GetTypeName();
                obs[name] = D(("type", tn.GetAsToken()),
                              ("length", arr.Length), ("xSum", xSum),
                              ("first", Program.Canon(arr[0])),
                              ("last", Program.Canon(arr[^1])));
            }
            else
            {
                obs[name] = Program.AttrObs(attr);
            }
        }
        Program.Obs["values"] = obs;
    }

    private static Dictionary<string, object?> SetAndObs(
        UsdAttribute attr, object? value)
    {
        using (attr)
        {
            SetAttr(attr, value, "schemas");
            return Program.AttrObs(attr);
        }
    }

    private static Dictionary<string, object?> SourceObs(
        bool has, UsdShadeConnectableAPI source, string name, int type)
    {
        using (source)
        {
            if (!has)
                return D(("sourcePath", null), ("sourceName", null),
                         ("sourceType", null));
            using var prim = source.GetPrim();
            // C++ UsdShade AttributeType: Output=0? pxr reports enum name
            // "Output"; map int back to name (verified differentially).
            // UsdShadeAttributeType: Invalid=0, Input=1, Output=2.
            string typeName = type switch
            {
                1 => "Input",
                2 => "Output",
                _ => type.ToString(),
            };
            return D(("sourcePath", D(("$path", prim.GetPath()))),
                     ("sourceName", name), ("sourceType", typeName));
        }
    }

    // -------------------------------------------------------------- schemas
    internal static void Schemas()
    {
        using var stage = UsdStage.CreateInMemory();
        using var root = stage.DefinePrim("/Schemas", "Scope");

        var cubeObs = D();
        using (var cube = UsdGeomCube.Define(stage, "/Schemas/Cube"))
        {
            cubeObs["size"] = SetAndObs(cube.CreateSizeAttr(), 3.5);
            cubeObs["extent"] = SetAndObs(cube.CreateExtentAttr(), new[]
                { new Vec3f(-1.75f, -1.75f, -1.75f),
                  new Vec3f(1.75f, 1.75f, 1.75f) });
            cubeObs["displayColor"] =
                SetAndObs(cube.CreateDisplayColorAttr(),
                          new[] { new Vec3f(1.0f, 0.5f, 0.25f) });
        }
        var sphereObs = D();
        using (var sphere = UsdGeomSphere.Define(stage, "/Schemas/Sphere"))
        {
            sphereObs["radius"] = SetAndObs(sphere.CreateRadiusAttr(), 2.5);
            sphereObs["extent"] = SetAndObs(sphere.CreateExtentAttr(), new[]
                { new Vec3f(-2.5f, -2.5f, -2.5f),
                  new Vec3f(2.5f, 2.5f, 2.5f) });
        }
        var meshObs = D();
        using (var mesh = UsdGeomMesh.Define(stage, "/Schemas/Mesh"))
        {
            meshObs["points"] = SetAndObs(mesh.CreatePointsAttr(), new[]
            {
                new Vec3f(0, 0, 0), new Vec3f(1, 0, 0),
                new Vec3f(1, 1, 0), new Vec3f(0, 1, 0),
            });
            meshObs["faceVertexCounts"] =
                SetAndObs(mesh.CreateFaceVertexCountsAttr(), new[] { 4 });
            meshObs["faceVertexIndices"] =
                SetAndObs(mesh.CreateFaceVertexIndicesAttr(),
                          new[] { 0, 1, 2, 3 });
            meshObs["extent"] = SetAndObs(mesh.CreateExtentAttr(), new[]
                { new Vec3f(0, 0, 0), new Vec3f(1, 1, 0) });
            meshObs["subdivisionScheme"] =
                SetAndObs(mesh.CreateSubdivisionSchemeAttr(),
                          new UsdToken("none"));
            Program.Check("schemas", "mesh face count",
                          mesh.GetFaceCount() == 1);
            Program.Check("schemas", "mesh ValidateTopology",
                UsdGeomMesh.ValidateTopology(new[] { 0, 1, 2, 3 },
                                             new[] { 4 }, 4));
        }
        var cameraObs = D();
        using (var camera = UsdGeomCamera.Define(stage, "/Schemas/Camera"))
        {
            cameraObs["focalLength"] =
                SetAndObs(camera.CreateFocalLengthAttr(), 35.0f);
            cameraObs["horizontalAperture"] =
                SetAndObs(camera.CreateHorizontalApertureAttr(), 36.0f);
            cameraObs["verticalAperture"] =
                SetAndObs(camera.CreateVerticalApertureAttr(), 24.0f);
            cameraObs["clippingRange"] =
                SetAndObs(camera.CreateClippingRangeAttr(),
                          new Vec2f(0.1f, 1000.0f));
            cameraObs["projection"] =
                SetAndObs(camera.CreateProjectionAttr(),
                          new UsdToken("orthographic"));
        }
        var xformObs = D();
        using (var xform = UsdGeomXform.Define(stage, "/Schemas/Xform"))
        using (var xformPrim = xform.GetPrim())
        using (var common = new UsdGeomXformCommonAPI(xformPrim))
        {
            Program.Check("schemas", "SetTranslate",
                common.SetTranslate(new Vec3d(1, 2, 3)));
            Program.Check("schemas", "SetRotate",
                common.SetRotate(new Vec3f(10, 20, 30)));
            Program.Check("schemas", "SetScale",
                common.SetScale(new Vec3f(2, 3, 4)));
            common.GetXformVectors(out Vec3d t, out Vec3f r, out Vec3f s,
                out Vec3f _, out UsdGeomXformCommonAPIRotationOrder _, UsdTimeCode.Default);
            xformObs["translate"] = Program.Canon(t);
            xformObs["rotate"] = Program.Canon(r);
            xformObs["scale"] = Program.Canon(s);
            using var xformable = new UsdGeomXformable(xformPrim);
            xformable.GetLocalTransformation(out Matrix4d local,
                                             out bool _);
            xformObs["localTransformation"] = Program.Canon(local);
        }
        var geom = D(("cube", cubeObs), ("sphere", sphereObs),
                     ("mesh", meshObs), ("camera", cameraObs),
                     ("xform", xformObs));

        // UsdShade
        var shade = D();
        using (var material = UsdShadeMaterial.Define(stage, "/Schemas/Mat"))
        using (var shader = UsdShadeShader.Define(stage, "/Schemas/Mat/Shader"))
        using (var tex = UsdShadeShader.Define(stage, "/Schemas/Mat/Tex"))
        {
            shade["shaderId"] = SetAndObs(shader.CreateIdAttr(),
                new UsdToken("UsdPreviewSurface"));
            using var colorType = SdfValueTypeName.FromToken("color3f");
            using var diffuse = shader.CreateInput("diffuseColor", colorType);
            Program.Check("schemas", "diffuseColor Set",
                diffuse.Set(new Vec3f(0.1f, 0.2f, 0.3f)));
            using var floatType = SdfValueTypeName.FromToken("float");
            using var roughness = shader.CreateInput("roughness", floatType);
            Program.Check("schemas", "roughness Set", roughness.Set(0.25f));
            using var diffuseAttr = diffuse.GetAttr();
            using var roughnessAttr = roughness.GetAttr();
            shade["inputs"] = D(
                ("diffuseColor", Program.AttrObs(diffuseAttr)),
                ("roughness", Program.AttrObs(roughnessAttr)));
            using var tokenType = SdfValueTypeName.FromToken("token");
            using var surfaceOut = shader.CreateOutput("surface", tokenType);
            using var matOut = material.CreateSurfaceOutput();
            Program.Check("schemas", "material surface connect",
                matOut.ConnectToSource(surfaceOut));
            bool has = matOut.GetConnectedSource(
                out UsdShadeConnectableAPI src, out string srcName,
                out UsdShadeAttributeType srcType);
            shade["materialSurface"] = SourceObs(has, src, srcName, (int)srcType);

            SetAndObs(tex.CreateIdAttr(), new UsdToken("UsdUVTexture"));
            using var float3Type = SdfValueTypeName.FromToken("float3");
            using var texOut = tex.CreateOutput("rgb", float3Type);
            using var specular =
                shader.CreateInput("specularColor", colorType);
            Program.Check("schemas", "specularColor connect",
                specular.ConnectToSource(texOut));
            bool has2 = specular.GetConnectedSource(
                out UsdShadeConnectableAPI src2, out string srcName2,
                out UsdShadeAttributeType srcType2);
            shade["inputConnection"] =
                SourceObs(has2, src2, srcName2, (int)srcType2);

            // Material binding (direct checks; not in oracle schema).
            using var cubePrim = stage.GetPrimAtPath("/Schemas/Cube");
            using var binding = UsdShadeMaterialBindingAPI.Apply(cubePrim);
            Program.Check("schemas", "material Bind",
                          binding.Bind(material));
            using var bound = binding.ComputeBoundMaterial();
            using var boundPrim = bound.GetPrim();
            Program.Check("schemas", "ComputeBoundMaterial path",
                          boundPrim.GetPath() == "/Schemas/Mat",
                          boundPrim.GetPath());
        }

        // UsdLux
        var lux = D();
        using (var light = UsdLuxSphereLight.Define(
                   stage, "/Schemas/SphereLight"))
        {
            lux["sphereLight"] = D(
                ("intensity", SetAndObs(light.CreateIntensityAttr(), 2.5f)),
                ("color", SetAndObs(light.CreateColorAttr(),
                                    new Vec3f(1.0f, 0.8f, 0.6f))),
                ("radius", SetAndObs(light.CreateRadiusAttr(), 0.5f)));
            using var api = light.LightAPI();
            using var exposure = api.CreateExposureAttr();
            Program.Check("schemas", "LightAPI exposure Set",
                          exposure.Set(1.5f));
        }
        using (var light = UsdLuxDistantLight.Define(
                   stage, "/Schemas/DistantLight"))
        {
            lux["distantLight"] = D(
                ("intensity", SetAndObs(light.CreateIntensityAttr(), 3.0f)),
                ("color", SetAndObs(light.CreateColorAttr(),
                                    new Vec3f(0.9f, 0.95f, 1.0f))),
                ("angle", SetAndObs(light.CreateAngleAttr(), 0.53f)));
        }
        using (var light = UsdLuxRectLight.Define(stage, "/Schemas/RectLight"))
        {
            lux["rectLight"] = D(
                ("intensity", SetAndObs(light.CreateIntensityAttr(), 4.0f)),
                ("color", SetAndObs(light.CreateColorAttr(),
                                    new Vec3f(1.0f, 1.0f, 0.9f))),
                ("width", SetAndObs(light.CreateWidthAttr(), 2.0f)),
                ("height", SetAndObs(light.CreateHeightAttr(), 1.0f)));
        }

        // UsdSkel
        var skel = D();
        var identity = new Matrix4d(new double[]
            { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 });
        var translated = new Matrix4d(new double[]
            { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 1, 0, 1 });
        var scaled = new Matrix4d(new double[]
            { 2, 0, 0, 0, 0, 2, 0, 0, 0, 0, 2, 0, 0, 0, 0, 1 });
        var joints = new[] { new UsdToken("Root"),
                             new UsdToken("Root/Hip") };
        using (var skelRoot = UsdSkelRoot.Define(stage, "/Schemas/SkelRoot"))
        using (var rootPrim = skelRoot.GetPrim())
            skel["rootType"] = rootPrim.GetTypeName();
        using (var skeleton = UsdSkelSkeleton.Define(
                   stage, "/Schemas/SkelRoot/Skeleton"))
        {
            skel["skeleton"] = D(
                ("joints", SetAndObs(skeleton.CreateJointsAttr(), joints)),
                ("bindTransforms",
                 SetAndObs(skeleton.CreateBindTransformsAttr(),
                           new[] { identity, translated })),
                ("restTransforms",
                 SetAndObs(skeleton.CreateRestTransformsAttr(),
                           new[] { identity, scaled })));
        }
        using (var anim = UsdSkelAnimation.Define(
                   stage, "/Schemas/SkelRoot/Anim"))
        {
            var animObs = D();
            animObs["joints"] = SetAndObs(anim.CreateJointsAttr(), joints);
            using var translations = anim.CreateTranslationsAttr();
            Program.Check("schemas", "anim translations Set@1",
                translations.Set(new[]
                    { new Vec3f(0, 1, 0), new Vec3f(0, 0.5f, 0) },
                    new UsdTimeCode(1)));
            animObs["translations"] = Program.AttrObsAt(translations, 1);
            using var rotations = anim.CreateRotationsAttr();
            Program.Check("schemas", "anim rotations Set@1",
                rotations.Set(new[]
                    {
                        new Quatf(1, new Vec3f(0, 0, 0)),
                        new Quatf(0.5f, new Vec3f(0.5f, 0.5f, 0.5f)),
                    }, new UsdTimeCode(1)));
            animObs["rotations"] = Program.AttrObsAt(rotations, 1);
            using var scales = anim.CreateScalesAttr();
            Program.Check("schemas", "anim scales Set@1",
                scales.Set(new[]
                    { new Vec3h(1, 1, 1), new Vec3h(2, 2, 2) },
                    new UsdTimeCode(1)));
            animObs["scales"] = Program.AttrObsAt(scales, 1);
            skel["animation"] = animObs;
        }
        using (var boundPrim = stage.DefinePrim("/Schemas/BoundMesh", "Mesh"))
        using (var binding = UsdSkelBindingAPI.Apply(boundPrim))
        {
            using var skelRel = binding.CreateSkeletonRel();
            skelRel.SetTargets(new[] { "/Schemas/SkelRoot/Skeleton" });
            using var animRel = binding.CreateAnimationSourceRel();
            animRel.SetTargets(new[] { "/Schemas/SkelRoot/Anim" });
            var geomBind = new Matrix4d(new double[]
                { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 5, 6, 7, 1 });
            skel["binding"] = D(
                ("skeletonTargets", TargetsObs(skelRel)),
                ("animationSourceTargets", TargetsObs(animRel)),
                ("joints", SetAndObs(binding.CreateJointsAttr(), joints)),
                ("geomBindTransform",
                 SetAndObs(binding.CreateGeomBindTransformAttr(), geomBind)));
        }

        // UsdVol
        var vol = D();
        using (var volume = UsdVolVolume.Define(stage, "/Schemas/Volume"))
        using (var vdb = UsdVolOpenVDBAsset.Define(
                   stage, "/Schemas/Volume/density"))
        using (var volumePrim = volume.GetPrim())
        {
            vol["volumeType"] = volumePrim.GetTypeName();
            vol["openVDBAsset"] = D(
                ("filePath", SetAndObs(vdb.CreateFilePathAttr(),
                                       new UsdAssetPath("./density.vdb"))),
                ("fieldName", SetAndObs(vdb.CreateFieldNameAttr(),
                                        new UsdToken("density"))),
                ("fieldClass", SetAndObs(vdb.CreateFieldClassAttr(),
                                         new UsdToken("fogVolume"))),
                ("fieldDataType", SetAndObs(vdb.CreateFieldDataTypeAttr(),
                                            new UsdToken("float"))));
            Program.Check("schemas", "CreateFieldRelationship",
                volume.CreateFieldRelationship("density",
                                               "/Schemas/Volume/density"));
            using var fieldRel = volumePrim.GetRelationship("field:density");
            vol["fieldRelationship"] = D(
                ("name", fieldRel.GetName()),
                ("targets", TargetsObs(fieldRel)));
            Program.Check("schemas", "HasFieldRelationship",
                          volume.HasFieldRelationship("density"));
            Program.Check("schemas", "GetFieldPath",
                          volume.GetFieldPath("density") ==
                          "/Schemas/Volume/density");
        }

        // UsdUI
        var ui = D();
        using (var uiPrim = stage.DefinePrim("/Schemas/UIPrim", "Xform"))
        using (var nodeGraph = UsdUINodeGraphNodeAPI.Apply(uiPrim))
        using (var sceneGraph = UsdUISceneGraphPrimAPI.Apply(uiPrim))
        {
            var displayName = SetAndObs(sceneGraph.CreateDisplayNameAttr(),
                                        new UsdToken("My Node"));
            var displayGroup = SetAndObs(sceneGraph.CreateDisplayGroupAttr(),
                                         new UsdToken("GroupA"));
            ui["nodeGraphNode"] = D(
                ("displayName", displayName),
                ("pos", SetAndObs(nodeGraph.CreatePosAttr(),
                                  new Vec2f(10, 20))),
                ("size", SetAndObs(nodeGraph.CreateSizeAttr(),
                                   new Vec2f(120, 80))),
                ("displayColor", SetAndObs(nodeGraph.CreateDisplayColorAttr(),
                                           new Vec3f(0.2f, 0.4f, 0.6f))),
                ("icon", SetAndObs(nodeGraph.CreateIconAttr(),
                                   new UsdAssetPath("./icon.png"))),
                ("expansionState",
                 SetAndObs(nodeGraph.CreateExpansionStateAttr(),
                           new UsdToken("open"))));
            ui["sceneGraphPrim"] = D(("displayName", displayName),
                                     ("displayGroup", displayGroup));
        }

        Program.Obs["schemas"] = D(("geom", geom), ("shade", shade),
            ("lux", lux), ("skel", skel), ("vol", vol), ("ui", ui));
    }

    // ------------------------------------------------------------------ sdf
    private static Dictionary<string, object?> LayerOffsetObs(
        SdfLayerOffset offset)
    {
        using var inverse = offset.GetInverse();
        return D(("offset", offset.GetOffset()),
                 ("scale", offset.GetScale()),
                 ("isIdentity", offset.IsIdentity()),
                 ("inverseOffset", inverse.GetOffset()),
                 ("inverseScale", inverse.GetScale()));
    }

    internal static void Sdf()
    {
        var obs = D();
        using var stage = UsdStage.CreateInMemory();
        using (var cube = UsdGeomCube.Define(stage, "/SdfCube"))
        {
            using (var size = cube.CreateSizeAttr()) size.Set(4.5);
            using (var extent = cube.CreateExtentAttr())
                extent.Set(new[] { new Vec3f(-2.25f, -2.25f, -2.25f),
                                   new Vec3f(2.25f, 2.25f, 2.25f) });
        }
        using var prim = stage.DefinePrim("/SdfPrim");
        Program.Check("sdf", "SetMetadata comment",
            prim.SetMetadata("comment", "sdf prim comment"));
        prim.SetCustomDataByKey("answer", 42L);
        prim.SetCustomDataByKey("label", "hello");
        prim.SetCustomDataByKey("ratio", 1.5);
        prim.SetCustomDataByKey("flag", true);
        using (var rel = prim.CreateRelationship("myRel"))
            Program.Check("sdf", "rel AddTarget", rel.AddTarget("/SdfCube"));

        using var layer = stage.GetRootLayer();
        layer.SetCustomLayerData(new Dictionary<string, object?>
        {
            ["author"] = "oracle", ["version"] = 1L,
        });
        using var pseudoRoot = layer.GetPseudoRoot();
        obs["pseudoRootValid"] = pseudoRoot.IsValid();
        obs["pseudoRootName"] = pseudoRoot.GetName();
        using var cubeSpec = layer.GetPrimAtPath("/SdfCube");
        obs["cubeSpec"] = D(("name", cubeSpec.GetName()),
                            ("typeName", cubeSpec.GetTypeName()),
                            ("specifier", cubeSpec.GetSpecifier()),
                            ("path", D(("$path", cubeSpec.GetPath()))));
        using (var cubePrim = stage.GetPrimAtPath("/SdfCube"))
        {
            // Authored property names on the composed prim; oracle reads
            // spec property names from the layer (same set here).
            obs["propertySpecNames"] = cubePrim.GetAuthoredPropertyNames()
                .OrderBy(s => s, StringComparer.Ordinal).ToArray();
        }
        using var attrSpec = layer.GetAttributeAtPath("/SdfCube.size");
        using var attrSpecType = attrSpec.GetTypeName();
        obs["attributeSpec"] = D(
            ("name", attrSpec.GetName()),
            ("type", attrSpecType.GetAsToken()),
            ("defaultValue", Program.Canon(attrSpec.GetDefaultValue())));
        using var relSpec = layer.GetRelationshipAtPath("/SdfPrim.myRel");
        using (var rel = prim.GetRelationship("myRel"))
        {
            obs["relationshipSpec"] = D(
                ("name", relSpec.GetName()),
                ("path", D(("$path", relSpec.GetPath()))),
                ("targets", TargetsObs(rel)));
        }
        obs["primMetadata"] = D(
            ("comment", prim.GetMetadata("comment", out object? c)
                ? Program.Canon(c) : null),
            ("customData", Program.Canon(prim.GetCustomData())));
        obs["layerCustomData"] = Program.Canon(layer.GetCustomLayerData());
        using (var offset = new SdfLayerOffset(10.0, 2.0))
            obs["layerOffset"] = LayerOffsetObs(offset);

        using var compStage = UsdStage.Open("/data/fixtures/comp/root.usda");
        using var compLayer = compStage.GetRootLayer();
        // NOTE: generated API has no subLayerPaths getter (C++ property);
        // only the count is observable. Recorded as a coverage gap.
        obs["subLayerPathCount"] = (long)compLayer.GetNumSubLayerPaths();
        obs["subLayerOffsets"] = compLayer.GetSubLayerOffsets()
            .Select(o => { using (o) return (object?)D(
                ("offset", o.GetOffset()), ("scale", o.GetScale()),
                ("isIdentity", o.IsIdentity())); })
            .ToArray();
        Program.Obs["sdf"] = obs;
    }

    // ----------------------------------------------------------- composition
    private static bool PrimExists(UsdStage stage, string path)
    {
        using var prim = stage.GetPrimAtPath(path);
        return prim.IsValid();
    }

    internal static void Composition()
    {
        var obs = D();
        // Generated UsdStage.Open with a guest /data path: relative
        // sublayers/references/payloads must resolve inside WASM FS.
        using var stage = UsdStage.Open("/data/fixtures/comp/root.usda");
        Program.Check("composition", "stage opened via /data path",
                      stage.IsValid());
        var paths = new List<string>();
        foreach (UsdPrim prim in stage.TraverseAll())
        {
            using (prim) paths.Add(prim.GetPath());
        }
        paths.Sort(StringComparer.Ordinal);
        obs["primPaths"] = paths.ToArray();
        using (var defaultPrim = stage.GetDefaultPrim())
            obs["defaultPrim"] = defaultPrim.GetPath();
        using var payloadPrim = stage.GetPrimAtPath("/World/PayloadPrim");
        obs["payloadLoadedInitially"] = payloadPrim.IsLoaded();
        obs["loadSet"] = stage.GetLoadSet().OrderBy(s => s, StringComparer.Ordinal).ToArray();
        obs["findLoadable"] = stage.FindLoadable().OrderBy(s => s, StringComparer.Ordinal).ToArray();

        var values = D(
            ("subValue", NamedAttrObs(stage, "/World/SubPrim", "value")),
            ("sharedValue", NamedAttrObs(stage, "/World/shared", "value")),
            ("refValue", NamedAttrObs(stage, "/World/RefPrim", "value")),
            ("refChildValue",
             NamedAttrObs(stage, "/World/RefPrim/RefChild", "value")),
            ("payloadValue",
             NamedAttrObs(stage, "/World/PayloadPrim", "value")),
            ("payloadChildValue",
             NamedAttrObs(stage, "/World/PayloadPrim/PayloadChild",
                          "value")),
            ("inheritValue",
             NamedAttrObs(stage, "/World/InheritPrim", "value")),
            ("specializeValue",
             NamedAttrObs(stage, "/World/SpecializePrim", "value")));
        // Composition arc presence (direct checks beyond oracle schema).
        using (var refPrim = stage.GetPrimAtPath("/World/RefPrim"))
            Program.Check("composition", "HasAuthoredReferences",
                          refPrim.HasAuthoredReferences());
        Program.Check("composition", "HasAuthoredPayloads",
                      payloadPrim.HasAuthoredPayloads());
        using (var inheritPrim = stage.GetPrimAtPath("/World/InheritPrim"))
        {
            Program.Check("composition", "HasAuthoredInherits",
                          inheritPrim.HasAuthoredInherits());
            using var inherits = inheritPrim.GetInherits();
            Program.Check("composition", "direct inherits",
                inherits.GetAllDirectInherits()
                    .SequenceEqual(new[] { "/_class_Base" }));
        }
        using (var specPrim = stage.GetPrimAtPath("/World/SpecializePrim"))
            Program.Check("composition", "HasAuthoredSpecializes",
                          specPrim.HasAuthoredSpecializes());

        stage.Unload("/World/PayloadPrim");
        obs["afterUnload"] = D(
            ("isLoaded", payloadPrim.IsLoaded()),
            ("payloadChildExists",
             PrimExists(stage, "/World/PayloadPrim/PayloadChild")));
        using (var loaded = stage.Load("/World/PayloadPrim", 0))
            Program.Check("composition", "Load returns payload prim",
                          loaded.GetPath() == "/World/PayloadPrim");
        obs["afterLoad"] = D(
            ("isLoaded", payloadPrim.IsLoaded()),
            ("payloadChildExists",
             PrimExists(stage, "/World/PayloadPrim/PayloadChild")));

        using var variantPrim = stage.GetPrimAtPath("/World/VariantPrim");
        using var variantSets = variantPrim.GetVariantSets();
        using var variantSet = variantSets.GetVariantSet("detail");
        var sequence = new List<object?>();
        foreach (string selection in new[] { "low", "high", "low" })
        {
            Program.Check("composition", $"select variant {selection}",
                variantSet.SetVariantSelection(selection));
            sequence.Add(D(
                ("selection", variantSet.GetVariantSelection()),
                ("value", NamedAttrObs(stage, "/World/VariantPrim",
                                       "value")),
                ("childExists",
                 PrimExists(stage, "/World/VariantPrim/HighChild"))));
        }
        values["variantLowValue"] =
            ((Dictionary<string, object?>)sequence[0]!)["value"];
        values["variantHighValue"] =
            ((Dictionary<string, object?>)sequence[1]!)["value"];
        values["variantChildExistsLow"] =
            ((Dictionary<string, object?>)sequence[0]!)["childExists"];
        values["variantChildExistsHigh"] =
            ((Dictionary<string, object?>)sequence[1]!)["childExists"];
        obs["values"] = values;
        obs["variantNames"] = variantSet.GetVariantNames()
            .OrderBy(s => s, StringComparer.Ordinal).ToArray();
        obs["variantSelectionSequence"] = sequence.ToArray();
        Program.Obs["composition"] = obs;
    }

    // ------------------------------------------------------------------ time
    internal static void Time()
    {
        var obs = D();
        using var stage = UsdStage.CreateInMemory();
        stage.SetInterpolationType(UsdInterpolationType.UsdInterpolationTypeLinear);
        stage.SetStartTimeCode(0);
        stage.SetEndTimeCode(20);
        stage.SetTimeCodesPerSecond(24);
        using var prim = stage.DefinePrim("/TimePrim", "Scope");
        using var attr = CreateAttr(prim, "value", "double");
        attr.Set(0.0, new UsdTimeCode(0));
        attr.Set(100.0, new UsdTimeCode(10));
        attr.Set(50.0, new UsdTimeCode(20));
        using var tokenAttr = CreateAttr(prim, "tokenValue", "token");
        tokenAttr.Set(new UsdToken("a"), new UsdTimeCode(0));
        tokenAttr.Set(new UsdToken("b"), new UsdTimeCode(10));

        obs["interpolation"] =
            stage.GetInterpolationType()
                == UsdInterpolationType.UsdInterpolationTypeLinear
            ? "linear" : "held";
        var values = D();
        foreach (double t in new[] { -5.0, 0, 5, 10, 15, 20, 25 })
            values[t.ToString("0")] = Program.AttrObsAt(attr, t);
        obs["values"] = values;
        obs["default"] = Program.AttrObs(attr);
        attr.GetTimeSamples(out var times);
        obs["timeSamples"] = times.ToArray();
        obs["numTimeSamples"] = (long)attr.GetNumTimeSamples();
        obs["hasValue"] = attr.HasValue();
        obs["valueMightBeTimeVarying"] = attr.ValueMightBeTimeVarying();
        var tokenValues = D();
        foreach (double t in new[] { 0.0, 5, 10 })
            tokenValues[t.ToString("0")] = Program.AttrObsAt(tokenAttr, t);
        obs["tokenValues"] = tokenValues;
        obs["startTimeCode"] = stage.GetStartTimeCode();
        obs["endTimeCode"] = stage.GetEndTimeCode();
        obs["timeCodesPerSecond"] = stage.GetTimeCodesPerSecond();

        // Held interpolation (direct check beyond oracle schema).
        stage.SetInterpolationType(0); // UsdInterpolationTypeHeld=0
        Program.Check("time", "held interpolation at 5 == 0",
            attr.Get(out object? hv, new UsdTimeCode(5)) &&
            Convert.ToDouble(hv) == 0.0);
        stage.SetInterpolationType(UsdInterpolationType.UsdInterpolationTypeLinear);
        Program.Obs["time"] = obs;
    }

    // ---------------------------------------------------------- relationships
    internal static void Relationships()
    {
        var obs = D();
        using var stage = UsdStage.CreateInMemory();
        using var root = stage.DefinePrim("/Rel", "Scope");
        foreach (string name in new[] { "A", "B", "C" })
            stage.DefinePrim("/Rel/" + name, "Scope").Dispose();
        using var prim = stage.DefinePrim("/Rel/Holder", "Scope");
        using var rel = prim.CreateRelationship("myRel");
        var steps = new List<object?>();
        void Record(string action) => steps.Add(D(
            ("action", action), ("targets", TargetsObs(rel)),
            ("hasAuthoredTargets", rel.HasAuthoredTargets())));
        Record("initial");
        Program.Check("relationships", "AddTarget A",
            rel.AddTarget("/Rel/A"));
        Record("addA");
        Program.Check("relationships", "AddTarget B",
            rel.AddTarget("/Rel/B"));
        Record("addB");
        Program.Check("relationships", "RemoveTarget A",
            rel.RemoveTarget("/Rel/A"));
        Record("removeA");
        Program.Check("relationships", "SetTargets B,C",
            rel.SetTargets(new[] { "/Rel/B", "/Rel/C" }));
        Record("setBC");
        obs["name"] = rel.GetName();
        obs["path"] = D(("$path", rel.GetPath()));
        obs["steps"] = steps.ToArray();
        obs["targets"] = TargetsObs(rel);
        obs["hasAuthoredTargets"] = rel.HasAuthoredTargets();
        Program.Obs["relationships"] = obs;
    }

    // ------------------------------------------------------------- roundtrip
    private static Dictionary<string, object?> ObserveRoundtrip(
        UsdStage stage)
    {
        var paths = new List<string>();
        foreach (UsdPrim prim in stage.TraverseAll())
        {
            using (prim) paths.Add(prim.GetPath());
        }
        paths.Sort(StringComparer.Ordinal);
        using var cubePrim = stage.GetPrimAtPath("/World/Cube");
        using var rel = cubePrim.GetRelationship("target");
        return D(("primPaths", paths.ToArray()),
                 ("cubeSize", NamedAttrObs(stage, "/World/Cube", "size")),
                 ("score", NamedAttrObs(stage, "/World/Cube", "score")),
                 ("label", NamedAttrObs(stage, "/World/Cube", "label")),
                 ("points", NamedAttrObs(stage, "/World/Cube", "points")),
                 ("targets", TargetsObs(rel)));
    }

    internal static void Roundtrip()
    {
        var obs = D();
        using (var stage = UsdStage.CreateInMemory())
        {
            using var world = UsdGeomXform.Define(stage, "/World");
            using var worldPrim = world.GetPrim();
            stage.SetDefaultPrim(worldPrim);
            using var cube = UsdGeomCube.Define(stage, "/World/Cube");
            using (var size = cube.CreateSizeAttr()) size.Set(7.5);
            using var cubePrim = cube.GetPrim();
            using (var score = CreateAttr(cubePrim, "score", "double"))
                score.Set(12.5);
            using (var label = CreateAttr(cubePrim, "label", "token"))
                label.Set(new UsdToken("roundtrip"));
            using (var points = CreateAttr(cubePrim, "points", "float3[]"))
                points.Set(new[] { new Vec3f(1, 2, 3), new Vec3f(4, 5, 6) });
            using var target = stage.DefinePrim("/World/Target", "Scope");
            using (var rel = cubePrim.CreateRelationship("target"))
                Program.Check("roundtrip", "rel AddTarget",
                    rel.AddTarget("/World/Target"));
            obs["authored"] = ObserveRoundtrip(stage);
            Program.Check("roundtrip", "ExportToString",
                stage.ExportToString(out string usda));
            using (var reopened = UsdStage.OpenBuffer(
                       System.Text.Encoding.UTF8.GetBytes(usda), "usda"))
            {
                obs["usdaString"] = ObserveRoundtrip(reopened);
            }
            Program.Check("roundtrip", "Export USDA file",
                stage.Export("/data/work/cs-authored.usda"));
            Program.Check("roundtrip", "Export USDC file",
                stage.Export("/data/work/cs-authored.usdc"));
            using (var probe = SdfLayer.FindOrOpen(
                       "/data/work/cs-authored.usda"))
                Program.Check("roundtrip",
                    "exported layer findable in guest FS",
                    probe.IsValid());
            int synced = UsdRuntime.SyncDataDir();
            Program.Check("roundtrip", "SyncDataDir wrote exports",
                          synced >= 2, $"synced={synced}");
        }
        using (var stage = UsdStage.OpenWasi("work/cs-authored.usda"))
            obs["usda"] = ObserveRoundtrip(stage);
        using (var stage = UsdStage.OpenWasi("work/cs-authored.usdc"))
            obs["usdc"] = ObserveRoundtrip(stage);
        using (var stage = UsdStage.OpenWasi("work/py-authored.usda"))
            obs["pythonAuthoredUsda"] = ObserveRoundtrip(stage);
        using (var stage = UsdStage.OpenWasi("work/py-authored.usdc"))
            obs["pythonAuthoredUsdc"] = ObserveRoundtrip(stage);
        Program.Obs["roundtrip"] = obs;
    }
}
