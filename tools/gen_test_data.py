#!/usr/bin/env python3
"""Generate the self-made test scenes used by sample/ and tests/.

Provenance: both files are synthetic scenes created for this project
(no third-party assets). Requires official pxr bindings, e.g.
`pip install usd-core==26.11`.

Usage: python3 tools/gen_test_data.py [output-dir]   (default: sample/data)
"""
import os
import sys

from pxr import Gf, Sdf, Usd, UsdGeom, Vt


def build_test_scene(out_dir: str) -> None:
    """Write the minimal test.usdc scene.

    Cube size / Sphere radius are schema fallback values (2 / 1),
    intentionally not authored.

    Args:
        out_dir: Directory the scene file is written to.
    """
    stage = Usd.Stage.CreateNew(os.path.join(out_dir, "test.usdc"))
    UsdGeom.Xform.Define(stage, "/World")
    UsdGeom.Cube.Define(stage, "/World/Cube")
    UsdGeom.Sphere.Define(stage, "/World/Sphere")
    UsdGeom.Mesh.Define(stage, "/World/Mesh")
    stage.SetDefaultPrim(stage.GetPrimAtPath("/World"))
    stage.GetRootLayer().Save()
    print("saved test.usdc")


def build_big_test_scene(out_dir: str) -> None:
    """Write big_test.usdc: 2,000 cubes plus a 50,000-point mesh.

    Expected checksums: prims=2002, cubes=2000, sizeSum=2900,
    scoreSum=999500, points=50000, pointsXSum=1249975.

    Args:
        out_dir: Directory the scene file is written to.
    """
    stage = Usd.Stage.CreateNew(os.path.join(out_dir, "big_test.usdc"))
    UsdGeom.Xform.Define(stage, "/World")
    for i in range(2000):
        cube = UsdGeom.Cube.Define(stage, f"/World/Cube_{i:04d}")
        cube.GetSizeAttr().Set(1.0 + (i % 10) * 0.1)
        prim = cube.GetPrim()
        prim.CreateAttribute("score", Sdf.ValueTypeNames.Double, True).Set(
            i * 0.5)
        prim.CreateAttribute("label", Sdf.ValueTypeNames.Token, True).Set(
            f"label_{i % 100}")
        prim.CreateAttribute("offset", Sdf.ValueTypeNames.Float3, True).Set(
            Gf.Vec3f(i * 0.01, 1.0, 2.0))

    mesh = UsdGeom.Mesh.Define(stage, "/World/BigMesh")
    points = Vt.Vec3fArray(50000)
    for i in range(50000):
        points[i] = Gf.Vec3f(i * 0.001, (i % 100) * 0.01, 3.0)
    mesh.GetPointsAttr().Set(points)
    stage.GetRootLayer().Save()
    print("saved big_test.usdc")


def main(argv: list[str]) -> int:
    """Generate both test scenes.

    Args:
        argv: Command line (argv[1] = output dir, optional).

    Returns:
        Process exit code.
    """
    out_dir = argv[1] if len(argv) > 1 else os.path.join(
        os.path.dirname(os.path.abspath(__file__)), "..", "sample", "data")
    os.makedirs(out_dir, exist_ok=True)
    build_test_scene(out_dir)
    build_big_test_scene(out_dir)
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
