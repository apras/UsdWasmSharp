// hdx_shim.cpp - UsdWasmSharp imaging module: Hydra hand-off delegate.
//
// Opens a UsdStage, populates an HdRenderIndex through the real
// UsdImagingDelegate, and syncs it into a custom HdRenderDelegate that
// records what Hydra produces (mesh topology + points/normals/primvars +
// world transforms + instancing basics, material networks, cameras,
// lights). Extracted data crosses to the C# host via a small hand-written
// C ABI (JSON summary + raw geometry buffers). No GL anywhere: HdStorm is
// not built (PXR_ENABLE_GL_SUPPORT=OFF); this delegate is the extraction
// endpoint and the host renders, following the needle-tools hdJavaScript
// pattern.
//
// Build config: single-thread + new Wasm exceptions, monolithic
// libusd_m.a with imaging enabled (see scripts/build-imaging-module.sh).

#include <cstdio>
#include <sys/stat.h>
#include <algorithm>
#include <cstring>
#include <cstdlib>
#include <iomanip>
#include <map>
#include <memory>
#include <sstream>
#include <string>
#include <utility>
#include <vector>

#include "pxr/pxr.h"
#include "pxr/base/gf/half.h"
#include "pxr/base/gf/matrix4d.h"
#include "pxr/base/gf/matrix4f.h"
#include "pxr/base/gf/quatd.h"
#include "pxr/base/gf/rotation.h"
#include "pxr/base/gf/vec2d.h"
#include "pxr/base/gf/vec2f.h"
#include "pxr/base/gf/vec2h.h"
#include "pxr/base/gf/vec2i.h"
#include "pxr/base/gf/vec3d.h"
#include "pxr/base/gf/vec3f.h"
#include "pxr/base/gf/vec3h.h"
#include "pxr/base/gf/vec3i.h"
#include "pxr/base/gf/vec4d.h"
#include "pxr/base/gf/vec4f.h"
#include "pxr/base/gf/vec4h.h"
#include "pxr/base/gf/vec4i.h"
#include "pxr/base/tf/token.h"
#include "pxr/base/vt/array.h"
#include "pxr/base/vt/value.h"
#include "pxr/usd/sdf/assetPath.h"
#include "pxr/usd/sdf/path.h"
#include "pxr/usd/usd/prim.h"
#include "pxr/usd/usd/stage.h"
#include "pxr/usd/usd/timeCode.h"

#include "pxr/imaging/hd/bprim.h"
#include "pxr/imaging/hd/camera.h"
#include "pxr/imaging/hd/changeTracker.h"
#include "pxr/imaging/hd/instancer.h"
#include "pxr/imaging/hd/light.h"
#include "pxr/imaging/hd/material.h"
#include "pxr/imaging/hd/meshTopology.h"
#include "pxr/imaging/hd/renderDelegate.h"
#include "pxr/imaging/hd/renderIndex.h"
#include "pxr/imaging/hd/resourceRegistry.h"
#include "pxr/imaging/hd/rprim.h"
#include "pxr/imaging/hd/rprimCollection.h"
#include "pxr/imaging/hd/sceneDelegate.h"
#include "pxr/imaging/hd/sprim.h"
#include "pxr/imaging/hd/tokens.h"
#include "pxr/imaging/hd/types.h"

#include "pxr/usdImaging/usdImaging/delegate.h"

#include "pxr/base/plug/registry.h"
#include "pxr/base/tf/errorMark.h"
#include "oneapi/tbb/global_control.h"

#include "embedded_resources.h"

PXR_NAMESPACE_USING_DIRECTIVE

static std::string g_lastError;
static int fail(const std::string& msg) { g_lastError = msg; return -1; }

// ------------------------------------------------------------ captured data
struct PrimvarCapture {
    std::string name;
    std::string interpolation;
    std::string role;
    std::string typeName;
    int elementSize = 1;
    bool indexed = false;
    VtIntArray indices;
    // JSON array of values (vectors/matrices are nested arrays), or an
    // empty string when the value type is not exported by this ABI.
    std::string valuesJson;
    std::string unsupportedReason;
};

struct MeshCapture {
    std::string path;
    std::string materialPath;
    VtVec3fArray points;
    VtVec3fArray normals;
    std::string normalsInterpolation;
    VtIntArray faceVertexCounts;
    VtIntArray faceVertexIndices;
    TfToken orientation;
    GfMatrix4d transform = GfMatrix4d(1.0);
    std::vector<PrimvarCapture> primvars;
    // Instancing basics (single-level PointInstancer / native instancing).
    // instancePrimvars are the raw Hydra instance primvars; the computed
    // world transforms are only emitted for a single instancer level --
    // nested instancing is reported in g_unsupported instead of guessing.
    std::string instancerPath;
    VtIntArray instanceIndices;
    std::vector<PrimvarCapture> instancePrimvars;
    std::vector<GfMatrix4d> instanceWorldTransforms;
};

struct UnsupportedCapture {
    std::string path;
    std::string typeName;
    std::string reason;
};

struct MaterialCapture {
    std::string path;
    // network dump: node identifier -> {param name -> json value}
    std::string networkJson;
};

struct CameraCapture {
    std::string path;
    GfMatrix4d transform = GfMatrix4d(1.0);
    GfMatrix4d projection = GfMatrix4d(1.0);
    float focalLength = 0, horizontalAperture = 0, verticalAperture = 0;
    float focusDistance = 0, fStop = 0;
};

struct LightCapture {
    std::string path;
    std::string typeId;
    GfMatrix4d transform = GfMatrix4d(1.0);
    std::string paramsJson;  // {name: value} for probed tokens
};

static std::vector<MeshCapture> g_meshes;
static std::vector<MaterialCapture> g_materials;
static std::vector<CameraCapture> g_cameras;
static std::vector<LightCapture> g_lights;
static std::vector<UnsupportedCapture> g_unsupported;
static int g_rprimCount = 0, g_sprimCount = 0;

static void _AddUnsupported(const std::string& path,
                            const std::string& typeName,
                            const std::string& reason) {
    for (const UnsupportedCapture& u : g_unsupported)
        if (u.path == path && u.typeName == typeName && u.reason == reason)
            return;
    g_unsupported.push_back({path, typeName, reason});
}

// ------------------------------------------------------------ VtValue -> JSON
static std::string _JsonEscape(const std::string& s) {
    std::string out;
    for (char c : s) {
        switch (c) {
        case '"': out += "\\\""; break;
        case '\\': out += "\\\\"; break;
        case '\n': out += "\\n"; break;
        default: out += c;
        }
    }
    return out;
}

static std::string _Num(double x) {
    std::ostringstream os;
    os << std::setprecision(9) << x;
    return os.str();
}

template <typename T>
static std::string _VecJson(const T& x, size_t n) {
    std::ostringstream os;
    os << "[";
    for (size_t i = 0; i < n; ++i) {
        if (i) os << ",";
        os << _Num(double(x[i]));
    }
    os << "]";
    return os.str();
}

// One scalar element -> JSON. Returns false for types this ABI does not
// export (the caller then reports the value as unsupported rather than
// silently dropping it).
static bool _ScalarToJson(const VtValue& v, std::string* out) {
    if (v.IsHolding<bool>()) { *out = v.Get<bool>() ? "true" : "false"; }
    else if (v.IsHolding<int>()) { *out = std::to_string(v.Get<int>()); }
    else if (v.IsHolding<unsigned int>()) { *out = std::to_string(v.Get<unsigned int>()); }
    else if (v.IsHolding<long>()) { *out = std::to_string(v.Get<long>()); }
    else if (v.IsHolding<unsigned long>()) { *out = std::to_string(v.Get<unsigned long>()); }
    else if (v.IsHolding<float>()) { *out = _Num(v.Get<float>()); }
    else if (v.IsHolding<double>()) { *out = _Num(v.Get<double>()); }
    else if (v.IsHolding<GfHalf>()) { *out = _Num(float(v.Get<GfHalf>())); }
    else if (v.IsHolding<GfVec2f>()) { *out = _VecJson(v.Get<GfVec2f>(), 2); }
    else if (v.IsHolding<GfVec3f>()) { *out = _VecJson(v.Get<GfVec3f>(), 3); }
    else if (v.IsHolding<GfVec4f>()) { *out = _VecJson(v.Get<GfVec4f>(), 4); }
    else if (v.IsHolding<GfVec2d>()) { *out = _VecJson(v.Get<GfVec2d>(), 2); }
    else if (v.IsHolding<GfVec3d>()) { *out = _VecJson(v.Get<GfVec3d>(), 3); }
    else if (v.IsHolding<GfVec4d>()) { *out = _VecJson(v.Get<GfVec4d>(), 4); }
    else if (v.IsHolding<GfVec2h>()) { *out = _VecJson(v.Get<GfVec2h>(), 2); }
    else if (v.IsHolding<GfVec3h>()) { *out = _VecJson(v.Get<GfVec3h>(), 3); }
    else if (v.IsHolding<GfVec4h>()) { *out = _VecJson(v.Get<GfVec4h>(), 4); }
    else if (v.IsHolding<GfVec2i>()) { *out = _VecJson(v.Get<GfVec2i>(), 2); }
    else if (v.IsHolding<GfVec3i>()) { *out = _VecJson(v.Get<GfVec3i>(), 3); }
    else if (v.IsHolding<GfVec4i>()) { *out = _VecJson(v.Get<GfVec4i>(), 4); }
    else if (v.IsHolding<GfMatrix4d>()) {
        auto m = v.Get<GfMatrix4d>();
        std::ostringstream os; os << "[";
        for (int r = 0; r < 4; ++r)
            for (int c = 0; c < 4; ++c) {
                if (r || c) os << ",";
                os << _Num(m[r][c]);
            }
        os << "]"; *out = os.str();
    }
    else if (v.IsHolding<TfToken>()) { *out = "\"" + _JsonEscape(v.Get<TfToken>().GetString()) + "\""; }
    else if (v.IsHolding<std::string>()) { *out = "\"" + _JsonEscape(v.Get<std::string>()) + "\""; }
    else if (v.IsHolding<SdfAssetPath>()) { *out = "\"" + _JsonEscape(v.Get<SdfAssetPath>().GetAssetPath()) + "\""; }
    else { return false; }
    return true;
}

template <typename T>
static bool _ArrayToJson(const VtValue& v, std::string* out) {
    if (!v.IsHolding<VtArray<T>>()) return false;
    const VtArray<T> a = v.Get<VtArray<T>>();
    std::ostringstream os;
    os << "[";
    for (size_t i = 0; i < a.size(); ++i) {
        if (i) os << ",";
        VtValue elem(a[i]);
        std::string s;
        if (!_ScalarToJson(elem, &s)) return false;
        os << s;
    }
    os << "]";
    *out = os.str();
    return true;
}

// VtValue -> JSON for scalars and the array types the extraction ABI
// exports. Unsupported types become a "<type>" placeholder in material /
// light parameter contexts (where the spike ABI already behaved that
// way); primvar capture checks _ValueToJsonSupported first and reports
// the primvar explicitly instead.
static bool _ValueToJsonSupported(const VtValue& v, std::string* out) {
    if (v.IsEmpty()) { *out = "null"; return true; }
    if (_ScalarToJson(v, out)) return true;
    return _ArrayToJson<bool>(v, out) || _ArrayToJson<int>(v, out) ||
           _ArrayToJson<unsigned int>(v, out) ||
           _ArrayToJson<long>(v, out) ||
           _ArrayToJson<unsigned long>(v, out) ||
           _ArrayToJson<float>(v, out) || _ArrayToJson<double>(v, out) ||
           _ArrayToJson<GfHalf>(v, out) ||
           _ArrayToJson<GfVec2f>(v, out) || _ArrayToJson<GfVec3f>(v, out) ||
           _ArrayToJson<GfVec4f>(v, out) || _ArrayToJson<GfVec2d>(v, out) ||
           _ArrayToJson<GfVec3d>(v, out) || _ArrayToJson<GfVec4d>(v, out) ||
           _ArrayToJson<GfVec2h>(v, out) || _ArrayToJson<GfVec3h>(v, out) ||
           _ArrayToJson<GfVec4h>(v, out) || _ArrayToJson<GfVec2i>(v, out) ||
           _ArrayToJson<GfVec3i>(v, out) || _ArrayToJson<GfVec4i>(v, out) ||
           _ArrayToJson<GfMatrix4d>(v, out) ||
           _ArrayToJson<TfToken>(v, out) ||
           _ArrayToJson<std::string>(v, out) ||
           _ArrayToJson<SdfAssetPath>(v, out);
}

static std::string _ValueToJson(const VtValue& v) {
    std::string s;
    if (_ValueToJsonSupported(v, &s)) return s;
    return "\"<" + _JsonEscape(v.GetTypeName()) + ">\"";
}

static std::string _MatrixJson(const GfMatrix4d& m) {
    std::ostringstream os;
    os << "[";
    for (int r = 0; r < 4; ++r)
        for (int c = 0; c < 4; ++c) {
            if (r || c) os << ",";
            os << m[r][c];
        }
    os << "]";
    return os.str();
}

// ------------------------------------------------------------ capture rprim
class CaptureMesh final : public HdRprim {
public:
    CaptureMesh(SdfPath const& id, SdfPath const& /*instancerId*/)
        : HdRprim(id) {}

    HdDirtyBits GetInitialDirtyBitsMask() const override {
        return HdChangeTracker::AllDirty;
    }
    void Sync(HdSceneDelegate* sceneDelegate, HdRenderParam* /*param*/,
              HdDirtyBits* dirtyBits, TfToken const& /*reprToken*/) override {
        const SdfPath& id = GetId();
        MeshCapture cap;
        cap.path = id.GetString();

        HdMeshTopology topo = sceneDelegate->GetMeshTopology(id);
        cap.faceVertexCounts = topo.GetFaceVertexCounts();
        cap.faceVertexIndices = topo.GetFaceVertexIndices();
        cap.orientation = topo.GetOrientation();

        cap.points = _GetVec3fPrimvar(sceneDelegate, id, HdTokens->points);

        // Primvars: points/normals have dedicated raw-buffer exports;
        // every other primvar is captured with its values (or an explicit
        // unsupported reason when its type is outside the ABI).
        static const HdInterpolation kInterps[] = {
            HdInterpolationConstant, HdInterpolationUniform,
            HdInterpolationVarying, HdInterpolationVertex,
            HdInterpolationFaceVarying, HdInterpolationInstance};
        for (HdInterpolation interp : kInterps) {
            for (const HdPrimvarDescriptor& d :
                     sceneDelegate->GetPrimvarDescriptors(id, interp)) {
                if (d.name == HdTokens->normals) {
                    cap.normalsInterpolation = _InterpName(interp);
                    cap.normals = _GetVec3fPrimvar(sceneDelegate, id, d.name);
                    continue;
                }
                if (d.name == HdTokens->points) continue;
                VtIntArray indices;
                VtValue value = sceneDelegate->GetIndexedPrimvar(
                    id, d.name, &indices);
                cap.primvars.push_back(
                    _MakePrimvar(d, interp, value, indices));
            }
        }

        cap.transform = sceneDelegate->GetTransform(id);
        SdfPath matId = sceneDelegate->GetMaterialId(id);
        cap.materialPath = matId.IsEmpty() ? std::string() : matId.GetString();

        _CaptureInstancing(sceneDelegate, id, &cap);

        g_meshes.push_back(std::move(cap));
        *dirtyBits = HdChangeTracker::Clean;
    }
    HdDirtyBits _PropagateDirtyBits(HdDirtyBits bits) const override { return bits; }
    void _InitRepr(TfToken const& /*reprToken*/, HdDirtyBits* dirtyBits) override {
        *dirtyBits = HdChangeTracker::AllDirty;
    }
    TfTokenVector const& GetBuiltinPrimvarNames() const override {
        static const TfTokenVector names;
        return names;
    }
    void Finalize(HdRenderParam* /*param*/) override {}

private:
    static const char* _InterpName(HdInterpolation i) {
        switch (i) {
        case HdInterpolationConstant: return "constant";
        case HdInterpolationUniform: return "uniform";
        case HdInterpolationVarying: return "varying";
        case HdInterpolationVertex: return "vertex";
        case HdInterpolationFaceVarying: return "faceVarying";
        case HdInterpolationInstance: return "instance";
        }
        return "unknown";
    }
    static VtVec3fArray _GetVec3fPrimvar(HdSceneDelegate* sd, SdfPath const& id,
                                         TfToken const& name) {
        VtIntArray indices;
        VtValue v = sd->GetIndexedPrimvar(id, name, &indices);
        if (!v.IsHolding<VtVec3fArray>()) return {};
        VtVec3fArray arr = v.Get<VtVec3fArray>();
        if (indices.empty()) return arr;
        VtVec3fArray out;
        out.reserve(indices.size());
        for (int i : indices)
            if (i >= 0 && i < (int)arr.size()) out.push_back(arr[i]);
        return out;
    }

    static PrimvarCapture _MakePrimvar(const HdPrimvarDescriptor& d,
                                       HdInterpolation interp,
                                       const VtValue& value,
                                       const VtIntArray& indices) {
        PrimvarCapture p;
        p.name = d.name.GetString();
        p.interpolation = _InterpName(interp);
        p.role = d.role.GetString();
        p.typeName = value.IsEmpty() ? std::string() : value.GetTypeName();
        p.elementSize = d.elementSize;
        p.indexed = d.indexed;
        p.indices = indices;
        if (value.IsEmpty()) {
            p.unsupportedReason = "scene delegate returned no value";
        } else if (!_ValueToJsonSupported(value, &p.valuesJson)) {
            p.unsupportedReason =
                "value type is not exported by the imaging ABI: " +
                value.GetTypeName();
        }
        return p;
    }

    // Single-level instancing: capture the instancer id, the prototype's
    // instance indices, the raw instance primvars, and -- when the
    // instancer has no parent -- the composed per-instance world
    // transforms, using Hydra's documented composition order
    // (instancerTransform * T * R * S * instanceTransform * proto local).
    static void _CaptureInstancing(HdSceneDelegate* sd, SdfPath const& id,
                                   MeshCapture* cap) {
        const SdfPath instancerId = sd->GetInstancerId(id);
        if (instancerId.IsEmpty()) return;
        cap->instancerPath = instancerId.GetString();
        cap->instanceIndices = sd->GetInstanceIndices(instancerId, id);

        for (const HdPrimvarDescriptor& d : sd->GetPrimvarDescriptors(
                 instancerId, HdInterpolationInstance)) {
            VtValue value = sd->Get(instancerId, d.name);
            cap->instancePrimvars.push_back(
                _MakePrimvar(d, HdInterpolationInstance, value, VtIntArray()));
        }

        const SdfPath parentId = sd->GetInstancerId(instancerId);
        if (!parentId.IsEmpty()) {
            _AddUnsupported(cap->path, "Mesh (nested instancing)",
                            "nested instancing: instance indices and raw "
                            "instance primvars are exported, but composed "
                            "per-instance world transforms are not computed "
                            "for nested instancers");
            return;
        }

        auto primvarValue = [&](const char* name) -> VtValue {
            for (const PrimvarCapture& p : cap->instancePrimvars)
                if (p.name == name && p.unsupportedReason.empty()) {
                    // Re-fetch the typed value; valuesJson is for the host.
                    return sd->Get(instancerId, TfToken(name));
                }
            return VtValue();
        };
        const VtValue translations = primvarValue("hydra:instanceTranslations");
        const VtValue rotations = primvarValue("hydra:instanceRotations");
        const VtValue scales = primvarValue("hydra:instanceScales");
        const VtValue transforms = primvarValue("hydra:instanceTransforms");
        const GfMatrix4d instancerXf = sd->GetInstancerTransform(instancerId);

        for (int index : cap->instanceIndices) {
            GfMatrix4d m = instancerXf;
            if (translations.IsHolding<VtVec3fArray>() &&
                index < (int)translations.Get<VtVec3fArray>().size()) {
                GfVec3f t = translations.Get<VtVec3fArray>()[index];
                m = m * GfMatrix4d(1.0).SetTranslate(GfVec3d(t));
            } else if (translations.IsHolding<VtVec3dArray>() &&
                       index < (int)translations.Get<VtVec3dArray>().size()) {
                m = m * GfMatrix4d(1.0).SetTranslate(
                            translations.Get<VtVec3dArray>()[index]);
            }
            if (rotations.IsHolding<VtVec4fArray>() &&
                index < (int)rotations.Get<VtVec4fArray>().size()) {
                GfVec4f q = rotations.Get<VtVec4fArray>()[index];
                GfMatrix4d r(1.0);
                r.SetRotate(GfRotation(GfQuatd(q[0], GfVec3d(q[1], q[2], q[3]))));
                m = m * r;
            }
            if (scales.IsHolding<VtVec3fArray>() &&
                index < (int)scales.Get<VtVec3fArray>().size()) {
                GfVec3f s = scales.Get<VtVec3fArray>()[index];
                m = m * GfMatrix4d(1.0).SetScale(GfVec3d(s));
            } else if (scales.IsHolding<VtVec3dArray>() &&
                       index < (int)scales.Get<VtVec3dArray>().size()) {
                m = m * GfMatrix4d(1.0).SetScale(
                            scales.Get<VtVec3dArray>()[index]);
            }
            if (transforms.IsHolding<VtMatrix4dArray>() &&
                index < (int)transforms.Get<VtMatrix4dArray>().size()) {
                m = m * transforms.Get<VtMatrix4dArray>()[index];
            } else if (transforms.IsHolding<VtArray<GfMatrix4f>>() &&
                       index < (int)transforms.Get<VtArray<GfMatrix4f>>().size()) {
                m = m * GfMatrix4d(transforms.Get<VtArray<GfMatrix4f>>()[index]);
            }
            cap->instanceWorldTransforms.push_back(m * cap->transform);
        }
    }
};

// HdMaterial / HdLight are abstract in 26.11 (no Sync of their own);
// render delegates subclass them. Ours just mark themselves clean --
// state is harvested from the scene delegate after SyncAll.
class CaptureMaterial final : public HdMaterial {
public:
    explicit CaptureMaterial(SdfPath const& id) : HdMaterial(id) {}
    void Sync(HdSceneDelegate*, HdRenderParam*, HdDirtyBits* bits) override {
        *bits = HdChangeTracker::Clean;
    }
    HdDirtyBits GetInitialDirtyBitsMask() const override {
        return HdChangeTracker::AllDirty;
    }
};

class CaptureLight final : public HdLight {
public:
    explicit CaptureLight(SdfPath const& id) : HdLight(id) {}
    void Sync(HdSceneDelegate*, HdRenderParam*, HdDirtyBits* bits) override {
        *bits = HdChangeTracker::Clean;
    }
    HdDirtyBits GetInitialDirtyBitsMask() const override {
        return HdChangeTracker::AllDirty;
    }
};

// Minimal instancer: the base HdInstancer tracks ids/parents and the
// scene delegate owns the data; extraction reads indices and instance
// primvars through the delegate, so no GPU buffer work is needed here.
class CaptureInstancer final : public HdInstancer {
public:
    CaptureInstancer(HdSceneDelegate* delegate, SdfPath const& id)
        : HdInstancer(delegate, id) {}
    void Sync(HdSceneDelegate* sceneDelegate, HdRenderParam* renderParam,
              HdDirtyBits* dirtyBits) override {
        HdInstancer::Sync(sceneDelegate, renderParam, dirtyBits);
        *dirtyBits = HdChangeTracker::Clean;
    }
    void Finalize(HdRenderParam* /*param*/) override {}
    HdDirtyBits GetInitialDirtyBitsMask() const override {
        return HdChangeTracker::AllDirty;
    }
};

// ------------------------------------------------------------ the delegate
class CaptureRenderDelegate final : public HdRenderDelegate {
public:
    CaptureRenderDelegate() : _registry(std::make_shared<HdResourceRegistry>()) {
        _supportedRprimTypes = {HdPrimTypeTokens->mesh};
        _supportedSprimTypes = {
            HdPrimTypeTokens->camera, HdPrimTypeTokens->material,
            TfToken("distantLight"), TfToken("sphereLight"),
            TfToken("rectLight"), TfToken("diskLight"), TfToken("domeLight"),
            TfToken("cylinderLight"), TfToken("portalLight"),
            TfToken("geometryLight")};
        _supportedBprimTypes = {};
    }

    const TfTokenVector& GetSupportedRprimTypes() const override { return _supportedRprimTypes; }
    const TfTokenVector& GetSupportedSprimTypes() const override { return _supportedSprimTypes; }
    const TfTokenVector& GetSupportedBprimTypes() const override { return _supportedBprimTypes; }
    HdResourceRegistrySharedPtr GetResourceRegistry() const override { return _registry; }
    void CommitResources(HdChangeTracker* /*tracker*/) override {}

    HdInstancer* CreateInstancer(HdSceneDelegate* delegate,
                                 SdfPath const& id) override {
        return new CaptureInstancer(delegate, id);
    }
    void DestroyInstancer(HdInstancer* instancer) override {
        delete instancer;
    }

    HdRprim* CreateRprim(TfToken const& typeId, SdfPath const& rprimId) override {
        if (typeId == HdPrimTypeTokens->mesh)
            return new CaptureMesh(rprimId, SdfPath());
        return nullptr;
    }

    HdRenderPassSharedPtr CreateRenderPass(
        HdRenderIndex* /*index*/, HdRprimCollection const& /*collection*/) override {
        return nullptr;  // capture-only delegate: no render passes
    }
    void DestroyRprim(HdRprim* rprim) override { delete rprim; }

    HdSprim* CreateSprim(TfToken const& typeId, SdfPath const& sprimId) override {
        _createdSprims.emplace_back(typeId, sprimId);
        if (typeId == HdPrimTypeTokens->camera) return new HdCamera(sprimId);
        if (typeId == HdPrimTypeTokens->material) return new CaptureMaterial(sprimId);
        // All light types share the concrete HdLight sprim in modern Hydra.
        return new CaptureLight(sprimId);
    }
    size_t CreatedSprimCount() const { return _createdSprims.size(); }
    HdSprim* CreateFallbackSprim(TfToken const& typeId) override {
        return CreateSprim(typeId, SdfPath::EmptyPath());
    }
    void DestroySprim(HdSprim* sprim) override { delete sprim; }

    HdBprim* CreateBprim(TfToken const& /*typeId*/, SdfPath const& /*id*/) override { return nullptr; }
    HdBprim* CreateFallbackBprim(TfToken const& /*typeId*/) override { return nullptr; }
    void DestroyBprim(HdBprim* bprim) override { delete bprim; }

    // Post-sync harvest of sprim state (called by hdx_extract).
    // HdRenderIndex has no public sprim enumeration, so we iterate the
    // (typeId, id) pairs this delegate recorded in CreateSprim.
    void Harvest(HdRenderIndex* index, HdSceneDelegate* sceneDelegate) {
        for (auto const& [typeId, id] : _createdSprims) {
            HdSprim* sprim = index->GetSprim(typeId, id);
            if (auto* cam = dynamic_cast<HdCamera*>(sprim)) {
                CameraCapture cap;
                cap.path = id.GetString();
                cap.transform = cam->GetTransform();
                cap.projection = cam->ComputeProjectionMatrix();
                cap.focalLength = cam->GetFocalLength();
                cap.horizontalAperture = cam->GetHorizontalAperture();
                cap.verticalAperture = cam->GetVerticalAperture();
                cap.focusDistance = cam->GetFocusDistance();
                cap.fStop = cam->GetFStop();
                g_cameras.push_back(std::move(cap));
            } else if (dynamic_cast<CaptureMaterial*>(sprim)) {
                MaterialCapture cap;
                cap.path = id.GetString();
                cap.networkJson = _MaterialNetworkJson(sceneDelegate, id);
                g_materials.push_back(std::move(cap));
            } else if (dynamic_cast<CaptureLight*>(sprim)) {
                LightCapture cap;
                cap.path = id.GetString();
                cap.typeId = typeId.GetString();
                cap.transform = sceneDelegate->GetTransform(id);
                cap.paramsJson = _LightParamsJson(sceneDelegate, id);
                g_lights.push_back(std::move(cap));
            }
        }
    }

private:
    static std::string _MaterialNetworkJson(HdSceneDelegate* sceneDelegate,
                                            SdfPath const& id) {
        VtValue res = sceneDelegate->GetMaterialResource(id);
        std::ostringstream os;
        os << "{";
        bool firstTop = true;
        if (res.IsHolding<HdMaterialNetworkMap>()) {
            const HdMaterialNetworkMap& map = res.Get<HdMaterialNetworkMap>();
            for (auto const& [term, net] : map.map) {
                if (!firstTop) os << ",";
                firstTop = false;
                os << "\"" << _JsonEscape(term.GetString()) << "\":{\"nodes\":[";
                bool firstNode = true;
                for (const HdMaterialNode& node : net.nodes) {
                    if (!firstNode) os << ",";
                    firstNode = false;
                    os << "{\"path\":\"" << _JsonEscape(node.path.GetString())
                       << "\",\"identifier\":\"" << _JsonEscape(node.identifier.GetString())
                       << "\",\"params\":{";
                    bool firstParam = true;
                    for (auto const& [name, val] : node.parameters) {
                        if (!firstParam) os << ",";
                        firstParam = false;
                        os << "\"" << _JsonEscape(name.GetString())
                           << "\":" << _ValueToJson(val);
                    }
                    os << "}}";
                }
                os << "]}";
            }
        }
        os << "}";
        return os.str();
    }

    static std::string _LightParamsJson(HdSceneDelegate* sceneDelegate,
                                        SdfPath const& id) {
        static const char* kTokens[] = {
            "intensity", "exposure", "color", "colorTemperature",
            "enableColorTemperature", "angle", "radius", "length",
            "width", "height", "texture:file"};
        std::ostringstream os;
        os << "{";
        bool first = true;
        for (const char* t : kTokens) {
            VtValue v = sceneDelegate->GetLightParamValue(id, TfToken(t));
            if (v.IsEmpty()) continue;
            if (!first) os << ",";
            first = false;
            os << "\"" << t << "\":" << _ValueToJson(v);
        }
        os << "}";
        return os.str();
    }

    HdResourceRegistrySharedPtr _registry;
    TfTokenVector _supportedRprimTypes, _supportedSprimTypes, _supportedBprimTypes;
    std::vector<std::pair<TfToken, SdfPath>> _createdSprims;
};

// ------------------------------------------------------------ stage/session
static UsdStageRefPtr g_stage;
static std::unique_ptr<CaptureRenderDelegate> g_renderDelegate;
static std::unique_ptr<HdRenderIndex> g_renderIndex;
static std::unique_ptr<UsdImagingDelegate> g_sceneDelegate;

// Honest coverage reporting: geometry kinds this module deliberately
// does not extract are listed in the result instead of vanishing.
// (Mesh-like gprims -- Mesh/Cube/Sphere/... -- arrive as Hydra meshes;
// cameras and lights are captured as sprims.)
static void _ScanUnsupported() {
    if (!g_stage) return;
    for (const UsdPrim& prim : g_stage->Traverse()) {
        const std::string type = prim.GetTypeName().GetString();
        const std::string path = prim.GetPath().GetString();
        if (type == "Points" || type == "BasisCurves" ||
            type == "NurbsCurves" || type == "Volume") {
            _AddUnsupported(path, type,
                            "geometry type is not extracted by the "
                            "imaging module in this release");
        } else if (type == "GeomSubset") {
            _AddUnsupported(path, type,
                            "GeomSubset material splits are not "
                            "extracted; the parent mesh is exported "
                            "without per-subset bindings");
        }
    }
}

// ---------------------------------------------------------------------
// Emscripten hook resolution (productization fix for the spike's two
// extra env imports). The imaging link otherwise imports
// emscripten_notify_memory_growth and emscripten_force_exit from the
// host: the first is referenced by OpenUSD's tf diagnostic/debugger
// objects in libusd_m.a, the second is synthesized by Emscripten's
// memory-growth support. Defining both inside the guest keeps the
// imaging module WASI-only like the core module:
//  - notify_memory_growth is a no-op: Wasmtime hosts read the exported
//    Memory object on every access, so growth needs no host bookkeeping.
//  - force_exit is only reached from Tf's fatal-signal handler, after
//    diagnostics have been flushed; _Exit maps to WASI proc_exit with
//    the same 128+signo status the Emscripten hook would have used.
extern "C" void emscripten_notify_memory_growth(int /*memoryIndex*/) {}
extern "C" void emscripten_force_exit(int status) { _Exit(status); }

extern "C" int hdx_init() {
    static bool done = false;
    if (done) return 0;
    done = true;
    setenv("PXR_WORK_THREAD_LIMIT", "1", 1);
    setenv("USDC_USE_PREAD", "1", 1);
    static tbb::global_control* gc = new tbb::global_control(
        tbb::global_control::max_allowed_parallelism, 1);
    (void)gc;
    mkdir("/tmp", 0777);
    for (const EmbeddedFile& f : kEmbeddedFiles) {
        std::string path = f.path;
        for (size_t i = 1; i < path.size(); ++i)
            if (path[i] == '/') mkdir(path.substr(0, i).c_str(), 0777);
        FILE* fp = fopen(path.c_str(), "wb");
        if (fp) { fwrite(f.data, 1, f.size, fp); fclose(fp); }
    }
    PlugRegistry::GetInstance().RegisterPlugins("/usd/lib/usd");
    PlugRegistry::GetInstance().RegisterPlugins("/usd/share/usd");
    PlugRegistry::GetInstance().RegisterPlugins("/usd/plugin/usd");
    return 0;
}

extern "C" int hdx_open_buffer(const uint8_t* data, int len, const char* ext) {
    static int counter = 0;
    std::string path = "/tmp/input_" + std::to_string(counter++) + "." +
                       (ext && *ext ? ext : "usdc");
    FILE* f = fopen(path.c_str(), "wb");
    if (!f) return fail("cannot write " + path);
    fwrite(data, 1, len, f);
    fclose(f);
    TfErrorMark mark;
    g_stage = UsdStage::Open(path);
    if (!g_stage) {
        std::ostringstream os;
        os << "UsdStage::Open failed for " << path;
        for (auto it = mark.GetBegin(); it != mark.GetEnd(); ++it)
            os << "\n  " << it->GetCommentary();
        return fail(os.str());
    }
    return 1;
}

static bool g_summaryDirty = true;
extern "C" int hdx_extract() {
    if (!g_stage) return fail("no stage open");
    g_summaryDirty = true;
    g_meshes.clear(); g_materials.clear(); g_cameras.clear(); g_lights.clear();
    g_unsupported.clear();
    _ScanUnsupported();
    // Tear down any previous extraction in dependency order: the
    // scene delegate references the render index, so it must die
    // first. (Replacing the unique_ptrs in creation order corrupts
    // the old index and traps on the second extraction.)
    g_sceneDelegate.reset();
    g_renderIndex.reset();
    g_renderDelegate.reset();
    try {
        g_renderDelegate = std::make_unique<CaptureRenderDelegate>();
        g_renderIndex.reset(HdRenderIndex::New(g_renderDelegate.get(),
                                               HdDriverVector{}));
        if (!g_renderIndex) return fail("HdRenderIndex::New failed");
        g_sceneDelegate = std::make_unique<UsdImagingDelegate>(
            g_renderIndex.get(), SdfPath::AbsoluteRootPath());
        g_sceneDelegate->SetTime(UsdTimeCode::Default());
        g_sceneDelegate->Populate(g_stage->GetPseudoRoot());

        // Rprim sync is driven by collections (normally enqueued by a
        // render task); enqueue a whole-scene geometry collection.
        HdRprimCollection collection(
            HdTokens->geometry, HdReprSelector(HdReprTokens->hull));
        collection.SetRootPath(SdfPath::AbsoluteRootPath());
        g_renderIndex->EnqueueCollectionToSync(collection);

        HdTaskSharedPtrVector tasks;
        HdTaskContext ctx;
        g_renderIndex->SyncAll(&tasks, &ctx);

        g_rprimCount = (int)g_renderIndex->GetRprimIds().size();
        g_sprimCount = (int)g_renderDelegate->CreatedSprimCount();
        g_renderDelegate->Harvest(g_renderIndex.get(), g_sceneDelegate.get());
    } catch (const std::exception& e) {
        return fail(std::string("extract exception: ") + e.what());
    }
    return 0;
}

// ------------------------------------------------------------ summary JSON
static std::string _IntArrayJson(const VtIntArray& a) {
    std::ostringstream os;
    os << "[";
    for (size_t i = 0; i < a.size(); ++i) {
        if (i) os << ",";
        os << a[i];
    }
    os << "]";
    return os.str();
}

static std::string _PrimvarJson(const PrimvarCapture& p) {
    std::ostringstream os;
    os << "{\"name\":\"" << _JsonEscape(p.name)
       << "\",\"interpolation\":\"" << _JsonEscape(p.interpolation)
       << "\",\"role\":\"" << _JsonEscape(p.role)
       << "\",\"typeName\":\"" << _JsonEscape(p.typeName)
       << "\",\"elementSize\":" << p.elementSize
       << ",\"indexed\":" << (p.indexed ? "true" : "false")
       << ",\"indices\":" << _IntArrayJson(p.indices)
       << ",\"values\":"
       << (p.valuesJson.empty() ? std::string("null") : p.valuesJson)
       << ",\"unsupportedReason\":"
       << (p.unsupportedReason.empty()
               ? std::string("null")
               : "\"" + _JsonEscape(p.unsupportedReason) + "\"")
       << "}";
    return os.str();
}

static std::string _PrimvarsJson(const std::vector<PrimvarCapture>& ps) {
    std::ostringstream os;
    os << "[";
    bool first = true;
    for (const PrimvarCapture& p : ps) {
        if (!first) os << ",";
        first = false;
        os << _PrimvarJson(p);
    }
    os << "]";
    return os.str();
}

static std::string _SummaryJson() {
    std::ostringstream os;
    os << "{\"rprimCount\":" << g_rprimCount
       << ",\"sprimCount\":" << g_sprimCount << ",\"meshes\":[";
    bool first = true;
    for (const MeshCapture& m : g_meshes) {
        if (!first) os << ",";
        first = false;
        GfVec3d mn, mx;
        if (!m.points.empty()) {
            GfVec3f p0 = m.points[0];
            mn = GfVec3d(p0[0], p0[1], p0[2]); mx = mn;
            for (const GfVec3f& p : m.points) {
                for (int i = 0; i < 3; ++i) {
                    mn[i] = std::min(mn[i], double(p[i]));
                    mx[i] = std::max(mx[i], double(p[i]));
                }
            }
        }
        long numFaces = (long)m.faceVertexCounts.size();
        os << "{\"path\":\"" << _JsonEscape(m.path)
           << "\",\"material\":\"" << _JsonEscape(m.materialPath)
           << "\",\"numPoints\":" << m.points.size()
           << ",\"numNormals\":" << m.normals.size()
           << ",\"normalsInterpolation\":\"" << m.normalsInterpolation
           << "\",\"numFaces\":" << numFaces
           << ",\"numIndices\":" << m.faceVertexIndices.size()
           << ",\"orientation\":\"" << m.orientation.GetString()
           << "\",\"bboxMin\":[" << mn[0] << "," << mn[1] << "," << mn[2] << "]"
           << ",\"bboxMax\":[" << mx[0] << "," << mx[1] << "," << mx[2] << "]"
           << ",\"transform\":" << _MatrixJson(m.transform)
           << ",\"primvars\":" << _PrimvarsJson(m.primvars)
           << ",\"instancer\":\"" << _JsonEscape(m.instancerPath)
           << "\",\"instanceIndices\":" << _IntArrayJson(m.instanceIndices)
           << ",\"instancePrimvars\":" << _PrimvarsJson(m.instancePrimvars)
           << ",\"instanceWorldTransforms\":[";
        bool ft = true;
        for (const GfMatrix4d& t : m.instanceWorldTransforms) {
            if (!ft) os << ",";
            ft = false;
            os << _MatrixJson(t);
        }
        os << "]}";
    }
    os << "],\"materials\":[";
    first = true;
    for (const MaterialCapture& m : g_materials) {
        if (!first) os << ",";
        first = false;
        os << "{\"path\":\"" << _JsonEscape(m.path)
           << "\",\"networks\":" << m.networkJson << "}";
    }
    os << "],\"cameras\":[";
    first = true;
    for (const CameraCapture& c : g_cameras) {
        if (!first) os << ",";
        first = false;
        os << "{\"path\":\"" << _JsonEscape(c.path)
           << "\",\"transform\":" << _MatrixJson(c.transform)
           << ",\"projection\":" << _MatrixJson(c.projection)
           << ",\"focalLength\":" << c.focalLength
           << ",\"horizontalAperture\":" << c.horizontalAperture
           << ",\"verticalAperture\":" << c.verticalAperture
           << ",\"focusDistance\":" << c.focusDistance
           << ",\"fStop\":" << c.fStop << "}";
    }
    os << "],\"lights\":[";
    first = true;
    for (const LightCapture& l : g_lights) {
        if (!first) os << ",";
        first = false;
        os << "{\"path\":\"" << _JsonEscape(l.path)
           << "\",\"type\":\"" << _JsonEscape(l.typeId)
           << "\",\"transform\":" << _MatrixJson(l.transform)
           << ",\"params\":" << l.paramsJson << "}";
    }
    os << "],\"unsupported\":[";
    first = true;
    for (const UnsupportedCapture& u : g_unsupported) {
        if (!first) os << ",";
        first = false;
        os << "{\"path\":\"" << _JsonEscape(u.path)
           << "\",\"type\":\"" << _JsonEscape(u.typeName)
           << "\",\"reason\":\"" << _JsonEscape(u.reason) << "\"}";
    }
    os << "]}";
    return os.str();
}

static std::string g_summaryCache;

extern "C" int hdx_summary_json(char* out, int cap) {
    if (g_summaryDirty) { g_summaryCache = _SummaryJson(); g_summaryDirty = false; }
    int n = (int)g_summaryCache.size();
    if (out && cap >= n) memcpy(out, g_summaryCache.data(), n);
    return n;
}

extern "C" int hdx_mesh_points(int meshIndex, float* out, int floatCap) {
    if (meshIndex < 0 || meshIndex >= (int)g_meshes.size()) return -1;
    const VtVec3fArray& pts = g_meshes[meshIndex].points;
    int n = (int)pts.size() * 3;
    if (out && floatCap >= n)
        for (size_t i = 0; i < pts.size(); ++i) {
            out[3*i] = pts[i][0]; out[3*i+1] = pts[i][1]; out[3*i+2] = pts[i][2];
        }
    return n;
}

extern "C" int hdx_mesh_normals(int meshIndex, float* out, int floatCap) {
    if (meshIndex < 0 || meshIndex >= (int)g_meshes.size()) return -1;
    const VtVec3fArray& normals = g_meshes[meshIndex].normals;
    int n = (int)normals.size() * 3;
    if (out && floatCap >= n)
        for (size_t i = 0; i < normals.size(); ++i) {
            out[3*i] = normals[i][0]; out[3*i+1] = normals[i][1];
            out[3*i+2] = normals[i][2];
        }
    return n;
}

extern "C" int hdx_mesh_indices(int meshIndex, int* out, int cap) {
    if (meshIndex < 0 || meshIndex >= (int)g_meshes.size()) return -1;
    const VtIntArray& idx = g_meshes[meshIndex].faceVertexIndices;
    int n = (int)idx.size();
    if (out && cap >= n) memcpy(out, idx.data(), n * sizeof(int));
    return n;
}

extern "C" int hdx_mesh_face_counts(int meshIndex, int* out, int cap) {
    if (meshIndex < 0 || meshIndex >= (int)g_meshes.size()) return -1;
    const VtIntArray& fc = g_meshes[meshIndex].faceVertexCounts;
    int n = (int)fc.size();
    if (out && cap >= n) memcpy(out, fc.data(), n * sizeof(int));
    return n;
}

extern "C" int hdx_last_error(char* out, int cap) {
    int n = (int)g_lastError.size();
    if (out && cap >= n) memcpy(out, g_lastError.data(), n);
    return n;
}
