// Batch write API (additive; requires the usd_batch_write shim export).
//
// A UsdWriteBatch accumulates authoring operations (define prims, create
// attributes, set attribute values, set active, remove prims) encoded
// eagerly into one wire buffer. UsdStage.WriteBatch sends the whole
// batch in ONE boundary crossing; the shim parses and validates the
// entire request first (a structurally malformed request applies
// nothing and throws), then applies the operations in order without
// creating any per-prim/per-attribute handles.
//
// Error / atomicity semantics (explicit, by design):
//   * NOT atomic. There is no rollback: operations that succeeded stay
//     applied even if a later operation fails. (USD has no transaction
//     API; SdfChangeBlock only defers notifications and its header
//     forbids using the Usd API while it is open, so it cannot wrap
//     this apply loop.)
//   * Default: every operation is attempted, in order. Each item gets
//     a per-item status (Success / Failed + message) in the result.
//   * UsdWriteBatchOptions.StopOnFirstError: application stops at the
//     first failure; earlier items stay applied, later items are
//     reported NotAttempted. Still not atomic.
//   * Whole-call failures throw UsdException and apply nothing: bad /
//     disposed stage, structurally malformed request (cannot be
//     produced through this builder), or a module without the
//     usd_batch_write export (older modules: the generated API and
//     ReadBatch keep working, only WriteBatch throws, naming the
//     missing export).
//   * Builder argument errors (null/empty path or name, unsupported
//     value type) throw at Add time, before anything is sent; the
//     builder stays usable (the partial operation is rolled back out
//     of the encode buffer).
//   * CreateAndSetAttribute is one item: if creation succeeds but the
//     set fails (e.g. value type does not match the declared type),
//     the item is Failed and the created attribute remains, with no
//     value authored by this item.
//   * Values are snapshotted (encoded) at Add time; mutating an array
//     after adding it does not change the batch. The builder can be
//     executed more than once and Cleared for reuse. It is not
//     thread-safe; WriteBatch itself is serialized with all other
//     runtime calls.
using System.Buffers.Binary;

namespace UsdWasmSharp;

/// <summary>Kind of one operation in a <see cref="UsdWriteBatch"/>.</summary>
public enum UsdWriteOpKind : byte
{
    DefinePrim = 1,
    CreateAttribute = 2,
    SetAttribute = 3,
    CreateAndSetAttribute = 4,
    SetActive = 5,
    RemovePrim = 6,
    SetAttributeHandle = 7,
}

/// <summary>Per-item outcome of a batch write.</summary>
public enum UsdWriteItemStatus
{
    Success = 0,
    Failed = 1,
    /// <summary>Not attempted because StopOnFirstError stopped the
    /// batch at an earlier failure.</summary>
    NotAttempted = 2,
}

/// <summary>Attribute variability (SdfVariability).</summary>
public enum UsdVariability
{
    Varying = 0,
    Uniform = 1,
}

/// <summary>Options for <see cref="UsdStage.WriteBatch"/>.</summary>
public sealed record UsdWriteBatchOptions
{
    /// <summary>Stop applying at the first failed item (later items
    /// are NotAttempted). Default false: attempt every item. Either
    /// way the batch is not atomic; see UsdWriteBatch remarks.</summary>
    public bool StopOnFirstError { get; init; }
}

/// <summary>Outcome of one batch-write item, in batch order. Error is
/// non-null exactly when Status is Failed.</summary>
public sealed record UsdWriteItemResult(
    int Index, UsdWriteOpKind Kind, UsdWriteItemStatus Status,
    string? Error)
{
    public bool Success => Status == UsdWriteItemStatus.Success;
}

/// <summary>Result of <see cref="UsdStage.WriteBatch"/>: one item per
/// batch operation, in order, plus tallies. No WASM handles are
/// created by a batch write.</summary>
public sealed record UsdWriteBatchResult(
    IReadOnlyList<UsdWriteItemResult> Items,
    int Succeeded, int Failed, int NotAttempted)
{
    public bool AllSucceeded => Failed == 0 && NotAttempted == 0;
}

/// <summary>
/// Builder for a batch of authoring operations applied by
/// <see cref="UsdStage.WriteBatch"/> in one boundary crossing.
/// Operations apply in the order added, so a batch can define a prim,
/// create its attributes, and set their values (or use
/// CreateAndSetAttribute). Attribute values use the same boxed types
/// as UsdAttribute.Set(object) (double, UsdToken, Vec3f, Vec3f[], ...),
/// including POD arrays, which are memcpy-encoded. Typed overloads
/// avoid boxing for common scalars. See the file header for the
/// error/atomicity semantics.
/// </summary>
public sealed class UsdWriteBatch
{
    private WireWriter _ops = new(4096);
    private readonly List<UsdWriteOpKind> _kinds = new();
    // All strings (paths, attribute names, type tokens) are interned
    // in a table sent once with the batch; operations reference ids.
    // Authoring batches repeat the same prim path / names / types for
    // every attribute, so this shrinks the request and lets the shim
    // cache prim/type/token resolution per id.
    private readonly List<string> _strings = new();
    private readonly Dictionary<string, uint> _stringIds = new();

    /// <summary>Number of operations currently in the batch.</summary>
    public int Count => _kinds.Count;

    internal IReadOnlyList<UsdWriteOpKind> Kinds => _kinds;
    internal IReadOnlyList<string> Strings => _strings;
    internal int OpsLength => _ops.Length;
    internal ReadOnlySpan<byte> OpsSpan => _ops.WrittenSpan;

    private uint Intern(string value)
    {
        if (_stringIds.TryGetValue(value, out uint id)) return id;
        id = (uint)_strings.Count;
        _strings.Add(value);
        _stringIds[value] = id;
        return id;
    }

    /// <summary>Remove all operations; the builder can be reused.</summary>
    public void Clear()
    {
        _ops = new WireWriter(4096);
        _kinds.Clear();
        _strings.Clear();
        _stringIds.Clear();
    }

    private static string Require(string? value, string param)
    {
        ArgumentNullException.ThrowIfNull(value, param);
        if (value.Length == 0)
            throw new ArgumentException("must not be empty", param);
        return value;
    }

    // Each Add encodes into _ops; on any encode error the partial op is
    // truncated back out so the builder remains valid and reusable.
    private UsdWriteBatch Commit(UsdWriteOpKind kind)
    {
        _kinds.Add(kind);
        return this;
    }

    /// <summary>Define a prim (UsdStage.DefinePrim). typeName may be
    /// "" for an untyped prim. Defining an existing prim succeeds and
    /// authors the type name, exactly like DefinePrim.</summary>
    public UsdWriteBatch DefinePrim(string path, string typeName = "")
    {
        Require(path, nameof(path));
        ArgumentNullException.ThrowIfNull(typeName);
        int mark = _ops.Length;
        try
        {
            _ops.RawByte((byte)UsdWriteOpKind.DefinePrim);
            _ops.RawU32(Intern(path));
            _ops.RawU32(Intern(typeName));
        }
        catch { _ops.Truncate(mark); throw; }
        return Commit(UsdWriteOpKind.DefinePrim);
    }

    /// <summary>Create an attribute on an existing prim (defined
    /// earlier in this batch or already on the stage).
    /// typeName is an Sdf value type token ("double", "token",
    /// "float3", "float3[]", ...). custom defaults to true, matching
    /// UsdPrim.CreateAttribute(name, typeName); pass false for
    /// schema-style attributes. An unknown typeName fails this item
    /// (not the whole batch).</summary>
    public UsdWriteBatch CreateAttribute(
        string primPath, string name, string typeName,
        bool custom = true,
        UsdVariability variability = UsdVariability.Varying)
    {
        Require(primPath, nameof(primPath));
        Require(name, nameof(name));
        Require(typeName, nameof(typeName));
        int mark = _ops.Length;
        try
        {
            _ops.RawByte((byte)UsdWriteOpKind.CreateAttribute);
            _ops.RawU32(Intern(primPath));
            _ops.RawU32(Intern(name));
            _ops.RawU32(Intern(typeName));
            _ops.RawByte((byte)(custom ? 1 : 0));
            _ops.RawByte((byte)variability);
        }
        catch { _ops.Truncate(mark); throw; }
        return Commit(UsdWriteOpKind.CreateAttribute);
    }

    private UsdWriteBatch SetCore(string primPath, string name,
                                  UsdTimeCode? timeCode,
                                  Action<WireWriter> writeValue)
    {
        Require(primPath, nameof(primPath));
        Require(name, nameof(name));
        int mark = _ops.Length;
        try
        {
            _ops.RawByte((byte)UsdWriteOpKind.SetAttribute);
            _ops.RawU32(Intern(primPath));
            _ops.RawU32(Intern(name));
            _ops.RawDouble(timeCode?.Value ?? double.NaN);
            writeValue(_ops);
        }
        catch { _ops.Truncate(mark); throw; }
        return Commit(UsdWriteOpKind.SetAttribute);
    }

    /// <summary>Set an existing attribute's value (schema attribute,
    /// created earlier in this batch, or already authored). The value
    /// type must match the attribute's declared type, as with
    /// UsdAttribute.Set(object); a mismatch fails this item only.
    /// timeCode null = UsdTimeCode.Default.</summary>
    public UsdWriteBatch SetAttribute(string primPath, string name,
                                      object? value,
                                      UsdTimeCode? timeCode = null) =>
        SetCore(primPath, name, timeCode, w => w.WriteValue(value));

    /// <summary>Typed SetAttribute (no boxing).</summary>
    public UsdWriteBatch SetAttribute(string primPath, string name,
                                      double value) =>
        SetCore(primPath, name, null, w => w.WriteDouble(value));
    /// <summary>Typed SetAttribute (no boxing).</summary>
    public UsdWriteBatch SetAttribute(string primPath, string name,
                                      float value) =>
        SetCore(primPath, name, null, w => w.WriteFloat(value));
    /// <summary>Typed SetAttribute (no boxing).</summary>
    public UsdWriteBatch SetAttribute(string primPath, string name,
                                      int value) =>
        SetCore(primPath, name, null, w => w.WriteInt(value));
    /// <summary>Typed SetAttribute (no boxing).</summary>
    public UsdWriteBatch SetAttribute(string primPath, string name,
                                      long value) =>
        SetCore(primPath, name, null, w => w.WriteLong(value));
    /// <summary>Typed SetAttribute (no boxing).</summary>
    public UsdWriteBatch SetAttribute(string primPath, string name,
                                      bool value) =>
        SetCore(primPath, name, null, w => w.WriteBool(value));
    /// <summary>Typed SetAttribute: a string (VtValue string) value.
    /// For token attributes pass UsdToken instead.</summary>
    public UsdWriteBatch SetAttribute(string primPath, string name,
                                      string value) =>
        SetCore(primPath, name, null, w => w.WriteString(value));
    /// <summary>Typed SetAttribute (no boxing).</summary>
    public UsdWriteBatch SetAttribute(string primPath, string name,
                                      UsdToken value) =>
        SetCore(primPath, name, null, w => w.WriteToken(value.Value));
    /// <summary>Typed SetAttribute (no boxing).</summary>
    public UsdWriteBatch SetAttribute(string primPath, string name,
                                      Vec3f value) =>
        SetCore(primPath, name, null, w => w.WriteVec3f(value));
    /// <summary>Typed SetAttribute (no boxing).</summary>
    public UsdWriteBatch SetAttribute(string primPath, string name,
                                      Vec3d value) =>
        SetCore(primPath, name, null, w => w.WriteVec3d(value));

    private UsdWriteBatch CreateAndSetCore(
        string primPath, string name, string typeName, bool custom,
        UsdVariability variability, UsdTimeCode? timeCode,
        Action<WireWriter> writeValue)
    {
        Require(primPath, nameof(primPath));
        Require(name, nameof(name));
        Require(typeName, nameof(typeName));
        int mark = _ops.Length;
        try
        {
            _ops.RawByte((byte)UsdWriteOpKind.CreateAndSetAttribute);
            _ops.RawU32(Intern(primPath));
            _ops.RawU32(Intern(name));
            _ops.RawU32(Intern(typeName));
            _ops.RawByte((byte)(custom ? 1 : 0));
            _ops.RawByte((byte)variability);
            _ops.RawDouble(timeCode?.Value ?? double.NaN);
            writeValue(_ops);
        }
        catch { _ops.Truncate(mark); throw; }
        return Commit(UsdWriteOpKind.CreateAndSetAttribute);
    }

    /// <summary>Create an attribute and set its value as one item.
    /// If creation succeeds but the set fails, the item is Failed and
    /// the attribute remains created with no value from this item.
    /// timeCode null = UsdTimeCode.Default.</summary>
    public UsdWriteBatch CreateAndSetAttribute(
        string primPath, string name, string typeName, object? value,
        bool custom = true,
        UsdVariability variability = UsdVariability.Varying,
        UsdTimeCode? timeCode = null) =>
        CreateAndSetCore(primPath, name, typeName, custom, variability,
                         timeCode, w => w.WriteValue(value));

    /// <summary>Typed CreateAndSetAttribute (no boxing).</summary>
    public UsdWriteBatch CreateAndSetAttribute(
        string primPath, string name, string typeName, double value,
        bool custom = true) =>
        CreateAndSetCore(primPath, name, typeName, custom,
                         UsdVariability.Varying, null,
                         w => w.WriteDouble(value));
    /// <summary>Typed CreateAndSetAttribute (no boxing).</summary>
    public UsdWriteBatch CreateAndSetAttribute(
        string primPath, string name, string typeName, float value,
        bool custom = true) =>
        CreateAndSetCore(primPath, name, typeName, custom,
                         UsdVariability.Varying, null,
                         w => w.WriteFloat(value));
    /// <summary>Typed CreateAndSetAttribute (no boxing).</summary>
    public UsdWriteBatch CreateAndSetAttribute(
        string primPath, string name, string typeName, int value,
        bool custom = true) =>
        CreateAndSetCore(primPath, name, typeName, custom,
                         UsdVariability.Varying, null,
                         w => w.WriteInt(value));
    /// <summary>Typed CreateAndSetAttribute (no boxing).</summary>
    public UsdWriteBatch CreateAndSetAttribute(
        string primPath, string name, string typeName, long value,
        bool custom = true) =>
        CreateAndSetCore(primPath, name, typeName, custom,
                         UsdVariability.Varying, null,
                         w => w.WriteLong(value));
    /// <summary>Typed CreateAndSetAttribute (no boxing).</summary>
    public UsdWriteBatch CreateAndSetAttribute(
        string primPath, string name, string typeName, bool value,
        bool custom = true) =>
        CreateAndSetCore(primPath, name, typeName, custom,
                         UsdVariability.Varying, null,
                         w => w.WriteBool(value));
    /// <summary>Typed CreateAndSetAttribute: a string value. For
    /// token attributes pass UsdToken instead.</summary>
    public UsdWriteBatch CreateAndSetAttribute(
        string primPath, string name, string typeName, string value,
        bool custom = true) =>
        CreateAndSetCore(primPath, name, typeName, custom,
                         UsdVariability.Varying, null,
                         w => w.WriteString(value));
    /// <summary>Typed CreateAndSetAttribute (no boxing).</summary>
    public UsdWriteBatch CreateAndSetAttribute(
        string primPath, string name, string typeName, UsdToken value,
        bool custom = true) =>
        CreateAndSetCore(primPath, name, typeName, custom,
                         UsdVariability.Varying, null,
                         w => w.WriteToken(value.Value));
    /// <summary>Typed CreateAndSetAttribute (no boxing).</summary>
    public UsdWriteBatch CreateAndSetAttribute(
        string primPath, string name, string typeName, Vec3f value,
        bool custom = true) =>
        CreateAndSetCore(primPath, name, typeName, custom,
                         UsdVariability.Varying, null,
                         w => w.WriteVec3f(value));
    /// <summary>Typed CreateAndSetAttribute (no boxing).</summary>
    public UsdWriteBatch CreateAndSetAttribute(
        string primPath, string name, string typeName, Vec3d value,
        bool custom = true) =>
        CreateAndSetCore(primPath, name, typeName, custom,
                         UsdVariability.Varying, null,
                         w => w.WriteVec3d(value));

    private UsdWriteBatch SetHandleCore(UsdAttribute attribute,
                                        UsdTimeCode? timeCode,
                                        Action<WireWriter> writeValue)
    {
        ArgumentNullException.ThrowIfNull(attribute);
        // Handle ids are per-runtime: build the batch under the same
        // runtime (lease) that owns the attribute and will execute it.
        attribute.ThrowIfForeign();
        int mark = _ops.Length;
        try
        {
            _ops.RawByte((byte)UsdWriteOpKind.SetAttributeHandle);
            // Handle id snapshot: ids are never reused, so a disposed
            // attribute fails this item cleanly at Execute time.
            _ops.RawI32(attribute.Handle);
            _ops.RawDouble(timeCode?.Value ?? double.NaN);
            writeValue(_ops);
        }
        catch { _ops.Truncate(mark); throw; }
        return Commit(UsdWriteOpKind.SetAttributeHandle);
    }

    /// <summary>Set a value on an attribute handle you already hold,
    /// skipping prim/attribute path lookup. The attribute must still
    /// be alive (not disposed) when the batch executes; a disposed or
    /// invalid attribute fails this item only. timeCode null =
    /// UsdTimeCode.Default.</summary>
    public UsdWriteBatch SetAttribute(UsdAttribute attribute, object? value,
                                      UsdTimeCode? timeCode = null) =>
        SetHandleCore(attribute, timeCode, w => w.WriteValue(value));

    /// <summary>Typed handle SetAttribute (no boxing).</summary>
    public UsdWriteBatch SetAttribute(UsdAttribute attribute, double value) =>
        SetHandleCore(attribute, null, w => w.WriteDouble(value));
    /// <summary>Typed handle SetAttribute (no boxing).</summary>
    public UsdWriteBatch SetAttribute(UsdAttribute attribute, float value) =>
        SetHandleCore(attribute, null, w => w.WriteFloat(value));
    /// <summary>Typed handle SetAttribute (no boxing).</summary>
    public UsdWriteBatch SetAttribute(UsdAttribute attribute, int value) =>
        SetHandleCore(attribute, null, w => w.WriteInt(value));
    /// <summary>Typed handle SetAttribute (no boxing).</summary>
    public UsdWriteBatch SetAttribute(UsdAttribute attribute, long value) =>
        SetHandleCore(attribute, null, w => w.WriteLong(value));
    /// <summary>Typed handle SetAttribute (no boxing).</summary>
    public UsdWriteBatch SetAttribute(UsdAttribute attribute, bool value) =>
        SetHandleCore(attribute, null, w => w.WriteBool(value));
    /// <summary>Typed handle SetAttribute (no boxing).</summary>
    public UsdWriteBatch SetAttribute(UsdAttribute attribute, UsdToken value) =>
        SetHandleCore(attribute, null, w => w.WriteToken(value.Value));
    /// <summary>Typed handle SetAttribute (no boxing).</summary>
    public UsdWriteBatch SetAttribute(UsdAttribute attribute, Vec3f value) =>
        SetHandleCore(attribute, null, w => w.WriteVec3f(value));

    /// <summary>Set a prim's active flag (UsdPrim.SetActive).</summary>
    public UsdWriteBatch SetActive(string primPath, bool active)
    {
        Require(primPath, nameof(primPath));
        int mark = _ops.Length;
        try
        {
            _ops.RawByte((byte)UsdWriteOpKind.SetActive);
            _ops.RawU32(Intern(primPath));
            _ops.RawByte((byte)(active ? 1 : 0));
        }
        catch { _ops.Truncate(mark); throw; }
        return Commit(UsdWriteOpKind.SetActive);
    }

    /// <summary>Remove a prim (UsdStage.RemovePrim: removes the
    /// authored prim spec in the edit target). Removing a prim that
    /// does not exist fails this item. Later items addressing the
    /// removed prim (or its descendants) fail unless it is redefined
    /// first.</summary>
    public UsdWriteBatch RemovePrim(string path)
    {
        Require(path, nameof(path));
        int mark = _ops.Length;
        try
        {
            _ops.RawByte((byte)UsdWriteOpKind.RemovePrim);
            _ops.RawU32(Intern(path));
        }
        catch { _ops.Truncate(mark); throw; }
        return Commit(UsdWriteOpKind.RemovePrim);
    }

    /// <summary>Apply this batch to a stage; same as
    /// stage.WriteBatch(this, options). The batch is not cleared.</summary>
    public UsdWriteBatchResult Execute(UsdStage stage,
                                       UsdWriteBatchOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(stage);
        return stage.WriteBatch(this, options);
    }
}

public sealed partial class UsdStage
{
    /// <summary>
    /// Apply a batch of authoring operations in one boundary crossing,
    /// without creating per-prim/per-attribute handles. Not atomic:
    /// per-item results report what succeeded; see UsdWriteBatch for
    /// the full error semantics. Throws UsdException (applying
    /// nothing) when the module has no usd_batch_write export.
    /// </summary>
    public UsdWriteBatchResult WriteBatch(UsdWriteBatch batch,
                                          UsdWriteBatchOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(batch);
        options ??= new UsdWriteBatchOptions();

        // Request v1: u8 version, u8 flags (bit0 stopOnFirstError),
        // u16 reserved, u32 stringCount, stringCount x str
        // (u32 len + UTF-8), u32 opCount, then the builder's op
        // records (u32 = string-table id):
        //   DefinePrim:            u32 path, u32 typeName
        //   CreateAttribute:       u32 primPath, u32 name, u32 typeName,
        //                          u8 custom, u8 variability
        //   SetAttribute:          u32 primPath, u32 name, f64 time
        //                          (NaN = Default), tagged VtValue
        //   CreateAndSetAttribute: u32 primPath, u32 name, u32 typeName,
        //                          u8 custom, u8 variability, f64 time,
        //                          tagged VtValue
        //   SetActive:             u32 primPath, u8 active
        //   RemovePrim:            u32 path
        //   SetAttributeHandle:    i32 handle, f64 time, tagged VtValue
        int tableBytes = 0;
        foreach (string s in batch.Strings)
            tableBytes += 4 + System.Text.Encoding.UTF8.GetByteCount(s);
        var w = new WireWriter(12 + tableBytes + batch.OpsLength);
        w.RawByte(1);
        w.RawByte((byte)(options.StopOnFirstError ? 1 : 0));
        w.RawU16(0);
        w.RawU32((uint)batch.Strings.Count);
        foreach (string s in batch.Strings) w.RawString(s);
        w.RawU32((uint)batch.Count);
        w.RawBytes(batch.OpsSpan);

        byte[] response;
        lock (UsdRuntime.Gate)
        {
            ThrowIfDisposed();
            response = UsdRuntime.BatchWriteRaw(Handle, w.WrittenSpan);
        }
        return WriteBatchProtocol.Parse(response, batch.Kinds);
    }
}

/// <summary>Bounds-checked parser for the batch-write response.
/// Malformed data throws InvalidDataException, never reads out of
/// range and never speculatively allocates from an unchecked count.</summary>
internal static class WriteBatchProtocol
{
    // Response v1: u8 version, u8 reserved, u16 reserved,
    // u32 itemCount, u32 succeeded, u32 failed, u32 notAttempted,
    // then per item: u8 kind, u8 status (0/1/2 as
    // UsdWriteItemStatus), [status 1: str error].
    public static UsdWriteBatchResult Parse(
        byte[] response, IReadOnlyList<UsdWriteOpKind> expectedKinds)
    {
        int pos = 0;
        byte U8(string what)
        {
            if (pos + 1 > response.Length)
                throw new InvalidDataException(
                    $"batch write response truncated reading {what} at {pos}");
            return response[pos++];
        }
        uint U32(string what)
        {
            if (pos + 4 > response.Length)
                throw new InvalidDataException(
                    $"batch write response truncated reading {what} at {pos}");
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(
                response.AsSpan(pos, 4));
            pos += 4;
            return v;
        }
        string Str(string what)
        {
            uint n = U32(what + " length");
            if (n > (uint)(response.Length - pos))
                throw new InvalidDataException(
                    $"batch write response {what} length {n} exceeds " +
                    $"remaining {response.Length - pos}");
            string s = System.Text.Encoding.UTF8.GetString(
                response, pos, (int)n);
            pos += (int)n;
            return s;
        }

        byte version = U8("version");
        if (version != 1)
            throw new InvalidDataException(
                $"unsupported batch write response version {version}");
        U8("reserved");
        U8("reserved");
        U8("reserved");
        uint itemCount = U32("itemCount");
        uint succeeded = U32("succeeded");
        uint failed = U32("failed");
        uint notAttempted = U32("notAttempted");
        // Minimum item record is 2 bytes; validate before allocating,
        // and cross-check against what we actually sent.
        if (itemCount != (uint)expectedKinds.Count
            || (long)itemCount * 2 > response.Length - pos
            || (long)succeeded + failed + notAttempted != itemCount)
            throw new InvalidDataException(
                $"batch write response counts inconsistent: items " +
                $"{itemCount} (sent {expectedKinds.Count}), succeeded " +
                $"{succeeded}, failed {failed}, notAttempted {notAttempted}");

        var items = new UsdWriteItemResult[itemCount];
        for (int i = 0; i < items.Length; i++)
        {
            var kind = (UsdWriteOpKind)U8("item.kind");
            byte statusByte = U8("item.status");
            if (kind != expectedKinds[i])
                throw new InvalidDataException(
                    $"batch write response item[{i}] kind {kind} != " +
                    $"sent {expectedKinds[i]}");
            if (statusByte > 2)
                throw new InvalidDataException(
                    $"batch write response item[{i}] unknown status " +
                    $"{statusByte}");
            var status = (UsdWriteItemStatus)statusByte;
            string? error = status == UsdWriteItemStatus.Failed
                ? Str("item.error") : null;
            items[i] = new UsdWriteItemResult(i, kind, status, error);
        }
        // Trailing bytes, if any, are ignored (forward compatibility
        // within version 1); everything above was bounds-checked.
        return new UsdWriteBatchResult(
            items, (int)succeeded, (int)failed, (int)notAttempted);
    }
}
