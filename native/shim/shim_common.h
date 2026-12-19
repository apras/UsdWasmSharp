// shim_common.h - Stage 2 full-API shim: shared runtime for generated exports.
//
// Protocol (one signature for every generated export):
//   int usdgen_<Class>_<Method>_<n>(int selfHandle, const uint8_t* in,
//                                   int inLen, uint8_t* out, int outCap)
//   - in:  sequence of tagged wire values (the arguments, in order;
//          out/inout parameters are not in `in`, except inout which is)
//   - out: tagged wire value for the return value (None for void),
//          followed by tagged values for out/inout parameters in order
//   - returns: bytes needed in out. If > outCap, the result is kept in a
//     pending slot and the host retrieves it via usd_fetch_pending()
//     (the method is NOT re-executed). Negative = error, see usd_last_error.
//   - every generated export wraps its body in try/catch: C++ exceptions
//     become error returns, never WASM exceptions across the boundary.
//
// Handle table and VtValue codec extend the Stage 1 design
// (usd-wasm-typed): monotonic ids, never reused, kind-tagged entries.
#pragma once
#include <cmath>
#include <cstdint>
#include <cstdlib>
#include <limits>
#include <cstring>
#include <map>
#include <memory>
#include <optional>
#include <set>
#include <stdexcept>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

#include "pxr/base/gf/bbox3d.h"
#include "pxr/base/gf/half.h"
#include "pxr/base/gf/interval.h"
#include "pxr/base/gf/matrix2d.h"
#include "pxr/base/gf/matrix2f.h"
#include "pxr/base/gf/matrix3d.h"
#include "pxr/base/gf/matrix3f.h"
#include "pxr/base/gf/matrix4d.h"
#include "pxr/base/gf/matrix4f.h"
#include "pxr/base/gf/quatd.h"
#include "pxr/base/gf/quatf.h"
#include "pxr/base/gf/quath.h"
#include "pxr/base/gf/range1d.h"
#include "pxr/base/gf/range1f.h"
#include "pxr/base/gf/range2d.h"
#include "pxr/base/gf/range2f.h"
#include "pxr/base/gf/range3d.h"
#include "pxr/base/gf/range3f.h"
#include "pxr/base/gf/ray.h"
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
#include "pxr/base/vt/dictionary.h"
#include "pxr/base/vt/value.h"
#include "pxr/usd/sdf/assetPath.h"
#include "pxr/usd/sdf/path.h"
#include "pxr/usd/usd/timeCode.h"

PXR_NAMESPACE_USING_DIRECTIVE

// ------------------------------------------------------------------ tags
enum Tag : uint8_t {
    TNone = 0, TBool = 1, TInt32 = 2, TInt64 = 3, TUInt32 = 4,
    TFloat = 5, TDouble = 6, TString = 7, TToken = 8,
    TVec2f = 9, TVec3f = 10, TVec4f = 11,
    TVec2d = 12, TVec3d = 13, TVec4d = 14,
    TMatrix4d = 15, TArray = 16, TUnknown = 17, TAssetPath = 18,
    THandle = 19, TDict = 20, TPair = 21, TValueArray = 22, TUInt64 = 23,
    TVec2i = 24, TVec3i = 25, TVec4i = 26,
    TVec2h = 27, TVec3h = 28, TVec4h = 29,
    TMatrix2d = 30, TMatrix3d = 31, TMatrix2f = 32, TMatrix3f = 33,
    TMatrix4f = 34, TQuatf = 35, TQuatd = 36, TQuath = 37,
    TRange1f = 38, TRange1d = 39, TRange2f = 40, TRange2d = 41,
    TRange3f = 42, TRange3d = 43, TRay = 44, TTimeCode = 45, TPath = 46,
    TBBox3d = 47, TInterval = 48, TPurposeInfo = 49,
};

// ---------------------------------------------------------------- errors
extern std::string g_lastError;
inline int fail(const std::string& msg) { g_lastError = msg; return -1; }

// ------------------------------------------------------------ handle table
struct Entry {
    // Generated C# class name. Always a string literal with static storage
    // duration (generated exports and hand-written exports pass literals
    // only), so storing the pointer is safe and avoids a std::string
    // copy/compare per handle operation. Callers must never pass a
    // pointer to a temporary/dynamic string here.
    const char* kind;
    std::shared_ptr<void> ptr;      // shared_ptr<StorageType>
};
extern std::unordered_map<int, Entry> g_table;
extern int g_nextHandle;            // 0 = invalid; ids never reused
// Owning byte buffer with geometric growth and no value-initialization
// on append (std::vector::resize zero-filled every appended range, so
// Writer::raw paid a memset plus the memcpy for large array payloads,
// and exact-size reserve() in the POD array path reallocated+copied the
// whole accumulated response for every large array). Move-only.
struct ByteBuffer {
    uint8_t* data_ = nullptr;
    size_t size_ = 0;
    size_t cap_ = 0;
    ByteBuffer() = default;
    ~ByteBuffer() { free(data_); }
    ByteBuffer(const ByteBuffer&) = delete;
    ByteBuffer& operator=(const ByteBuffer&) = delete;
    ByteBuffer(ByteBuffer&& o) noexcept
        : data_(o.data_), size_(o.size_), cap_(o.cap_) {
        o.data_ = nullptr; o.size_ = 0; o.cap_ = 0;
    }
    ByteBuffer& operator=(ByteBuffer&& o) noexcept {
        if (this != &o) {
            free(data_);
            data_ = o.data_; size_ = o.size_; cap_ = o.cap_;
            o.data_ = nullptr; o.size_ = 0; o.cap_ = 0;
        }
        return *this;
    }
    uint8_t* data() { return data_; }
    const uint8_t* data() const { return data_; }
    size_t size() const { return size_; }
    size_t capacity() const { return cap_; }
    bool empty() const { return size_ == 0; }
    void clear() { size_ = 0; }
    void release() { free(data_); data_ = nullptr; size_ = 0; cap_ = 0; }
    // Ensure capacity for at least `total` bytes in total. Growth is
    // geometric (at least doubling) so repeated exact-size reserves
    // from array encodes do not reallocate per array.
    void reserve(size_t total) {
        if (total <= cap_) return;
        size_t grown = cap_ ? cap_ * 2 : 256;
        if (grown < total) grown = total;
        uint8_t* nd = (uint8_t*)realloc(data_, grown);
        if (!nd) throw std::bad_alloc();
        data_ = nd; cap_ = grown;
    }
    void append(const void* p, size_t n) {
        if (n == 0) return;
        reserve(size_ + n);
        memcpy(data_ + size_, p, n);
        size_ += n;
    }
    void push(uint8_t v) {
        if (size_ == cap_) reserve(size_ + 1);
        data_[size_++] = v;
    }
};
extern ByteBuffer g_pending;

template <typename T>
int addHandle(const char* kind, std::shared_ptr<T> p) {
    int h = g_nextHandle++;
    g_table[h] = Entry{kind, std::static_pointer_cast<void>(p)};
    return h;
}
template <typename T>
std::shared_ptr<T> getHandle(int h, const char* kind) {
    auto it = g_table.find(h);
    if (it == g_table.end()) return nullptr;
    const char* k = it->second.kind;
    // Same literal (the common case within one translation unit, and
    // across TUs when the linker merges identical literals) hits the
    // pointer check; strcmp keeps cross-TU duplicates correct.
    if (k != kind && strcmp(k, kind) != 0) return nullptr;
    return std::static_pointer_cast<T>(it->second.ptr);
}

// ------------------------------------------------------------- wire writer
// Writer borrows a retained buffer (recycled on destruction, capped) so
// repeated large responses do not malloc/free tens of MB per call. The
// shim is single-threaded from the host's perspective (host gate); a
// thread_local retained buffer also keeps any future threading safe.
// finish() either copies to the host scratch (small results; buffer is
// then recycled) or moves the buffer into g_pending (large results;
// host decodes it in place via usd_pending_ptr, zero copy).
struct Writer {
    ByteBuffer b;
    Writer() {
        ByteBuffer& retained = retainedBuffer();
        if (retained.capacity() > 0) {
            b = std::move(retained);
            b.clear();
        }
    }
    ~Writer() {
        ByteBuffer& retained = retainedBuffer();
        // Recycle up to 64 MiB; larger one-off buffers are freed so a
        // single giant export does not pin linear-memory heap forever.
        if (b.capacity() > 0 && b.capacity() <= 64u * 1024u * 1024u
            && retained.capacity() < b.capacity()) {
            b.clear();
            retained = std::move(b);
        }
    }
    Writer(const Writer&) = delete;
    Writer& operator=(const Writer&) = delete;
    static ByteBuffer& retainedBuffer() {
        static thread_local ByteBuffer retained;
        return retained;
    }
    size_t size() const { return b.size(); }
    size_t capacity() const { return b.capacity(); }
    uint8_t* data() { return b.data(); }
    void u8(uint8_t v) { b.push(v); }
    // Ensure capacity for at least `total` bytes in total (geometric).
    void reserve(size_t total) { b.reserve(total); }
    void raw(const void* p, size_t n) { b.append(p, n); }
    template <typename T> void pod(T v) { b.append(&v, sizeof(T)); }
    void str(const char* s, size_t n) {
        pod<uint32_t>((uint32_t)n);
        raw(s, n);
    }
    void str(const std::string& s) { str(s.data(), s.size()); }
    // Patch a previously written u32 (batch v2 header/record fields).
    void patchU32(size_t offset, uint32_t v) {
        memcpy(b.data() + offset, &v, sizeof(v));
    }
    void patchU8(size_t offset, uint8_t v) { b.data()[offset] = v; }
};

struct Reader {
    const uint8_t* p;
    size_t len;
    size_t pos = 0;
    uint8_t u8() {
        if (pos + 1 > len) throw std::runtime_error("wire: truncated");
        return p[pos++];
    }
    uint8_t peek() {
        if (pos + 1 > len) throw std::runtime_error("wire: truncated");
        return p[pos];
    }
    template <typename T> T pod() {
        if (pos + sizeof(T) > len) throw std::runtime_error("wire: truncated");
        T v; memcpy(&v, p + pos, sizeof(T)); pos += sizeof(T); return v;
    }
    std::string str() {
        uint32_t n = pod<uint32_t>();
        if (pos + n > len) throw std::runtime_error("wire: truncated string");
        std::string s((const char*)p + pos, n); pos += n; return s;
    }
    int handle() {  // expects THandle tag
        uint8_t t = u8();
        if (t == TNone) return 0;
        if (t != THandle) throw std::runtime_error("wire: expected handle");
        return pod<int32_t>();
    }
};

// Finish an export: copy result to out, or park it in the pending slot.
// Note: when the result goes to the pending slot the Writer's buffer is
// moved (w.b is left empty); callers must not use w after finish().
// Every generated export returns finish(...) directly, so this is safe.
inline int finish(Writer& w, uint8_t* out, int cap) {
    int n = (int)w.size();
    if (n <= cap && out) {
        if (n) memcpy(out, w.data(), (size_t)n);
    } else {
        g_pending = std::move(w.b);
    }
    return n;
}

// ------------------------------------------------------- encode (C++ -> wire)
// Primary template is intentionally undefined; overloads/specializations
// below plus generated per-class overloads cover the marshalable types.
template <typename T> void encodeAs(Writer& w, const T& v);

inline void encodeAs(Writer& w, bool v) { w.u8(TBool); w.u8(v ? 1 : 0); }
inline void encodeAs(Writer& w, int8_t v) { w.u8(TInt32); w.pod<int32_t>(v); }
inline void encodeAs(Writer& w, uint8_t v) { w.u8(TUInt32); w.pod<uint32_t>(v); }
inline void encodeAs(Writer& w, int16_t v) { w.u8(TInt32); w.pod<int32_t>(v); }
inline void encodeAs(Writer& w, uint16_t v) { w.u8(TUInt32); w.pod<uint32_t>(v); }
inline void encodeAs(Writer& w, int32_t v) { w.u8(TInt32); w.pod(v); }
inline void encodeAs(Writer& w, uint32_t v) { w.u8(TUInt32); w.pod(v); }
inline void encodeAs(Writer& w, int64_t v) { w.u8(TInt64); w.pod(v); }
inline void encodeAs(Writer& w, uint64_t v) { w.u8(TUInt64); w.pod(v); }
inline void encodeAs(Writer& w, char v) { w.u8(TInt32); w.pod<int32_t>(v); }
inline void encodeAs(Writer& w, long v) { w.u8(TInt64); w.pod<int64_t>(v); }
inline void encodeAs(Writer& w, unsigned long v) { w.u8(TUInt64); w.pod<uint64_t>(v); }
inline void encodeAs(Writer& w, float v) { w.u8(TFloat); w.pod(v); }
inline void encodeAs(Writer& w, double v) { w.u8(TDouble); w.pod(v); }
inline void encodeAs(Writer& w, const std::string& v) { w.u8(TString); w.str(v); }
inline void encodeAs(Writer& w, const char* v) {
    if (!v) { w.u8(TNone); return; }
    w.u8(TString); w.str(v);
}
inline void encodeAs(Writer& w, const TfToken& v) { w.u8(TToken); w.str(v.GetString()); }
inline void encodeAs(Writer& w, const SdfPath& v) { w.u8(TPath); w.str(v.GetString()); }
inline void encodeAs(Writer& w, const SdfAssetPath& v) { w.u8(TAssetPath); w.str(v.GetAssetPath()); }
inline void encodeAs(Writer& w, const UsdTimeCode& v) {
    w.u8(TTimeCode);
    w.pod<double>(v.IsDefault() ? std::numeric_limits<double>::quiet_NaN()
                                : v.GetValue());
}
inline void encodeAs(Writer& w, const GfHalf& v) { w.u8(TFloat); w.pod<float>((float)v); }

// Gf value types: fixed-layout payloads.
#define ENC_VEC(Type, tag, N, Elem)                                            \
    inline void encodeAs(Writer& w, const Type& v) {                           \
        w.u8(tag); for (int i = 0; i < N; ++i) w.pod<Elem>((Elem)v[i]);       \
    }
ENC_VEC(GfVec2f, TVec2f, 2, float)  ENC_VEC(GfVec3f, TVec3f, 3, float)
ENC_VEC(GfVec4f, TVec4f, 4, float)  ENC_VEC(GfVec2d, TVec2d, 2, double)
ENC_VEC(GfVec3d, TVec3d, 3, double) ENC_VEC(GfVec4d, TVec4d, 4, double)
ENC_VEC(GfVec2i, TVec2i, 2, int32_t) ENC_VEC(GfVec3i, TVec3i, 3, int32_t)
ENC_VEC(GfVec4i, TVec4i, 4, int32_t)
ENC_VEC(GfVec2h, TVec2h, 2, float)  ENC_VEC(GfVec3h, TVec3h, 3, float)
ENC_VEC(GfVec4h, TVec4h, 4, float)
#define ENC_MAT(Type, tag, N, Elem)                                            \
    inline void encodeAs(Writer& w, const Type& v) {                           \
        w.u8(tag);                                                             \
        for (int i = 0; i < N; ++i)                                            \
            for (int j = 0; j < N; ++j) w.pod<Elem>((Elem)v[i][j]);           \
    }
ENC_MAT(GfMatrix2d, TMatrix2d, 2, double) ENC_MAT(GfMatrix3d, TMatrix3d, 3, double)
ENC_MAT(GfMatrix4d, TMatrix4d, 4, double) ENC_MAT(GfMatrix2f, TMatrix2f, 2, float)
ENC_MAT(GfMatrix3f, TMatrix3f, 3, float)  ENC_MAT(GfMatrix4f, TMatrix4f, 4, float)
#define ENC_QUAT(Type, tag, Elem)                                              \
    inline void encodeAs(Writer& w, const Type& v) {                           \
        w.u8(tag); w.pod<Elem>((Elem)v.GetReal());                             \
        auto im = v.GetImaginary();                                            \
        for (int i = 0; i < 3; ++i) w.pod<Elem>((Elem)im[i]);                 \
    }
ENC_QUAT(GfQuatf, TQuatf, float) ENC_QUAT(GfQuatd, TQuatd, double)
ENC_QUAT(GfQuath, TQuath, float)
#define ENC_RANGE(Type, tag, VecType)                                          \
    inline void encodeAs(Writer& w, const Type& v) {                           \
        w.u8(tag);                                                             \
        VecType mn = v.GetMin(), mx = v.GetMax();                              \
        for (int i = 0; i < (int)VecType::dimension; ++i)                      \
            w.pod<decltype(mn[0])>(mn[i]);                                     \
        for (int i = 0; i < (int)VecType::dimension; ++i)                      \
            w.pod<decltype(mx[0])>(mx[i]);                                     \
    }
inline void encodeAs(Writer& w, const GfRange1f& v) {
    w.u8(TRange1f); w.pod<float>(v.GetMin()); w.pod<float>(v.GetMax());
}
inline void encodeAs(Writer& w, const GfRange1d& v) {
    w.u8(TRange1d); w.pod<double>(v.GetMin()); w.pod<double>(v.GetMax());
}
ENC_RANGE(GfRange2f, TRange2f, GfVec2f) ENC_RANGE(GfRange2d, TRange2d, GfVec2d)
ENC_RANGE(GfRange3f, TRange3f, GfVec3f) ENC_RANGE(GfRange3d, TRange3d, GfVec3d)
inline void encodeAs(Writer& w, const GfRay& v) {
    w.u8(TRay);
    GfVec3d o = v.GetStartPoint(), d = v.GetDirection();
    for (int i = 0; i < 3; ++i) w.pod<double>(o[i]);
    for (int i = 0; i < 3; ++i) w.pod<double>(d[i]);
}

inline void encodeAs(Writer& w, const GfBBox3d& v) {
    w.u8(TBBox3d);
    GfRange3d r = v.GetRange();
    GfVec3d mn = r.GetMin(), mx = r.GetMax();
    for (int i = 0; i < 3; ++i) w.pod<double>(mn[i]);
    for (int i = 0; i < 3; ++i) w.pod<double>(mx[i]);
    GfMatrix4d m = v.GetMatrix();
    for (int i = 0; i < 4; ++i)
        for (int j = 0; j < 4; ++j) w.pod<double>(m[i][j]);
}
inline void encodeAs(Writer& w, const GfInterval& v) {
    w.u8(TInterval);
    w.pod<double>(v.GetMin()); w.pod<double>(v.GetMax());
    w.u8(v.IsMinClosed() ? 1 : 0); w.u8(v.IsMaxClosed() ? 1 : 0);
}

// VtValue / VtDictionary (defined in shim_runtime.cpp)
void encodeValue(Writer& w, const VtValue& v);
inline void encodeAs(Writer& w, const VtValue& v) { encodeValue(w, v); }
inline void encodeAs(Writer& w, const VtDictionary& d) {
    w.u8(TDict);
    w.pod<uint32_t>((uint32_t)d.size());
    for (const auto& kv : d) { w.str(kv.first); encodeValue(w, kv.second); }
}

// Containers. Element encoding recurses through encodeAs overloads
// (including generated per-class handle overloads).
template <typename T, typename A>
void encodeAs(Writer& w, const std::vector<T, A>& v) {
    w.u8(TValueArray);
    w.pod<uint32_t>((uint32_t)v.size());
    for (const auto& e : v) encodeAs(w, e);
}
template <typename T>
void encodeAs(Writer& w, const VtArray<T>& v) {
    w.u8(TValueArray);
    w.pod<uint32_t>((uint32_t)v.size());
    for (size_t i = 0; i < v.size(); ++i) encodeAs(w, v[i]);
}
template <typename K, typename V, typename C, typename A>
void encodeAs(Writer& w, const std::map<K, V, C, A>& m) {
    w.u8(TDict);
    w.pod<uint32_t>((uint32_t)m.size());
    for (const auto& kv : m) { encodeAs(w, kv.first); encodeAs(w, kv.second); }
}
template <typename K, typename V, typename H, typename E, typename A>
void encodeAs(Writer& w, const std::unordered_map<K, V, H, E, A>& m) {
    w.u8(TDict);
    w.pod<uint32_t>((uint32_t)m.size());
    for (const auto& kv : m) { encodeAs(w, kv.first); encodeAs(w, kv.second); }
}
template <typename A, typename B>
void encodeAs(Writer& w, const std::pair<A, B>& p) {
    w.u8(TPair);
    encodeAs(w, p.first);
    encodeAs(w, p.second);
}
template <typename T>
void encodeAs(Writer& w, const std::optional<T>& v) {
    if (!v) { w.u8(TNone); return; }
    encodeAs(w, *v);
}
template <typename T, typename C, typename A>
void encodeAs(Writer& w, const std::set<T, C, A>& s) {
    w.u8(TValueArray);
    w.pod<uint32_t>((uint32_t)s.size());
    for (const auto& e : s) encodeAs(w, e);
}
template <typename T, typename H, typename E, typename A>
void encodeAs(Writer& w, const std::unordered_set<T, H, E, A>& s) {
    w.u8(TValueArray);
    w.pod<uint32_t>((uint32_t)s.size());
    for (const auto& e : s) encodeAs(w, e);
}

// Handle encoding helper used by generated per-class overloads.
// StorageType is the canonical stored type (value class, RefPtr or Handle).
template <typename Storage, bool Nullable = false>
void encodeHandle(Writer& w, Storage&& obj, const char* kind) {
    w.u8(THandle);
    // Null RefPtr/Handle encodes as handle 0; value types always get a handle.
    if constexpr (Nullable) {
        if (!obj) { w.pod<int32_t>(0); return; }
    }
    int h = addHandle<Storage>(kind,
        std::make_shared<Storage>(std::forward<Storage>(obj)));
    w.pod<int32_t>(h);
}

template <typename Storage>
void encodeHandleShared(Writer& w, std::shared_ptr<Storage> p,
                        const char* kind) {
    w.u8(THandle);
    int h = addHandle<Storage>(kind, std::move(p));
    w.pod<int32_t>(h);
}

// ------------------------------------------------------- decode (wire -> C++)
template <typename T> T decodeAs(Reader& r);

inline double readNumeric(Reader& r) {  // flexible numeric tag acceptance
    uint8_t t = r.u8();
    switch (t) {
        case TBool: return r.u8() ? 1 : 0;
        case TInt32: return r.pod<int32_t>();
        case TInt64: return (double)r.pod<int64_t>();
        case TUInt32: return r.pod<uint32_t>();
        case TUInt64: return (double)r.pod<uint64_t>();
        case TFloat: return r.pod<float>();
        case TDouble: return r.pod<double>();
        case TTimeCode: return r.pod<double>();
        default: throw std::runtime_error("wire: expected numeric tag");
    }
}
#define DEC_NUM(Type)                                                          \
    template <> inline Type decodeAs<Type>(Reader& r) {                        \
        return (Type)readNumeric(r);                                           \
    }
DEC_NUM(bool) DEC_NUM(int8_t) DEC_NUM(uint8_t) DEC_NUM(int16_t)
DEC_NUM(uint16_t) DEC_NUM(int32_t) DEC_NUM(uint32_t) DEC_NUM(int64_t)
DEC_NUM(uint64_t) DEC_NUM(float) DEC_NUM(double) DEC_NUM(char) DEC_NUM(long)
DEC_NUM(unsigned long)
template <> inline GfHalf decodeAs<GfHalf>(Reader& r) {
    return GfHalf((float)readNumeric(r));
}
inline std::string readStringLike(Reader& r) {
    uint8_t t = r.u8();
    if (t == TNone) return {};
    if (t == TString || t == TToken || t == TPath || t == TAssetPath)
        return r.str();
    throw std::runtime_error("wire: expected string tag");
}
template <> inline std::string decodeAs<std::string>(Reader& r) {
    return readStringLike(r);
}
template <> inline TfToken decodeAs<TfToken>(Reader& r) {
    return TfToken(readStringLike(r));
}
template <> inline SdfPath decodeAs<SdfPath>(Reader& r) {
    std::string s = readStringLike(r);
    return s.empty() ? SdfPath() : SdfPath(s);
}
template <> inline SdfAssetPath decodeAs<SdfAssetPath>(Reader& r) {
    return SdfAssetPath(readStringLike(r));
}
template <> inline UsdTimeCode decodeAs<UsdTimeCode>(Reader& r) {
    double d = readNumeric(r);
    return std::isnan(d) ? UsdTimeCode::Default() : UsdTimeCode(d);
}
#define DEC_VEC(Type, tag, N, Elem)                                            \
    template <> inline Type decodeAs<Type>(Reader& r) {                        \
        if (r.u8() != tag) throw std::runtime_error("wire: vec tag");          \
        Elem a[N]; for (int i = 0; i < N; ++i) a[i] = r.pod<Elem>();          \
        return Type(a);                                                        \
    }
DEC_VEC(GfVec2f, TVec2f, 2, float)  DEC_VEC(GfVec3f, TVec3f, 3, float)
DEC_VEC(GfVec4f, TVec4f, 4, float)  DEC_VEC(GfVec2d, TVec2d, 2, double)
DEC_VEC(GfVec3d, TVec3d, 3, double) DEC_VEC(GfVec4d, TVec4d, 4, double)
DEC_VEC(GfVec2i, TVec2i, 2, int32_t) DEC_VEC(GfVec3i, TVec3i, 3, int32_t)
DEC_VEC(GfVec4i, TVec4i, 4, int32_t)
template <> inline GfVec2h decodeAs<GfVec2h>(Reader& r) {
    if (r.u8() != TVec2h) throw std::runtime_error("wire: vec tag");
    float a = r.pod<float>(), b = r.pod<float>();
    return GfVec2h(GfHalf(a), GfHalf(b));
}
template <> inline GfVec3h decodeAs<GfVec3h>(Reader& r) {
    if (r.u8() != TVec3h) throw std::runtime_error("wire: vec tag");
    float a = r.pod<float>(), b = r.pod<float>(), c = r.pod<float>();
    return GfVec3h(GfHalf(a), GfHalf(b), GfHalf(c));
}
template <> inline GfVec4h decodeAs<GfVec4h>(Reader& r) {
    if (r.u8() != TVec4h) throw std::runtime_error("wire: vec tag");
    float a = r.pod<float>(), b = r.pod<float>(), c = r.pod<float>(), d = r.pod<float>();
    return GfVec4h(GfHalf(a), GfHalf(b), GfHalf(c), GfHalf(d));
}
#define DEC_MAT(Type, tag, N, Elem)                                            \
    template <> inline Type decodeAs<Type>(Reader& r) {                        \
        if (r.u8() != tag) throw std::runtime_error("wire: matrix tag");       \
        Type m;                                                                \
        for (int i = 0; i < N; ++i)                                            \
            for (int j = 0; j < N; ++j) m[i][j] = r.pod<Elem>();              \
        return m;                                                              \
    }
DEC_MAT(GfMatrix2d, TMatrix2d, 2, double) DEC_MAT(GfMatrix3d, TMatrix3d, 3, double)
DEC_MAT(GfMatrix4d, TMatrix4d, 4, double) DEC_MAT(GfMatrix2f, TMatrix2f, 2, float)
DEC_MAT(GfMatrix3f, TMatrix3f, 3, float)  DEC_MAT(GfMatrix4f, TMatrix4f, 4, float)
#define DEC_QUAT(Type, tag, Elem, VecType)                                     \
    template <> inline Type decodeAs<Type>(Reader& r) {                        \
        if (r.u8() != tag) throw std::runtime_error("wire: quat tag");         \
        Elem re = r.pod<Elem>();                                               \
        Elem x = r.pod<Elem>(), y = r.pod<Elem>(), z = r.pod<Elem>();          \
        return Type(re, VecType(x, y, z));                                     \
    }
DEC_QUAT(GfQuatf, TQuatf, float, GfVec3f)
DEC_QUAT(GfQuatd, TQuatd, double, GfVec3d)
template <> inline GfQuath decodeAs<GfQuath>(Reader& r) {
    if (r.u8() != TQuath) throw std::runtime_error("wire: quat tag");
    float re = r.pod<float>(), x = r.pod<float>(), y = r.pod<float>(), z = r.pod<float>();
    return GfQuath(GfHalf(re), GfVec3h(GfHalf(x), GfHalf(y), GfHalf(z)));
}
#define DEC_RANGE(Type, tag, VecType, Elem)                                    \
    template <> inline Type decodeAs<Type>(Reader& r) {                        \
        if (r.u8() != tag) throw std::runtime_error("wire: range tag");        \
        Elem mn[VecType::dimension], mx[VecType::dimension];                   \
        for (int i = 0; i < (int)VecType::dimension; ++i) mn[i] = r.pod<Elem>(); \
        for (int i = 0; i < (int)VecType::dimension; ++i) mx[i] = r.pod<Elem>(); \
        return Type(VecType(mn), VecType(mx));                                 \
    }
template <> inline GfRange1f decodeAs<GfRange1f>(Reader& r) {
    if (r.u8() != TRange1f) throw std::runtime_error("wire: range tag");
    float mn = r.pod<float>(), mx = r.pod<float>();
    return GfRange1f(mn, mx);
}
template <> inline GfRange1d decodeAs<GfRange1d>(Reader& r) {
    if (r.u8() != TRange1d) throw std::runtime_error("wire: range tag");
    double mn = r.pod<double>(), mx = r.pod<double>();
    return GfRange1d(mn, mx);
}
DEC_RANGE(GfRange2f, TRange2f, GfVec2f, float)
DEC_RANGE(GfRange2d, TRange2d, GfVec2d, double)
DEC_RANGE(GfRange3f, TRange3f, GfVec3f, float)
DEC_RANGE(GfRange3d, TRange3d, GfVec3d, double)
template <> inline GfRay decodeAs<GfRay>(Reader& r) {
    if (r.u8() != TRay) throw std::runtime_error("wire: ray tag");
    double o[3], d[3];
    for (int i = 0; i < 3; ++i) o[i] = r.pod<double>();
    for (int i = 0; i < 3; ++i) d[i] = r.pod<double>();
    return GfRay(GfVec3d(o), GfVec3d(d));
}

template <> inline GfBBox3d decodeAs<GfBBox3d>(Reader& r) {
    if (r.u8() != TBBox3d) throw std::runtime_error("wire: bbox tag");
    double mn[3], mx[3];
    for (int i = 0; i < 3; ++i) mn[i] = r.pod<double>();
    for (int i = 0; i < 3; ++i) mx[i] = r.pod<double>();
    GfMatrix4d m;
    for (int i = 0; i < 4; ++i)
        for (int j = 0; j < 4; ++j) m[i][j] = r.pod<double>();
    return GfBBox3d(GfRange3d(GfVec3d(mn), GfVec3d(mx)), m);
}
template <> inline GfInterval decodeAs<GfInterval>(Reader& r) {
    if (r.u8() != TInterval) throw std::runtime_error("wire: interval tag");
    double mn = r.pod<double>(), mx = r.pod<double>();
    bool mc = r.u8() != 0, xc = r.u8() != 0;
    return GfInterval(mn, mx, mc, xc);
}

bool decodeValue(Reader& r, VtValue& out);  // shim_runtime.cpp
template <> inline VtValue decodeAs<VtValue>(Reader& r) {
    VtValue v;
    if (!decodeValue(r, v)) throw std::runtime_error(g_lastError);
    return v;
}
template <> inline VtDictionary decodeAs<VtDictionary>(Reader& r) {
    if (r.u8() != TDict) throw std::runtime_error("wire: dict tag");
    uint32_t n = r.pod<uint32_t>();
    VtDictionary d;
    for (uint32_t i = 0; i < n; ++i) {
        std::string k = r.str();
        VtValue v;
        if (!decodeValue(r, v)) throw std::runtime_error(g_lastError);
        d[k] = v;
    }
    return d;
}

// Containers (partial specializations).
template <typename T>
std::vector<T> decodeVectorImpl(Reader& r) {
    uint8_t t = r.u8();
    if (t == TNone) return {};
    if (t != TValueArray) throw std::runtime_error("wire: array tag");
    uint32_t n = r.pod<uint32_t>();
    std::vector<T> v;
    v.reserve(n);
    for (uint32_t i = 0; i < n; ++i) v.push_back(decodeAs<T>(r));
    return v;
}
// NOTE: decodeAs<T> partial specialization via tag dispatch is done by the
// generator emitting decodeAs<ExactType>(r); container types therefore use
// the helper templates below through explicit specializations the
// generator emits for each distinct container type it encounters.
template <typename T>
VtArray<T> decodeVtArrayImpl(Reader& r) {
    auto v = decodeVectorImpl<T>(r);
    VtArray<T> a(v.size());
    for (size_t i = 0; i < v.size(); ++i) a[i] = v[i];
    return a;
}
template <typename Map, typename K, typename V>
Map decodeMapImpl(Reader& r) {
    uint8_t t = r.u8();
    if (t == TNone) return {};
    if (t != TDict) throw std::runtime_error("wire: dict tag");
    uint32_t n = r.pod<uint32_t>();
    Map m;
    for (uint32_t i = 0; i < n; ++i) {
        K k = decodeAs<K>(r);
        V v = decodeAs<V>(r);
        m.emplace(std::move(k), std::move(v));
    }
    return m;
}

template <typename A, typename B>
std::pair<A, B> decodePairImpl(Reader& r) {
    if (r.u8() != TPair) throw std::runtime_error("wire: pair tag");
    A a = decodeAs<A>(r);
    B b = decodeAs<B>(r);
    return {std::move(a), std::move(b)};
}
template <typename T>
std::optional<T> decodeOptionalImpl(Reader& r) {
    if (r.peek() == TNone) { r.u8(); return std::nullopt; }
    return decodeAs<T>(r);
}
template <typename List, typename T>
List decodeListImpl(Reader& r) {
    auto v = decodeVectorImpl<T>(r);
    return List(v.begin(), v.end());
}
