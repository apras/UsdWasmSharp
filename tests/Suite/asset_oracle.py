#!/usr/bin/env python3
"""Canonical observations of real USD assets via Python pxr (the oracle).

Usage:
  asset_oracle.py --manifest CACHE/resolved.json --out FILE

The manifest is written by fetch_assets.py:
  [{"id": ..., "rootPath": <absolute path>, "license": ..., "source": ...}]

Output JSON: {assetId: observation}.  The C# test runner must produce the
identical schema through the typed UsdWasmSharp API; compare.py diffs them.

Observation schema (all ordering deterministic; JSON dumped sort_keys):

  {
    "primCount": int,                 # len(stage.TraverseAll())
    "typeHistogram": {typeName: int}, # GetTypeName(); "" = typeless prim
    "firstPaths": [str, ...],         # first 20 TraverseAll() prim paths
    "defaultPrim": str | null,        # default prim path
    "startTimeCode": float,           # stage.GetStartTimeCode()
    "endTimeCode": float,             # stage.GetEndTimeCode()
    "timeCodesPerSecond": float,      # stage.GetTimeCodesPerSecond()
    "upAxis": str | null,             # authored stage metadata only
    "metersPerUnit": float | null,    # authored stage metadata only
    "compositionCounts": {            # prims (TraverseAll) having each arc
      "references": int,              #   HasAuthoredReferences()
      "payloads": int,                #   HasAuthoredPayloads()
      "variantSets": int,             #   HasVariantSets()
      "inherits": int,                #   HasAuthoredInherits()
      "specializes": int              #   HasAuthoredSpecializes()
    },
    "attrStats": {                    # over all prims' GetAttributes()
      "total": int,
      "valued": int,                  #   HasValue() (default or samples)
      "timeSampled": int,             #   GetNumTimeSamples() > 0
      "typeHistogram": {typeName: int}  # str(GetTypeName()), e.g. float3[]
    },
    "representativeAttrs": [          # first 12, sorted by (primPath, name),
      {"path": str,                   #   among attrs whose default-time
       "type": str,                   #   Get() is not None and is scalar
       "value": <canonical>}          #   or an array of <= 16 elements
    ],
    "largeArraySummary": {            # largest array attr by element count
      "path": str, "type": str,       #   (ties: first in (path, name) sort)
      "length": int,
      "checksum": float               # sum of all numeric components
    } | null,                         #   (bool counts as 0/1); for
                                      #   non-numeric arrays, float(length)
    "rootLayer": {"subLayerCount": int},   # len(rootLayer.subLayerPaths)
    "flatten": {
      "primCount": int,               # TraverseAll() of flattened stage
      "typeHistogram": {typeName: int},
      "exportLength": int,            # len of canonical export text (chars)
      "exportSha256": str             # sha256 of canonical export (utf-8)
    }
  }

Canonical values:
  bool/int/float/str  as-is (non-finite float -> {"$float": "NaN"|"Infinity"
                      |"-Infinity"})
  token (by attr type; pxr returns plain str)
                      {"$token": str}; token[] -> [{"$token": str}, ...]
  Sdf.AssetPath       {"$asset": authored path}   (never the resolved path,
                      which is machine-dependent)
  Sdf.Path            {"$path": str}
  Gf vec/matrix/range list of components (matrix: row-major flat list;
                      range: [min..., max...])
  Gf quat             [real, imagX, imagY, imagZ]
  Vt array / list     list of canonical elements
  dict                {key: canonical} (keys sorted by JSON dump)
  anything else       {"$unsupported": "<python type name>"}

Flatten canonicalization (the C# runner must apply exactly this):
SdfLayer.ExportToString() of a flattened stage is not byte-stable:
  * the layer doc metadata embeds the root layer identifier (absolute
    host path here, WASI path in the C# runner);
  * asset-valued attributes are exported as absolute paths @/abs/...@;
  * instance prototypes are named Flattened_Prototype_<n> with unstable
    numbering, and prim order inside flattened prototypes varies.
Canonical form, in order:
  1. replace every occurrence of the exact root-layer identifier with
     "<rootLayer>";
  2. replace @/any/abs/path/<basename>@ with @<basename>@
     (regex: @/[^@]*/([^/@]+)@ -> @\\1@);
  3. replace @anon:0x<hex>: with @anon:ADDR:;
  4. replace Flattened_Prototype_<digits> with Flattened_Prototype_N;
  5. sort the lines (lexicographic, by Unicode code point) and join
     with "\n" (no trailing newline added beyond the join).
exportLength/exportSha256 are over this canonical text (utf-8).

An asset that fails to open/read yields {"error": "<message>"} and the run
continues; the exit code is nonzero only if every asset failed.  A flatten
failure alone yields "flatten": {"error": "<message>"}.
"""

import argparse
import hashlib
import json
import math
import re
import sys


def canon(value, type_name=None):
    """Canonical JSON-able form of a pxr attribute value (see docstring).
    type_name (str(GetTypeName())) drives token marking, because pxr
    returns token values as plain str."""
    from pxr import Sdf

    if type_name == "token":
        return {"$token": str(value)}
    if type_name == "token[]":
        return [{"$token": str(v)} for v in value]

    if value is None or isinstance(value, (bool, int, str)):
        return value
    if isinstance(value, float):
        if math.isnan(value):
            return {"$float": "NaN"}
        if math.isinf(value):
            return {"$float": "Infinity" if value > 0 else "-Infinity"}
        return value
    if isinstance(value, Sdf.AssetPath):
        return {"$asset": value.path}
    if isinstance(value, Sdf.Path):
        return {"$path": str(value)}
    # (pxr returns half values as plain float; no Gf.Half wrapper)
    if hasattr(value, "GetReal") and hasattr(value, "GetImaginary"):
        imag = value.GetImaginary()
        return [canon(float(value.GetReal())),
                canon(float(imag[0])), canon(float(imag[1])),
                canon(float(imag[2]))]
    if hasattr(value, "GetMin") and hasattr(value, "GetMax"):
        return [canon(v) for v in list(value.GetMin()) + list(value.GetMax())]
    if isinstance(value, dict):
        return {str(k): canon(v) for k, v in value.items()}
    # Gf matrix: flat row-major list (matches oracle.py canonical form).
    if type(value).__module__ == "pxr.Gf" and \
            type(value).__name__.startswith("Matrix"):
        dim = int(type(value).__name__[-2])
        return [canon(float(value[r][c]))
                for r in range(dim) for c in range(dim)]
    # Vt arrays, Gf vec, lists, tuples.
    try:
        items = list(value)
    except TypeError:
        return {"$unsupported": type(value).__name__}
    return [canon(v) for v in items]


def numeric_checksum(value):
    """Sum of all numeric components, or None if any component is
    non-numeric (token/string/asset/path/...).  Bool counts as 0/1."""
    from pxr import Sdf

    if isinstance(value, bool):
        return float(value)
    if isinstance(value, (int, float)):
        return float(value)
    if isinstance(value, (str, Sdf.AssetPath, Sdf.Path)):
        return None
    if hasattr(value, "GetReal") and hasattr(value, "GetImaginary"):
        parts = [value.GetReal()] + list(value.GetImaginary())
        return sum(float(p) for p in parts)
    if hasattr(value, "GetMin") and hasattr(value, "GetMax"):
        parts = list(value.GetMin()) + list(value.GetMax())
        return sum(float(p) for p in parts)
    try:
        items = list(value)
    except TypeError:
        # other scalar wrappers
        try:
            return float(value)
        except (TypeError, ValueError):
            return None
    total = 0.0
    for item in items:
        part = numeric_checksum(item)
        if part is None:
            return None
        total += part
    return total


def type_histogram(prims):
    hist = {}
    for prim in prims:
        t = prim.GetTypeName()
        hist[t] = hist.get(t, 0) + 1
    return hist


def observe(root_path):
    from pxr import Usd

    stage = Usd.Stage.Open(root_path)
    if stage is None:
        raise RuntimeError(f"Usd.Stage.Open returned None for {root_path}")
    prims = list(stage.TraverseAll())

    composition = {"references": 0, "payloads": 0, "variantSets": 0,
                   "inherits": 0, "specializes": 0}
    attr_total = attr_valued = attr_sampled = 0
    attr_types = {}
    all_attrs = []  # (primPath, attrName, attr)
    for prim in prims:
        if prim.HasAuthoredReferences():
            composition["references"] += 1
        if prim.HasAuthoredPayloads():
            composition["payloads"] += 1
        if prim.HasVariantSets():
            composition["variantSets"] += 1
        if prim.HasAuthoredInherits():
            composition["inherits"] += 1
        if prim.HasAuthoredSpecializes():
            composition["specializes"] += 1
        prim_path = str(prim.GetPath())
        for attr in prim.GetAttributes():
            attr_total += 1
            if attr.HasValue():
                attr_valued += 1
            if attr.GetNumTimeSamples() > 0:
                attr_sampled += 1
            t = str(attr.GetTypeName())
            attr_types[t] = attr_types.get(t, 0) + 1
            all_attrs.append((prim_path, attr.GetName(), attr))
    all_attrs.sort(key=lambda e: (e[0], e[1]))

    representative = []
    largest = None  # (length, path, type, checksum)
    for prim_path, name, attr in all_attrs:
        type_name = str(attr.GetTypeName())
        is_array = type_name.endswith("[]")
        value = attr.Get()  # default time; None if only time samples
        if value is None:
            continue
        if is_array:
            length = len(value)
            if largest is None or length > largest[0]:
                checksum = numeric_checksum(value)
                if checksum is None:
                    checksum = float(length)
                largest = (length, f"{prim_path}.{name}", type_name, checksum)
            if length > 16:
                continue
        if len(representative) < 12:
            representative.append({
                "path": f"{prim_path}.{name}",
                "type": type_name,
                "value": canon(value, type_name),
            })

    default_prim = stage.GetDefaultPrim()
    obs = {
        "primCount": len(prims),
        "typeHistogram": type_histogram(prims),
        "firstPaths": [str(p.GetPath()) for p in prims[:20]],
        "defaultPrim": (str(default_prim.GetPath())
                        if default_prim and default_prim.IsValid() else None),
        "startTimeCode": float(stage.GetStartTimeCode()),
        "endTimeCode": float(stage.GetEndTimeCode()),
        "timeCodesPerSecond": float(stage.GetTimeCodesPerSecond()),
        "upAxis": (str(stage.GetMetadata("upAxis"))
                   if stage.HasAuthoredMetadata("upAxis") else None),
        "metersPerUnit": (float(stage.GetMetadata("metersPerUnit"))
                          if stage.HasAuthoredMetadata("metersPerUnit")
                          else None),
        "compositionCounts": composition,
        "attrStats": {
            "total": attr_total,
            "valued": attr_valued,
            "timeSampled": attr_sampled,
            "typeHistogram": attr_types,
        },
        "representativeAttrs": representative,
        "largeArraySummary": (
            {"path": largest[1], "type": largest[2], "length": largest[0],
             "checksum": largest[3]} if largest is not None else None),
        "rootLayer": {
            "subLayerCount": len(stage.GetRootLayer().subLayerPaths),
        },
    }

    try:
        flat_layer = stage.Flatten()
        flat_stage = Usd.Stage.Open(flat_layer)
        flat_prims = list(flat_stage.TraverseAll())
        export = flat_layer.ExportToString()
        root_id = stage.GetRootLayer().identifier
        if root_id:
            export = export.replace(root_id, "<rootLayer>")
        export = re.sub(r"@/[^@]*/([^/@]+)@", r"@\1@", export)
        export = re.sub(r"@anon:0x[0-9a-fA-F]+:", "@anon:ADDR:", export)
        export = re.sub(r"Flattened_Prototype_\d+",
                        "Flattened_Prototype_N", export)
        export = "\n".join(sorted(export.split("\n")))
        obs["flatten"] = {
            "primCount": len(flat_prims),
            "typeHistogram": type_histogram(flat_prims),
            "exportLength": len(export),
            "exportSha256": hashlib.sha256(
                export.encode("utf-8")).hexdigest(),
        }
    except Exception as e:  # keep the rest of the observation usable
        obs["flatten"] = {"error": f"{type(e).__name__}: {e}"}
    return obs


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--manifest", required=True,
                    help="resolved.json written by fetch_assets.py")
    ap.add_argument("--out", required=True, help="output JSON file")
    args = ap.parse_args(argv)

    with open(args.manifest) as f:
        manifest = json.load(f)

    results = {}
    failures = 0
    for entry in manifest:
        asset_id = entry["id"]
        try:
            results[asset_id] = observe(entry["rootPath"])
            obs = results[asset_id]
            print(f"[{asset_id}] prims={obs['primCount']} "
                  f"attrs={obs['attrStats']['total']} "
                  f"timeSampled={obs['attrStats']['timeSampled']} "
                  f"flattenPrims={obs['flatten'].get('primCount', 'ERROR')}")
        except Exception as e:
            failures += 1
            results[asset_id] = {"error": f"{type(e).__name__}: {e}"}
            print(f"[{asset_id}] ERROR: {e}", file=sys.stderr)

    with open(args.out, "w") as f:
        json.dump(results, f, indent=2, sort_keys=True, ensure_ascii=True,
                  allow_nan=False)
        f.write("\n")
    print(f"wrote {args.out} ({len(results)} asset(s), {failures} failed)")
    if manifest and failures == len(manifest):
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
