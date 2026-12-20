// Hand-written convenience partials (not generated): opening stages from
// host memory / WASI preopen, which the generated UsdStage.Open(path)
// cannot do (path would be inside the WASM filesystem), plus the
// additive fast/batch APIs (usd_batch_read, usd_fast_* shim exports).
// The fast/batch APIs require a shim built with those exports; against
// an older module they throw UsdException naming the missing export,
// while the generated API keeps working.
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace UsdWasmSharp;

// ------------------------------------------------------------- batch read

/// <summary>Options for <see cref="UsdStage.ReadBatch"/>.</summary>
public sealed record UsdBatchReadOptions
{
    /// <summary>Subtree root to traverse (default the pseudo-root "/").</summary>
    public string RootPath { get; init; } = "/";
    /// <summary>Include attribute names/values (default true).</summary>
    public bool IncludeAttributes { get; init; } = true;
    /// <summary>TraverseAll semantics (inactive / undefined / abstract /
    /// instance-proxy prims included) instead of Traverse.</summary>
    public bool TraverseAll { get; init; }
    /// <summary>Only attributes with authored opinions.</summary>
    public bool AuthoredAttributesOnly { get; init; }
    /// <summary>Time at which attribute values are read
    /// (default UsdTimeCode.Default).</summary>
    public UsdTimeCode TimeCode { get; init; } = UsdTimeCode.Default;
    /// <summary>Stop after this many prims (0 = unlimited); the result's
    /// Truncated flag reports whether anything was cut.</summary>
    public int MaxPrims { get; init; }
    /// <summary>Stop after this many attributes (0 = unlimited).</summary>
    public int MaxAttributes { get; init; }
}

/// <summary>One prim from a batch read. Attributes of this prim are
/// UsdBatchResult.Attributes[FirstAttributeIndex ..
/// FirstAttributeIndex+AttributeCount]. ParentIndex is the index of the
/// parent prim in the same result, or -1 for the traversal root(s).</summary>
public sealed record UsdBatchPrim(
    string Path, string TypeName, int ParentIndex,
    int FirstAttributeIndex, int AttributeCount);

/// <summary>One attribute from a batch read. HasValue=false means the
/// attribute had no value at the requested time (Value is null, Error
/// is null). Error non-null means reading this attribute failed; the
/// rest of the batch is unaffected. Value uses the same boxed types as
/// UsdAttribute.Get(out object?) (double, UsdToken, Vec3f[], ...).</summary>
public sealed record UsdBatchAttribute(
    int PrimIndex, string Name, bool HasValue, object? Value,
    string? Error);

/// <summary>Result of <see cref="UsdStage.ReadBatch"/>: prims in
/// traversal order, attributes grouped by prim, no WASM handles created.
/// Truncated is true when MaxPrims/MaxAttributes cut the result.</summary>
public sealed record UsdBatchResult(
    IReadOnlyList<UsdBatchPrim> Prims,
    IReadOnlyList<UsdBatchAttribute> Attributes,
    bool Truncated);

/// <summary>Struct-record variant of <see cref="UsdBatchPrim"/> for
/// <see cref="UsdStage.ReadBatchStruct"/>: same fields, no per-prim
/// heap allocation.</summary>
public readonly record struct UsdBatchPrimData(
    string Path, string TypeName, int ParentIndex,
    int FirstAttributeIndex, int AttributeCount);

/// <summary>Struct-record variant of <see cref="UsdBatchAttribute"/>.</summary>
public readonly record struct UsdBatchAttributeData(
    int PrimIndex, string Name, bool HasValue, object? Value,
    string? Error);

/// <summary>Result of <see cref="UsdStage.ReadBatchStruct"/>.</summary>
public sealed record UsdBatchStructResult(
    UsdBatchPrimData[] Prims,
    UsdBatchAttributeData[] Attributes,
    bool Truncated);

/// <summary>Handle-free prim identity from
/// <see cref="UsdStage.TryGetPrimInfo"/>.</summary>
public sealed record UsdPrimInfo(bool IsValid, string Path, string TypeName);

public sealed partial class UsdStage
{
    /// <summary>Open a stage from in-memory USD bytes (usdc/usda/usdz).</summary>
    public static UsdStage OpenBuffer(byte[] data, string extension = "usdc") =>
        new(UsdRuntime.OpenBufferHandle(data, extension));

    /// <summary>Open a stage from the WASI-preopened data directory
    /// (UsdRuntime.Initialize dataDir), by relative path.</summary>
    public static UsdStage OpenWasi(string relativePath) =>
        new(UsdRuntime.OpenWasiHandle(relativePath));

    /// <summary>
    /// Load a prim whose payload files were not mirrored at
    /// Initialize (lazy / on-demand mirroring): mirror the payload's
    /// data subtree into the guest now, then Unload + Load the prim.
    /// This is the composed form of the manual sequence
    /// (UsdRuntime.SyncDirectory -&gt; Unload -&gt; Load); the
    /// Unload step is not optional decoration — a Load that already
    /// failed because the payload file was missing caches that
    /// failure in the stage's prim index, and a bare Load retry
    /// never revisits the file, so the copy-in only takes effect
    /// after an Unload clears the cached miss.
    /// </summary>
    /// <param name="primPath">Path of the prim carrying the
    /// payload (e.g. "/island/isCoral").</param>
    /// <param name="dataSubtree">Data-directory subtree holding
    /// the payload file and its own references, '/'-separated and
    /// relative to the data directory (e.g. "elements/isCoral").
    /// A subtree — not a single file — is the practical unit: the
    /// payload's references (instance.usda -&gt; geometry.usda ...)
    /// live next to it.</param>
    /// <returns>The loaded prim. Load follows USD's standard
    /// missing-payload semantics: if the payload asset is still
    /// missing after the copy-in (wrong subtree, typo), no
    /// exception is thrown — USD logs a warning and no payload
    /// content is composed. Note that UsdPrim.IsLoaded() reports
    /// the stage's load state, not composition success: a payload
    /// that failed to open still reads as loaded. Check for the
    /// payload's content instead (children / attribute values on
    /// the returned prim).</returns>
    public UsdPrim LoadOnDemand(string primPath, string dataSubtree)
    {
        UsdRuntime.SyncDirectory(dataSubtree);
        Unload(primPath);
        return Load(primPath, 0);
    }

    /// <summary>
    /// Read a whole subtree (prim paths/type names and, optionally,
    /// attribute names/values) in one boundary crossing, without
    /// creating per-prim/per-attribute handles. This is the fast path
    /// for bulk scene inspection; use GetPrimAtPath afterwards for the
    /// few prims you need to operate on.
    /// </summary>
    // Bytes of the previous batch response are kept per runtime
    // instance (UsdRuntime.LastBatchResponseBytes) as a reserve hint
    // so the shim Writer does not grow geometrically from empty on
    // every large batch. Guarded by that instance's Gate.

    private WireWriter BuildBatchRequest(UsdBatchReadOptions options)
    {
        // Request v1 (+round2 extensions older shims ignore):
        // u8 version, u8 flags (bit0 includeAttributes, bit1
        // traverseAll, bit2 authoredOnly, bit3 wantV2Response),
        // u8 reserved, f64 time (NaN = Default), u32 maxPrims,
        // u32 maxAttributes, u32-length-prefixed UTF-8 root path,
        // u32 responseSizeHint.
        var w = new WireWriter();
        w.RawByte(1);
        w.RawByte((byte)((options.IncludeAttributes ? 1 : 0)
                         | (options.TraverseAll ? 2 : 0)
                         | (options.AuthoredAttributesOnly ? 4 : 0)
                         | (BatchProtocol.ForceVersion1 ? 0 : 8)));
        w.RawByte(0);
        w.RawDouble(options.TimeCode.Value);
        w.RawU32((uint)options.MaxPrims);
        w.RawU32((uint)options.MaxAttributes);
        w.RawString(options.RootPath);
        // Clamped hint: see UsdRuntime.BatchResponseHintBytes
        // (an unclamped hint pins a large retained Writer buffer
        // when the next batch result is small).
        w.RawU32((uint)UsdRuntime.BatchResponseHintBytes);
        return w;
    }

    private static UsdBatchReadOptions ValidateBatchOptions(
        UsdBatchReadOptions? options)
    {
        options ??= new UsdBatchReadOptions();
        if (options.RootPath is null)
            throw new ArgumentNullException(nameof(options) + ".RootPath");
        if (options.MaxPrims < 0)
            throw new ArgumentOutOfRangeException(
                nameof(options) + ".MaxPrims", "must be >= 0 (0 = unlimited)");
        if (options.MaxAttributes < 0)
            throw new ArgumentOutOfRangeException(
                nameof(options) + ".MaxAttributes",
                "must be >= 0 (0 = unlimited)");
        return options;
    }

    public UsdBatchResult ReadBatch(UsdBatchReadOptions? options = null)
    {
        options = ValidateBatchOptions(options);
        lock (UsdRuntime.Gate)
        {
            ThrowIfDisposed();
            // Zero-copy: parse in place from linear memory while
            // holding Gate (the response is overwritten by the next
            // shim call). This serializes parsing with other API
            // calls, in exchange for eliminating the response copies.
            var raw = UsdRuntime.BatchReadBegin(
                Handle, BuildBatchRequest(options).WrittenSpan);
            UsdRuntime.LastBatchResponseBytes = raw.Len;
            try
            {
                unsafe { return BatchProtocol.ParsePtr(raw.Ptr, raw.Len); }
            }
            finally { UsdRuntime.ReleasePendingAfterDecode(raw); }
        }
    }

    /// <summary>
    /// <see cref="ReadBatch"/> with struct records: identical data and
    /// semantics, but prim/attribute records are value types in arrays
    /// (no per-record heap allocation). Prefer this for traversal-only
    /// and other record-heavy reads.
    /// </summary>
    public UsdBatchStructResult ReadBatchStruct(
        UsdBatchReadOptions? options = null)
    {
        options = ValidateBatchOptions(options);
        lock (UsdRuntime.Gate)
        {
            ThrowIfDisposed();
            var raw = UsdRuntime.BatchReadBegin(
                Handle, BuildBatchRequest(options).WrittenSpan);
            UsdRuntime.LastBatchResponseBytes = raw.Len;
            try
            {
                unsafe
                {
                    return BatchProtocol.ParseStructPtr(raw.Ptr, raw.Len);
                }
            }
            finally { UsdRuntime.ReleasePendingAfterDecode(raw); }
        }
    }

    /// <summary>
    /// Look up a prim by path without creating a handle: returns false
    /// (and an IsValid=false info) when no prim exists there. One
    /// boundary crossing, versus GetPrimAtPath + GetTypeName + Dispose.
    /// </summary>
    public bool TryGetPrimInfo(string path, out UsdPrimInfo info)
    {
        ArgumentNullException.ThrowIfNull(path);
        byte[] pathBytes = Encoding.UTF8.GetBytes(path);
        lock (UsdRuntime.Gate)
        {
            ThrowIfDisposed();
            var raw = UsdRuntime.FastPrimInfoBegin(Handle, pathBytes);
            try
            {
                unsafe
                {
                    info = BatchProtocol.ParsePrimInfoPtr(raw.Ptr, raw.Len);
                }
            }
            finally { UsdRuntime.ReleasePendingAfterDecode(raw); }
        }
        return info.IsValid;
    }
}

/// <summary>Bounds-checked parsers for the batch / prim-info responses.
/// Malformed data throws InvalidDataException, never reads out of range
/// and never speculatively allocates from an unchecked count. Parses
/// in place from linear memory (Gate held by caller); the byte[]
/// entry points pin the array for profile/compat use.</summary>
internal static class BatchProtocol
{
    /// <summary>Test/profile hook: request the v1 response even from a
    /// v2-capable shim (deep-equality checks). Not public API.</summary>
    internal static bool ForceVersion1;

    private unsafe struct Cursor
    {
        private readonly byte* _p;
        private readonly int _len;
        private int _pos;
        public Cursor(byte* p, int len) { _p = p; _len = len; _pos = 0; }
        public Cursor(byte* p, int len, int pos)
        { _p = p; _len = len; _pos = pos; }
        public int Pos => _pos;
        public int Remaining => _len - _pos;

        private void Ensure(int count, string what)
        {
            if (count < 0 || count > Remaining)
                throw new InvalidDataException(
                    $"batch response truncated reading {what} at {_pos}: " +
                    $"need {count}, have {Remaining}");
        }
        public byte U8(string what)
        {
            Ensure(1, what);
            return _p[_pos++];
        }
        public ushort U16(string what)
        {
            Ensure(2, what);
            ushort v = PodLayout.Ok
                ? Unsafe.ReadUnaligned<ushort>(_p + _pos)
                : BinaryPrimitives.ReadUInt16LittleEndian(
                    new ReadOnlySpan<byte>(_p + _pos, 2));
            _pos += 2;
            return v;
        }
        public uint U32(string what)
        {
            Ensure(4, what);
            uint v = PodLayout.Ok
                ? Unsafe.ReadUnaligned<uint>(_p + _pos)
                : BinaryPrimitives.ReadUInt32LittleEndian(
                    new ReadOnlySpan<byte>(_p + _pos, 4));
            _pos += 4;
            return v;
        }
        public int I32(string what) => (int)U32(what);
        public void Skip(int count, string what)
        {
            Ensure(count, what);
            _pos += count;
        }
        public string Str(string what)
        {
            uint n = U32(what + " length");
            if (n > (uint)Remaining)
                throw new InvalidDataException(
                    $"batch response {what} length {n} exceeds " +
                    $"remaining {Remaining}");
            string s = Encoding.UTF8.GetString(_p + _pos, (int)n);
            _pos += (int)n;
            return s;
        }
        /// <summary>Validate a record count against the bytes left
        /// before allocating anything sized by it.</summary>
        public int Count(uint count, int minBytesEach, string what)
        {
            if (count > int.MaxValue
                || (long)count * minBytesEach > Remaining)
                throw new InvalidDataException(
                    $"batch response {what} count {count} exceeds " +
                    $"remaining {Remaining} bytes");
            return (int)count;
        }
        public object? Value(string what)
        {
            var reader = new WireReader(_p, _len, _pos);
            object? v;
            try { v = reader.ReadValue(); }
            catch (InvalidDataException) { throw; }
            catch (Exception e) when (e is IndexOutOfRangeException
                                      or ArgumentOutOfRangeException
                                      or OverflowException)
            {
                throw new InvalidDataException(
                    $"batch response malformed {what} value at {_pos}", e);
            }
            _pos = reader.Position;
            return v;
        }
    }

    // Header shared by v1/v2. Returns strings table and counts; the
    // record cursor is positioned at the first prim record and bounded
    // by the string table in v2.
    private static unsafe (string[] Strings, int PrimCount, int AttrCount,
                           bool Truncated, int Version, Cursor Records)
        ReadHeader(byte* p, int len)
    {
        var c = new Cursor(p, len);
        byte version = c.U8("version");
        if (version != 1 && version != 2)
            throw new InvalidDataException(
                $"unsupported batch response version {version}");
        bool truncated = c.U8("truncated") != 0;
        c.U16("reserved");
        uint primCountRaw = c.U32("primCount");
        uint attrCountRaw = c.U32("attrCount");
        uint stringCountRaw = c.U32("stringCount");
        if (version == 1)
        {
            int stringCount = c.Count(stringCountRaw, 4, "string");
            var strings = new string[stringCount];
            for (int i = 0; i < stringCount; i++)
                strings[i] = c.Str("string");
            int primCount = c.Count(primCountRaw, 20, "prim");
            int attrCount = c.Count(attrCountRaw, 12, "attribute");
            return (strings, primCount, attrCount, truncated, 1, c);
        }
        uint stringTableOffset = c.U32("stringTableOffset");
        if (stringTableOffset < (uint)c.Pos
            || stringTableOffset > (uint)len)
            throw new InvalidDataException(
                $"batch response stringTableOffset {stringTableOffset} " +
                $"out of range (len {len})");
        var sc = new Cursor(p, len, (int)stringTableOffset);
        int scount = sc.Count(stringCountRaw, 4, "string");
        var strs = new string[scount];
        for (int i = 0; i < scount; i++)
            strs[i] = sc.Str("string");
        var records = new Cursor(p, (int)stringTableOffset, c.Pos);
        int pcount = records.Count(primCountRaw, 20, "prim");
        int acount = records.Count(attrCountRaw, 12, "attribute");
        return (strs, pcount, acount, truncated, 2, records);
    }

    private static string StringAt(string[] strings, uint id, string what)
    {
        if (id >= (uint)strings.Length)
            throw new InvalidDataException(
                $"batch response {what} string id {id} out of range " +
                $"(stringCount {strings.Length})");
        return strings[id];
    }

    // Response v1: prim records, then attr records.
    // Response v2: per prim, prim record then its attr records;
    // string table at the end. Record fields are identical.
    public static unsafe UsdBatchResult ParsePtr(byte* p, int len)
    {
        var (strings, primCount, attrCount, truncated, version, c) =
            ReadHeader(p, len);
        var prims = new UsdBatchPrim[primCount];
        var attrs = new UsdBatchAttribute[attrCount];

        UsdBatchAttribute ReadAttr(int i)
        {
            uint primIndex = c.U32("attr.primIndex");
            uint nameId = c.U32("attr.nameStringId");
            byte status = c.U8("attr.status");
            c.Skip(3, "attr.reserved");
            if (primIndex >= (uint)primCount)
                throw new InvalidDataException(
                    $"batch response attr[{i}] primIndex {primIndex} " +
                    $"out of range (primCount {primCount})");
            string name = StringAt(strings, nameId, "attr.name");
            return status switch
            {
                0 => new UsdBatchAttribute(
                    (int)primIndex, name, false, null, null),
                1 => new UsdBatchAttribute(
                    (int)primIndex, name, true,
                    c.Value("attr value"), null),
                2 => new UsdBatchAttribute(
                    (int)primIndex, name, false, null,
                    c.Str("attr.error")),
                _ => throw new InvalidDataException(
                    $"batch response attr[{i}] unknown status {status}"),
            };
        }
        (int Parent, string Type, int First, int Count, string Path)
            ReadPrim(int i)
        {
            int parent = c.I32("prim.parentIndex");
            uint typeId = c.U32("prim.typeStringId");
            uint firstAttr = c.U32("prim.firstAttributeIndex");
            uint nAttrs = c.U32("prim.attributeCount");
            string path = c.Str("prim.path");
            if (parent < -1 || parent >= primCount)
                throw new InvalidDataException(
                    $"batch response prim[{i}] parentIndex {parent} " +
                    $"out of range (primCount {primCount})");
            if ((long)firstAttr + nAttrs > attrCount)
                throw new InvalidDataException(
                    $"batch response prim[{i}] attribute range " +
                    $"{firstAttr}+{nAttrs} exceeds attrCount {attrCount}");
            return (parent, StringAt(strings, typeId, "prim.typeName"),
                    (int)firstAttr, (int)nAttrs, path);
        }

        if (version == 1)
        {
            for (int i = 0; i < primCount; i++)
            {
                var r = ReadPrim(i);
                prims[i] = new UsdBatchPrim(
                    r.Path, r.Type, r.Parent, r.First, r.Count);
            }
            for (int i = 0; i < attrCount; i++)
                attrs[i] = ReadAttr(i);
        }
        else
        {
            int attrCursor = 0;
            for (int i = 0; i < primCount; i++)
            {
                var r = ReadPrim(i);
                if (r.First != attrCursor)
                    throw new InvalidDataException(
                        $"batch response prim[{i}] firstAttributeIndex " +
                        $"{r.First} != {attrCursor}");
                prims[i] = new UsdBatchPrim(
                    r.Path, r.Type, r.Parent, r.First, r.Count);
                for (int j = 0; j < r.Count; j++)
                    attrs[attrCursor++] = ReadAttr(attrCursor - 1);
            }
            if (attrCursor != attrCount)
                throw new InvalidDataException(
                    $"batch response attrCount {attrCount} != " +
                    $"records {attrCursor}");
        }
        // Trailing bytes, if any, are ignored (forward compatibility
        // within a version); everything above was bounds-checked.
        return new UsdBatchResult(prims, attrs, truncated);
    }

    /// <summary>Struct-record variant of ParsePtr: identical data, no
    /// per-record heap allocation.</summary>
    public static unsafe UsdBatchStructResult ParseStructPtr(byte* p, int len)
    {
        var (strings, primCount, attrCount, truncated, version, c) =
            ReadHeader(p, len);
        var prims = new UsdBatchPrimData[primCount];
        var attrs = new UsdBatchAttributeData[attrCount];

        UsdBatchAttributeData ReadAttr(int i)
        {
            uint primIndex = c.U32("attr.primIndex");
            uint nameId = c.U32("attr.nameStringId");
            byte status = c.U8("attr.status");
            c.Skip(3, "attr.reserved");
            if (primIndex >= (uint)primCount)
                throw new InvalidDataException(
                    $"batch response attr[{i}] primIndex {primIndex} " +
                    $"out of range (primCount {primCount})");
            string name = StringAt(strings, nameId, "attr.name");
            return status switch
            {
                0 => new UsdBatchAttributeData(
                    (int)primIndex, name, false, null, null),
                1 => new UsdBatchAttributeData(
                    (int)primIndex, name, true,
                    c.Value("attr value"), null),
                2 => new UsdBatchAttributeData(
                    (int)primIndex, name, false, null,
                    c.Str("attr.error")),
                _ => throw new InvalidDataException(
                    $"batch response attr[{i}] unknown status {status}"),
            };
        }
        (int Parent, string Type, int First, int Count, string Path)
            ReadPrim(int i)
        {
            int parent = c.I32("prim.parentIndex");
            uint typeId = c.U32("prim.typeStringId");
            uint firstAttr = c.U32("prim.firstAttributeIndex");
            uint nAttrs = c.U32("prim.attributeCount");
            string path = c.Str("prim.path");
            if (parent < -1 || parent >= primCount)
                throw new InvalidDataException(
                    $"batch response prim[{i}] parentIndex {parent} " +
                    $"out of range (primCount {primCount})");
            if ((long)firstAttr + nAttrs > attrCount)
                throw new InvalidDataException(
                    $"batch response prim[{i}] attribute range " +
                    $"{firstAttr}+{nAttrs} exceeds attrCount {attrCount}");
            return (parent, StringAt(strings, typeId, "prim.typeName"),
                    (int)firstAttr, (int)nAttrs, path);
        }

        if (version == 1)
        {
            for (int i = 0; i < primCount; i++)
            {
                var r = ReadPrim(i);
                prims[i] = new UsdBatchPrimData(
                    r.Path, r.Type, r.Parent, r.First, r.Count);
            }
            for (int i = 0; i < attrCount; i++)
                attrs[i] = ReadAttr(i);
        }
        else
        {
            int attrCursor = 0;
            for (int i = 0; i < primCount; i++)
            {
                var r = ReadPrim(i);
                if (r.First != attrCursor)
                    throw new InvalidDataException(
                        $"batch response prim[{i}] firstAttributeIndex " +
                        $"{r.First} != {attrCursor}");
                prims[i] = new UsdBatchPrimData(
                    r.Path, r.Type, r.Parent, r.First, r.Count);
                for (int j = 0; j < r.Count; j++)
                    attrs[attrCursor++] = ReadAttr(attrCursor - 1);
            }
            if (attrCursor != attrCount)
                throw new InvalidDataException(
                    $"batch response attrCount {attrCount} != " +
                    $"records {attrCursor}");
        }
        return new UsdBatchStructResult(prims, attrs, truncated);
    }

    public static unsafe UsdBatchResult Parse(byte[] response)
    {
        fixed (byte* p = response)
            return ParsePtr(p, response.Length);
    }

    // Response: u8 valid, string typeName (u32 len + UTF-8),
    // string path (u32 len + UTF-8).
    public static unsafe UsdPrimInfo ParsePrimInfoPtr(byte* p, int len)
    {
        var c = new Cursor(p, len);
        bool valid = c.U8("valid") != 0;
        string typeName = c.Str("typeName");
        string path = c.Str("path");
        return new UsdPrimInfo(valid, path, typeName);
    }

    public static unsafe UsdPrimInfo ParsePrimInfo(byte[] response)
    {
        fixed (byte* p = response)
            return ParsePrimInfoPtr(p, response.Length);
    }
}

public sealed partial class UsdAttribute
{
    /// <summary>Typed convenience over generated Get(out object?).
    /// For double/float/int/long/bool this first tries the fast scalar
    /// export (exact type only, no conversion); on no-value or type
    /// mismatch — or when the module has no fast exports — it falls back
    /// to the generic Get, so existing conversion semantics (e.g. a
    /// float attribute read as double via Convert.ChangeType) are
    /// preserved exactly.</summary>
    public T? Get<T>()
    {
        if (typeof(T) == typeof(double))
        {
            var st = FastGetDouble(UsdTimeCode.Default, out double v);
            if (st == UsdRuntime.FastStatus.Value) return (T)(object)v;
        }
        else if (typeof(T) == typeof(float))
        {
            var st = FastGetFloat(UsdTimeCode.Default, out float v);
            if (st == UsdRuntime.FastStatus.Value) return (T)(object)v;
        }
        else if (typeof(T) == typeof(int))
        {
            var st = FastGetInt32(UsdTimeCode.Default, out int v);
            if (st == UsdRuntime.FastStatus.Value) return (T)(object)v;
        }
        else if (typeof(T) == typeof(long))
        {
            var st = FastGetInt64(UsdTimeCode.Default, out long v);
            if (st == UsdRuntime.FastStatus.Value) return (T)(object)v;
        }
        else if (typeof(T) == typeof(bool))
        {
            var st = FastGetBool(UsdTimeCode.Default, out bool v);
            if (st == UsdRuntime.FastStatus.Value) return (T)(object)v;
        }
        if (!Get(out object? boxed) || boxed is null) return default;
        return boxed is T t ? t : (T)Convert.ChangeType(boxed, typeof(T));
    }

    // Fast scalar accessors. Exact-type only: TryGetDouble returns
    // false when the attribute has no value at the time OR holds a
    // different type (no numeric conversion). Set* likewise return the
    // shim status (false = not set, e.g. type mismatch). Errors throw
    // UsdException. A module without the fast exports makes these throw
    // UsdException naming the missing export.

    private UsdRuntime.FastStatus FastGetDouble(UsdTimeCode time,
                                                out double value)
    {
        lock (UsdRuntime.Gate)
        {
            ThrowIfDisposed();
            return UsdRuntime.FastGetDouble(Handle, time, out value);
        }
    }
    private UsdRuntime.FastStatus FastGetFloat(UsdTimeCode time,
                                               out float value)
    {
        lock (UsdRuntime.Gate)
        {
            ThrowIfDisposed();
            return UsdRuntime.FastGetFloat(Handle, time, out value);
        }
    }
    private UsdRuntime.FastStatus FastGetInt32(UsdTimeCode time,
                                               out int value)
    {
        lock (UsdRuntime.Gate)
        {
            ThrowIfDisposed();
            return UsdRuntime.FastGetInt32(Handle, time, out value);
        }
    }
    private UsdRuntime.FastStatus FastGetInt64(UsdTimeCode time,
                                               out long value)
    {
        lock (UsdRuntime.Gate)
        {
            ThrowIfDisposed();
            return UsdRuntime.FastGetInt64(Handle, time, out value);
        }
    }
    private UsdRuntime.FastStatus FastGetBool(UsdTimeCode time,
                                              out bool value)
    {
        lock (UsdRuntime.Gate)
        {
            ThrowIfDisposed();
            return UsdRuntime.FastGetBool(Handle, time, out value);
        }
    }

    private static bool RequireFast(UsdRuntime.FastStatus st, string name) =>
        st switch
        {
            UsdRuntime.FastStatus.Value => true,
            UsdRuntime.FastStatus.NoValueOrMismatch => false,
            _ => throw UsdRuntime.MissingExport(name),
        };

    /// <summary>Fast exact-type double read at UsdTimeCode.Default.</summary>
    public bool TryGetDouble(out double value) =>
        RequireFast(FastGetDouble(UsdTimeCode.Default, out value),
                    "usd_fast_attr_get_double");
    /// <summary>Fast exact-type double read at the given time.</summary>
    public bool TryGetDouble(out double value, UsdTimeCode timeCode) =>
        RequireFast(FastGetDouble(timeCode, out value),
                    "usd_fast_attr_get_double");
    /// <summary>Fast exact-type float read at UsdTimeCode.Default.</summary>
    public bool TryGetFloat(out float value) =>
        RequireFast(FastGetFloat(UsdTimeCode.Default, out value),
                    "usd_fast_attr_get_float");
    /// <summary>Fast exact-type float read at the given time.</summary>
    public bool TryGetFloat(out float value, UsdTimeCode timeCode) =>
        RequireFast(FastGetFloat(timeCode, out value),
                    "usd_fast_attr_get_float");
    /// <summary>Fast exact-type int read at UsdTimeCode.Default.</summary>
    public bool TryGetInt32(out int value) =>
        RequireFast(FastGetInt32(UsdTimeCode.Default, out value),
                    "usd_fast_attr_get_int32");
    /// <summary>Fast exact-type int read at the given time.</summary>
    public bool TryGetInt32(out int value, UsdTimeCode timeCode) =>
        RequireFast(FastGetInt32(timeCode, out value),
                    "usd_fast_attr_get_int32");
    /// <summary>Fast exact-type long read at UsdTimeCode.Default.</summary>
    public bool TryGetInt64(out long value) =>
        RequireFast(FastGetInt64(UsdTimeCode.Default, out value),
                    "usd_fast_attr_get_int64");
    /// <summary>Fast exact-type long read at the given time.</summary>
    public bool TryGetInt64(out long value, UsdTimeCode timeCode) =>
        RequireFast(FastGetInt64(timeCode, out value),
                    "usd_fast_attr_get_int64");
    /// <summary>Fast exact-type bool read at UsdTimeCode.Default.</summary>
    public bool TryGetBool(out bool value) =>
        RequireFast(FastGetBool(UsdTimeCode.Default, out value),
                    "usd_fast_attr_get_bool");
    /// <summary>Fast exact-type bool read at the given time.</summary>
    public bool TryGetBool(out bool value, UsdTimeCode timeCode) =>
        RequireFast(FastGetBool(timeCode, out value),
                    "usd_fast_attr_get_bool");

    /// <summary>Fast exact-type double write at UsdTimeCode.Default.</summary>
    public bool SetDouble(double value) =>
        SetDouble(value, UsdTimeCode.Default);
    /// <summary>Fast exact-type double write at the given time.</summary>
    public bool SetDouble(double value, UsdTimeCode timeCode)
    {
        lock (UsdRuntime.Gate)
        {
            ThrowIfDisposed();
            return UsdRuntime.FastSetDouble(Handle, timeCode, value);
        }
    }
    /// <summary>Fast exact-type float write at UsdTimeCode.Default.</summary>
    public bool SetFloat(float value) =>
        SetFloat(value, UsdTimeCode.Default);
    /// <summary>Fast exact-type float write at the given time.</summary>
    public bool SetFloat(float value, UsdTimeCode timeCode)
    {
        lock (UsdRuntime.Gate)
        {
            ThrowIfDisposed();
            return UsdRuntime.FastSetFloat(Handle, timeCode, value);
        }
    }
    /// <summary>Fast exact-type int write at UsdTimeCode.Default.</summary>
    public bool SetInt32(int value) =>
        SetInt32(value, UsdTimeCode.Default);
    /// <summary>Fast exact-type int write at the given time.</summary>
    public bool SetInt32(int value, UsdTimeCode timeCode)
    {
        lock (UsdRuntime.Gate)
        {
            ThrowIfDisposed();
            return UsdRuntime.FastSetInt32(Handle, timeCode, value);
        }
    }
    /// <summary>Fast exact-type long write at UsdTimeCode.Default.</summary>
    public bool SetInt64(long value) =>
        SetInt64(value, UsdTimeCode.Default);
    /// <summary>Fast exact-type long write at the given time.</summary>
    public bool SetInt64(long value, UsdTimeCode timeCode)
    {
        lock (UsdRuntime.Gate)
        {
            ThrowIfDisposed();
            return UsdRuntime.FastSetInt64(Handle, timeCode, value);
        }
    }
    /// <summary>Fast exact-type bool write at UsdTimeCode.Default.</summary>
    public bool SetBool(bool value) =>
        SetBool(value, UsdTimeCode.Default);
    /// <summary>Fast exact-type bool write at the given time.</summary>
    public bool SetBool(bool value, UsdTimeCode timeCode)
    {
        lock (UsdRuntime.Gate)
        {
            ThrowIfDisposed();
            return UsdRuntime.FastSetBool(Handle, timeCode, value);
        }
    }
}

/// <summary>
/// Zero-copy view of a VtArray attribute payload in WASM linear memory
/// (see <see cref="UsdAttribute.TryGetArraySpan{T}(out UsdArraySpanLease{T})"/>).
/// LIFETIME RULES: the span is valid only until the next UsdWasm call
/// of any kind (attribute/stage operations, Dispose of handles,
/// ReadBatch, ...) on the same runtime instance, because that call
/// may overwrite the
/// scratch/pending buffer or grow linear memory. Copy the data out
/// (or use the pooled API) if it must outlive the next call. The
/// <see cref="Span"/> getter enforces this by generation check and
/// throws InvalidOperationException after another call; a span already
/// obtained cannot be revoked, so do not hold it across calls.
/// The underlying buffer may be freed and reused by the next call
/// (large result buffers are released after decode / on the next
/// small call / by UsdRuntime.TrimBuffers), so a held span can
/// observe unrelated data, not just stale data.
/// Dispose is idempotent and only invalidates the lease.
/// </summary>
public sealed unsafe class UsdArraySpanLease<T> : IDisposable
    where T : unmanaged
{
    private readonly byte* _ptr;
    private readonly int _length;
    private readonly int _generation;
    private readonly RuntimeInstance _runtime;
    private bool _disposed;

    internal UsdArraySpanLease(byte* ptr, int length, int generation,
                               RuntimeInstance runtime)
    {
        _ptr = ptr;
        _length = length;
        _generation = generation;
        _runtime = runtime;
    }

    public int Length => _length;

    public ReadOnlySpan<T> Span
    {
        get
        {
            if (_disposed)
                throw new ObjectDisposedException(
                    nameof(UsdArraySpanLease<T>));
            if (_generation != _runtime.CallGeneration)
                throw new InvalidOperationException(
                    "array span lease expired: another UsdWasm call " +
                    "was made after the lease was created; copy the " +
                    "data out or use TryGetArrayPooled");
            return new ReadOnlySpan<T>(_ptr, _length);
        }
    }

    public void Dispose() => _disposed = true;
}

/// <summary>
/// Pooled copy of a VtArray attribute payload (see
/// <see cref="UsdAttribute.TryGetArrayPooled{T}(out UsdPooledArrayLease{T})"/>).
/// Unlike the span lease this owns its buffer (rented from
/// ArrayPool&lt;T&gt;.Shared) and stays valid across other UsdWasm
/// calls; Dispose returns the buffer to the pool. Do not use Span
/// after Dispose.
/// </summary>
public sealed class UsdPooledArrayLease<T> : IDisposable
{
    private T[]? _array;
    private readonly int _length;

    internal UsdPooledArrayLease(T[] array, int length)
    {
        _array = array;
        _length = length;
    }

    public int Length => _length;

    public ReadOnlySpan<T> Span =>
        (_array ?? throw new ObjectDisposedException(
            nameof(UsdPooledArrayLease<T>))).AsSpan(0, _length);

    public void Dispose()
    {
        var a = _array;
        _array = null;
        if (a != null) ArrayPool<T>.Shared.Return(a);
    }
}

public sealed partial class UsdAttribute
{
    // POD element types whose wire payload is a plain memcpy image of
    // the C# struct (same set as the codec POD paths, plus half
    // vectors whose wire form is float-expanded and matches the C#
    // float-component structs, and UsdTimeCode's f64). Excluded:
    // string/token/path/asset arrays (variable length), Matrix*
    // (classes), Quatf/Quatd/Quath (wire order differs from any
    // single struct image used here).
    private static (Tag Elem, int WireSize) ArrayElemInfo<T>()
        where T : unmanaged
    {
        (Tag, int) info =
            typeof(T) == typeof(bool) ? (Tag.Bool, 1) :
            typeof(T) == typeof(int) ? (Tag.Int32, 4) :
            typeof(T) == typeof(long) ? (Tag.Int64, 8) :
            typeof(T) == typeof(uint) ? (Tag.UInt32, 4) :
            typeof(T) == typeof(ulong) ? (Tag.UInt64, 8) :
            typeof(T) == typeof(float) ? (Tag.Float, 4) :
            typeof(T) == typeof(double) ? (Tag.Double, 8) :
            typeof(T) == typeof(UsdTimeCode) ? (Tag.TimeCode, 8) :
            typeof(T) == typeof(Vec2f) ? (Tag.Vec2f, 8) :
            typeof(T) == typeof(Vec3f) ? (Tag.Vec3f, 12) :
            typeof(T) == typeof(Vec4f) ? (Tag.Vec4f, 16) :
            typeof(T) == typeof(Vec2d) ? (Tag.Vec2d, 16) :
            typeof(T) == typeof(Vec3d) ? (Tag.Vec3d, 24) :
            typeof(T) == typeof(Vec4d) ? (Tag.Vec4d, 32) :
            typeof(T) == typeof(Vec2i) ? (Tag.Vec2i, 8) :
            typeof(T) == typeof(Vec3i) ? (Tag.Vec3i, 12) :
            typeof(T) == typeof(Vec4i) ? (Tag.Vec4i, 16) :
            typeof(T) == typeof(Vec2h) ? (Tag.Vec2h, 8) :
            typeof(T) == typeof(Vec3h) ? (Tag.Vec3h, 12) :
            typeof(T) == typeof(Vec4h) ? (Tag.Vec4h, 16) :
            typeof(T) == typeof(Range1f) ? (Tag.Range1f, 8) :
            typeof(T) == typeof(Range1d) ? (Tag.Range1d, 16) :
            typeof(T) == typeof(Range2f) ? (Tag.Range2f, 16) :
            typeof(T) == typeof(Range2d) ? (Tag.Range2d, 32) :
            typeof(T) == typeof(Range3f) ? (Tag.Range3f, 24) :
            typeof(T) == typeof(Range3d) ? (Tag.Range3d, 48) :
            throw new ArgumentException(
                $"{typeof(T).Name} is not a POD VtArray element type " +
                "supported by the span/pooled APIs; use Get(out object?)");
        if (!PodLayout.Ok || Unsafe.SizeOf<T>() != info.Item2)
            throw new ArgumentException(
                $"{typeof(T).Name} layout does not match the wire " +
                "payload on this host; use Get(out object?)");
        return info;
    }

    // Invoke UsdAttribute.Get(time) and locate the array payload.
    // Caller holds Gate. Returns false on no value / non-array /
    // element-type mismatch (exact type only, no conversion, matching
    // the fast scalar APIs). NOTE: export name is the generated
    // UsdAttribute.Get(UsdTimeCode) export; if the generated API is
    // regenerated with different numbering this must be updated
    // (a wrong name fails loudly with "no export", never silently).
    private unsafe bool TryLocateArrayPayload<T>(UsdTimeCode time,
        out byte* payload, out int count)
        where T : unmanaged
    {
        payload = null;
        count = 0;
        var (elem, wireSize) = ArrayElemInfo<T>();
        ThrowIfDisposed();
        var w = new WireWriter();
        w.WriteTimeCode(time);
        var raw = UsdRuntime.CallBegin(
            "usdgen_UsdAttribute_Get_18", Handle, w.WrittenSpan);
        var reader = new WireReader(raw.Ptr, raw.Len);
        if (!reader.ReadBool()) return false;
        if (!reader.TryReadArrayHeader(out Tag gotElem, out count,
                                       out payload))
            return false;
        if (gotElem != elem) return false;
        long bytes = (long)count * wireSize;
        if (bytes > reader.Remaining)
            throw new InvalidDataException(
                $"VtArray payload {bytes} exceeds remaining " +
                $"{reader.Remaining} bytes");
        return true;
    }

    /// <summary>Zero-copy array read at UsdTimeCode.Default. See
    /// <see cref="UsdArraySpanLease{T}"/> for lifetime rules. Returns
    /// false when the attribute has no value, holds a non-array, or
    /// holds a different element type. Existing Get semantics are
    /// unchanged; this is an additive fast path.</summary>
    public bool TryGetArraySpan<T>(out UsdArraySpanLease<T>? lease)
        where T : unmanaged =>
        TryGetArraySpan(out lease, UsdTimeCode.Default);

    /// <summary>Zero-copy array read at the given time.</summary>
    public bool TryGetArraySpan<T>(out UsdArraySpanLease<T>? lease,
                                   UsdTimeCode timeCode)
        where T : unmanaged
    {
        lease = null;
        lock (UsdRuntime.Gate)
        {
            unsafe
            {
                if (!TryLocateArrayPayload<T>(timeCode, out byte* payload,
                                              out int count))
                    return false;
                lease = new UsdArraySpanLease<T>(
                    payload, count, UsdRuntime.CallGeneration,
                    UsdRuntime.Current);
                return true;
            }
        }
    }

    /// <summary>Pooled-copy array read at UsdTimeCode.Default: one
    /// memcpy into an ArrayPool buffer, no per-call allocation after
    /// warmup, valid across other calls until Dispose.</summary>
    public bool TryGetArrayPooled<T>(out UsdPooledArrayLease<T>? lease)
        where T : unmanaged =>
        TryGetArrayPooled(out lease, UsdTimeCode.Default);

    /// <summary>Pooled-copy array read at the given time.</summary>
    public bool TryGetArrayPooled<T>(out UsdPooledArrayLease<T>? lease,
                                     UsdTimeCode timeCode)
        where T : unmanaged
    {
        lease = null;
        lock (UsdRuntime.Gate)
        {
            unsafe
            {
                if (!TryLocateArrayPayload<T>(timeCode, out byte* payload,
                                              out int count))
                    return false;
                var array = ArrayPool<T>.Shared.Rent(count);
                new ReadOnlySpan<byte>(payload,
                                       count * Unsafe.SizeOf<T>())
                    .CopyTo(MemoryMarshal.AsBytes(array.AsSpan()));
                lease = new UsdPooledArrayLease<T>(array, count);
                return true;
            }
        }
    }
}

public sealed partial class SdfValueTypeName
{
    /// <summary>Look up a value type by token (e.g. "double", "token",
    /// "float3", "matrix4d"). C++ has no public token constructor;
    /// this goes through SdfSchema::FindType in the shim.</summary>
    public static SdfValueTypeName FromToken(string token) =>
        new(UsdRuntime.ValueTypeNameHandle(token));
}
