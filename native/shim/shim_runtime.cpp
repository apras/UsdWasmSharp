// shim_runtime.cpp - Stage 2 shim runtime: init, handle table storage,
// VtValue codec (extended from Stage 1), and hand-written convenience
// exports (open from buffer / WASI preopen). Generated exports live in
// shim_generated.cpp and share shim_common.h.
#include <cstdio>
#ifdef USD_BATCH_PROFILE
#include <chrono>
#endif
#include <cstdlib>
#include <cstring>
#include <dirent.h>
#include <map>
#include <sstream>
#include <string_view>
#include <sys/stat.h>
#include <unistd.h>
#include <type_traits>
#include <wasi/api.h>

#define RAW_WASI(name) __attribute__((import_module("wasi_snapshot_preview1"), import_name(name)))
extern "C" {
RAW_WASI("path_open") __wasi_errno_t raw_path_open(__wasi_fd_t, __wasi_lookupflags_t, const char*, size_t, __wasi_oflags_t, __wasi_rights_t, __wasi_rights_t, __wasi_fdflags_t, __wasi_fd_t*);
RAW_WASI("fd_read") __wasi_errno_t raw_fd_read(__wasi_fd_t, const __wasi_iovec_t*, size_t, __wasi_size_t*);
RAW_WASI("fd_close") __wasi_errno_t raw_fd_close(__wasi_fd_t);
RAW_WASI("fd_readdir") __wasi_errno_t raw_fd_readdir(__wasi_fd_t, void*, __wasi_size_t, __wasi_dircookie_t, __wasi_size_t*);
RAW_WASI("fd_write") __wasi_errno_t raw_fd_write(__wasi_fd_t, const __wasi_ciovec_t*, size_t, __wasi_size_t*);
RAW_WASI("path_create_directory") __wasi_errno_t raw_path_create_directory(__wasi_fd_t, const char*, size_t);
RAW_WASI("fd_filestat_get") __wasi_errno_t raw_fd_filestat_get(__wasi_fd_t, __wasi_filestat_t*);
}

#include "shim_common.h"
#include "hostfs_backend.h"
#include "pxr/base/gf/timeCode.h"
#include "pxr/base/plug/registry.h"
#include "pxr/base/tf/errorMark.h"
#include "pxr/usd/sdf/schema.h"
#include "pxr/usd/sdf/types.h"
#include "pxr/usd/usd/attribute.h"
#include "pxr/usd/usd/primRange.h"
#include "pxr/usd/usd/stage.h"
#include "pxr/usd/usd/stageCache.h"
#include "pxr/usd/usd/stageCacheContext.h"
#include "oneapi/tbb/global_control.h"
#include "embedded_resources.h"

// Keep the module import-clean (WASI only), as in the spike.
extern "C" void emscripten_notify_memory_growth(size_t) {}
extern "C" __attribute__((noreturn)) void emscripten_force_exit(int) {
    __builtin_trap();
}

std::string g_lastError;
std::unordered_map<int, Entry> g_table;
int g_nextHandle = 1;
ByteBuffer g_pending;

// ------------------------------------------------------------- VtValue codec
// Scalar payload writers (no tag; tag written by caller).
template <typename T> static void writeElem(Writer& w, const T& v);
template <> void writeElem<bool>(Writer& w, const bool& v) { w.u8(v ? 1 : 0); }
template <> void writeElem<int32_t>(Writer& w, const int32_t& v) { w.pod(v); }
template <> void writeElem<int64_t>(Writer& w, const int64_t& v) { w.pod(v); }
template <> void writeElem<uint32_t>(Writer& w, const uint32_t& v) { w.pod(v); }
template <> void writeElem<uint64_t>(Writer& w, const uint64_t& v) { w.pod(v); }
template <> void writeElem<float>(Writer& w, const float& v) { w.pod(v); }
template <> void writeElem<double>(Writer& w, const double& v) { w.pod(v); }
template <> void writeElem<GfHalf>(Writer& w, const GfHalf& v) { w.pod<float>((float)v); }
template <> void writeElem<std::string>(Writer& w, const std::string& v) { w.str(v); }
template <> void writeElem<TfToken>(Writer& w, const TfToken& v) { w.str(v.GetString()); }
template <> void writeElem<SdfPath>(Writer& w, const SdfPath& v) { w.str(v.GetString()); }
template <> void writeElem<SdfAssetPath>(Writer& w, const SdfAssetPath& v) { w.str(v.GetAssetPath()); }
template <> void writeElem<UsdTimeCode>(Writer& w, const UsdTimeCode& v) {
    w.pod<double>(v.IsDefault() ? std::numeric_limits<double>::quiet_NaN()
                                : v.GetValue());
}
template <> void writeElem<GfTimeCode>(Writer& w, const GfTimeCode& v) {
    w.pod<double>(v.GetValue());
}
#define WE_VEC(Type, N, Elem)                                                  \
    template <> void writeElem<Type>(Writer& w, const Type& v) {               \
        for (int i = 0; i < N; ++i) w.pod<Elem>((Elem)v[i]);                  \
    }
WE_VEC(GfVec2f, 2, float) WE_VEC(GfVec3f, 3, float) WE_VEC(GfVec4f, 4, float)
WE_VEC(GfVec2d, 2, double) WE_VEC(GfVec3d, 3, double) WE_VEC(GfVec4d, 4, double)
WE_VEC(GfVec2i, 2, int32_t) WE_VEC(GfVec3i, 3, int32_t) WE_VEC(GfVec4i, 4, int32_t)
WE_VEC(GfVec2h, 2, float) WE_VEC(GfVec3h, 3, float) WE_VEC(GfVec4h, 4, float)
#define WE_MAT(Type, N, Elem)                                                  \
    template <> void writeElem<Type>(Writer& w, const Type& v) {               \
        for (int i = 0; i < N; ++i)                                            \
            for (int j = 0; j < N; ++j) w.pod<Elem>((Elem)v[i][j]);           \
    }
WE_MAT(GfMatrix2d, 2, double) WE_MAT(GfMatrix3d, 3, double)
WE_MAT(GfMatrix4d, 4, double) WE_MAT(GfMatrix2f, 2, float)
WE_MAT(GfMatrix3f, 3, float) WE_MAT(GfMatrix4f, 4, float)
#define WE_QUAT(Type, Elem)                                                    \
    template <> void writeElem<Type>(Writer& w, const Type& v) {               \
        w.pod<Elem>((Elem)v.GetReal());                                        \
        auto im = v.GetImaginary();                                            \
        for (int i = 0; i < 3; ++i) w.pod<Elem>((Elem)im[i]);                 \
    }
WE_QUAT(GfQuatf, float) WE_QUAT(GfQuatd, double) WE_QUAT(GfQuath, float)
template <> void writeElem<GfRange1f>(Writer& w, const GfRange1f& v) {
    w.pod<float>(v.GetMin()); w.pod<float>(v.GetMax());
}
template <> void writeElem<GfRange1d>(Writer& w, const GfRange1d& v) {
    w.pod<double>(v.GetMin()); w.pod<double>(v.GetMax());
}
#define WE_RANGE(Type, VecType, Elem)                                          \
    template <> void writeElem<Type>(Writer& w, const Type& v) {               \
        VecType mn = v.GetMin(), mx = v.GetMax();                              \
        for (int i = 0; i < (int)VecType::dimension; ++i) w.pod<Elem>((Elem)mn[i]); \
        for (int i = 0; i < (int)VecType::dimension; ++i) w.pod<Elem>((Elem)mx[i]); \
    }
WE_RANGE(GfRange2f, GfVec2f, float) WE_RANGE(GfRange2d, GfVec2d, double)
WE_RANGE(GfRange3f, GfVec3f, float) WE_RANGE(GfRange3d, GfVec3d, double)

#define TRY_SCALAR(Type, tag)                                                  \
    if (v.IsHolding<Type>()) { w.u8(tag); writeElem<Type>(w, v.UncheckedGet<Type>()); return; }
#define TRY_ARRAY(Type, tag)                                                   \
    if (v.IsHolding<VtArray<Type>>()) {                                        \
        const VtArray<Type>& a = v.UncheckedGet<VtArray<Type>>();              \
        w.u8(TArray); w.u8(tag); w.pod<uint32_t>((uint32_t)a.size());          \
        for (size_t i = 0; i < a.size(); ++i) writeElem<Type>(w, a[i]);        \
        return;                                                                \
    }
#define TRY_BOTH(Type, tag) TRY_SCALAR(Type, tag) TRY_ARRAY(Type, tag)

// POD array fast path: for types whose in-memory layout is byte-identical
// to the wire element payload (little-endian WASM, components in wire
// order, no padding), the whole VtArray payload is one memcpy. Wire
// format is unchanged. Layout evidence (install headers):
//  - GfVec*: public components x,y,z,w declared in order, contiguous
//    ("&x points to dimension values", vec3f.h), no other members.
//  - GfRange*: _min then _max (range1f.h/range2f.h/range3f.h), each a
//    scalar/GfVec as above; wire order is min components then max.
//  - GfMatrix*: sole member GfMatrixData _mtx, "Matrix storage, in
//    row-major order" (matrix4d.h); GfMatrixData holds T _data[Rows*Cols]
//    with row stride Columns (matrixData.h). Wire order is row-major
//    elements, so the layouts match.
// Excluded (layout differs from wire, element loop kept):
//  - GfQuatf/GfQuatd: members are _imaginary (GfVec3) then _real
//    (quatf.h/quatd.h), but wire order is real,imaginary.
//  - UsdTimeCode: double _value + bool _isPreTime (sizeof 16), wire is
//    one f64 with NaN = Default.
//  - bool, GfHalf/GfVec*h/GfQuath (wire widens half to float),
//    string/TfToken/SdfPath/SdfAssetPath (variable length).
#define TRY_ARRAY_POD(Type, tag, wireBytes)                                    \
    if (v.IsHolding<VtArray<Type>>()) {                                        \
        static_assert(sizeof(Type) == (wireBytes),                             \
                      "POD wire layout size mismatch: " #Type);                \
        static_assert(std::is_trivially_copyable<Type>::value,                 \
                      "POD wire type not trivially copyable: " #Type);         \
        const VtArray<Type>& a = v.UncheckedGet<VtArray<Type>>();              \
        size_t payload = a.size() * sizeof(Type);                              \
        w.reserve(w.size() + 6 + payload);                                   \
        w.u8(TArray); w.u8(tag); w.pod<uint32_t>((uint32_t)a.size());          \
        if (payload) w.raw(a.cdata(), payload);                                \
        return;                                                                \
    }
#define TRY_BOTH_POD(Type, tag, wireBytes)                                     \
    TRY_SCALAR(Type, tag) TRY_ARRAY_POD(Type, tag, wireBytes)

void encodeValue(Writer& w, const VtValue& v) {
    if (v.IsEmpty()) { w.u8(TNone); return; }
    if (v.IsHolding<VtDictionary>()) {
        encodeAs(w, v.UncheckedGet<VtDictionary>());
        return;
    }
    // Hot types first (dispatch order has no semantic effect; the
    // held types are mutually exclusive).
    TRY_BOTH_POD(double, TDouble, 8)
    TRY_BOTH(TfToken, TToken)
    TRY_BOTH(bool, TBool)
    TRY_BOTH_POD(GfVec3f, TVec3f, 12)
    TRY_BOTH_POD(GfVec2f, TVec2f, 8)
    TRY_BOTH_POD(int32_t, TInt32, 4)
    TRY_BOTH_POD(float, TFloat, 4)
    TRY_BOTH_POD(int64_t, TInt64, 8)
    TRY_BOTH_POD(uint32_t, TUInt32, 4)
    TRY_BOTH_POD(uint64_t, TUInt64, 8)
    TRY_BOTH(GfHalf, TFloat)
    TRY_BOTH(std::string, TString)
    TRY_BOTH(SdfPath, TPath)
    TRY_BOTH(SdfAssetPath, TAssetPath)
    TRY_BOTH(GfTimeCode, TTimeCode)
    TRY_BOTH(UsdTimeCode, TTimeCode)
    TRY_BOTH_POD(GfVec4f, TVec4f, 16)
    TRY_BOTH_POD(GfVec2d, TVec2d, 16) TRY_BOTH_POD(GfVec3d, TVec3d, 24)
    TRY_BOTH_POD(GfVec4d, TVec4d, 32)
    TRY_BOTH_POD(GfVec2i, TVec2i, 8) TRY_BOTH_POD(GfVec3i, TVec3i, 12)
    TRY_BOTH_POD(GfVec4i, TVec4i, 16)
    TRY_BOTH(GfVec2h, TVec2h) TRY_BOTH(GfVec3h, TVec3h) TRY_BOTH(GfVec4h, TVec4h)
    TRY_BOTH_POD(GfMatrix2d, TMatrix2d, 32) TRY_BOTH_POD(GfMatrix3d, TMatrix3d, 72)
    TRY_BOTH_POD(GfMatrix4d, TMatrix4d, 128) TRY_BOTH_POD(GfMatrix2f, TMatrix2f, 16)
    TRY_BOTH_POD(GfMatrix3f, TMatrix3f, 36) TRY_BOTH_POD(GfMatrix4f, TMatrix4f, 64)
    TRY_BOTH(GfQuatf, TQuatf) TRY_BOTH(GfQuatd, TQuatd) TRY_BOTH(GfQuath, TQuath)
    TRY_BOTH_POD(GfRange1f, TRange1f, 8) TRY_BOTH_POD(GfRange1d, TRange1d, 16)
    TRY_BOTH_POD(GfRange2f, TRange2f, 16) TRY_BOTH_POD(GfRange2d, TRange2d, 32)
    TRY_BOTH_POD(GfRange3f, TRange3f, 24) TRY_BOTH_POD(GfRange3d, TRange3d, 48)
    if (v.IsHolding<GfBBox3d>()) { encodeAs(w, v.UncheckedGet<GfBBox3d>()); return; }
    if (v.IsHolding<GfInterval>()) { encodeAs(w, v.UncheckedGet<GfInterval>()); return; }
    // Graceful degradation: report the type, don't crash.
    w.u8(TUnknown);
    w.str(v.GetTypeName());
}

template <typename T> static T readElem(Reader& r);
template <> bool readElem<bool>(Reader& r) { return r.u8() != 0; }
template <> int32_t readElem<int32_t>(Reader& r) { return r.pod<int32_t>(); }
template <> int64_t readElem<int64_t>(Reader& r) { return r.pod<int64_t>(); }
template <> uint32_t readElem<uint32_t>(Reader& r) { return r.pod<uint32_t>(); }
template <> uint64_t readElem<uint64_t>(Reader& r) { return r.pod<uint64_t>(); }
template <> float readElem<float>(Reader& r) { return r.pod<float>(); }
template <> double readElem<double>(Reader& r) { return r.pod<double>(); }
template <> std::string readElem<std::string>(Reader& r) { return r.str(); }
template <> TfToken readElem<TfToken>(Reader& r) { return TfToken(r.str()); }
template <> SdfPath readElem<SdfPath>(Reader& r) {
    std::string s = r.str();
    return s.empty() ? SdfPath() : SdfPath(s);
}
template <> SdfAssetPath readElem<SdfAssetPath>(Reader& r) { return SdfAssetPath(r.str()); }
template <> UsdTimeCode readElem<UsdTimeCode>(Reader& r) {
    double d = r.pod<double>();
    return std::isnan(d) ? UsdTimeCode::Default() : UsdTimeCode(d);
}
template <> GfTimeCode readElem<GfTimeCode>(Reader& r) {
    return GfTimeCode(r.pod<double>());
}
#define RE_VEC(Type, N, Elem)                                                  \
    template <> Type readElem<Type>(Reader& r) {                               \
        Elem a[N]; for (int i = 0; i < N; ++i) a[i] = r.pod<Elem>();          \
        return Type(a);                                                        \
    }
RE_VEC(GfVec2f, 2, float) RE_VEC(GfVec3f, 3, float) RE_VEC(GfVec4f, 4, float)
RE_VEC(GfVec2d, 2, double) RE_VEC(GfVec3d, 3, double) RE_VEC(GfVec4d, 4, double)
RE_VEC(GfVec2i, 2, int32_t) RE_VEC(GfVec3i, 3, int32_t) RE_VEC(GfVec4i, 4, int32_t)
template <> GfVec2h readElem<GfVec2h>(Reader& r) {
    float a = r.pod<float>(), b = r.pod<float>();
    return GfVec2h(GfHalf(a), GfHalf(b));
}
template <> GfVec3h readElem<GfVec3h>(Reader& r) {
    float a = r.pod<float>(), b = r.pod<float>(), c = r.pod<float>();
    return GfVec3h(GfHalf(a), GfHalf(b), GfHalf(c));
}
template <> GfVec4h readElem<GfVec4h>(Reader& r) {
    float a = r.pod<float>(), b = r.pod<float>(), c = r.pod<float>(), d = r.pod<float>();
    return GfVec4h(GfHalf(a), GfHalf(b), GfHalf(c), GfHalf(d));
}
#define RE_MAT(Type, N, Elem)                                                  \
    template <> Type readElem<Type>(Reader& r) {                               \
        Type m;                                                                \
        for (int i = 0; i < N; ++i)                                            \
            for (int j = 0; j < N; ++j) m[i][j] = r.pod<Elem>();              \
        return m;                                                              \
    }
RE_MAT(GfMatrix2d, 2, double) RE_MAT(GfMatrix3d, 3, double)
RE_MAT(GfMatrix4d, 4, double) RE_MAT(GfMatrix2f, 2, float)
RE_MAT(GfMatrix3f, 3, float) RE_MAT(GfMatrix4f, 4, float)
#define RE_QUAT(Type, Elem, VecType)                                           \
    template <> Type readElem<Type>(Reader& r) {                               \
        Elem re = r.pod<Elem>();                                               \
        Elem x = r.pod<Elem>(), y = r.pod<Elem>(), z = r.pod<Elem>();          \
        return Type(re, VecType(x, y, z));                                     \
    }
RE_QUAT(GfQuatf, float, GfVec3f) RE_QUAT(GfQuatd, double, GfVec3d)
template <> GfQuath readElem<GfQuath>(Reader& r) {
    float re = r.pod<float>(), x = r.pod<float>(), y = r.pod<float>(), z = r.pod<float>();
    return GfQuath(GfHalf(re), GfVec3h(GfHalf(x), GfHalf(y), GfHalf(z)));
}
template <> GfRange1f readElem<GfRange1f>(Reader& r) {
    float mn = r.pod<float>(), mx = r.pod<float>();
    return GfRange1f(mn, mx);
}
template <> GfRange1d readElem<GfRange1d>(Reader& r) {
    double mn = r.pod<double>(), mx = r.pod<double>();
    return GfRange1d(mn, mx);
}
#define RE_RANGE(Type, VecType, Elem)                                          \
    template <> Type readElem<Type>(Reader& r) {                               \
        Elem mn[VecType::dimension], mx[VecType::dimension];                   \
        for (int i = 0; i < (int)VecType::dimension; ++i) mn[i] = r.pod<Elem>(); \
        for (int i = 0; i < (int)VecType::dimension; ++i) mx[i] = r.pod<Elem>(); \
        return Type(VecType(mn), VecType(mx));                                 \
    }
RE_RANGE(GfRange2f, GfVec2f, float) RE_RANGE(GfRange2d, GfVec2d, double)
RE_RANGE(GfRange3f, GfVec3f, float) RE_RANGE(GfRange3d, GfVec3d, double)

#define DEC_SCALAR(tag, Type)                                                  \
    case tag: out = VtValue(readElem<Type>(r)); break;
#define DEC_ARRAY(tag, Type)                                                   \
    case tag: {                                                                \
        VtArray<Type> a(count);                                                \
        for (uint32_t i = 0; i < count; ++i) a[i] = readElem<Type>(r);        \
        out = VtValue(a); break;                                               \
    }
// POD decode: bounds/overflow are checked against the remaining wire
// bytes before allocating the VtArray or copying (see TRY_ARRAY_POD for
// which types qualify and why quat/timecode/half/bool/string do not).
#define DEC_ARRAY_POD(tag, Type, wireBytes)                                    \
    case tag: {                                                                \
        static_assert(sizeof(Type) == (wireBytes),                             \
                      "POD wire layout size mismatch: " #Type);                \
        static_assert(std::is_trivially_copyable<Type>::value,                 \
                      "POD wire type not trivially copyable: " #Type);         \
        if ((size_t)count > (size_t)-1 / sizeof(Type))                        \
            throw std::runtime_error("wire: array count overflow");            \
        size_t payload = (size_t)count * sizeof(Type);                         \
        if (payload > r.len - r.pos)                                           \
            throw std::runtime_error("wire: truncated array");                 \
        VtArray<Type> a(count);                                                \
        if (payload) memcpy(a.data(), r.p + r.pos, payload);                   \
        r.pos += payload;                                                      \
        out = VtValue(a); break;                                               \
    }

bool decodeValue(Reader& r, VtValue& out) {
    try {
        uint8_t tag = r.u8();
        switch (tag) {
            case TNone: out = VtValue(); break;
            DEC_SCALAR(TBool, bool)
            DEC_SCALAR(TInt32, int32_t)
            DEC_SCALAR(TInt64, int64_t)
            DEC_SCALAR(TUInt32, uint32_t)
            DEC_SCALAR(TUInt64, uint64_t)
            DEC_SCALAR(TFloat, float)
            DEC_SCALAR(TDouble, double)
            DEC_SCALAR(TString, std::string)
            DEC_SCALAR(TToken, TfToken)
            DEC_SCALAR(TPath, SdfPath)
            DEC_SCALAR(TAssetPath, SdfAssetPath)
            DEC_SCALAR(TTimeCode, GfTimeCode)
            DEC_SCALAR(TVec2f, GfVec2f) DEC_SCALAR(TVec3f, GfVec3f)
            DEC_SCALAR(TVec4f, GfVec4f) DEC_SCALAR(TVec2d, GfVec2d)
            DEC_SCALAR(TVec3d, GfVec3d) DEC_SCALAR(TVec4d, GfVec4d)
            DEC_SCALAR(TVec2i, GfVec2i) DEC_SCALAR(TVec3i, GfVec3i)
            DEC_SCALAR(TVec4i, GfVec4i) DEC_SCALAR(TVec2h, GfVec2h)
            DEC_SCALAR(TVec3h, GfVec3h) DEC_SCALAR(TVec4h, GfVec4h)
            DEC_SCALAR(TMatrix2d, GfMatrix2d) DEC_SCALAR(TMatrix3d, GfMatrix3d)
            DEC_SCALAR(TMatrix4d, GfMatrix4d) DEC_SCALAR(TMatrix2f, GfMatrix2f)
            DEC_SCALAR(TMatrix3f, GfMatrix3f) DEC_SCALAR(TMatrix4f, GfMatrix4f)
            DEC_SCALAR(TQuatf, GfQuatf) DEC_SCALAR(TQuatd, GfQuatd)
            DEC_SCALAR(TQuath, GfQuath)
            DEC_SCALAR(TRange1f, GfRange1f) DEC_SCALAR(TRange1d, GfRange1d)
            DEC_SCALAR(TRange2f, GfRange2f) DEC_SCALAR(TRange2d, GfRange2d)
            DEC_SCALAR(TRange3f, GfRange3f) DEC_SCALAR(TRange3d, GfRange3d)
            case TBBox3d: { r.pos--; out = VtValue(decodeAs<GfBBox3d>(r)); break; }
            case TInterval: { r.pos--; out = VtValue(decodeAs<GfInterval>(r)); break; }
            case TDict: {
                uint32_t n = r.pod<uint32_t>();
                VtDictionary d;
                for (uint32_t i = 0; i < n; ++i) {
                    std::string k = r.str();
                    VtValue v;
                    if (!decodeValue(r, v)) return false;
                    d[k] = v;
                }
                out = VtValue(d);
                break;
            }
            case TArray: {
                uint8_t elemTag = r.u8();
                uint32_t count = r.pod<uint32_t>();
                // Every element encoding is at least 1 byte, so a count
                // larger than the remaining input is necessarily
                // truncated; reject before allocating VtArray(count).
                if ((size_t)count > r.len - r.pos)
                    throw std::runtime_error("wire: truncated array");
                switch (elemTag) {
                    DEC_ARRAY(TBool, bool)
                    DEC_ARRAY_POD(TInt32, int32_t, 4)
                    DEC_ARRAY_POD(TInt64, int64_t, 8)
                    DEC_ARRAY_POD(TUInt32, uint32_t, 4)
                    DEC_ARRAY_POD(TUInt64, uint64_t, 8)
                    DEC_ARRAY_POD(TFloat, float, 4)
                    DEC_ARRAY_POD(TDouble, double, 8)
                    DEC_ARRAY(TString, std::string)
                    DEC_ARRAY(TToken, TfToken)
                    DEC_ARRAY(TPath, SdfPath)
                    DEC_ARRAY(TAssetPath, SdfAssetPath)
                    DEC_ARRAY(TTimeCode, GfTimeCode)
                    DEC_ARRAY_POD(TVec2f, GfVec2f, 8)
                    DEC_ARRAY_POD(TVec3f, GfVec3f, 12)
                    DEC_ARRAY_POD(TVec4f, GfVec4f, 16)
                    DEC_ARRAY_POD(TVec2d, GfVec2d, 16)
                    DEC_ARRAY_POD(TVec3d, GfVec3d, 24)
                    DEC_ARRAY_POD(TVec4d, GfVec4d, 32)
                    DEC_ARRAY_POD(TVec2i, GfVec2i, 8)
                    DEC_ARRAY_POD(TVec3i, GfVec3i, 12)
                    DEC_ARRAY_POD(TVec4i, GfVec4i, 16)
                    DEC_ARRAY(TVec2h, GfVec2h) DEC_ARRAY(TVec3h, GfVec3h)
                    DEC_ARRAY(TVec4h, GfVec4h)
                    DEC_ARRAY_POD(TMatrix2d, GfMatrix2d, 32)
                    DEC_ARRAY_POD(TMatrix3d, GfMatrix3d, 72)
                    DEC_ARRAY_POD(TMatrix4d, GfMatrix4d, 128)
                    DEC_ARRAY_POD(TMatrix2f, GfMatrix2f, 16)
                    DEC_ARRAY_POD(TMatrix3f, GfMatrix3f, 36)
                    DEC_ARRAY_POD(TMatrix4f, GfMatrix4f, 64)
                    DEC_ARRAY(TQuatf, GfQuatf) DEC_ARRAY(TQuatd, GfQuatd)
                    DEC_ARRAY(TQuath, GfQuath)
                    DEC_ARRAY_POD(TRange1f, GfRange1f, 8)
                    DEC_ARRAY_POD(TRange1d, GfRange1d, 16)
                    DEC_ARRAY_POD(TRange2f, GfRange2f, 16)
                    DEC_ARRAY_POD(TRange2d, GfRange2d, 32)
                    DEC_ARRAY_POD(TRange3f, GfRange3f, 24)
                    DEC_ARRAY_POD(TRange3d, GfRange3d, 48)
                    default:
                        g_lastError = "decode: unknown array elem tag";
                        return false;
                }
                break;
            }
            default:
                g_lastError = "decode: unknown tag " + std::to_string((int)tag);
                return false;
        }
    } catch (const std::exception& e) {
        g_lastError = e.what();
        return false;
    }
    return true;
}


// ------------------------------------------------- /data preopen mirroring
// WASMFS does not see the WASI preopen (fd 3), so stdio-based USD file
// access (UsdStage::Open("/data/..."), relative sublayers/references/
// payloads, Export to /data/...) cannot reach host files. Mirror the
// preopen tree into WASMFS /data at init, and write back new/changed
// files on usd_sync_data(). Manifest maps relative path -> size.
static std::map<std::string, uint64_t> g_dataManifest;
static bool g_dataMirrored = false;
// Route C (opt-in): /data is served directly from the preopen by
// the HostFs WASMFS backend (hostfs_backend.cpp); nothing is
// mirrored, and g_dataMirrored stays false, which also makes
// usd_sync_data a no-op (writes already reached the host).
static bool g_hostFs = false;
static int g_syncSeen = 0;
static int g_syncErrno = 0;


// Copy one file out of the preopen (named `name` under dirFd) into
// the WASMFS mirror at guestPath, and register it in g_dataManifest
// so usd_sync_data() write-back treats it exactly like any other
// mirrored file. Shared by the init mirror (mirrorDir below) and the
// mid-session copy-in exports (usd_mirror_file / usd_mirror_dir).
static uint64_t g_mirrorFilesCopied = 0;

static bool mirrorFile(__wasi_fd_t dirFd, const std::string& name,
                       const std::string& guestPath,
                       const std::string& rel) {
    __wasi_fd_t fd = 0;
    if (raw_path_open(dirFd, 0, name.c_str(), name.size(), 0,
            __WASI_RIGHTS_FD_READ, __WASI_RIGHTS_FD_READ, 0, &fd) != 0)
        return false;
    bool ok = false;
    FILE* out = fopen(guestPath.c_str(), "wb");
    uint64_t total = 0;
    if (out) {
        // Pre-size the destination to the source's exact size before
        // streaming. WASMFS stores each file in a single
        // std::vector<uint8_t> that grows geometrically (x2): for a
        // source in (512 MiB, 1 GiB] the last growth step allocates a
        // fresh 1 GiB buffer while the heap already holds ~2x the
        // previous capacity from the doubling history, which crosses
        // the module's 2 GiB linear-memory maximum; memory.grow
        // fails and std::bad_alloc escapes usd_init (files <= 512 MiB
        // never reach that step, larger trees of small files are
        // unaffected). ftruncate performs one exact-size allocation
        // instead (WASMFS setSize -> vector::resize from empty). If
        // the size is unknown or ftruncate fails, fall back to plain
        // streaming.
        uint64_t srcSize = 0;
        __wasi_filestat_t fst;
        if (raw_fd_filestat_get(fd, &fst) == 0 &&
            fst.filetype == __WASI_FILETYPE_REGULAR_FILE)
            srcSize = fst.size;
        if (srcSize > 0)
            ftruncate(fileno(out), (off_t)srcSize);
        uint8_t chunk[16384];
        for (;;) {
            __wasi_iovec_t iov{chunk, sizeof(chunk)};
            __wasi_size_t n = 0;
            if (raw_fd_read(fd, &iov, 1, &n) != 0 || n == 0)
                break;
            fwrite(chunk, 1, n, out);
            total += n;
        }
        // A short copy (read error) must not leave a zero-padded tail
        // at the pre-sized length: the manifest records `total`, and
        // syncDir treats a size mismatch as an edit to write back.
        if (srcSize > 0 && total != srcSize)
            ftruncate(fileno(out), (off_t)total);
        fclose(out);
        g_dataManifest[rel] = total;
        g_mirrorFilesCopied++;
        ok = true;
    }
    raw_fd_close(fd);
    return ok;
}

// ------------------------------------------- lazy (on-demand) mirroring
// USD's own composition model is lazy: a stage opens from its root
// layer and sublayers, and payload files are only read when a prim
// is loaded. The mirror follows the same model instead of copying
// the whole preopen up front: an init manifest restricts the init
// mirror to the files a stage needs to open, and heavy payload
// subtrees are copied in later, when the host asks for them
// (usd_mirror_file / usd_mirror_dir; C# UsdRuntime.SyncFile /
// SyncDirectory). The init set comes from, in order:
//   1. the USD_WASM_SHARP_MIRROR_INIT environment variable
//      (newline-separated relative paths; composed by
//      UsdOptions.InitialMirrorFiles), or
//   2. a "_mirror_init.txt" file in the preopen root (one relative
//      path per line, '#' comments).
// With neither present, the init mirror copies the whole preopen,
// exactly as before.
static std::set<std::string> g_mirrorOnly;
static bool g_mirrorOnlyActive = false;
// The manifest gate applies ONLY while mirrorPreopen walks the tree
// at init (g_inInitMirror). Copy-in walks are never gated: they
// exist precisely to fetch the files the manifest left out.
static bool g_inInitMirror = false;

static void parseMirrorList(const std::string& text) {
    size_t pos = 0;
    while (pos <= text.size()) {
        size_t nl = text.find('\n', pos);
        std::string line = text.substr(
            pos, nl == std::string::npos ? std::string::npos : nl - pos);
        while (!line.empty() && (line.back() == '\r' ||
                                 line.back() == ' ' ||
                                 line.back() == '\t'))
            line.pop_back();
        if (!line.empty() && line[0] != '#')
            g_mirrorOnly.insert(line);
        if (nl == std::string::npos) break;
        pos = nl + 1;
    }
}

static void loadMirrorManifest() {
    if (const char* env = getenv("USD_WASM_SHARP_MIRROR_INIT")) {
        parseMirrorList(env);
        g_mirrorOnlyActive = true;
        return;
    }
    const char* name = "_mirror_init.txt";
    __wasi_fd_t fd = 0;
    if (raw_path_open(3, 0, name, strlen(name), 0,
            __WASI_RIGHTS_FD_READ, __WASI_RIGHTS_FD_READ, 0, &fd) != 0)
        return;
    std::string text;
    uint8_t buf[4096];
    for (;;) {
        __wasi_iovec_t iov{buf, sizeof(buf)};
        __wasi_size_t n = 0;
        if (raw_fd_read(fd, &iov, 1, &n) != 0 || n == 0) break;
        text.append((const char*)buf, n);
    }
    raw_fd_close(fd);
    parseMirrorList(text);
    g_mirrorOnlyActive = true;
}

static bool mirrorDir(__wasi_fd_t dirFd, const std::string& guestDir,
                      const std::string& relPrefix) {
    std::vector<uint8_t> buf(8192);
    __wasi_dircookie_t cookie = 0;
    for (;;) {
        __wasi_size_t used = 0;
        if (raw_fd_readdir(dirFd, buf.data(), buf.size(), cookie,
                           &used) != 0)
            return false;
        if (used == 0) return true;
        size_t off = 0;
        while (off + sizeof(__wasi_dirent_t) <= used) {
            __wasi_dirent_t ent;
            memcpy(&ent, buf.data() + off, sizeof(ent));
            off += sizeof(ent);
            if (off + ent.d_namlen > used) return true;  // truncated tail
            std::string name((const char*)buf.data() + off, ent.d_namlen);
            off += ent.d_namlen;
            cookie = ent.d_next;
            if (name == "." || name == "..") continue;
            std::string rel = relPrefix.empty() ? name
                                                : relPrefix + "/" + name;
            std::string guest = guestDir + "/" + name;
            if (ent.d_type == __WASI_FILETYPE_DIRECTORY) {
                mkdir(guest.c_str(), 0777);
                __wasi_fd_t sub = 0;
                if (raw_path_open(dirFd, 0, name.c_str(), name.size(),
                        __WASI_OFLAGS_DIRECTORY,
                        __WASI_RIGHTS_FD_READ | __WASI_RIGHTS_PATH_OPEN,
                        __WASI_RIGHTS_FD_READ | __WASI_RIGHTS_PATH_OPEN,
                        0, &sub) == 0) {
                    mirrorDir(sub, guest, rel);
                    raw_fd_close(sub);
                }
            } else if (ent.d_type == __WASI_FILETYPE_REGULAR_FILE) {
                // Init manifest: unlisted files stay in the preopen
                // for mid-session copy-in (see loadMirrorManifest).
                // The gate is scoped to the init walk by
                // g_inInitMirror; copy-in walks are never gated.
                if (g_inInitMirror && g_mirrorOnlyActive &&
                    !g_mirrorOnly.count(rel))
                    continue;
                mirrorFile(dirFd, name, guest, rel);
            }
        }
        if (used < buf.size()) return true;
    }
}

static void mirrorPreopen() {
    mkdir("/data", 0777);
    // Probe: readdir on fd 3 fails when no preopen was configured.
    uint8_t probe[64];
    __wasi_size_t used = 0;
    if (raw_fd_readdir(3, probe, sizeof(probe), 0, &used) != 0) return;
    loadMirrorManifest();
    g_inInitMirror = true;
    g_dataMirrored = mirrorDir(3, "/data", "");
    g_inInitMirror = false;
}

static int syncDir(const std::string& guestDir,
                   const std::string& relPrefix) {
    DIR* dir = opendir(guestDir.c_str());
    if (!dir) return 0;
    int written = 0;
    while (dirent* ent = readdir(dir)) {
        std::string name = ent->d_name;
        if (name == "." || name == "..") continue;
        std::string rel = relPrefix.empty() ? name : relPrefix + "/" + name;
        std::string guest = guestDir + "/" + name;
        g_syncSeen++;
        struct stat st;
        if (stat(guest.c_str(), &st) != 0) continue;
        DIR* probe = opendir(guest.c_str());
        bool isDir = probe != nullptr;
        if (probe) closedir(probe);
        if (isDir) {
            raw_path_create_directory(3, rel.c_str(), rel.size());
            written += syncDir(guest, rel);
        } else {
            auto it = g_dataManifest.find(rel);
            if (it != g_dataManifest.end() &&
                it->second == (uint64_t)st.st_size)
                continue;
            FILE* in = fopen(guest.c_str(), "rb");
            if (!in) continue;
            __wasi_fd_t fd = 0;
            __wasi_rights_t rights = __WASI_RIGHTS_FD_WRITE;
            __wasi_errno_t oe = raw_path_open(3, 0, rel.c_str(),
                    rel.size(),
                    __WASI_OFLAGS_CREAT | __WASI_OFLAGS_TRUNC,
                    rights, rights, 0, &fd);
            if (oe != 0) {
                g_syncErrno = (int)oe;
                fclose(in);
                continue;
            }
            uint8_t chunk[16384];
            size_t n;
            while ((n = fread(chunk, 1, sizeof(chunk), in)) > 0) {
                __wasi_ciovec_t iov{chunk, n};
                __wasi_size_t wrote = 0;
                if (raw_fd_write(fd, &iov, 1, &wrote) != 0) break;
            }
            fclose(in);
            raw_fd_close(fd);
            g_dataManifest[rel] = (uint64_t)st.st_size;
            written++;
        }
    }
    closedir(dir);
    return written;
}

extern "C" int usd_sync_data() {
    try {
        if (!g_dataMirrored) return 0;
        g_syncSeen = 0;
        g_syncErrno = 0;
        int written = syncDir("/data", "");
        if (written == 0 && g_syncErrno != 0) {
            g_lastError = "usd_sync_data: path_open errno=" +
                          std::to_string(g_syncErrno);
            return -1;
        }
        return written;
    } catch (const std::exception& e) {
        g_lastError = e.what();
        return -1;
    }
}


// ------------------------------------------------ mid-session copy-in
// Mirror one file (usd_mirror_file) or a whole subtree
// (usd_mirror_dir) from the preopen into /data after usd_init,
// reusing mirrorFile/mirrorDir so pre-sizing and manifest
// registration (write-back via usd_sync_data) behave exactly as for
// init-mirrored files. Paths are relative to the preopen root;
// absolute paths and "." / ".." components are rejected.
static bool validMirrorRelPath(const std::string& rel) {
    if (rel.empty() || rel.front() == '/') return false;
    size_t pos = 0;
    while (pos < rel.size()) {
        size_t slash = rel.find('/', pos);
        std::string comp = rel.substr(
            pos, slash == std::string::npos ? std::string::npos
                                            : slash - pos);
        if (comp.empty() || comp == "." || comp == "..") return false;
        if (slash == std::string::npos) break;
        pos = slash + 1;
    }
    return true;
}

// Open the preopen directory at relDir ("" = the preopen root, fd 3)
// by walking path components from fd 3. On success outFd owns a new
// fd (or is 3 for the root); the caller closes it when it is not 3.
static bool openPreopenDir(const std::string& relDir,
                           __wasi_fd_t& outFd) {
    outFd = 3;
    if (relDir.empty()) return true;
    __wasi_fd_t cur = 3;
    size_t pos = 0;
    while (pos < relDir.size()) {
        size_t slash = relDir.find('/', pos);
        std::string comp = relDir.substr(
            pos, slash == std::string::npos ? std::string::npos
                                            : slash - pos);
        if (!comp.empty() && comp != ".") {
            __wasi_fd_t next = 0;
            __wasi_rights_t rights =
                __WASI_RIGHTS_FD_READ | __WASI_RIGHTS_PATH_OPEN;
            if (raw_path_open(cur, 0, comp.c_str(), comp.size(),
                    __WASI_OFLAGS_DIRECTORY, rights, rights, 0,
                    &next) != 0) {
                if (cur != 3) raw_fd_close(cur);
                return false;
            }
            if (cur != 3) raw_fd_close(cur);
            cur = next;
        }
        if (slash == std::string::npos) break;
        pos = slash + 1;
    }
    outFd = cur;
    return true;
}

static void mkdirsGuest(const std::string& guestDir) {
    for (size_t i = 1; i < guestDir.size(); ++i)
        if (guestDir[i] == '/')
            mkdir(guestDir.substr(0, i).c_str(), 0777);
    mkdir(guestDir.c_str(), 0777);
}

// Mirror one preopen file into /data. Returns 0 on success.
extern "C" int usd_mirror_file(const char* relPath) {
    try {
        if (!relPath || !validMirrorRelPath(relPath)) {
            g_lastError = std::string("usd_mirror_file: invalid path ") +
                          (relPath ? relPath : "(null)");
            return -1;
        }
        // HostFs mode: every preopen file is already visible under
        // /data; a "copy-in" would copy each host file onto itself.
        if (g_hostFs) return 0;
        std::string rel = relPath;
        size_t slash = rel.find_last_of('/');
        std::string dir =
            slash == std::string::npos ? "" : rel.substr(0, slash);
        std::string name =
            slash == std::string::npos ? rel : rel.substr(slash + 1);
        __wasi_fd_t fd = 0;
        if (!openPreopenDir(dir, fd)) {
            g_lastError =
                "usd_mirror_file: cannot open preopen dir for " + rel;
            return -1;
        }
        mkdirsGuest(dir.empty() ? "/data" : "/data/" + dir);
        bool ok = mirrorFile(fd, name, "/data/" + rel, rel);
        if (fd != 3) raw_fd_close(fd);
        if (!ok) {
            g_lastError = "usd_mirror_file: copy failed for " + rel;
            return -1;
        }
        g_dataMirrored = true;
        return 0;
    } catch (const std::exception& e) {
        g_lastError = e.what();
        return -1;
    }
}

// Mirror a whole preopen subtree into /data. Returns the number of
// files copied (re-copying an already-mirrored file counts: the copy
// is how host-side edits are picked up), or -1 on error.
extern "C" int usd_mirror_dir(const char* relPath) {
    try {
        if (!relPath) {
            g_lastError = "usd_mirror_dir: null path";
            return -1;
        }
        std::string rel = relPath;
        while (!rel.empty() && rel.back() == '/') rel.pop_back();
        if (!validMirrorRelPath(rel)) {
            g_lastError = "usd_mirror_dir: invalid path " + rel;
            return -1;
        }
        // HostFs mode: see usd_mirror_file (nothing to copy in).
        if (g_hostFs) return 0;
        __wasi_fd_t fd = 0;
        if (!openPreopenDir(rel, fd)) {
            g_lastError = "usd_mirror_dir: cannot open preopen dir " + rel;
            return -1;
        }
        mkdirsGuest("/data/" + rel);
        uint64_t before = g_mirrorFilesCopied;
        bool ok = mirrorDir(fd, "/data/" + rel, rel);
        if (fd != 3) raw_fd_close(fd);
        if (!ok) {
            g_lastError = "usd_mirror_dir: walk failed for " + rel;
            return -1;
        }
        g_dataMirrored = true;
        return (int)(g_mirrorFilesCopied - before);
    } catch (const std::exception& e) {
        g_lastError = e.what();
        return -1;
    }
}

// ------------------------------------------------------------------- init
extern "C" int usd_init() {
    static bool done = false;
    if (done) return 0;
    done = true;
    // Bulk traversals create thousands of handles; pre-size the bucket
    // array so early inserts do not repeatedly rehash. 4096 buckets is
    // a few tens of KB. Id allocation/reuse semantics are unchanged.
    g_table.reserve(4096);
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
    // Route C (opt-in, USD_WASM_SHARP_HOSTFS=1 from
    // UsdOptions.HostFileAccess): mount the HostFs backend at /data
    // instead of mirroring the preopen into guest memory. When the
    // mount does not happen (no preopen configured), fall back to
    // the mirror, which no-ops in that case as well.
    const char* hostfsEnv = getenv("USD_WASM_SHARP_HOSTFS");
    if (hostfsEnv && hostfsEnv[0] == '1' && usd_hostfs_mount_data())
        g_hostFs = true;
    else
        mirrorPreopen();
    return 0;
}

extern "C" int usd_release(int handle) {
    auto it = g_table.find(handle);
    if (it == g_table.end()) return 1;  // already released: safe no-op
    g_table.erase(it);
    return 0;
}
extern "C" int usd_handle_count() { return (int)g_table.size(); }
// Library/module pairing handshake: the C# host reads this at
// Initialize and refuses a module whose version differs from the
// library's ExpectedModuleApiVersion (a module built before this
// export existed is refused as well). Bump together with the C#
// constant when the wire protocol or the required-export set
// changes incompatibly.
extern "C" int usd_module_api_version() { return 1; }
extern "C" int usd_last_error(uint8_t* out, int cap) {
    if (out && cap >= (int)g_lastError.size())
        memcpy(out, g_lastError.data(), g_lastError.size());
    return (int)g_lastError.size();
}
// Zero-copy pending access (round2): host decodes the pending result
// directly from linear memory instead of fetch-copying it to scratch.
// usd_pending_ptr returns the guest offset of g_pending data (0 when
// empty); bytes stay valid until the next export that parks a new
// pending result, or usd_pending_clear/fetch_pending. Host must finish
// decoding before any other shim call (it holds its gate meanwhile).
extern "C" int usd_pending_ptr() {
    return g_pending.empty() ? 0 : (int)(uintptr_t)g_pending.data();
}
extern "C" int usd_pending_size() { return (int)g_pending.size(); }
// Release the pending buffer (capacity included). Returns bytes cleared.
extern "C" int usd_pending_clear() {
    int n = (int)g_pending.size();
    g_pending.release();
    return n;
}
extern "C" int usd_fetch_pending(uint8_t* out, int cap) {
    if ((int)g_pending.size() > cap) return (int)g_pending.size();
    if (out) memcpy(out, g_pending.data(), g_pending.size());
    int n = (int)g_pending.size();
    g_pending.clear();
    // Do not retain a huge buffer forever after one giant result (e.g. a
    // multi-MB USDA export): above 4 MiB capacity, release the storage
    // back to the allocator heap for reuse. Linear memory itself does
    // not shrink, but the heap block becomes available again.
    if (g_pending.capacity() > 4u * 1024u * 1024u)
        g_pending.release();
    return n;
}

// ------------------------------------------------- hand-written convenience
// Content-addressed temp file for openBytes: identical bytes map to the
// same /tmp path, so repeated OpenBuffer of the same asset reuses the
// MEMFS file (and the SdfLayer cache entry keyed by that path) instead
// of accumulating one full copy per open (+7.8 MB/open measured for the
// chess asset). The existing file is byte-compared before reuse, so a
// hash collision falls back to a unique counter path and can never open
// the wrong content. Note the root layer identifier becomes
// /tmp/input_<hash>_<len>.<ext> instead of /tmp/input_<counter>.<ext>.
static bool fileEqualsBytes(const std::string& path, const uint8_t* data,
                            size_t len) {
    FILE* f = fopen(path.c_str(), "rb");
    if (!f) return false;
    bool ok = true;
    uint8_t buf[65536];
    size_t off = 0;
    while (off < len) {
        size_t want = len - off;
        if (want > sizeof(buf)) want = sizeof(buf);
        if (fread(buf, 1, want, f) != want ||
            memcmp(buf, data + off, want) != 0) {
            ok = false;
            break;
        }
        off += want;
    }
    if (ok && fgetc(f) != EOF) ok = false;  // longer than len
    fclose(f);
    return ok;
}
// Write data to the content-addressed /tmp path described above and
// return the path; "" on failure (g_lastError set). Split out of
// openBytes so the stage-cache exports can open the same file under
// a UsdStageCacheContext.
static std::string writeTmpBytes(const uint8_t* data, size_t len,
                                 const char* ext) {
    static int counter = 0;
    uint64_t hash = 1469598103934665603ull;  // FNV-1a 64
    for (size_t i = 0; i < len; ++i) {
        hash ^= data[i];
        hash *= 1099511628211ull;
    }
    char name[96];
    snprintf(name, sizeof(name), "/tmp/input_%016llx_%zu.%s",
             (unsigned long long)hash, len, (ext && *ext ? ext : "usdc"));
    std::string path = name;
    struct stat st;
    bool reuse = stat(path.c_str(), &st) == 0 &&
                 (size_t)st.st_size == len &&
                 fileEqualsBytes(path, data, len);
    if (!reuse) {
        if (stat(path.c_str(), &st) == 0) {
            // Same name, different content (hash collision): unique path.
            path = "/tmp/input_" + std::to_string(counter++) + "." +
                   (ext && *ext ? ext : "usdc");
        }
        FILE* f = fopen(path.c_str(), "wb");
        if (!f) return fail("cannot write " + path), "";
        // Pre-size like the /data mirror does: streaming a >512 MiB
        // buffer through WASMFS's geometrically growing file vector
        // hits the same bad_alloc at the 512 MiB -> 1 GiB growth step.
        ftruncate(fileno(f), (off_t)len);
        fwrite(data, 1, len, f);
        fclose(f);
    }
    return path;
}

static int openBytes(const uint8_t* data, size_t len, const char* ext) {
    std::string path = writeTmpBytes(data, len, ext);
    if (path.empty()) return 0;
    TfErrorMark mark;
    UsdStageRefPtr stage = UsdStage::Open(path);
    if (!stage) {
        std::ostringstream os;
        os << "UsdStage::Open failed for " << path << " (" << len << " bytes)";
        for (auto it = mark.GetBegin(); it != mark.GetEnd(); ++it)
            os << "\n  " << it->GetCommentary();
        return fail(os.str()), 0;
    }
    return addHandle<UsdStageRefPtr>("UsdStage",
        std::make_shared<UsdStageRefPtr>(stage));
}

extern "C" int usd_stage_open_buffer(const uint8_t* data, int len,
                                     const char* ext) {
    try {
        if (!data || len <= 0) return fail("empty buffer"), 0;
        return openBytes(data, (size_t)len, ext);
    } catch (const std::exception& e) { return fail(e.what()), 0; }
}

// Read a whole file from the WASI preopen (fd 3) into memory: the
// fallback half of usd_stage_open_wasi (no /data mirror hit), shared
// with the stage-cache WASI open. 1 MiB reads instead of 16 KiB, and
// when fd_filestat_get reports a plausible regular-file size,
// reserve/read directly into the destination buffer. False on failure
// (g_lastError set).
static bool readWasiFileBytes(const char* relPath,
                              std::vector<uint8_t>& bytes) {
    __wasi_fd_t fd = 0;
    __wasi_errno_t e = raw_path_open(3, 0, relPath, strlen(relPath), 0,
        __WASI_RIGHTS_FD_READ, __WASI_RIGHTS_FD_READ, 0, &fd);
    if (e != 0) {
        fail(std::string("raw_path_open(\"") + relPath +
             "\") errno=" + std::to_string((int)e));
        return false;
    }
    const size_t kChunk = 1024u * 1024u;
    const uint64_t kMaxDirect = 256ull * 1024ull * 1024ull;
    __wasi_filestat_t fst;
    uint64_t fileSize = 0;
    if (raw_fd_filestat_get(fd, &fst) == 0 &&
        fst.filetype == __WASI_FILETYPE_REGULAR_FILE)
        fileSize = fst.size;
    if (fileSize > 0 && fileSize <= kMaxDirect) {
        bytes.resize((size_t)fileSize);
        size_t off = 0;
        while (off < bytes.size()) {
            size_t want = bytes.size() - off;
            if (want > kChunk) want = kChunk;
            __wasi_iovec_t iov{bytes.data() + off, want};
            __wasi_size_t n = 0;
            __wasi_errno_t re = raw_fd_read(fd, &iov, 1, &n);
            if (re != 0 || n == 0) break;
            off += n;
        }
        bytes.resize(off);  // file may have shrunk since stat
        // If the file grew since stat, append the remainder.
        if (off == (size_t)fileSize) {
            std::vector<uint8_t> buf(kChunk);
            for (;;) {
                __wasi_iovec_t iov{buf.data(), buf.size()};
                __wasi_size_t n = 0;
                __wasi_errno_t re = raw_fd_read(fd, &iov, 1, &n);
                if (re != 0 || n == 0) break;
                size_t old = bytes.size();
                bytes.resize(old + n);
                memcpy(bytes.data() + old, buf.data(), n);
            }
        }
    } else {
        if (fileSize > kMaxDirect) bytes.reserve(kChunk);
        std::vector<uint8_t> buf(kChunk);
        for (;;) {
            __wasi_iovec_t iov{buf.data(), buf.size()};
            __wasi_size_t n = 0;
            __wasi_errno_t re = raw_fd_read(fd, &iov, 1, &n);
            if (re != 0 || n == 0) break;
            size_t old = bytes.size();
            bytes.resize(old + n);
            memcpy(bytes.data() + old, buf.data(), n);
        }
    }
    raw_fd_close(fd);
    if (bytes.empty()) { fail("empty file via WASI"); return false; }
    return true;
}

extern "C" int usd_stage_open_wasi(const char* relPath) {
    try {
        // In place when /data has the file: mirrored at init, or
        // served directly by the HostFs backend (Route C). The
        // /tmp-copy fallback below would break the file's relative
        // references/payloads, so it is only for files that are
        // not under /data at all.
        if (g_dataMirrored || g_hostFs) {
            std::string guest = std::string("/data/") + relPath;
            struct stat st;
            if (stat(guest.c_str(), &st) == 0 && S_ISREG(st.st_mode)) {
                TfErrorMark mark;
                UsdStageRefPtr stage = UsdStage::Open(guest);
                if (stage)
                    return addHandle<UsdStageRefPtr>("UsdStage",
                        std::make_shared<UsdStageRefPtr>(stage));
                std::ostringstream os;
                os << "UsdStage::Open failed for " << guest;
                for (auto it = mark.GetBegin(); it != mark.GetEnd(); ++it)
                    os << "\n  " << it->GetCommentary();
                return fail(os.str()), 0;
            }
        }
        std::vector<uint8_t> bytes;
        if (!readWasiFileBytes(relPath, bytes)) return 0;
        const char* dot = strrchr(relPath, '.');
        return openBytes(bytes.data(), bytes.size(), dot ? dot + 1 : "usdc");
    } catch (const std::exception& e) { return fail(e.what()), 0; }
}

// ------------------------------------------------------- stage cache
// Hand-written exports backing the cache-bound Open overloads on
// the C# UsdStageCache class. The generated bindings DO include
// UsdStageCache itself (create / Size / Find / Erase / Clear), but
// UsdStageCacheContext -- the RAII object that binds a cache so
// UsdStage::Open consults it -- is not generatable (scoped,
// non-copyable), so without these exports the generated cache could
// never be populated by an open. Each export below binds the
// context around one open, so a repeat open of the same request
// returns the SAME stage object instead of recomposing it
// (measured in the hot/cache spike: repeat opens of a 12k-prim
// scene drop from ~650 ms to ~2 ms; the win is for the "same file
// opened repeatedly" pattern only -- a cache lives in this
// instance's memory and cannot be shared across pool instances).
// The cache handle is the generated class's handle (kind
// "UsdStageCache", storage std::shared_ptr<UsdStageCache>).
//
// Identity: a cache hit returns a fresh handle to the same stage
// object, exactly like every other repeated fetch in this library
// (cf. GetPrimAtPath): wrappers are distinct, the stage is one.
// The load set is not part of cache matching (USD semantics): it
// takes effect when the stage is first manufactured; on a hit the
// cached stage is returned with its current load state.

// Open the stage at a guest path under the cache; returns the
// stage's handle, or 0 with g_lastError set.
static int stageCacheOpenPath(UsdStageCache& cache,
                              const std::string& guestPath,
                              int loadSet) {
    TfErrorMark mark;
    UsdStageRefPtr stage;
    {
        UsdStageCacheContext ctx(cache);
        stage = UsdStage::Open(guestPath,
            (UsdStage::InitialLoadSet)loadSet);
    }
    if (!stage) {
        std::ostringstream os;
        os << "UsdStage::Open failed for " << guestPath;
        for (auto it = mark.GetBegin(); it != mark.GetEnd(); ++it)
            os << "\n  " << it->GetCommentary();
        return fail(os.str()), 0;
    }
    return addHandle<UsdStageRefPtr>("UsdStage",
        std::make_shared<UsdStageRefPtr>(stage));
}

static std::shared_ptr<UsdStageCache> getStageCache(int h) {
    auto c = getHandle<UsdStageCache>(h, "UsdStageCache");
    if (!c) fail("bad/stale handle for UsdStageCache");
    return c;
}

extern "C" int usd_stage_cache_open(int cacheH, const char* guestPath,
                                    int loadSet) {
    try {
        if (!guestPath)
            return fail("usd_stage_cache_open: null path"), 0;
        auto cache = getStageCache(cacheH);
        if (!cache) return 0;
        return stageCacheOpenPath(*cache, guestPath, loadSet);
    } catch (const std::exception& e) { return fail(e.what()), 0; }
}

extern "C" int usd_stage_cache_open_wasi(int cacheH,
                                         const char* relPath,
                                         int loadSet) {
    try {
        if (!relPath)
            return fail("usd_stage_cache_open_wasi: null path"), 0;
        auto cache = getStageCache(cacheH);
        if (!cache) return 0;
        // Same resolution as usd_stage_open_wasi: the /data tree
        // when it has the file (mirrored, or served in place by
        // HostFs), otherwise read the bytes via raw WASI and open
        // the content-addressed /tmp copy.
        if (g_dataMirrored || g_hostFs) {
            std::string guest = std::string("/data/") + relPath;
            struct stat st;
            if (stat(guest.c_str(), &st) == 0 && S_ISREG(st.st_mode))
                return stageCacheOpenPath(*cache, guest, loadSet);
        }
        std::vector<uint8_t> bytes;
        if (!readWasiFileBytes(relPath, bytes)) return 0;
        const char* dot = strrchr(relPath, '.');
        std::string tmp = writeTmpBytes(bytes.data(), bytes.size(),
                                        dot ? dot + 1 : "usdc");
        if (tmp.empty()) return 0;
        return stageCacheOpenPath(*cache, tmp, loadSet);
    } catch (const std::exception& e) { return fail(e.what()), 0; }
}

extern "C" int usd_stage_cache_open_buffer(int cacheH,
                                           const uint8_t* data,
                                           int len, const char* ext,
                                           int loadSet) {
    try {
        if (!data || len <= 0) return fail("empty buffer"), 0;
        auto cache = getStageCache(cacheH);
        if (!cache) return 0;
        std::string tmp = writeTmpBytes(data, (size_t)len, ext);
        if (tmp.empty()) return 0;
        return stageCacheOpenPath(*cache, tmp, loadSet);
    } catch (const std::exception& e) { return fail(e.what()), 0; }
}

extern "C" int usd_sdf_value_type_name_from_token(const char* token) {
    try {
        SdfValueTypeName tn =
            SdfSchema::GetInstance().FindType(TfToken(token));
        if (!tn) return fail(std::string("unknown Sdf type: ") + token), 0;
        return addHandle<SdfValueTypeName>("SdfValueTypeName",
            std::make_shared<SdfValueTypeName>(tn));
    } catch (const std::exception& e) { return fail(e.what()), 0; }
}

// ------------------------------------------------- batch read (additive)
// One boundary crossing for a whole prim subtree + attribute values.
// No prim/attribute handles are created.
//
// Request (little-endian):
//   u8  version = 1
//   u8  flags: bit0 includeAttributes, bit1 traverseAll, bit2 authoredOnly,
//       bit3 wantV2Response (round2; older shims ignore unknown flag
//       bits and answer v1, newer hosts parse both)
//   ... rootPath, then optional u32 responseSizeHint (bytes of the
//       previous batch response; older shims ignore trailing bytes).
//       Used only to reserve the Writer buffer; clamped to 256 MiB.
//   u8  reserved (ignored)
//   f64 timeCode (NaN = UsdTimeCode::Default())
//   u32 maxPrims      (0 = unlimited)
//   u32 maxAttributes (0 = unlimited; total across all prims)
//   u32 rootPathLen + UTF-8 rootPath bytes
// Root selection:
//   rootPath "" or "/"  -> stage->Traverse() / stage->TraverseAll()
//     (pseudo-root itself is not a record, exactly as Traverse()).
//   otherwise           -> GetPrimAtPath(rootPath); invalid prim (or a
//     non-absolute path) returns -1 with LastError set. The subtree is
//     walked with UsdPrimRange(root) / UsdPrimRange::AllPrims(root),
//     i.e. the default predicate (active, loaded, defined, non-abstract;
//     instance proxies are not descended into) or the all-prims
//     predicate for descendants. The root prim itself is always the
//     first record, even if it would fail the default predicate; that
//     is UsdPrimRange's rooted-traversal behavior and the closest
//     match to "subtree including root".
// Limits: collection stops without exceeding either cap. If another
// prim exists beyond maxPrims, or an attribute would exceed
// maxAttributes (the current prim is still emitted with the partial
// attribute count collected so far, then traversal stops), the
// response truncated flag is 1. Exactly reaching a cap at the natural
// end is not truncation.
// Attributes per prim: GetAttributes(), or GetAuthoredAttributes() when
// authoredOnly. Value via attr.Get(&VtValue, timeCode): status 0 = Get
// returned false (no value), 1 = value (existing tagged encodeValue
// payload, including TUnknown degradation), 2 = exception during Get,
// payload is u32 len + UTF-8 message. Per-attribute errors never fail
// the whole call; bad stage handle / bad request / invalid root do (-1).
//
// Response (little-endian), via finish()/pending protocol:
//   u8 version = 1, u8 truncated, u16 reserved = 0
//   u32 primCount, u32 attrCount, u32 stringCount
//   strings: stringCount * (u32 len + UTF-8 bytes)
//     Deduplicated type names and attribute names. Ids are indexes.
//   prim records: i32 parentIndex (index of the prim whose path is
//     this prim's parent path, among included prims; -1 if the parent
//     is not included, e.g. top-level prims and the subtree root),
//     u32 typeStringId, u32 firstAttr, u32 attrCount,
//     u32 pathLen + UTF-8 path bytes
//   attr records: u32 primIndex, u32 nameStringId, u8 status,
//     3 reserved zero bytes, then status payload as above
//     (status 0 has no payload).
//
// Response v2 (only when request flag bit3 is set; same semantics,
// limits, statuses and truncation rules as v1):
//   u8 version = 2, u8 truncated, u16 reserved = 0
//   u32 primCount, u32 attrCount, u32 stringCount,
//   u32 stringTableOffset (from response start)
//   then, interleaved in traversal order, per prim:
//     prim record (same fields as v1), followed immediately by its
//     attrCount attr records (same fields as v1)
//   at stringTableOffset: stringCount * (u32 len + UTF-8 bytes)
// v2 is encoded in a single pass during the walk (no intermediate
// prim/attr record vectors, no stored VtValues, no parent-path hash
// map): header counts, per-prim attrCount and the string table offset
// are patched in place. Parent index comes from a depth stack, valid
// because UsdPrimRange is a pre-order DFS: the parent of a prim at
// depth d is the most recent prim at depth d-1.
namespace {
struct BatchPrim {
    int32_t parentIndex;
    uint32_t typeStringId;
    uint32_t firstAttr;
    uint32_t attrCount;
    std::string path;
};
struct BatchAttr {
    uint32_t primIndex;
    uint32_t nameStringId;
    uint8_t status;
    VtValue value;        // status 1
    std::string error;    // status 2
};
}  // namespace

extern "C" int usd_batch_read(int stageHandle, const uint8_t* in, int inLen,
                              uint8_t* out, int outCap) {
    try {
        if (!in || inLen < 0) return fail("usd_batch_read: null request");
        Reader r{in, (size_t)inLen, 0};
        uint8_t version = r.u8();
        if (version != 1)
            return fail("usd_batch_read: unsupported version " +
                        std::to_string((int)version));
        uint8_t flags = r.u8();
        (void)r.u8();  // reserved
        bool includeAttributes = (flags & 0x01) != 0;
        bool traverseAll = (flags & 0x02) != 0;
        bool authoredOnly = (flags & 0x04) != 0;
        bool wantV2 = (flags & 0x08) != 0;
        double time = r.pod<double>();
        uint32_t maxPrims = r.pod<uint32_t>();
        uint32_t maxAttributes = r.pod<uint32_t>();
        std::string rootPath = r.str();
        uint32_t sizeHint = 0;
        if (r.len - r.pos >= 4) sizeHint = r.pod<uint32_t>();
        if (sizeHint > 256u * 1024u * 1024u)
            sizeHint = 256u * 1024u * 1024u;
        UsdTimeCode timeCode =
            std::isnan(time) ? UsdTimeCode::Default() : UsdTimeCode(time);

        auto stagePtr = getHandle<UsdStageRefPtr>(stageHandle, "UsdStage");
        if (!stagePtr || !*stagePtr)
            return fail("usd_batch_read: bad/stale UsdStage handle");
        UsdStageRefPtr stage = *stagePtr;

        UsdPrimRange range;
        if (rootPath.empty() || rootPath == "/") {
            range = traverseAll ? stage->TraverseAll() : stage->Traverse();
        } else {
            if (rootPath[0] != '/')
                return fail("usd_batch_read: rootPath is not absolute: " +
                            rootPath);
            SdfPath root(rootPath);
            UsdPrim rootPrim =
                root.IsAbsolutePath() ? stage->GetPrimAtPath(root) : UsdPrim();
            if (!rootPrim.IsValid())
                return fail("usd_batch_read: no prim at rootPath " + rootPath);
            range = traverseAll ? UsdPrimRange::AllPrims(rootPrim)
                                : UsdPrimRange(rootPrim);
        }


        if (wantV2) {
#ifdef USD_BATCH_PROFILE
            auto _profT0 = std::chrono::steady_clock::now();
            long long _profGetUs = 0;
            std::map<std::string, std::pair<long long,long long>> _profHist;
#endif
            std::vector<std::string> strings;
            // Intern by TfToken text pointer: registry text is stable
            // and unique per distinct token, so pointer hashing avoids
            // hashing the name bytes for every attribute. (If a text
            // ever had two pointers, the table would hold two equal
            // strings under different ids -- still correct.)
            std::unordered_map<const char*, uint32_t> stringIds;
            stringIds.reserve(256);
            auto intern = [&](const TfToken& tok) -> uint32_t {
                const char* key = tok.GetText();
                auto it = stringIds.find(key);
                if (it != stringIds.end()) return it->second;
                uint32_t id = (uint32_t)strings.size();
                strings.emplace_back(key, tok.size());
                stringIds.emplace(key, id);
                return id;
            };

            Writer w;
            if (sizeHint) w.reserve(sizeHint);
            // Header placeholder, patched at the end:
            // u8 ver, u8 truncated, u16 reserved, u32 primCount,
            // u32 attrCount, u32 stringCount, u32 stringTableOffset.
            w.u8(2); w.u8(0); w.pod<uint16_t>(0);
            w.pod<uint32_t>(0); w.pod<uint32_t>(0);
            w.pod<uint32_t>(0); w.pod<uint32_t>(0);

            uint32_t primCount = 0, attrCount = 0;
            bool truncated = false, stop = false;
            // Depth stack: stack[d - baseDepth] = most recent prim at
            // that depth (index + path location in the Writer buffer).
            // The candidate parent is verified by path prefix, so a
            // prim whose direct parent was pruned by the traversal
            // predicate gets parentIndex -1 exactly as v1's path map
            // produced, never a stale stack entry.
            struct StackEntry { int32_t index; size_t pathOff;
                                uint32_t pathLen; };
            std::vector<StackEntry> depthStack;
            int baseDepth = -1;

            for (auto it = range.begin(); !stop && it != range.end(); ++it) {
                if (maxPrims != 0 && primCount >= maxPrims) {
                    truncated = true;
                    break;
                }
                UsdPrim prim = *it;
                SdfPath primPath = prim.GetPath();
                const std::string& path = primPath.GetString();
                int depth = (int)primPath.GetPathElementCount();
                if (baseDepth < 0) baseDepth = depth;
                int rel = depth - baseDepth;
                int32_t parentIndex = -1;
                if (rel > 0 && rel - 1 < (int)depthStack.size()) {
                    const StackEntry& cand = depthStack[rel - 1];
                    if (cand.index >= 0
                        && cand.pathLen < path.size()
                        && path[cand.pathLen] == '/'
                        && memcmp(w.data() + cand.pathOff, path.data(),
                                  cand.pathLen) == 0)
                        parentIndex = cand.index;
                }
                if (rel >= (int)depthStack.size())
                    depthStack.resize(rel + 1, StackEntry{-1, 0, 0});

                TfToken typeName = prim.GetTypeName();
                size_t recOffset = w.size();
                w.pod<int32_t>(parentIndex);
                w.pod<uint32_t>(intern(typeName));
                w.pod<uint32_t>(attrCount);       // firstAttr
                w.pod<uint32_t>(0);               // attrCount, patched
                w.str(path);
                depthStack[rel] = StackEntry{(int32_t)primCount,
                                             recOffset + 20,
                                             (uint32_t)path.size()};
                uint32_t primIndex = primCount++;
                uint32_t primAttrCount = 0;

                if (includeAttributes) {
                    std::vector<UsdAttribute> primAttrs =
                        authoredOnly ? prim.GetAuthoredAttributes()
                                     : prim.GetAttributes();
                    for (const UsdAttribute& attr : primAttrs) {
                        if (maxAttributes != 0 &&
                            attrCount >= maxAttributes) {
                            truncated = true;
                            stop = true;
                            break;
                        }
                        TfToken name = attr.GetName();
                        uint32_t nameId = intern(name);
                        uint8_t status = 0;
                        VtValue value;
                        std::string error;
                        try {
#ifdef USD_BATCH_PROFILE
                            auto _profG0 = std::chrono::steady_clock::now();
#endif
                            bool gotValue = attr.Get(&value, timeCode);
#ifdef USD_BATCH_PROFILE
                            _profGetUs += std::chrono::duration_cast<
                                std::chrono::microseconds>(
                                std::chrono::steady_clock::now()
                                - _profG0).count();
#ifdef USD_BATCH_PROFILE_HIST
                            if (gotValue) {
                                auto& e = _profHist[value.GetTypeName()];
                                e.first++;
                                e.second += (long long)value.GetArraySize();
                            }
#endif
#endif
                            if (gotValue) status = 1;
                        } catch (const std::exception& e) {
                            status = 2;
                            error = e.what();
                        }
                        w.pod<uint32_t>(primIndex);
                        w.pod<uint32_t>(nameId);
                        w.u8(status);
                        w.u8(0); w.u8(0); w.u8(0);  // reserved
                        if (status == 1) encodeValue(w, value);
                        else if (status == 2) w.str(error);
                        attrCount++;
                        primAttrCount++;
                    }
                }
                w.patchU32(recOffset + 12, primAttrCount);
            }

            uint32_t stringTableOffset = (uint32_t)w.size();
            for (const std::string& str : strings) w.str(str);
            w.patchU8(1, truncated ? 1 : 0);
            w.patchU32(4, primCount);
            w.patchU32(8, attrCount);
            w.patchU32(12, (uint32_t)strings.size());
            w.patchU32(16, stringTableOffset);
#ifdef USD_BATCH_PROFILE
            auto _profT2 = std::chrono::steady_clock::now();
            size_t _profBytes = w.size(); size_t _profCap = w.capacity();
            int _profRc = finish(w, out, outCap);
            auto _profT3 = std::chrono::steady_clock::now();
            using namespace std::chrono;
            fprintf(stderr,
                "BATCHPROF v2 prims=%u attrs=%u strings=%zu resp=%zu "
                "wcap=%zu collect_encode_us=%lld get_us=%lld "
                "finish_us=%lld\n",
                primCount, attrCount, strings.size(), _profBytes,
                _profCap,
                (long long)duration_cast<microseconds>(
                    _profT2 - _profT0).count(),
                _profGetUs,
                (long long)duration_cast<microseconds>(
                    _profT3 - _profT2).count());
            for (auto& kv : _profHist)
                fprintf(stderr, "BATCHTYPE %s count=%lld elems=%lld\n",
                        kv.first.c_str(), kv.second.first, kv.second.second);
            return _profRc;
#else
            return finish(w, out, outCap);
#endif
        }

        std::vector<std::string> strings;
        std::map<std::string, uint32_t, std::less<>> stringIds;
        auto intern = [&](std::string_view sv) -> uint32_t {
            auto it = stringIds.find(sv);
            if (it != stringIds.end()) return it->second;
            uint32_t id = (uint32_t)strings.size();
            strings.emplace_back(sv);
            stringIds.emplace(strings.back(), id);
            return id;
        };

#ifdef USD_BATCH_PROFILE
        auto _profT0 = std::chrono::steady_clock::now();
        long long _profGetUs = 0;
#endif
        std::vector<BatchPrim> prims;
        std::vector<BatchAttr> attrs;
        std::unordered_map<std::string, int32_t> indexByPath;
        bool truncated = false;
        bool stop = false;

        for (auto it = range.begin(); !stop && it != range.end(); ++it) {
            if (maxPrims != 0 && prims.size() >= maxPrims) {
                truncated = true;
                break;
            }
            UsdPrim prim = *it;
            SdfPath primPath = prim.GetPath();
            const std::string& path = primPath.GetString();
            SdfPath parentSdfPath = primPath.GetParentPath();
            const std::string& parentPath = parentSdfPath.GetString();
            auto pit = indexByPath.find(parentPath);
            int32_t parentIndex = pit == indexByPath.end() ? -1 : pit->second;
            TfToken typeName = prim.GetTypeName();
            uint32_t primIndex = (uint32_t)prims.size();
            BatchPrim rec{parentIndex,
                          intern(std::string_view(typeName.GetText(),
                                                  typeName.size())),
                          (uint32_t)attrs.size(), 0, path};
            indexByPath.emplace(rec.path, (int32_t)primIndex);

            if (includeAttributes) {
                std::vector<UsdAttribute> primAttrs =
                    authoredOnly ? prim.GetAuthoredAttributes()
                                 : prim.GetAttributes();
                for (const UsdAttribute& attr : primAttrs) {
                    if (maxAttributes != 0 &&
                        attrs.size() >= maxAttributes) {
                        truncated = true;
                        stop = true;
                        break;
                    }
                    TfToken name = attr.GetName();
                    BatchAttr arec{primIndex,
                                   intern(std::string_view(name.GetText(),
                                                           name.size())),
                                   0, VtValue(), std::string()};
                    try {
                        VtValue value;
#ifdef USD_BATCH_PROFILE
                        auto _profG0 = std::chrono::steady_clock::now();
#endif
                        bool gotValue = attr.Get(&value, timeCode);
#ifdef USD_BATCH_PROFILE
                        _profGetUs += std::chrono::duration_cast<
                            std::chrono::microseconds>(
                            std::chrono::steady_clock::now()
                            - _profG0).count();
#endif
                        if (gotValue) {
                            arec.status = 1;
                            arec.value = value;
                        }
                    } catch (const std::exception& e) {
                        arec.status = 2;
                        arec.error = e.what();
                    }
                    attrs.push_back(std::move(arec));
                    rec.attrCount++;
                }
            }
            prims.push_back(std::move(rec));
        }

#ifdef USD_BATCH_PROFILE
        auto _profT1 = std::chrono::steady_clock::now();
#endif
        Writer w;
        if (sizeHint) w.reserve(sizeHint);
        // Reserve heuristic: exact header/string/prim-record bytes plus
        // attr record headers and slack for scalar value payloads.
        // Large array payloads grow the buffer geometrically via raw().
        size_t estimate = 16 + 4096 + attrs.size() * 24;
        for (const std::string& s : strings) estimate += 4 + s.size();
        for (const BatchPrim& rec : prims) estimate += 20 + rec.path.size();
        w.reserve(estimate);

        w.u8(1);
        w.u8(truncated ? 1 : 0);
        w.pod<uint16_t>(0);
        w.pod<uint32_t>((uint32_t)prims.size());
        w.pod<uint32_t>((uint32_t)attrs.size());
        w.pod<uint32_t>((uint32_t)strings.size());
        for (const std::string& s : strings) w.str(s);
        for (const BatchPrim& rec : prims) {
            w.pod<int32_t>(rec.parentIndex);
            w.pod<uint32_t>(rec.typeStringId);
            w.pod<uint32_t>(rec.firstAttr);
            w.pod<uint32_t>(rec.attrCount);
            w.str(rec.path);
        }
        for (const BatchAttr& rec : attrs) {
            w.pod<uint32_t>(rec.primIndex);
            w.pod<uint32_t>(rec.nameStringId);
            w.u8(rec.status);
            w.u8(0); w.u8(0); w.u8(0);  // reserved
            if (rec.status == 1) {
                encodeValue(w, rec.value);
            } else if (rec.status == 2) {
                w.str(rec.error);
            }
        }
#ifdef USD_BATCH_PROFILE
        auto _profT2 = std::chrono::steady_clock::now();
        size_t _profBytes = w.size(); size_t _profCap = w.capacity();
        int _profRc = finish(w, out, outCap);
        auto _profT3 = std::chrono::steady_clock::now();
        using namespace std::chrono;
        fprintf(stderr,
            "BATCHPROF v1 prims=%zu attrs=%zu strings=%zu resp=%zu "
            "wcap=%zu collect_us=%lld get_us=%lld encode_us=%lld "
            "finish_us=%lld\n",
            prims.size(), attrs.size(), strings.size(), _profBytes,
            _profCap,
            (long long)duration_cast<microseconds>(_profT1 - _profT0).count(),
            _profGetUs,
            (long long)duration_cast<microseconds>(_profT2 - _profT1).count(),
            (long long)duration_cast<microseconds>(_profT3 - _profT2).count());
#ifdef USD_BATCH_PROFILE_HIST
        {
            std::map<std::string, std::pair<long long,long long>> hist;
            for (const BatchAttr& rec : attrs) if (rec.status == 1) {
                auto& e = hist[rec.value.GetTypeName()];
                e.first++; e.second += (long long)rec.value.GetArraySize();
            }
            for (auto& kv : hist)
                fprintf(stderr, "BATCHTYPE %s count=%lld elems=%lld\n",
                        kv.first.c_str(), kv.second.first, kv.second.second);
        }
#endif
        return _profRc;
#else
        return finish(w, out, outCap);
#endif
    } catch (const std::exception& e) {
        return fail(std::string("usd_batch_read: ") + e.what());
    } catch (...) {
        return fail("usd_batch_read: unknown C++ exception");
    }
}

// ------------------------------------------------- fast scalar exports
// Exact-type attribute access without the wire codec. No numeric
// conversion: templated UsdAttribute::Get<T> returns true only when a
// value of exactly type T was read (attribute.h), and Set<T> requires
// the attribute's defined type to match T exactly. The set path checks
// GetTypeName() first so a type mismatch returns 0 without posting a
// Tf error. time is a time code; NaN = UsdTimeCode::Default().
// Returns: 1 = value read/written, 0 = no value or type mismatch,
// -1 = bad/stale handle, invalid UsdAttribute object, null out pointer,
// Set failure after the type matched, or exception (LastError set).
namespace {
template <typename T>
int fastAttrGet(int attr, double time, int outPtr) {
    try {
        if (outPtr == 0) return fail("usd_fast_attr_get: null out pointer");
        auto p = getHandle<UsdAttribute>(attr, "UsdAttribute");
        if (!p) return fail("usd_fast_attr_get: bad/stale UsdAttribute handle");
        if (!p->IsValid()) return fail("usd_fast_attr_get: invalid UsdAttribute");
        UsdTimeCode tc =
            std::isnan(time) ? UsdTimeCode::Default() : UsdTimeCode(time);
        T value{};
        if (!p->template Get<T>(&value, tc)) return 0;
        if constexpr (std::is_same<T, bool>::value) {
            uint8_t b = value ? 1 : 0;
            memcpy((void*)(uintptr_t)outPtr, &b, 1);
        } else {
            memcpy((void*)(uintptr_t)outPtr, &value, sizeof(T));
        }
        return 1;
    } catch (const std::exception& e) {
        return fail(std::string("usd_fast_attr_get: ") + e.what());
    } catch (...) {
        return fail("usd_fast_attr_get: unknown C++ exception");
    }
}

template <typename T>
int fastAttrSet(int attr, double time, T value,
                const SdfValueTypeName& expectedType) {
    try {
        auto p = getHandle<UsdAttribute>(attr, "UsdAttribute");
        if (!p) return fail("usd_fast_attr_set: bad/stale UsdAttribute handle");
        if (!p->IsValid()) return fail("usd_fast_attr_set: invalid UsdAttribute");
        if (p->GetTypeName() != expectedType) return 0;  // exact type only
        UsdTimeCode tc =
            std::isnan(time) ? UsdTimeCode::Default() : UsdTimeCode(time);
        if (!p->template Set<T>(value, tc))
            return fail("usd_fast_attr_set: UsdAttribute::Set failed");
        return 1;
    } catch (const std::exception& e) {
        return fail(std::string("usd_fast_attr_set: ") + e.what());
    } catch (...) {
        return fail("usd_fast_attr_set: unknown C++ exception");
    }
}
}  // namespace

extern "C" int usd_fast_attr_get_double(int attr, double time, int outPtr) {
    return fastAttrGet<double>(attr, time, outPtr);
}
extern "C" int usd_fast_attr_get_float(int attr, double time, int outPtr) {
    return fastAttrGet<float>(attr, time, outPtr);
}
extern "C" int usd_fast_attr_get_int32(int attr, double time, int outPtr) {
    return fastAttrGet<int32_t>(attr, time, outPtr);
}
extern "C" int usd_fast_attr_get_int64(int attr, double time, int outPtr) {
    return fastAttrGet<int64_t>(attr, time, outPtr);
}
extern "C" int usd_fast_attr_get_bool(int attr, double time, int outPtr) {
    return fastAttrGet<bool>(attr, time, outPtr);  // out is uint8 0/1
}
extern "C" int usd_fast_attr_set_double(int attr, double time, double v) {
    return fastAttrSet<double>(attr, time, v, SdfValueTypeNames->Double);
}
extern "C" int usd_fast_attr_set_float(int attr, double time, float v) {
    return fastAttrSet<float>(attr, time, v, SdfValueTypeNames->Float);
}
extern "C" int usd_fast_attr_set_int32(int attr, double time, int32_t v) {
    return fastAttrSet<int32_t>(attr, time, v, SdfValueTypeNames->Int);
}
extern "C" int usd_fast_attr_set_int64(int attr, double time, int64_t v) {
    return fastAttrSet<int64_t>(attr, time, v, SdfValueTypeNames->Int64);
}
extern "C" int usd_fast_attr_set_bool(int attr, double time, int v) {
    return fastAttrSet<bool>(attr, time, v != 0, SdfValueTypeNames->Bool);
}

// Prim info without creating a handle. Response via finish()/pending:
//   u8 valid, typeName (u32 len + UTF-8), path (u32 len + UTF-8)
// valid=1: typeName and normalized prim path ("/" is the pseudo-root,
// valid with empty typeName). valid=0: empty typeName and the input
// path echoed back. Returns bytes needed, or -1 (bad stage handle /
// bad arguments / exception) with LastError set.
extern "C" int usd_fast_stage_prim_info(int stage, const char* path,
                                        int pathLen, int out, int outCap) {
    try {
        if (pathLen < 0 || (pathLen > 0 && !path))
            return fail("usd_fast_stage_prim_info: bad path argument");
        auto stagePtr = getHandle<UsdStageRefPtr>(stage, "UsdStage");
        if (!stagePtr || !*stagePtr)
            return fail("usd_fast_stage_prim_info: bad/stale UsdStage handle");
        std::string input(path ? path : "", (size_t)pathLen);
        UsdPrim prim;
        if (!input.empty() && input[0] == '/') {
            SdfPath sdfPath(input);
            if (sdfPath.IsAbsolutePath())
                prim = (*stagePtr)->GetPrimAtPath(sdfPath);
        }
        Writer w;
        w.reserve(1 + 4 + 4 + input.size() + 32);
        if (prim.IsValid()) {
            TfToken typeName = prim.GetTypeName();
            w.u8(1);
            w.str(typeName.GetText(), typeName.size());
            w.str(prim.GetPath().GetString());
        } else {
            w.u8(0);
            w.str("", 0);
            w.str(input);
        }
        return finish(w, (uint8_t*)(uintptr_t)out, outCap);
    } catch (const std::exception& e) {
        return fail(std::string("usd_fast_stage_prim_info: ") + e.what());
    } catch (...) {
        return fail("usd_fast_stage_prim_info: unknown C++ exception");
    }
}

// ============================================================ optimize2/memory
// Virtual-memory reserve cap (production fix, additive).
//
// Root cause of the ~710 MB linear-memory high-water: SdfPath node pools
// (Sdf_Pool, pxr/usd/sdf/pool.h) reserve huge virtual regions up front --
// 2^24 elems * 16 B = 256 MiB for prim path nodes and 2^24 * 20 B =
// 320 MiB for property path nodes -- via ArchReserveVirtualMemory
// (mmap PROT_NONE), then commit only the spans they actually use
// (ElemsPerSpan=16384 elems: 256 KiB / 320 KiB) via mprotect. On native
// that costs only the committed pages. Under Emscripten, anonymous mmap
// is a real dlmalloc allocation (emscripten_builtin_memalign) that is
// also memset to zero, so the full 576 MiB becomes resident linear
// memory on first stage open and is never released (pool regions live
// for the process lifetime). Measured: first big_test open mmaps
// 268435456 + 335544320 bytes PROT_NONE, mprotect-commits 589860 bytes.
//
// Fix: interpose mmap/munmap/mprotect (link with
// -Wl,--wrap,mmap -Wl,--wrap,munmap -Wl,--wrap,mprotect). Large
// PROT_NONE anonymous reservations are backed by a capped malloc
// (default 32 MiB, ~2M prim / ~1.6M property path nodes) instead of the
// full requested length. mprotect commits inside a capped reservation
// zero the newly committed tail (preserving ArchCommitVirtualMemoryRange
// semantics) and fail with ENOMEM past the cap instead of corrupting
// memory; munmap of the reservation frees the backing. All other
// mmap/munmap/mprotect calls pass through unchanged. Without the --wrap
// link flags these functions are simply never called and behavior is
// exactly as before. Cap is tunable before first use via
// usd_mem_set_reserve_cap() (0 = no cap, pass everything through).
#include <cerrno>
#include <mutex>
#include <sys/mman.h>

namespace memreserve {
struct Reserve {
    void* base = nullptr;      // capped backing allocation
    size_t requested = 0;      // length the caller asked to reserve
    size_t cap = 0;            // backing size actually allocated
    size_t committed = 0;      // high-water of mprotect-committed bytes
};
static Reserve g_reserves[16];
static size_t g_capBytes = 32u * 1024u * 1024u;
// Diagnostics (read by the USD_MEM_INSTR stats export when present).
struct MmapLog { uint32_t len; int prot; int flags; int fd; uint32_t result; };
static MmapLog g_mmapLog[128] = {};
static int g_mmapLogN = 0;
static uint64_t g_mmapTotalBytes = 0, g_munmapTotalBytes = 0;
static uint64_t g_mprotectCount = 0, g_mprotectBytes = 0;
struct MprotectLog { uint32_t addr; uint32_t len; int prot; int reserve; };
static MprotectLog g_mprotectLog[64] = {};
static int g_mprotectLogN = 0;
static uint64_t g_cappedCount = 0, g_cappedRequestedBytes = 0;
static uint64_t g_cappedBackingBytes = 0, g_commitOverflow = 0;
static std::mutex& mutex() {
    static std::mutex m;
    return m;
}
static Reserve* findByBase(void* addr) {
    for (auto& r : g_reserves)
        if (r.base && r.base == addr) return &r;
    return nullptr;
}
// Containment is judged against the capped backing, not the requested
// length: the requested range extends far past the backing into unrelated
// heap (including other reservations' backings), so matching on it would
// misattribute other pools' commits. A legitimate commit past the cap
// starts exactly at base+cap when the backing is fully committed (spans
// are reserved sequentially), which mprotect handling checks separately.
static Reserve* findContaining(void* addr) {
    uintptr_t a = (uintptr_t)addr;
    for (auto& r : g_reserves) {
        if (!r.base) continue;
        uintptr_t b = (uintptr_t)r.base;
        if (a >= b && a < b + r.cap) return &r;
    }
    return nullptr;
}
}  // namespace memreserve

extern "C" {
// Weak so the shim still links when --wrap is not used (then __wrap_*
// are never called and the real symbols resolve to nullptr).
__attribute__((weak)) void* __real_mmap(void*, size_t, int, int, int, off_t);
__attribute__((weak)) int __real_munmap(void*, size_t);
__attribute__((weak)) int __real_mprotect(void*, size_t, int);

void* __wrap_mmap(void* addr, size_t len, int prot, int flags, int fd,
                  off_t off) {
    using namespace memreserve;
    bool isReserve = addr == nullptr && prot == PROT_NONE &&
                     (flags & MAP_ANONYMOUS) && fd == -1;
    if (isReserve) {
        std::lock_guard<std::mutex> lock(mutex());
        if (g_capBytes > 0 && len > g_capBytes) {
            for (auto& r : g_reserves) {
                if (r.base) continue;
                // Page-align the backing like a real mmap: commit
                // (mprotect) ranges are aligned down to the 64 KiB WASM
                // page by the caller, and an unaligned base would make
                // the first commit start below the backing, spilling
                // into whatever allocation precedes it.
                void* backing = memalign(65536, g_capBytes);
                if (!backing) {
                    errno = ENOMEM;
                    return MAP_FAILED;
                }
                r.base = backing;
                r.requested = len;
                r.cap = g_capBytes;
                r.committed = 0;
                ++g_cappedCount;
                g_cappedRequestedBytes += len;
                g_cappedBackingBytes += g_capBytes;
                if (g_mmapLogN < 128) {
                    auto& e = g_mmapLog[g_mmapLogN++];
                    e.len = (uint32_t)len; e.prot = prot; e.flags = flags;
                    e.fd = fd; e.result = (uint32_t)(uintptr_t)backing;
                }
                g_mmapTotalBytes += len;
                return backing;
            }
            // No free slot: fall through to the real mmap.
        }
    }
    if (!__real_mmap) {
        errno = ENOSYS;
        return MAP_FAILED;
    }
    void* r = __real_mmap(addr, len, prot, flags, fd, off);
    {
        std::lock_guard<std::mutex> lock(mutex());
        if (g_mmapLogN < 128) {
            auto& e = g_mmapLog[g_mmapLogN++];
            e.len = (uint32_t)len; e.prot = prot; e.flags = flags;
            e.fd = fd; e.result = (uint32_t)(uintptr_t)r;
        }
        if (r != MAP_FAILED) g_mmapTotalBytes += len;
    }
    return r;
}

int __wrap_munmap(void* addr, size_t len) {
    using namespace memreserve;
    {
        std::lock_guard<std::mutex> lock(mutex());
        if (Reserve* r = findContaining(addr)) {
            if (addr == r->base) {
                free(r->base);
                *r = Reserve();
            }
            // Partial unmap inside a capped reservation: no-op, the
            // backing stays until the whole reservation is freed.
            g_munmapTotalBytes += len;
            return 0;
        }
    }
    if (!__real_munmap) {
        errno = ENOSYS;
        return -1;
    }
    int rc = __real_munmap(addr, len);
    if (rc == 0) {
        std::lock_guard<std::mutex> lock(mutex());
        g_munmapTotalBytes += len;
    }
    return rc;
}

int __wrap_mprotect(void* addr, size_t len, int prot) {
    using namespace memreserve;
    {
        std::lock_guard<std::mutex> lock(mutex());
        ++g_mprotectCount;
        g_mprotectBytes += len;
        if (g_mprotectLogN < 64) {
            auto& e = g_mprotectLog[g_mprotectLogN++];
            e.addr = (uint32_t)(uintptr_t)addr; e.len = (uint32_t)len;
            e.prot = prot; e.reserve = -1;
            for (int i = 0; i < 16; ++i) {
                if (!g_reserves[i].base) continue;
                uintptr_t b = (uintptr_t)g_reserves[i].base;
                if ((uintptr_t)addr >= b &&
                    (uintptr_t)addr < b + g_reserves[i].requested)
                    e.reserve = i;
            }
        }
        Reserve* r = nullptr;
        // Prefer a reservation whose base the (page-aligned-down) commit
        // range starts just below and overlaps: that is the reservation
        // being committed, even if the aligned-down start happens to lie
        // in the tail of an adjacent backing.
        for (auto& cand : g_reserves) {
            if (!cand.base) continue;
            uintptr_t b = (uintptr_t)cand.base;
            if ((uintptr_t)addr < b && (uintptr_t)addr + len > b &&
                (uintptr_t)addr >= b - 65536) {
                r = &cand;
                break;
            }
        }
        if (!r) r = findContaining(addr);
        if (!r && (prot & PROT_WRITE)) {
            // Sequential commit starting exactly where the fully
            // committed backing ends: the pool needs more than the cap.
            for (auto& cand : g_reserves) {
                if (cand.base && cand.committed >= cand.cap &&
                    (uintptr_t)addr == (uintptr_t)cand.base + cand.cap) {
                    ++g_commitOverflow;
                    errno = ENOMEM;
                    return -1;
                }
            }
        }
        if (r) {
            // Clamp a page-aligned-down start below the base to 0.
            size_t begin = (uintptr_t)addr < (uintptr_t)r->base
                               ? 0
                               : (size_t)((uintptr_t)addr -
                                          (uintptr_t)r->base);
            size_t end = (size_t)((uintptr_t)addr + len -
                                  (uintptr_t)r->base);
            if (prot & PROT_WRITE) {
                if (end > r->cap) {
                    // Past the capped backing: fail cleanly (the pool
                    // sees a commit failure) instead of writing into
                    // unrelated heap. Raise the cap if this ever hits.
                    ++g_commitOverflow;
                    errno = ENOMEM;
                    return -1;
                }
                // Newly committed memory must read as zero; re-commits
                // of already-committed ranges preserve contents.
                if (end > r->committed) {
                    size_t zeroBegin =
                        begin > r->committed ? begin : r->committed;
                    memset((char*)r->base + zeroBegin, 0, end - zeroBegin);
                    r->committed = end;
                }
            }
            return 0;
        }
    }
    if (!__real_mprotect) {
        errno = ENOSYS;
        return -1;
    }
    return __real_mprotect(addr, len, prot);
}

// Set the per-reservation backing cap in bytes (0 disables capping).
// Call after Initialize, before opening stages. Returns the previous cap.
int usd_mem_set_reserve_cap(int bytes) {
    std::lock_guard<std::mutex> lock(memreserve::mutex());
    int prev = (int)memreserve::g_capBytes;
    memreserve::g_capBytes = bytes < 0 ? 0 : (size_t)bytes;
    return prev;
}
}  // extern "C"




// ------------------------------------------------- batch write export
// usd_batch_write(stage, in, inLen, out, outCap) -> bytes | -1
// Additive counterpart of usd_batch_read: apply many authoring
// operations in one boundary crossing, creating no handles.
//
// Request v1 (little-endian; str = u32 len + UTF-8 bytes;
// u32 string ids index the string table):
//   u8 version = 1, u8 flags (bit0 stopOnFirstError), u16 reserved,
//   u32 stringCount, stringCount x str, u32 opCount,
//   then opCount records, each u8 kind + payload:
//     1 DefinePrim:            u32 path, u32 typeName (may be "")
//     2 CreateAttribute:       u32 primPath, u32 name, u32 typeName,
//                              u8 custom, u8 variability (0/1)
//     3 SetAttribute:          u32 primPath, u32 name, f64 time
//                              (NaN = Default), tagged VtValue
//     4 CreateAndSetAttribute: u32 primPath, u32 name, u32 typeName,
//                              u8 custom, u8 variability, f64 time,
//                              tagged VtValue
//     5 SetActive:             u32 primPath, u8 active
//     6 RemovePrim:            u32 path
//     7 SetAttributeHandle:    i32 handle, f64 time, tagged VtValue
// Values use the existing tagged VtValue codec (decodeValue), so POD
// arrays take the memcpy decode path. Interning paths/names/types in
// the table lets the apply loop cache prim, Sdf type, and TfToken
// resolution per string id (authoring batches repeat them per attr).
//
// Semantics (mirrors UsdWriteBatch.cs; NOT atomic, no rollback):
//   Phase 1 parses and structurally validates the WHOLE request
//   (kinds, string-id bounds, variability range, value decode, exact
//   end-of-input). Any structural failure returns -1 with LastError
//   and applies nothing. Phase 2 applies ops in order; each op is
//   attempted (or until the first failure with stopOnFirstError) and
//   reported per item. Semantic failures (relative/missing prim path,
//   unknown Sdf type token, Set type mismatch, RemovePrim of a
//   missing prim, disposed attribute handle, ...) fail only that
//   item; USD Tf errors posted by the op are captured into the item
//   message and cleared, not leaked to stderr. CreateAndSetAttribute
//   whose set fails leaves the attribute created (message says so).
//   Prim resolution is cached per string id within the call
//   (populated by DefinePrim results and lookups), so the common
//   define->create->set chain does no repeated GetPrimAtPath.
//   RemovePrim invalidates cached prims in the removed subtree.
//   Caches die with the call; no handles are created
//   (LiveHandleCount is unchanged by a batch).
//   SdfChangeBlock is deliberately NOT used: its header forbids using
//   the Usd API while it is open, and this loop is all Usd API.
//
// Response v1, via finish()/pending protocol:
//   u8 version = 1, u8 reserved, u16 reserved,
//   u32 itemCount, u32 succeeded, u32 failed, u32 notAttempted,
//   per item: u8 kind, u8 status (0 success, 1 failed,
//   2 notAttempted), [status 1: str error]
namespace {
struct WriteOp {
    uint8_t kind = 0;
    uint32_t a = 0;         // path / primPath string id
    uint32_t b = 0;         // typeName / attr name string id
    uint32_t c = 0;         // attr typeName string id (create kinds)
    int32_t handle = 0;     // SetAttributeHandle
    bool flag = false;      // custom / active
    uint8_t variability = 0;
    double time = std::numeric_limits<double>::quiet_NaN();
    VtValue value;          // set kinds
};
}  // namespace

extern "C" int usd_batch_write(int stageHandle, const uint8_t* in,
                               int inLen, uint8_t* out, int outCap) {
    try {
        if (!in || inLen < 0) return fail("usd_batch_write: null request");
        Reader r{in, (size_t)inLen, 0};
        uint8_t version = r.u8();
        if (version != 1)
            return fail("usd_batch_write: unsupported version " +
                        std::to_string((int)version));
        uint8_t flags = r.u8();
        (void)r.pod<uint16_t>();  // reserved
        bool stopOnFirstError = (flags & 0x01) != 0;

        auto stagePtr = getHandle<UsdStageRefPtr>(stageHandle, "UsdStage");
        if (!stagePtr || !*stagePtr)
            return fail("usd_batch_write: bad/stale UsdStage handle");
        UsdStageRefPtr stage = *stagePtr;

        // Phase 1: parse + structural validation. Nothing applied yet.
        uint32_t stringCount = r.pod<uint32_t>();
        // Each table entry is at least a 4-byte length.
        if ((size_t)stringCount > (r.len - r.pos) / 4 + 1)
            return fail("usd_batch_write: stringCount exceeds request");
        std::vector<std::string> strings;
        strings.reserve(stringCount);
        for (uint32_t i = 0; i < stringCount; ++i)
            strings.push_back(r.str());

        uint32_t opCount = r.pod<uint32_t>();
        // Every op record is at least 6 bytes (kind + one u32 id +
        // 1 payload byte); reject impossible counts before reserving.
        if ((size_t)opCount > (r.len - r.pos) / 6 + 1)
            return fail("usd_batch_write: opCount exceeds request size");
        auto checkId = [&](uint32_t id, uint32_t opIndex) {
            if (id >= stringCount)
                throw std::runtime_error(
                    "usd_batch_write: string id out of range at op " +
                    std::to_string(opIndex));
            return id;
        };
        std::vector<WriteOp> ops;
        ops.reserve(opCount);
        for (uint32_t i = 0; i < opCount; ++i) {
            WriteOp op;
            op.kind = r.u8();
            switch (op.kind) {
                case 1:  // DefinePrim
                    op.a = checkId(r.pod<uint32_t>(), i);
                    op.b = checkId(r.pod<uint32_t>(), i);
                    break;
                case 2:  // CreateAttribute
                    op.a = checkId(r.pod<uint32_t>(), i);
                    op.b = checkId(r.pod<uint32_t>(), i);
                    op.c = checkId(r.pod<uint32_t>(), i);
                    op.flag = r.u8() != 0;
                    op.variability = r.u8();
                    break;
                case 3:  // SetAttribute
                    op.a = checkId(r.pod<uint32_t>(), i);
                    op.b = checkId(r.pod<uint32_t>(), i);
                    op.time = r.pod<double>();
                    if (!decodeValue(r, op.value))
                        return fail("usd_batch_write: op " +
                                    std::to_string(i) + " value: " +
                                    g_lastError);
                    break;
                case 4:  // CreateAndSetAttribute
                    op.a = checkId(r.pod<uint32_t>(), i);
                    op.b = checkId(r.pod<uint32_t>(), i);
                    op.c = checkId(r.pod<uint32_t>(), i);
                    op.flag = r.u8() != 0;
                    op.variability = r.u8();
                    op.time = r.pod<double>();
                    if (!decodeValue(r, op.value))
                        return fail("usd_batch_write: op " +
                                    std::to_string(i) + " value: " +
                                    g_lastError);
                    break;
                case 5:  // SetActive
                    op.a = checkId(r.pod<uint32_t>(), i);
                    op.flag = r.u8() != 0;
                    break;
                case 6:  // RemovePrim
                    op.a = checkId(r.pod<uint32_t>(), i);
                    break;
                case 7:  // SetAttributeHandle
                    op.handle = r.pod<int32_t>();
                    op.time = r.pod<double>();
                    if (!decodeValue(r, op.value))
                        return fail("usd_batch_write: op " +
                                    std::to_string(i) + " value: " +
                                    g_lastError);
                    break;
                default:
                    return fail("usd_batch_write: unknown op kind " +
                                std::to_string((int)op.kind) + " at op " +
                                std::to_string(i));
            }
            if (op.variability > 1)
                return fail("usd_batch_write: bad variability at op " +
                            std::to_string(i));
            ops.push_back(std::move(op));
        }
        if (r.pos != r.len)
            return fail("usd_batch_write: trailing bytes after ops");

        // Phase 2: apply in order, per-item status. Resolution caches
        // are indexed by string id and live only for this call.
        struct ItemResult {
            uint8_t kind;
            uint8_t status;  // 0 success, 1 failed, 2 notAttempted
            std::string error;
        };
        std::vector<ItemResult> results;
        results.reserve(ops.size());
        std::vector<UsdPrim> primById(stringCount);
        std::vector<char> primMissing(stringCount, 0);
        std::vector<TfToken> tokenById(stringCount);
        std::vector<char> tokenKnown(stringCount, 0);
        std::vector<SdfValueTypeName> typeById(stringCount);
        std::vector<char> typeKnown(stringCount, 0);

        auto tokenOf = [&](uint32_t id) -> const TfToken& {
            if (!tokenKnown[id]) {
                tokenById[id] = TfToken(strings[id]);
                tokenKnown[id] = 1;
            }
            return tokenById[id];
        };
        auto lookupPrim = [&](uint32_t id, UsdPrim& prim,
                              std::string& err) -> bool {
            if (primById[id].IsValid()) {
                prim = primById[id];
                return true;
            }
            const std::string& pathStr = strings[id];
            if (primMissing[id]) {
                err = "no prim at path: " + pathStr;
                return false;
            }
            SdfPath path(pathStr);
            if (!path.IsAbsolutePath()) {
                err = "prim path is not absolute: " + pathStr;
                return false;
            }
            prim = stage->GetPrimAtPath(path);
            if (!prim.IsValid()) {
                primMissing[id] = 1;
                err = "no prim at path: " + pathStr;
                return false;
            }
            primById[id] = prim;
            return true;
        };
        auto createAttr = [&](const WriteOp& op, UsdAttribute& attr,
                              std::string& err) -> bool {
            UsdPrim prim;
            if (!lookupPrim(op.a, prim, err)) return false;
            if (!typeKnown[op.c]) {
                typeById[op.c] =
                    SdfSchema::GetInstance().FindType(tokenOf(op.c));
                typeKnown[op.c] = 1;
            }
            if (!typeById[op.c]) {
                err = "unknown Sdf value type: " + strings[op.c];
                return false;
            }
            attr = prim.CreateAttribute(
                tokenOf(op.b), typeById[op.c], op.flag,
                (SdfVariability)op.variability);
            if (!attr.IsValid()) {
                err = "CreateAttribute failed for '" + strings[op.b] +
                      "' (" + strings[op.c] + ") on prim " +
                      strings[op.a];
                return false;
            }
            return true;
        };
        auto setAttr = [&](UsdAttribute& attr, const WriteOp& op,
                           const std::string& where,
                           std::string& err) -> bool {
            UsdTimeCode tc = std::isnan(op.time)
                                 ? UsdTimeCode::Default()
                                 : UsdTimeCode(op.time);
            if (attr.Set(op.value, tc)) return true;
            err = "Set failed for " + where + ": declared type " +
                  attr.GetTypeName().GetAsToken().GetString() +
                  ", value type " +
                  (op.value.IsEmpty()
                       ? std::string("(empty)")
                       : op.value.GetTypeName());
            return false;
        };

        uint32_t succeeded = 0, failed = 0, notAttempted = 0;
        bool stopped = false;
        // One error mark for the whole batch; collected and cleared
        // after every op so messages stay per-item.
        TfErrorMark mark;
        for (const WriteOp& op : ops) {
            if (stopped) {
                results.push_back({op.kind, 2, std::string()});
                notAttempted++;
                continue;
            }
            std::string err;
            bool ok = false;
            try {
                switch (op.kind) {
                    case 1: {  // DefinePrim
                        const std::string& pathStr = strings[op.a];
                        SdfPath path(pathStr);
                        if (!path.IsAbsolutePath()) {
                            err = "prim path is not absolute: " + pathStr;
                            break;
                        }
                        UsdPrim prim = strings[op.b].empty()
                            ? stage->DefinePrim(path)
                            : stage->DefinePrim(path, tokenOf(op.b));
                        if (!prim.IsValid()) {
                            err = "DefinePrim failed: " + pathStr;
                            break;
                        }
                        primById[op.a] = prim;
                        primMissing[op.a] = 0;
                        ok = true;
                        break;
                    }
                    case 2: {  // CreateAttribute
                        UsdAttribute attr;
                        ok = createAttr(op, attr, err);
                        break;
                    }
                    case 3: {  // SetAttribute
                        UsdPrim prim;
                        if (!lookupPrim(op.a, prim, err)) break;
                        UsdAttribute attr =
                            prim.GetAttribute(tokenOf(op.b));
                        if (!attr.IsValid()) {
                            err = "no attribute '" + strings[op.b] +
                                  "' on prim " + strings[op.a];
                            break;
                        }
                        ok = setAttr(attr, op,
                                     "attribute '" + strings[op.b] +
                                         "' on prim " + strings[op.a],
                                     err);
                        break;
                    }
                    case 4: {  // CreateAndSetAttribute
                        UsdAttribute attr;
                        if (!createAttr(op, attr, err)) break;
                        ok = setAttr(attr, op,
                                     "attribute '" + strings[op.b] +
                                         "' on prim " + strings[op.a],
                                     err);
                        if (!ok)
                            err += " (attribute was created; no value "
                                   "authored by this item)";
                        break;
                    }
                    case 5: {  // SetActive
                        UsdPrim prim;
                        if (!lookupPrim(op.a, prim, err)) break;
                        ok = prim.SetActive(op.flag);
                        if (!ok)
                            err = "SetActive failed: " + strings[op.a];
                        break;
                    }
                    case 6: {  // RemovePrim
                        const std::string& pathStr = strings[op.a];
                        SdfPath path(pathStr);
                        if (!path.IsAbsolutePath()) {
                            err = "prim path is not absolute: " + pathStr;
                            break;
                        }
                        ok = stage->RemovePrim(path);
                        if (!ok) {
                            err = "RemovePrim failed (no authored prim "
                                  "spec?): " +
                                  pathStr;
                            break;
                        }
                        // Invalidate cached prims in the removed
                        // subtree (table scan; removes are rare).
                        for (uint32_t id = 0; id < stringCount; ++id) {
                            if (!primById[id].IsValid() &&
                                !primMissing[id])
                                continue;
                            const std::string& k = strings[id];
                            if (k == pathStr ||
                                (k.size() > pathStr.size() &&
                                 k.compare(0, pathStr.size(), pathStr) ==
                                     0 &&
                                 k[pathStr.size()] == '/')) {
                                primById[id] = UsdPrim();
                                primMissing[id] = 0;
                            }
                        }
                        break;
                    }
                    case 7: {  // SetAttributeHandle
                        auto p = getHandle<UsdAttribute>(op.handle,
                                                         "UsdAttribute");
                        if (!p) {
                            err = "bad/stale UsdAttribute handle " +
                                  std::to_string(op.handle) +
                                  " (disposed before Execute?)";
                            break;
                        }
                        if (!p->IsValid()) {
                            err = "invalid UsdAttribute handle";
                            break;
                        }
                        UsdAttribute attr = *p;
                        ok = setAttr(attr, op,
                                     "attribute handle " +
                                         std::to_string(op.handle),
                                     err);
                        break;
                    }
                }
            } catch (const std::exception& e) {
                ok = false;
                if (err.empty()) err = e.what();
            } catch (...) {
                ok = false;
                if (err.empty()) err = "unknown C++ exception";
            }
            std::string tf;
            for (auto it = mark.GetBegin(); it != mark.GetEnd(); ++it) {
                if (!tf.empty()) tf += "; ";
                tf += it->GetCommentary();
            }
            mark.Clear();
            if (!ok && !tf.empty())
                err = err.empty() ? tf : err + " [" + tf + "]";
            results.push_back(
                {op.kind, (uint8_t)(ok ? 0 : 1),
                 ok ? std::string() : err});
            if (ok) {
                succeeded++;
            } else {
                failed++;
                if (stopOnFirstError) stopped = true;
            }
        }

        Writer w;
        w.reserve(20 + results.size() * 2 + failed * 64);
        w.u8(1);
        w.u8(0);
        w.pod<uint16_t>(0);
        w.pod<uint32_t>((uint32_t)results.size());
        w.pod<uint32_t>(succeeded);
        w.pod<uint32_t>(failed);
        w.pod<uint32_t>(notAttempted);
        for (const ItemResult& rec : results) {
            w.u8(rec.kind);
            w.u8(rec.status);
            if (rec.status == 1) w.str(rec.error);
        }
        return finish(w, out, outCap);
    } catch (const std::exception& e) {
        return fail(std::string("usd_batch_write: ") + e.what());
    } catch (...) {
        return fail("usd_batch_write: unknown C++ exception");
    }
}

