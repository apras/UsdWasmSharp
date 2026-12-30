#!/usr/bin/env python3
"""Python pxr differential oracle for UsdWasmSharp tests.

Modes:
  prepare       --fixtures DIR --data-dir DIR --work DIR --out FILE
  verify-csharp --work DIR --out FILE

Canonical JSON encoding:
  None/bool/numbers/strings as-is
  token values  -> {"$token": str}  (pxr returns tokens as plain str;
                  the Sdf type name disambiguates token vs string)
  Sdf.Path      -> {"$path": str}
  Sdf.AssetPath -> {"$asset": path}
  Gf Vec        -> list of components
  Gf Matrix     -> flat row-major list
  Gf Quat       -> [real, imagX, imagY, imagZ]
  Gf Range      -> [minList, maxList]
  Vt arrays / lists / tuples -> lists
  dicts         -> keys sorted at dump time (sort_keys=True)

Attribute observation format everywhere:
  {"type": typeNameToken, "value": canonical}
Exception: the largeVec3fArray value observation is
  {"type": ..., "length": N, "xSum": ..., "first": [...], "last": [...]}
"""

import argparse
import json
import os
import sys

from pxr import Gf, Sdf, Usd, UsdGeom, UsdLux, UsdShade, UsdSkel, UsdUI, UsdVol, Vt


# --------------------------------------------------------------------------
# Canonical encoding
# --------------------------------------------------------------------------

def canonical(value, type_name=None):
    """Encode a pxr value as canonical JSON-able data.

    type_name (the Sdf value type name string, e.g. "token" or "float3[]")
    disambiguates values pxr returns as plain Python types (token vs string).
    """
    if value is None:
        return None
    if type_name:
        type_name = str(type_name)
        if type_name.endswith("[]"):
            elem_type = type_name[:-2]
            return [canonical(v, elem_type) for v in value]
        if type_name == "token":
            return {"$token": str(value)}
        if type_name == "asset":
            path = value.path if isinstance(value, Sdf.AssetPath) else str(value)
            return {"$asset": path}
        if type_name == "string":
            return str(value)
    if isinstance(value, bool):
        return value
    if isinstance(value, (int, float)):
        return value
    if isinstance(value, str):
        return value
    if isinstance(value, Sdf.Path):
        return {"$path": str(value)}
    if isinstance(value, Sdf.AssetPath):
        return {"$asset": value.path}
    if isinstance(value, dict):
        return {str(k): canonical(v) for k, v in value.items()}
    module = type(value).__module__
    cls = type(value).__name__
    if module == "pxr.Gf":
        if cls.startswith("Vec"):
            return [canonical(c) for c in value]
        if cls.startswith("Matrix"):
            dim = int(cls[-2])  # Matrix4d / Matrix3d / Matrix2d
            return [canonical(value[r][c]) for r in range(dim) for c in range(dim)]
        if cls.startswith("Quat"):
            imag = value.GetImaginary()
            return [canonical(value.GetReal())] + [canonical(c) for c in imag]
        if cls.startswith("Range"):
            return [canonical(value.GetMin()), canonical(value.GetMax())]
    if isinstance(value, (list, tuple)) or module == "pxr.Vt":
        return [canonical(v) for v in value]
    # Fallback: stringify unknown scalar-ish values rather than crash.
    return str(value)


def attr_obs(attr, time=None):
    """{"type": ..., "value": ...} for a Usd.Attribute (default time if None)."""
    type_name = str(attr.GetTypeName())
    value = attr.Get() if time is None else attr.Get(Usd.TimeCode(time))
    return {"type": type_name, "value": canonical(value, type_name)}


def named_attr_obs(prim, name, time=None):
    return attr_obs(prim.GetAttribute(name), time)


def targets_obs(rel):
    return [canonical(t) for t in rel.GetTargets()]


# --------------------------------------------------------------------------
# existing scenes (test.usdc / big_test.usdc)
# --------------------------------------------------------------------------

def observe_existing(data_dir):
    test_path = os.path.join(data_dir, "test.usdc")
    big_path = os.path.join(data_dir, "big_test.usdc")
    for p in (test_path, big_path):
        if not os.path.isfile(p):
            raise FileNotFoundError(
                "prepare requires existing scene file: %s" % p)

    stage = Usd.Stage.Open(test_path)
    prims = []
    attrs = {}
    for prim in stage.TraverseAll():
        path = str(prim.GetPath())
        prims.append([path, prim.GetTypeName()])
        attrs[path] = {a.GetName(): attr_obs(a) for a in prim.GetAttributes()}

    big_stage = Usd.Stage.Open(big_path)
    big_prims = list(big_stage.TraverseAll())
    cubes = [p for p in big_prims if p.GetTypeName() == "Cube"]
    size_sum = 0.0
    score_sum = 0.0
    for cube in cubes:
        size_sum += cube.GetAttribute("size").Get()
        score_sum += cube.GetAttribute("score").Get()
    points = []
    for prim in big_prims:
        attr = prim.GetAttribute("points")
        if attr and attr.IsValid() and attr.Get() is not None:
            points = attr.Get()
            break
    points_x_sum = 0.0
    for pt in points:
        points_x_sum += pt[0]
    attr_names_sample = []
    if cubes:
        attr_names_sample = sorted({a.GetName() for a in cubes[0].GetAttributes()})

    return {
        "prims": prims,
        "attrs": attrs,
        "cubeSize": named_attr_obs(stage.GetPrimAtPath("/World/Cube"), "size"),
        "sphereRadius": named_attr_obs(
            stage.GetPrimAtPath("/World/Sphere"), "radius"),
        "big": {
            "prims": len(big_prims),
            "cubes": len(cubes),
            "sizeSum": size_sum,
            "scoreSum": score_sum,
            "points": len(points),
            "pointsXSum": points_x_sum,
            "attrNamesSample": attr_names_sample,
        },
    }


# --------------------------------------------------------------------------
# values
# --------------------------------------------------------------------------

def values_table():
    """(name, Sdf.ValueTypeNames entry, Python value) in authoring order.

    NOTE: there is no Sdf value type for a path-valued attribute
    (only pathExpression / pathExpressionArray exist), so no pathVal.
    """
    vtn = Sdf.ValueTypeNames
    matrix = Gf.Matrix4d(*[i * 0.5 for i in range(16)])
    matrix2 = Gf.Matrix4d(1, 0, 0, 0, 0, 2, 0, 0, 0, 0, 3, 0, 10, 20, 30, 1)
    return [
        ("boolVal", vtn.Bool, True),
        ("intVal", vtn.Int, -123456),
        ("int64Val", vtn.Int64, -5000000000),
        ("uintVal", vtn.UInt, 4000000000),
        ("uint64Val", vtn.UInt64, 12000000000000000000),
        ("floatVal", vtn.Float, 1.25),
        ("doubleVal", vtn.Double, -9876.5),
        ("stringVal", vtn.String, "hello\nworld ☃"),
        ("tokenVal", vtn.Token, "tokenValue"),
        ("assetVal", vtn.Asset, Sdf.AssetPath("./textures/example.png")),
        ("vec2f", vtn.Float2, Gf.Vec2f(1.5, -2.5)),
        ("vec3f", vtn.Float3, Gf.Vec3f(1.5, -2.5, 3.25)),
        ("vec4f", vtn.Float4, Gf.Vec4f(1.5, -2.5, 3.25, -4.75)),
        ("vec2d", vtn.Double2, Gf.Vec2d(100000.125, -200000.25)),
        ("vec3d", vtn.Double3, Gf.Vec3d(1.125, -2.25, 3.375)),
        ("vec4d", vtn.Double4, Gf.Vec4d(1.125, -2.25, 3.375, -4.5)),
        ("vec2i", vtn.Int2, Gf.Vec2i(10, -20)),
        ("vec3i", vtn.Int3, Gf.Vec3i(10, -20, 30)),
        ("vec4i", vtn.Int4, Gf.Vec4i(10, -20, 30, -40)),
        ("matrix4d", vtn.Matrix4d, matrix),
        ("quatf", vtn.Quatf, Gf.Quatf(0.5, Gf.Vec3f(0.5, 0.5, 0.5))),
        ("quatd", vtn.Quatd, Gf.Quatd(0.25, Gf.Vec3d(0.5, -0.5, 0.75))),
        ("boolArray", vtn.BoolArray, Vt.BoolArray([True, False, True])),
        ("intArray", vtn.IntArray, Vt.IntArray([1, -2, 3])),
        ("int64Array", vtn.Int64Array,
         Vt.Int64Array([5000000000, -6000000000])),
        ("uintArray", vtn.UIntArray, Vt.UIntArray([4000000000, 5])),
        ("uint64Array", vtn.UInt64Array,
         Vt.UInt64Array([12000000000000000000, 7])),
        ("floatArray", vtn.FloatArray, Vt.FloatArray([1.25, -2.5])),
        ("doubleArray", vtn.DoubleArray, Vt.DoubleArray([1.125, -9876.5])),
        ("stringArray", vtn.StringArray, Vt.StringArray(["a", "b\nc"])),
        ("tokenArray", vtn.TokenArray,
         Vt.TokenArray(["alpha", "beta"])),
        ("assetArray", vtn.AssetArray,
         Sdf.AssetPathArray([Sdf.AssetPath("./a.png"),
                            Sdf.AssetPath("./b.exr")])),
        ("vec3fArray", vtn.Float3Array,
         Vt.Vec3fArray([Gf.Vec3f(1, 2, 3), Gf.Vec3f(-4, 5.5, 6)])),
        ("vec3dArray", vtn.Double3Array,
         Vt.Vec3dArray([Gf.Vec3d(1.125, 2.25, 3.375),
                        Gf.Vec3d(-4.5, 5.625, 6.75)])),
        ("vec3iArray", vtn.Int3Array,
         Vt.Vec3iArray([Gf.Vec3i(1, 2, 3), Gf.Vec3i(-4, 5, 6)])),
        ("matrix4dArray", vtn.Matrix4dArray,
         Vt.Matrix4dArray([matrix, matrix2])),
        ("emptyIntArray", vtn.IntArray, Vt.IntArray([])),
        ("emptyTokenArray", vtn.TokenArray, Vt.TokenArray([])),
        ("largeVec3fArray", vtn.Float3Array,
         Vt.Vec3fArray([Gf.Vec3f(i % 1000, i % 100, i % 10)
                        for i in range(50000)])),
    ]


def observe_values():
    stage = Usd.Stage.CreateInMemory()
    prim = stage.DefinePrim("/Values", "Scope")
    result = {}
    for name, type_name, value in values_table():
        attr = prim.CreateAttribute(name, type_name)
        attr.Set(value)
        if name == "largeVec3fArray":
            arr = attr.Get()
            x_sum = 0.0
            for pt in arr:
                x_sum += pt[0]
            result[name] = {
                "type": str(attr.GetTypeName()),
                "length": len(arr),
                "xSum": x_sum,
                "first": canonical(arr[0]),
                "last": canonical(arr[-1]),
            }
        else:
            result[name] = attr_obs(attr)
    return result


# --------------------------------------------------------------------------
# schemas
# --------------------------------------------------------------------------

def _source_obs(connected):
    """UsdShade GetConnectedSource() tuple -> observation dict."""
    if not connected or not connected[0]:
        return {"sourcePath": None, "sourceName": None, "sourceType": None}
    api, name, attr_type = connected
    return {
        "sourcePath": canonical(api.GetPath()),
        "sourceName": str(name),
        "sourceType": getattr(attr_type, "name", str(attr_type)),
    }


def observe_schemas():
    stage = Usd.Stage.CreateInMemory()
    stage.DefinePrim("/Schemas", "Scope")

    # ---- geom ----
    cube = UsdGeom.Cube.Define(stage, "/Schemas/Cube")
    cube.CreateSizeAttr(3.5)
    cube.CreateExtentAttr(Vt.Vec3fArray(
        [Gf.Vec3f(-1.75, -1.75, -1.75), Gf.Vec3f(1.75, 1.75, 1.75)]))
    cube.CreateDisplayColorAttr(Vt.Vec3fArray([Gf.Vec3f(1.0, 0.5, 0.25)]))

    sphere = UsdGeom.Sphere.Define(stage, "/Schemas/Sphere")
    sphere.CreateRadiusAttr(2.5)
    sphere.CreateExtentAttr(Vt.Vec3fArray(
        [Gf.Vec3f(-2.5, -2.5, -2.5), Gf.Vec3f(2.5, 2.5, 2.5)]))

    mesh = UsdGeom.Mesh.Define(stage, "/Schemas/Mesh")
    mesh.CreatePointsAttr(Vt.Vec3fArray(
        [Gf.Vec3f(0, 0, 0), Gf.Vec3f(1, 0, 0),
         Gf.Vec3f(1, 1, 0), Gf.Vec3f(0, 1, 0)]))
    mesh.CreateFaceVertexCountsAttr(Vt.IntArray([4]))
    mesh.CreateFaceVertexIndicesAttr(Vt.IntArray([0, 1, 2, 3]))
    mesh.CreateExtentAttr(Vt.Vec3fArray([Gf.Vec3f(0, 0, 0), Gf.Vec3f(1, 1, 0)]))
    mesh.CreateSubdivisionSchemeAttr("none")

    camera = UsdGeom.Camera.Define(stage, "/Schemas/Camera")
    camera.CreateFocalLengthAttr(35.0)
    camera.CreateHorizontalApertureAttr(36.0)
    camera.CreateVerticalApertureAttr(24.0)
    camera.CreateClippingRangeAttr(Gf.Vec2f(0.1, 1000.0))
    camera.CreateProjectionAttr("orthographic")

    xform = UsdGeom.Xform.Define(stage, "/Schemas/Xform")
    xform_api = UsdGeom.XformCommonAPI(xform)
    xform_api.SetTranslate(Gf.Vec3d(1, 2, 3))
    xform_api.SetRotate(Gf.Vec3f(10, 20, 30))
    xform_api.SetScale(Gf.Vec3f(2, 3, 4))
    translate, rotate, scale, _pivot, _order = xform_api.GetXformVectors(
        Usd.TimeCode.Default())

    geom = {
        "cube": {
            "size": attr_obs(cube.GetSizeAttr()),
            "extent": attr_obs(cube.GetExtentAttr()),
            "displayColor": attr_obs(cube.GetDisplayColorAttr()),
        },
        "sphere": {
            "radius": attr_obs(sphere.GetRadiusAttr()),
            "extent": attr_obs(sphere.GetExtentAttr()),
        },
        "mesh": {
            "points": attr_obs(mesh.GetPointsAttr()),
            "faceVertexCounts": attr_obs(mesh.GetFaceVertexCountsAttr()),
            "faceVertexIndices": attr_obs(mesh.GetFaceVertexIndicesAttr()),
            "extent": attr_obs(mesh.GetExtentAttr()),
            "subdivisionScheme": attr_obs(mesh.GetSubdivisionSchemeAttr()),
        },
        "camera": {
            "focalLength": attr_obs(camera.GetFocalLengthAttr()),
            "horizontalAperture": attr_obs(camera.GetHorizontalApertureAttr()),
            "verticalAperture": attr_obs(camera.GetVerticalApertureAttr()),
            "clippingRange": attr_obs(camera.GetClippingRangeAttr()),
            "projection": attr_obs(camera.GetProjectionAttr()),
        },
        "xform": {
            "translate": canonical(translate),
            "rotate": canonical(rotate),
            "scale": canonical(scale),
            "localTransformation": canonical(xform.GetLocalTransformation()),
        },
    }

    # ---- shade ----
    material = UsdShade.Material.Define(stage, "/Schemas/Mat")
    shader = UsdShade.Shader.Define(stage, "/Schemas/Mat/Shader")
    shader.CreateIdAttr("UsdPreviewSurface")
    diffuse = shader.CreateInput("diffuseColor", Sdf.ValueTypeNames.Color3f)
    diffuse.Set(Gf.Vec3f(0.1, 0.2, 0.3))
    roughness = shader.CreateInput("roughness", Sdf.ValueTypeNames.Float)
    roughness.Set(0.25)
    surface_out = shader.CreateOutput("surface", Sdf.ValueTypeNames.Token)
    material.CreateSurfaceOutput().ConnectToSource(surface_out)

    tex = UsdShade.Shader.Define(stage, "/Schemas/Mat/Tex")
    tex.CreateIdAttr("UsdUVTexture")
    tex_out = tex.CreateOutput("rgb", Sdf.ValueTypeNames.Float3)
    specular = shader.CreateInput("specularColor", Sdf.ValueTypeNames.Color3f)
    specular.ConnectToSource(tex_out)

    shade = {
        "materialSurface": _source_obs(
            material.GetSurfaceOutput().GetConnectedSource()),
        "shaderId": attr_obs(shader.GetIdAttr()),
        "inputs": {
            "diffuseColor": attr_obs(diffuse.GetAttr()),
            "roughness": attr_obs(roughness.GetAttr()),
        },
        "inputConnection": _source_obs(specular.GetConnectedSource()),
    }

    # ---- lux ----
    sphere_light = UsdLux.SphereLight.Define(stage, "/Schemas/SphereLight")
    sphere_light.CreateIntensityAttr(2.5)
    sphere_light.CreateColorAttr(Gf.Vec3f(1.0, 0.8, 0.6))
    sphere_light.CreateRadiusAttr(0.5)

    distant_light = UsdLux.DistantLight.Define(stage, "/Schemas/DistantLight")
    distant_light.CreateIntensityAttr(3.0)
    distant_light.CreateColorAttr(Gf.Vec3f(0.9, 0.95, 1.0))
    distant_light.CreateAngleAttr(0.53)

    rect_light = UsdLux.RectLight.Define(stage, "/Schemas/RectLight")
    rect_light.CreateIntensityAttr(4.0)
    rect_light.CreateColorAttr(Gf.Vec3f(1.0, 1.0, 0.9))
    rect_light.CreateWidthAttr(2.0)
    rect_light.CreateHeightAttr(1.0)

    lux = {
        "sphereLight": {
            "intensity": attr_obs(sphere_light.GetIntensityAttr()),
            "color": attr_obs(sphere_light.GetColorAttr()),
            "radius": attr_obs(sphere_light.GetRadiusAttr()),
        },
        "distantLight": {
            "intensity": attr_obs(distant_light.GetIntensityAttr()),
            "color": attr_obs(distant_light.GetColorAttr()),
            "angle": attr_obs(distant_light.GetAngleAttr()),
        },
        "rectLight": {
            "intensity": attr_obs(rect_light.GetIntensityAttr()),
            "color": attr_obs(rect_light.GetColorAttr()),
            "width": attr_obs(rect_light.GetWidthAttr()),
            "height": attr_obs(rect_light.GetHeightAttr()),
        },
    }

    # ---- skel ----
    skel_root = UsdSkel.Root.Define(stage, "/Schemas/SkelRoot")
    skeleton = UsdSkel.Skeleton.Define(stage, "/Schemas/SkelRoot/Skeleton")
    joints = Vt.TokenArray(["Root", "Root/Hip"])
    identity = Gf.Matrix4d(1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1)
    translated = Gf.Matrix4d(1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 1, 0, 1)
    scaled = Gf.Matrix4d(2, 0, 0, 0, 0, 2, 0, 0, 0, 0, 2, 0, 0, 0, 0, 1)
    skeleton.CreateJointsAttr(joints)
    skeleton.CreateBindTransformsAttr(Vt.Matrix4dArray([identity, translated]))
    skeleton.CreateRestTransformsAttr(Vt.Matrix4dArray([identity, scaled]))

    animation = UsdSkel.Animation.Define(stage, "/Schemas/SkelRoot/Anim")
    animation.CreateJointsAttr(joints)
    translations = animation.CreateTranslationsAttr()
    translations.Set(Vt.Vec3fArray([Gf.Vec3f(0, 1, 0), Gf.Vec3f(0, 0.5, 0)]),
                     Usd.TimeCode(1))
    rotations = animation.CreateRotationsAttr()
    rotations.Set(Vt.QuatfArray([Gf.Quatf(1, Gf.Vec3f(0, 0, 0)),
                                 Gf.Quatf(0.5, Gf.Vec3f(0.5, 0.5, 0.5))]),
                  Usd.TimeCode(1))
    scales = animation.CreateScalesAttr()
    scales.Set(Vt.Vec3hArray([Gf.Vec3h(1, 1, 1), Gf.Vec3h(2, 2, 2)]),
               Usd.TimeCode(1))

    bound_prim = stage.DefinePrim("/Schemas/BoundMesh", "Mesh")
    binding = UsdSkel.BindingAPI.Apply(bound_prim)
    binding.CreateSkeletonRel().SetTargets([Sdf.Path("/Schemas/SkelRoot/Skeleton")])
    binding.CreateAnimationSourceRel().SetTargets(
        [Sdf.Path("/Schemas/SkelRoot/Anim")])
    binding.CreateJointsAttr(joints)
    binding.CreateGeomBindTransformAttr(
        Gf.Matrix4d(1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 5, 6, 7, 1))

    skel = {
        "rootType": skel_root.GetPrim().GetTypeName(),
        "skeleton": {
            "joints": attr_obs(skeleton.GetJointsAttr()),
            "bindTransforms": attr_obs(skeleton.GetBindTransformsAttr()),
            "restTransforms": attr_obs(skeleton.GetRestTransformsAttr()),
        },
        "animation": {
            "joints": attr_obs(animation.GetJointsAttr()),
            "translations": attr_obs(animation.GetTranslationsAttr(), time=1),
            "rotations": attr_obs(animation.GetRotationsAttr(), time=1),
            "scales": attr_obs(animation.GetScalesAttr(), time=1),
        },
        "binding": {
            "skeletonTargets": targets_obs(binding.GetSkeletonRel()),
            "animationSourceTargets": targets_obs(
                binding.GetAnimationSourceRel()),
            "joints": attr_obs(binding.GetJointsAttr()),
            "geomBindTransform": attr_obs(binding.GetGeomBindTransformAttr()),
        },
    }

    # ---- vol ----
    volume = UsdVol.Volume.Define(stage, "/Schemas/Volume")
    vdb = UsdVol.OpenVDBAsset.Define(stage, "/Schemas/Volume/density")
    vdb.CreateFilePathAttr(Sdf.AssetPath("./density.vdb"))
    vdb.CreateFieldNameAttr("density")
    vdb.CreateFieldClassAttr("fogVolume")
    vdb.CreateFieldDataTypeAttr("float")
    # CreateFieldRelationship(name, targetPath) returns bool in pxr;
    # it authors the relationship "field:density" on the volume prim.
    volume.CreateFieldRelationship("density", Sdf.Path("/Schemas/Volume/density"))
    field_rel = volume.GetPrim().GetRelationship("field:density")

    vol = {
        "volumeType": volume.GetPrim().GetTypeName(),
        "openVDBAsset": {
            "filePath": attr_obs(vdb.GetFilePathAttr()),
            "fieldName": attr_obs(vdb.GetFieldNameAttr()),
            "fieldClass": attr_obs(vdb.GetFieldClassAttr()),
            "fieldDataType": attr_obs(vdb.GetFieldDataTypeAttr()),
        },
        "fieldRelationship": {
            "name": field_rel.GetName(),
            "targets": targets_obs(field_rel),
        },
    }

    # ---- ui ----
    # NodeGraphNodeAPI has no displayName of its own; ui:displayName comes
    # from SceneGraphPrimAPI. Both APIs are applied to the same prim, so
    # nodeGraphNode.displayName and sceneGraphPrim.displayName observe the
    # same attribute.
    ui_prim = stage.DefinePrim("/Schemas/UIPrim", "Xform")
    node_graph = UsdUI.NodeGraphNodeAPI.Apply(ui_prim)
    scene_graph = UsdUI.SceneGraphPrimAPI.Apply(ui_prim)
    scene_graph.CreateDisplayNameAttr("My Node")
    scene_graph.CreateDisplayGroupAttr("GroupA")
    node_graph.CreatePosAttr(Gf.Vec2f(10, 20))
    node_graph.CreateSizeAttr(Gf.Vec2f(120, 80))
    node_graph.CreateDisplayColorAttr(Gf.Vec3f(0.2, 0.4, 0.6))
    node_graph.CreateIconAttr(Sdf.AssetPath("./icon.png"))
    node_graph.CreateExpansionStateAttr("open")

    ui = {
        "nodeGraphNode": {
            "displayName": attr_obs(scene_graph.GetDisplayNameAttr()),
            "pos": attr_obs(node_graph.GetPosAttr()),
            "size": attr_obs(node_graph.GetSizeAttr()),
            "displayColor": attr_obs(node_graph.GetDisplayColorAttr()),
            "icon": attr_obs(node_graph.GetIconAttr()),
            "expansionState": attr_obs(node_graph.GetExpansionStateAttr()),
        },
        "sceneGraphPrim": {
            "displayName": attr_obs(scene_graph.GetDisplayNameAttr()),
            "displayGroup": attr_obs(scene_graph.GetDisplayGroupAttr()),
        },
    }

    return {"geom": geom, "shade": shade, "lux": lux,
            "skel": skel, "vol": vol, "ui": ui}


# --------------------------------------------------------------------------
# sdf
# --------------------------------------------------------------------------

def _layer_offset_obs(offset):
    inverse = offset.GetInverse()
    return {
        "offset": offset.offset,
        "scale": offset.scale,
        "isIdentity": offset.IsIdentity(),
        "inverseOffset": inverse.offset,
        "inverseScale": inverse.scale,
    }


def observe_sdf(fixtures_dir):
    stage = Usd.Stage.CreateInMemory()
    cube = UsdGeom.Cube.Define(stage, "/SdfCube")
    cube.CreateSizeAttr(4.5)
    cube.CreateExtentAttr(Vt.Vec3fArray(
        [Gf.Vec3f(-2.25, -2.25, -2.25), Gf.Vec3f(2.25, 2.25, 2.25)]))

    # Typeless prim: a typed prim's GetCustomData() merges schema custom
    # data (e.g. userDocBrief), which would pollute the observation.
    prim = stage.DefinePrim("/SdfPrim")
    prim.SetMetadata("comment", "sdf prim comment")
    for key, val in [("answer", 42), ("label", "hello"),
                     ("ratio", 1.5), ("flag", True)]:
        prim.SetCustomDataByKey(key, val)
    rel = prim.CreateRelationship("myRel")
    rel.AddTarget(Sdf.Path("/SdfCube"))

    layer = stage.GetRootLayer()
    layer.customLayerData = {"author": "oracle", "version": 1}

    cube_spec = layer.GetPrimAtPath("/SdfCube")
    attr_spec = layer.GetAttributeAtPath("/SdfCube.size")
    rel_spec = layer.GetRelationshipAtPath("/SdfPrim.myRel")

    comp_stage = Usd.Stage.Open(_comp_root_path(fixtures_dir))
    comp_layer = comp_stage.GetRootLayer()

    return {
        "pseudoRootValid": bool(layer.pseudoRoot),
        "pseudoRootName": layer.pseudoRoot.name,
        "cubeSpec": {
            "name": cube_spec.name,
            "typeName": cube_spec.typeName,
            "specifier": cube_spec.specifier.value,
            "path": canonical(cube_spec.path),
        },
        "propertySpecNames": sorted(cube_spec.properties.keys()),
        "attributeSpec": {
            "name": attr_spec.name,
            "type": str(attr_spec.typeName),
            "defaultValue": canonical(attr_spec.default,
                                      str(attr_spec.typeName)),
        },
        "relationshipSpec": {
            "name": rel_spec.name,
            "path": canonical(rel_spec.path),
            "targets": [canonical(t)
                        for t in rel_spec.targetPathList.GetAppliedItems()],
        },
        "primMetadata": {
            "comment": prim.GetMetadata("comment"),
            "customData": canonical(prim.GetCustomData()),
        },
        "layerCustomData": canonical(layer.customLayerData),
        # Constructed Sdf.LayerOffset(offset=10, scale=2), not from a layer.
        "layerOffset": _layer_offset_obs(Sdf.LayerOffset(10.0, 2.0)),
        "subLayerPathCount": len(comp_layer.subLayerPaths),
        "subLayerOffsets": [
            {"offset": o.offset, "scale": o.scale,
             "isIdentity": o.IsIdentity()}
            for o in comp_layer.subLayerOffsets
        ],
    }


# --------------------------------------------------------------------------
# composition
# --------------------------------------------------------------------------

def _comp_root_path(fixtures_dir):
    """Accept either the fixtures dir (containing comp/) or comp/ itself."""
    candidate = os.path.join(fixtures_dir, "comp", "root.usda")
    if os.path.isfile(candidate):
        return candidate
    candidate = os.path.join(fixtures_dir, "root.usda")
    if os.path.isfile(candidate):
        return candidate
    raise FileNotFoundError(
        "composition fixture root.usda not found under %s" % fixtures_dir)


def observe_composition(fixtures_dir):
    stage = Usd.Stage.Open(_comp_root_path(fixtures_dir))

    def value_at(path):
        return named_attr_obs(stage.GetPrimAtPath(path), "value")

    prim_paths = sorted(str(p.GetPath()) for p in stage.TraverseAll())
    payload_prim = stage.GetPrimAtPath("/World/PayloadPrim")
    payload_loaded_initially = payload_prim.IsLoaded()
    load_set = sorted(str(p) for p in stage.GetLoadSet())
    find_loadable = sorted(str(p) for p in stage.FindLoadable())

    values = {
        "subValue": value_at("/World/SubPrim"),
        "sharedValue": value_at("/World/shared"),
        "refValue": value_at("/World/RefPrim"),
        "refChildValue": value_at("/World/RefPrim/RefChild"),
        "payloadValue": value_at("/World/PayloadPrim"),
        "payloadChildValue": value_at("/World/PayloadPrim/PayloadChild"),
        "inheritValue": value_at("/World/InheritPrim"),
        "specializeValue": value_at("/World/SpecializePrim"),
    }

    stage.Unload("/World/PayloadPrim")
    after_unload = {
        "isLoaded": payload_prim.IsLoaded(),
        "payloadChildExists": bool(
            stage.GetPrimAtPath("/World/PayloadPrim/PayloadChild")),
    }
    stage.Load("/World/PayloadPrim")
    after_load = {
        "isLoaded": payload_prim.IsLoaded(),
        "payloadChildExists": bool(
            stage.GetPrimAtPath("/World/PayloadPrim/PayloadChild")),
    }

    variant_set = (stage.GetPrimAtPath("/World/VariantPrim")
                   .GetVariantSets().GetVariantSet("detail"))
    sequence = []
    for selection in ("low", "high", "low"):
        variant_set.SetVariantSelection(selection)
        sequence.append({
            "selection": variant_set.GetVariantSelection(),
            "value": value_at("/World/VariantPrim"),
            "childExists": bool(
                stage.GetPrimAtPath("/World/VariantPrim/HighChild")),
        })
    values["variantLowValue"] = sequence[0]["value"]
    values["variantHighValue"] = sequence[1]["value"]
    values["variantChildExistsLow"] = sequence[0]["childExists"]
    values["variantChildExistsHigh"] = sequence[1]["childExists"]

    return {
        "primPaths": prim_paths,
        "defaultPrim": str(stage.GetDefaultPrim().GetPath()),
        "values": values,
        "payloadLoadedInitially": payload_loaded_initially,
        "afterUnload": after_unload,
        "afterLoad": after_load,
        "loadSet": load_set,
        "findLoadable": find_loadable,
        "variantNames": sorted(variant_set.GetVariantNames()),
        "variantSelectionSequence": sequence,
    }


# --------------------------------------------------------------------------
# time
# --------------------------------------------------------------------------

def observe_time():
    stage = Usd.Stage.CreateInMemory()
    stage.SetInterpolationType(Usd.InterpolationTypeLinear)
    stage.SetStartTimeCode(0)
    stage.SetEndTimeCode(20)
    stage.SetTimeCodesPerSecond(24)

    prim = stage.DefinePrim("/TimePrim", "Scope")
    attr = prim.CreateAttribute("value", Sdf.ValueTypeNames.Double)
    attr.Set(0.0, Usd.TimeCode(0))
    attr.Set(100.0, Usd.TimeCode(10))
    attr.Set(50.0, Usd.TimeCode(20))

    token_attr = prim.CreateAttribute("tokenValue", Sdf.ValueTypeNames.Token)
    token_attr.Set("a", Usd.TimeCode(0))
    token_attr.Set("b", Usd.TimeCode(10))

    interpolation = ("linear"
                     if stage.GetInterpolationType() == Usd.InterpolationTypeLinear
                     else "held")
    return {
        "interpolation": interpolation,
        "values": {str(t): attr_obs(attr, time=t)
                   for t in (-5, 0, 5, 10, 15, 20, 25)},
        "default": attr_obs(attr),
        "timeSamples": list(attr.GetTimeSamples()),
        "numTimeSamples": attr.GetNumTimeSamples(),
        "hasValue": attr.HasValue(),
        "valueMightBeTimeVarying": attr.ValueMightBeTimeVarying(),
        "tokenValues": {str(t): attr_obs(token_attr, time=t)
                        for t in (0, 5, 10)},
        "startTimeCode": stage.GetStartTimeCode(),
        "endTimeCode": stage.GetEndTimeCode(),
        "timeCodesPerSecond": stage.GetTimeCodesPerSecond(),
    }


# --------------------------------------------------------------------------
# relationships
# --------------------------------------------------------------------------

def observe_relationships():
    stage = Usd.Stage.CreateInMemory()
    stage.DefinePrim("/Rel", "Scope")
    for name in ("A", "B", "C"):
        stage.DefinePrim("/Rel/" + name, "Scope")
    prim = stage.DefinePrim("/Rel/Holder", "Scope")
    rel = prim.CreateRelationship("myRel")

    steps = []

    def record(action):
        steps.append({
            "action": action,
            "targets": targets_obs(rel),
            "hasAuthoredTargets": rel.HasAuthoredTargets(),
        })

    record("initial")
    rel.AddTarget(Sdf.Path("/Rel/A"))
    record("addA")
    rel.AddTarget(Sdf.Path("/Rel/B"))
    record("addB")
    rel.RemoveTarget(Sdf.Path("/Rel/A"))
    record("removeA")
    rel.SetTargets([Sdf.Path("/Rel/B"), Sdf.Path("/Rel/C")])
    record("setBC")

    return {
        "name": rel.GetName(),
        "path": canonical(rel.GetPath()),
        "steps": steps,
        "targets": targets_obs(rel),
        "hasAuthoredTargets": rel.HasAuthoredTargets(),
    }


# --------------------------------------------------------------------------
# roundtrip / verify-csharp
# --------------------------------------------------------------------------

def observe_roundtrip_stage(stage):
    cube = stage.GetPrimAtPath("/World/Cube")
    return {
        "primPaths": sorted(str(p.GetPath()) for p in stage.TraverseAll()),
        "cubeSize": named_attr_obs(cube, "size"),
        "score": named_attr_obs(cube, "score"),
        "label": named_attr_obs(cube, "label"),
        "points": named_attr_obs(cube, "points"),
        "targets": targets_obs(cube.GetRelationship("target")),
    }


def observe_roundtrip(work_dir):
    stage = Usd.Stage.CreateInMemory()
    world = UsdGeom.Xform.Define(stage, "/World")
    stage.SetDefaultPrim(world.GetPrim())
    cube = UsdGeom.Cube.Define(stage, "/World/Cube")
    cube.CreateSizeAttr(7.5)
    cube_prim = cube.GetPrim()
    cube_prim.CreateAttribute(
        "score", Sdf.ValueTypeNames.Double).Set(12.5)
    cube_prim.CreateAttribute(
        "label", Sdf.ValueTypeNames.Token).Set("roundtrip")
    cube_prim.CreateAttribute(
        "points", Sdf.ValueTypeNames.Float3Array).Set(
            Vt.Vec3fArray([Gf.Vec3f(1, 2, 3), Gf.Vec3f(4, 5, 6)]))
    stage.DefinePrim("/World/Target", "Scope")
    cube_prim.CreateRelationship("target").AddTarget(Sdf.Path("/World/Target"))

    authored = observe_roundtrip_stage(stage)

    os.makedirs(work_dir, exist_ok=True)
    usda_path = os.path.join(work_dir, "py-authored.usda")
    usdc_path = os.path.join(work_dir, "py-authored.usdc")
    layer = stage.GetRootLayer()
    if not layer.Export(usda_path):
        raise RuntimeError("failed to export %s" % usda_path)
    if not layer.Export(usdc_path):
        raise RuntimeError("failed to export %s" % usdc_path)

    return {
        "authored": authored,
        "usda": observe_roundtrip_stage(Usd.Stage.Open(usda_path)),
        "usdc": observe_roundtrip_stage(Usd.Stage.Open(usdc_path)),
    }


def observe_csharp(work_dir):
    result = {}
    authored = {}
    for key, filename in (("usda", "cs-authored.usda"),
                          ("usdc", "cs-authored.usdc")):
        path = os.path.join(work_dir, filename)
        if not os.path.isfile(path):
            raise FileNotFoundError("verify-csharp requires %s" % path)
        authored[key] = observe_roundtrip_stage(Usd.Stage.Open(path))
    result["csharpAuthored"] = authored

    random_path = os.path.join(work_dir, "cs-random.usda")
    if not os.path.isfile(random_path):
        raise FileNotFoundError("verify-csharp requires %s" % random_path)
    stage = Usd.Stage.Open(random_path)
    prims = [p for p in stage.TraverseAll()
             if p.GetPath().GetParentPath() == Sdf.Path("/Random")]
    prims.sort(key=lambda p: str(p.GetPath()))
    attr_count = sum(len(p.GetAttributes()) for p in prims)
    checksum = 0.0
    for prim in prims:
        checksum += prim.GetAttribute("score").Get()
        checksum += prim.GetAttribute("index").Get()

    def sample(prim):
        return {
            "path": str(prim.GetPath()),
            "score": named_attr_obs(prim, "score"),
            "index": named_attr_obs(prim, "index"),
        }

    result["csharpRandom"] = {
        "primCount": len(prims),
        "attrCount": attr_count,
        "checksum": checksum,
        "first": sample(prims[0]) if prims else None,
        "last": sample(prims[-1]) if prims else None,
    }
    return result


# --------------------------------------------------------------------------
# CLI
# --------------------------------------------------------------------------

def write_json(path, data):
    parent = os.path.dirname(os.path.abspath(path))
    os.makedirs(parent, exist_ok=True)
    with open(path, "w", encoding="utf-8") as fh:
        json.dump(data, fh, sort_keys=True, indent=2, ensure_ascii=False)
        fh.write("\n")


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="mode", required=True)

    p_prepare = sub.add_parser("prepare")
    p_prepare.add_argument("--fixtures", required=True)
    p_prepare.add_argument("--data-dir", required=True)
    p_prepare.add_argument("--work", required=True)
    p_prepare.add_argument("--out", required=True)

    p_verify = sub.add_parser("verify-csharp")
    p_verify.add_argument("--work", required=True)
    p_verify.add_argument("--out", required=True)

    args = parser.parse_args(argv)

    if args.mode == "prepare":
        data = {
            "existing": observe_existing(args.data_dir),
            "values": observe_values(),
            "schemas": observe_schemas(),
            "sdf": observe_sdf(args.fixtures),
            "composition": observe_composition(args.fixtures),
            "time": observe_time(),
            "relationships": observe_relationships(),
            "roundtrip": observe_roundtrip(args.work),
        }
    else:
        data = observe_csharp(args.work)

    write_json(args.out, data)
    return 0


if __name__ == "__main__":
    sys.exit(main())
