#!/usr/bin/env python3
"""Build the imaging instancing fixture + pxr ground truth.

Scene (written to <outdir>/instancing.usdc):
  /World/Proto/Box          Mesh prototype: cube, a vertex float primvar
                            (temperature) and a constant color3f primvar
                            (displayColor), plus a GeomSubset child.
  /World/Copies             PointInstancer over the prototype with
                            positions + scales (3 instances).
  /World/Dust               Points prim -- must be reported as
                            unsupported, never silently dropped.

Expected per-instance world transforms are composed here with Gf in
Hydra's documented order (instancer * T * R * S * instanceTransform *
prototype), so the C# test compares the native capture delegate's
composition against an independent computation.

Usage: make_instancing.py <outdir>   (needs pxr: pip install usd-core)
"""
import json
import os
import sys

from pxr import Gf, Usd, UsdGeom, UsdLux  # noqa: F401  (UsdLux: schema reg)


def main() -> int:
    outdir = sys.argv[1]
    os.makedirs(outdir, exist_ok=True)
    scene_path = os.path.join(outdir, "instancing.usdc")
    stage = Usd.Stage.CreateNew(scene_path)
    world = UsdGeom.Xform.Define(stage, "/World")
    stage.SetDefaultPrim(world.GetPrim())

    proto = UsdGeom.Xform.Define(stage, "/World/Proto")
    box = UsdGeom.Mesh.Define(stage, "/World/Proto/Box")
    h = 0.5
    pts = [(-h, -h, -h), (h, -h, -h), (h, h, -h), (-h, h, -h),
           (-h, -h, h), (h, -h, h), (h, h, h), (-h, h, h)]
    counts = [4, 4, 4, 4, 4, 4]
    indices = [0, 1, 2, 3, 3, 2, 6, 7, 7, 6, 5, 4,
               4, 5, 1, 0, 5, 6, 2, 1, 4, 0, 3, 7]
    box.GetPointsAttr().Set(pts)
    box.GetFaceVertexCountsAttr().Set(counts)
    box.GetFaceVertexIndicesAttr().Set(indices)
    box.GetSubdivisionSchemeAttr().Set("none")
    api = UsdGeom.PrimvarsAPI(box)
    temp = api.CreatePrimvar("temperature", _float_array_type(),
                             UsdGeom.Tokens.vertex)
    temp.Set([0.0, 0.125, 0.25, 0.375, 0.5, 0.625, 0.75, 0.875])
    color = api.CreatePrimvar("displayColor", _color_array_type(),
                              UsdGeom.Tokens.constant)
    color.Set([Gf.Vec3f(1.0, 0.0, 0.0)])
    subset = UsdGeom.Subset.Define(stage, "/World/Proto/Box/MatSubset")
    subset.GetFamilyNameAttr().Set("materialBind")
    subset.GetIndicesAttr().Set([0, 1])

    inst = UsdGeom.PointInstancer.Define(stage, "/World/Copies")
    inst.CreatePrototypesRel().SetTargets(["/World/Proto"])
    positions = [Gf.Vec3f(0, 0, 0), Gf.Vec3f(3, 0, 0), Gf.Vec3f(0, 4, 0)]
    scales = [Gf.Vec3f(1, 1, 1), Gf.Vec3f(2, 1, 1), Gf.Vec3f(1, 0.5, 1)]
    inst.GetPositionsAttr().Set(positions)
    inst.GetScalesAttr().Set(scales)
    inst.GetProtoIndicesAttr().Set([0, 0, 0])

    dust = UsdGeom.Points.Define(stage, "/World/Dust")
    dust.GetPointsAttr().Set([Gf.Vec3f(0, 0, 0), Gf.Vec3f(1, 1, 1)])

    stage.GetRootLayer().Save()

    # Expected world transforms: identity instancer transform, then
    # T * S per instance, then the prototype's world transform (identity
    # here -- Proto and Box carry no xform ops).
    expected = []
    for pos, scale in zip(positions, scales):
        m = Gf.Matrix4d(1.0)
        m = m * Gf.Matrix4d(1.0).SetTranslate(Gf.Vec3d(pos))
        m = m * Gf.Matrix4d(1.0).SetScale(Gf.Vec3d(scale))
        expected.append([x for row in m for x in row])

    truth = {
        "meshPath": "/World/Proto/Box",
        "instancerPath": "/World/Copies",
        "instanceIndices": [0, 1, 2],
        "instanceWorldTransforms": expected,
        "instanceTranslations": [[p[0], p[1], p[2]] for p in positions],
        "temperature": {
            "interpolation": "vertex",
            "typeName": "float[]",
            "values": [0.0, 0.125, 0.25, 0.375, 0.5, 0.625, 0.75, 0.875],
        },
        "displayColor": {
            "interpolation": "constant",
            "values": [[1.0, 0.0, 0.0]],
        },
        "unsupported": [
            {"path": "/World/Dust", "type": "Points"},
            {"path": "/World/Proto/Box/MatSubset", "type": "GeomSubset"},
        ],
    }
    with open(os.path.join(outdir, "instancing_truth.json"), "w") as f:
        json.dump(truth, f, indent=1)
    print("instancing fixture:", scene_path)
    return 0


def _float_array_type():
    from pxr import Sdf
    return Sdf.ValueTypeNames.FloatArray


def _color_array_type():
    from pxr import Sdf
    return Sdf.ValueTypeNames.Color3fArray


if __name__ == "__main__":
    raise SystemExit(main())
