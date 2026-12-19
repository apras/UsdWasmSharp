// Value types + wire codec (mirror of shim/shim_common.h).
// Wire format (little-endian): u8 tag + payload. See shim_common.h Tag.
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace UsdWasmSharp;

public readonly record struct UsdToken(string Value)
{
    public override string ToString() => Value;
    public static implicit operator UsdToken(string v) => new(v);
}
public readonly record struct UsdAssetPath(string Value)
{
    public override string ToString() => Value;
}
/// <summary>An SdfPath carried inside a VtValue (generated method
/// parameters/returns of SdfPath type use plain string).</summary>
public readonly record struct SdfPath(string Value)
{
    public override string ToString() => Value;
}
/// <summary>UsdTimeCode; NaN value means UsdTimeCode::Default().</summary>
public readonly record struct UsdTimeCode(double Value)
{
    public static UsdTimeCode Default => new(double.NaN);
    public bool IsDefault => double.IsNaN(Value);
    public static implicit operator UsdTimeCode(double v) => new(v);
}
/// <summary>A VtValue whose type this layer does not encode yet.
/// Degrades gracefully: you get the type name instead of a crash.</summary>
public sealed record UsdUnknownValue(string TypeName);

public readonly record struct Vec2f(float X, float Y);
public readonly record struct Vec3f(float X, float Y, float Z);
public readonly record struct Vec4f(float X, float Y, float Z, float W);
public readonly record struct Vec2d(double X, double Y);
public readonly record struct Vec3d(double X, double Y, double Z);
public readonly record struct Vec4d(double X, double Y, double Z, double W);
public readonly record struct Vec2i(int X, int Y);
public readonly record struct Vec3i(int X, int Y, int Z);
public readonly record struct Vec4i(int X, int Y, int Z, int W);
/// <summary>Half-precision vectors; components carried as float.</summary>
public readonly record struct Vec2h(float X, float Y);
public readonly record struct Vec3h(float X, float Y, float Z);
public readonly record struct Vec4h(float X, float Y, float Z, float W);
public readonly record struct Quatf(float Real, Vec3f Imaginary);
public readonly record struct Quatd(double Real, Vec3d Imaginary);
public readonly record struct Quath(float Real, Vec3h Imaginary);
public readonly record struct Range1f(float Min, float Max);
public readonly record struct Range1d(double Min, double Max);
public readonly record struct Range2f(Vec2f Min, Vec2f Max);
public readonly record struct Range2d(Vec2d Min, Vec2d Max);
public readonly record struct Range3f(Vec3f Min, Vec3f Max);
public readonly record struct Range3d(Vec3d Min, Vec3d Max);
public readonly record struct Ray(Vec3d Origin, Vec3d Direction);
public readonly record struct BBox3d(Range3d Range, Matrix4d Matrix);
public readonly record struct Interval(double Min, double Max,
                                      bool MinClosed, bool MaxClosed);
/// <summary>UsdGeomImageable::PurposeInfo.</summary>
public readonly record struct PurposeInfo(string Purpose, bool IsInheritable);

public sealed class Matrix2d
{
    public double[] Elements { get; }
    public Matrix2d(double[] e) { if (e.Length != 4) throw new ArgumentException("Matrix2d needs 4"); Elements = e; }
    public double this[int r, int c] => Elements[r * 2 + c];
}
public sealed class Matrix3d
{
    public double[] Elements { get; }
    public Matrix3d(double[] e) { if (e.Length != 9) throw new ArgumentException("Matrix3d needs 9"); Elements = e; }
    public double this[int r, int c] => Elements[r * 3 + c];
}
public sealed class Matrix4d
{
    /// <summary>16 elements, row-major: Elements[row * 4 + col].</summary>
    public double[] Elements { get; }
    public Matrix4d(double[] e) { if (e.Length != 16) throw new ArgumentException("Matrix4d needs 16"); Elements = e; }
    public double this[int r, int c] => Elements[r * 4 + c];
    public override string ToString() => $"Matrix4d[{string.Join(", ", Elements)}]";
}
public sealed class Matrix2f
{
    public float[] Elements { get; }
    public Matrix2f(float[] e) { if (e.Length != 4) throw new ArgumentException("Matrix2f needs 4"); Elements = e; }
    public float this[int r, int c] => Elements[r * 2 + c];
}
public sealed class Matrix3f
{
    public float[] Elements { get; }
    public Matrix3f(float[] e) { if (e.Length != 9) throw new ArgumentException("Matrix3f needs 9"); Elements = e; }
    public float this[int r, int c] => Elements[r * 3 + c];
}
public sealed class Matrix4f
{
    public float[] Elements { get; }
    public Matrix4f(float[] e) { if (e.Length != 16) throw new ArgumentException("Matrix4f needs 16"); Elements = e; }
    public float this[int r, int c] => Elements[r * 4 + c];
}

internal enum Tag : byte
{
    None = 0, Bool = 1, Int32 = 2, Int64 = 3, UInt32 = 4,
    Float = 5, Double = 6, String = 7, Token = 8,
    Vec2f = 9, Vec3f = 10, Vec4f = 11, Vec2d = 12, Vec3d = 13, Vec4d = 14,
    Matrix4d = 15, Array = 16, Unknown = 17, AssetPath = 18,
    Handle = 19, Dict = 20, Pair = 21, ValueArray = 22, UInt64 = 23,
    Vec2i = 24, Vec3i = 25, Vec4i = 26, Vec2h = 27, Vec3h = 28, Vec4h = 29,
    Matrix2d = 30, Matrix3d = 31, Matrix2f = 32, Matrix3f = 33, Matrix4f = 34,
    Quatf = 35, Quatd = 36, Quath = 37,
    Range1f = 38, Range1d = 39, Range2f = 40, Range2d = 41,
    Range3f = 42, Range3d = 43, Ray = 44, TimeCode = 45, Path = 46,
    BBox3d = 47, Interval = 48, PurposeInfo = 49,
}

/// <summary>
/// POD layout facts relied on by the memcpy array paths below. The wire
/// payload of a VtArray element is the baseline element-by-element write
/// order; memcpy of a C# array reproduces exactly those bytes iff each
/// struct is sequential-layout with fields in write order and no padding.
/// That holds for the types listed here: every component is a float /
/// double / int (or a nested struct of one such component type), so size
/// is a plain multiple of the component size:
///   Vec2f 8, Vec3f 12, Vec4f 16, Vec2d 16, Vec3d 24, Vec4d 32,
///   Vec2i 8, Vec3i 12, Vec4i 16, Range1f 8, Range1d 16, Range2f 16,
///   Range2d 32, Range3f 24, Range3d 48.
/// Sizes are verified at runtime (Unsafe.SizeOf); if any check fails, or
/// the host is big-endian (wire is little-endian), the codec falls back
/// to the element loop. Excluded from memcpy: bool on write (byte
/// normalization), half vectors / Quath (float-expanded on the wire),
/// string/token/path/asset (variable length), Interval / Ray / BBox3d
/// (not VtArray element types in this layer), and Quatf / Quatd /
/// UsdTimeCode: their C++ layouts do not match the wire (GfQuat* stores
/// imaginary then real, opposite the wire's real-then-imaginary;
/// UsdTimeCode is double+bool, sizeof 16, not the wire f64), so the shim
/// excludes them from memcpy and this side does the same, keeping both
/// ends on the element loop for those types. Matrix types are classes,
/// so their Elements arrays are copied per element instead.
/// </summary>
internal static class PodLayout
{
    public static readonly bool Ok =
        BitConverter.IsLittleEndian
        && Unsafe.SizeOf<Vec2f>() == 8 && Unsafe.SizeOf<Vec3f>() == 12
        && Unsafe.SizeOf<Vec4f>() == 16 && Unsafe.SizeOf<Vec2d>() == 16
        && Unsafe.SizeOf<Vec3d>() == 24 && Unsafe.SizeOf<Vec4d>() == 32
        && Unsafe.SizeOf<Vec2i>() == 8 && Unsafe.SizeOf<Vec3i>() == 12
        && Unsafe.SizeOf<Vec4i>() == 16 && Unsafe.SizeOf<Range1f>() == 8
        && Unsafe.SizeOf<Range1d>() == 16 && Unsafe.SizeOf<Range2f>() == 16
        && Unsafe.SizeOf<Range2d>() == 32 && Unsafe.SizeOf<Range3f>() == 24
        && Unsafe.SizeOf<Range3d>() == 48 && Unsafe.SizeOf<UsdTimeCode>() == 8;
}

internal sealed class WireWriter
{
    // Lightweight growable buffer (was MemoryStream + BinaryWriter).
    // Wire bytes are unchanged: little-endian, same tags, same order.
    private byte[] _buf = new byte[128];
    private int _len;

    internal WireWriter() { }
    internal WireWriter(int capacity)
    {
        if (capacity > _buf.Length) _buf = new byte[capacity];
    }

    /// <summary>Roll the buffer back to a previous Length (used by
    /// UsdWriteBatch to drop a partially encoded operation when value
    /// encoding throws, keeping the builder usable).</summary>
    internal void Truncate(int length)
    {
        if (length < 0 || length > _len)
            throw new ArgumentOutOfRangeException(nameof(length));
        _len = length;
    }

    public int Length => _len;
    internal ReadOnlySpan<byte> WrittenSpan => _buf.AsSpan(0, _len);
    public byte[] ToArray() => _buf.AsSpan(0, _len).ToArray();

    private Span<byte> Reserve(int count)
    {
        int needed = _len + count;
        if (needed > _buf.Length)
        {
            int cap = Math.Max(needed, _buf.Length * 2);
            Array.Resize(ref _buf, cap);
        }
        var span = _buf.AsSpan(_len, count);
        _len = needed;
        return span;
    }

    // Raw (untagged) primitives, also used by the batch/fast protocols.
    internal void RawByte(byte v) => Reserve(1)[0] = v;
    internal void RawU16(ushort v) =>
        BinaryPrimitives.WriteUInt16LittleEndian(Reserve(2), v);
    internal void RawU32(uint v) =>
        BinaryPrimitives.WriteUInt32LittleEndian(Reserve(4), v);
    internal void RawI32(int v) =>
        BinaryPrimitives.WriteInt32LittleEndian(Reserve(4), v);
    internal void RawI64(long v) =>
        BinaryPrimitives.WriteInt64LittleEndian(Reserve(8), v);
    internal void RawU64(ulong v) =>
        BinaryPrimitives.WriteUInt64LittleEndian(Reserve(8), v);
    internal void RawFloat(float v) =>
        RawI32(BitConverter.SingleToInt32Bits(v));
    internal void RawDouble(double v) =>
        RawI64(BitConverter.DoubleToInt64Bits(v));
    internal void RawBytes(ReadOnlySpan<byte> bytes) =>
        bytes.CopyTo(Reserve(bytes.Length));
    /// <summary>u32 byte length + UTF-8 bytes, no tag, no intermediate
    /// byte[] (encoded straight into the buffer).</summary>
    internal void RawString(string s)
    {
        int byteCount = Encoding.UTF8.GetByteCount(s);
        RawU32((uint)byteCount);
        Encoding.UTF8.GetBytes(s.AsSpan(), Reserve(byteCount));
    }

    private void TagB(Tag t) => RawByte((byte)t);
    private void Str(string s) => RawString(s);

    public void WriteNone() => TagB(Tag.None);
    public void WriteBool(bool v) { TagB(Tag.Bool); RawByte((byte)(v ? 1 : 0)); }
    public void WriteChar(char v) { TagB(Tag.Int32); RawI32(v); }
    public void WriteSByte(sbyte v) { TagB(Tag.Int32); RawI32(v); }
    public void WriteByte(byte v) { TagB(Tag.UInt32); RawU32(v); }
    public void WriteShort(short v) { TagB(Tag.Int32); RawI32(v); }
    public void WriteUShort(ushort v) { TagB(Tag.UInt32); RawU32(v); }
    public void WriteInt(int v) { TagB(Tag.Int32); RawI32(v); }
    public void WriteUInt(uint v) { TagB(Tag.UInt32); RawU32(v); }
    public void WriteLong(long v) { TagB(Tag.Int64); RawI64(v); }
    public void WriteULong(ulong v) { TagB(Tag.UInt64); RawU64(v); }
    public void WriteFloat(float v) { TagB(Tag.Float); RawFloat(v); }
    public void WriteDouble(double v) { TagB(Tag.Double); RawDouble(v); }
    public void WriteString(string? v) { if (v is null) { WriteNone(); return; } TagB(Tag.String); Str(v); }
    public void WriteToken(string? v) { if (v is null) { WriteNone(); return; } TagB(Tag.Token); Str(v); }
    public void WritePath(string? v) { if (v is null) { WriteNone(); return; } TagB(Tag.Path); Str(v); }
    public void WriteAssetPath(UsdAssetPath v) { TagB(Tag.AssetPath); Str(v.Value); }
    public void WriteTimeCode(UsdTimeCode v) { TagB(Tag.TimeCode); RawDouble(v.Value); }
    public void WriteHandle(UsdHandleObject? o)
    {
        o?.ThrowIfForeign();
        TagB(Tag.Handle);
        RawI32(o?.Handle ?? 0);
    }

    public void WriteVec2f(Vec2f v) { TagB(Tag.Vec2f); RawFloat(v.X); RawFloat(v.Y); }
    public void WriteVec3f(Vec3f v) { TagB(Tag.Vec3f); RawFloat(v.X); RawFloat(v.Y); RawFloat(v.Z); }
    public void WriteVec4f(Vec4f v) { TagB(Tag.Vec4f); RawFloat(v.X); RawFloat(v.Y); RawFloat(v.Z); RawFloat(v.W); }
    public void WriteVec2d(Vec2d v) { TagB(Tag.Vec2d); RawDouble(v.X); RawDouble(v.Y); }
    public void WriteVec3d(Vec3d v) { TagB(Tag.Vec3d); RawDouble(v.X); RawDouble(v.Y); RawDouble(v.Z); }
    public void WriteVec4d(Vec4d v) { TagB(Tag.Vec4d); RawDouble(v.X); RawDouble(v.Y); RawDouble(v.Z); RawDouble(v.W); }
    public void WriteVec2i(Vec2i v) { TagB(Tag.Vec2i); RawI32(v.X); RawI32(v.Y); }
    public void WriteVec3i(Vec3i v) { TagB(Tag.Vec3i); RawI32(v.X); RawI32(v.Y); RawI32(v.Z); }
    public void WriteVec4i(Vec4i v) { TagB(Tag.Vec4i); RawI32(v.X); RawI32(v.Y); RawI32(v.Z); RawI32(v.W); }
    public void WriteVec2h(Vec2h v) { TagB(Tag.Vec2h); RawFloat(v.X); RawFloat(v.Y); }
    public void WriteVec3h(Vec3h v) { TagB(Tag.Vec3h); RawFloat(v.X); RawFloat(v.Y); RawFloat(v.Z); }
    public void WriteVec4h(Vec4h v) { TagB(Tag.Vec4h); RawFloat(v.X); RawFloat(v.Y); RawFloat(v.Z); RawFloat(v.W); }
    public void WriteMatrix2d(Matrix2d v) { TagB(Tag.Matrix2d); WriteDoubles(v.Elements); }
    public void WriteMatrix3d(Matrix3d v) { TagB(Tag.Matrix3d); WriteDoubles(v.Elements); }
    public void WriteMatrix4d(Matrix4d v) { TagB(Tag.Matrix4d); WriteDoubles(v.Elements); }
    public void WriteMatrix2f(Matrix2f v) { TagB(Tag.Matrix2f); WriteFloats(v.Elements); }
    public void WriteMatrix3f(Matrix3f v) { TagB(Tag.Matrix3f); WriteFloats(v.Elements); }
    public void WriteMatrix4f(Matrix4f v) { TagB(Tag.Matrix4f); WriteFloats(v.Elements); }
    public void WriteQuatf(Quatf v) { TagB(Tag.Quatf); RawFloat(v.Real); RawFloat(v.Imaginary.X); RawFloat(v.Imaginary.Y); RawFloat(v.Imaginary.Z); }
    public void WriteQuatd(Quatd v) { TagB(Tag.Quatd); RawDouble(v.Real); RawDouble(v.Imaginary.X); RawDouble(v.Imaginary.Y); RawDouble(v.Imaginary.Z); }
    public void WriteQuath(Quath v) { TagB(Tag.Quath); RawFloat(v.Real); RawFloat(v.Imaginary.X); RawFloat(v.Imaginary.Y); RawFloat(v.Imaginary.Z); }
    public void WriteRange1f(Range1f v) { TagB(Tag.Range1f); RawFloat(v.Min); RawFloat(v.Max); }
    public void WriteRange1d(Range1d v) { TagB(Tag.Range1d); RawDouble(v.Min); RawDouble(v.Max); }
    public void WriteRange2f(Range2f v) { TagB(Tag.Range2f); RawFloat(v.Min.X); RawFloat(v.Min.Y); RawFloat(v.Max.X); RawFloat(v.Max.Y); }
    public void WriteRange2d(Range2d v) { TagB(Tag.Range2d); RawDouble(v.Min.X); RawDouble(v.Min.Y); RawDouble(v.Max.X); RawDouble(v.Max.Y); }
    public void WriteRange3f(Range3f v) { TagB(Tag.Range3f); RawFloat(v.Min.X); RawFloat(v.Min.Y); RawFloat(v.Min.Z); RawFloat(v.Max.X); RawFloat(v.Max.Y); RawFloat(v.Max.Z); }
    public void WriteRange3d(Range3d v) { TagB(Tag.Range3d); RawDouble(v.Min.X); RawDouble(v.Min.Y); RawDouble(v.Min.Z); RawDouble(v.Max.X); RawDouble(v.Max.Y); RawDouble(v.Max.Z); }
    public void WriteRay(Ray v)
    {
        TagB(Tag.Ray);
        RawDouble(v.Origin.X); RawDouble(v.Origin.Y); RawDouble(v.Origin.Z);
        RawDouble(v.Direction.X); RawDouble(v.Direction.Y); RawDouble(v.Direction.Z);
    }

    public void WriteBBox3d(BBox3d v)
    {
        TagB(Tag.BBox3d);
        RawDouble(v.Range.Min.X); RawDouble(v.Range.Min.Y); RawDouble(v.Range.Min.Z);
        RawDouble(v.Range.Max.X); RawDouble(v.Range.Max.Y); RawDouble(v.Range.Max.Z);
        WriteDoubles(v.Matrix.Elements);
    }
    public void WriteInterval(Interval v)
    {
        TagB(Tag.Interval);
        RawDouble(v.Min); RawDouble(v.Max);
        RawByte((byte)(v.MinClosed ? 1 : 0));
        RawByte((byte)(v.MaxClosed ? 1 : 0));
    }
    public void WritePurposeInfo(PurposeInfo v)
    {
        TagB(Tag.PurposeInfo);
        Str(v.Purpose);
        RawByte((byte)(v.IsInheritable ? 1 : 0));
    }
    public void WriteList<T>(IReadOnlyList<T>? list, Action<T> writeElem)
    {
        if (list is null) { WriteNone(); return; }
        TagB(Tag.ValueArray);
        RawU32((uint)list.Count);
        foreach (var e in list) writeElem(e);
    }
    public void WriteMap<K, V>(IReadOnlyDictionary<K, V>? map,
                                Action<K> writeKey, Action<V> writeVal)
        where K : notnull
    {
        if (map is null) { WriteNone(); return; }
        TagB(Tag.Dict);
        RawU32((uint)map.Count);
        foreach (var kv in map) { writeKey(kv.Key); writeVal(kv.Value); }
    }
    public void WritePair<A, B>((A, B) p, Action<A> wa, Action<B> wb)
    {
        TagB(Tag.Pair);
        wa(p.Item1);
        wb(p.Item2);
    }
    public void WriteOptional<T>(T? v, Action<T> write) where T : struct
    {
        if (v is null) { WriteNone(); return; }
        write(v.Value);
    }
    public void WriteDict(IReadOnlyDictionary<string, object?>? d)
    {
        if (d is null) { WriteNone(); return; }
        TagB(Tag.Dict);
        RawU32((uint)d.Count);
        foreach (var kv in d) { Str(kv.Key); WriteValue(kv.Value); }
    }

    private void WriteDoubles(double[] a)
    {
        if (PodLayout.Ok) RawBytes(MemoryMarshal.AsBytes(a.AsSpan()));
        else foreach (var d in a) RawDouble(d);
    }
    private void WriteFloats(float[] a)
    {
        if (PodLayout.Ok) RawBytes(MemoryMarshal.AsBytes(a.AsSpan()));
        else foreach (var f in a) RawFloat(f);
    }
    private void WritePod<T>(T[] a) where T : unmanaged =>
        RawBytes(MemoryMarshal.AsBytes(a.AsSpan()));

    /// <summary>Encode a VtValue (object) with its concrete tag.</summary>
    public void WriteValue(object? value)
    {
        switch (value)
        {
            case null: WriteNone(); break;
            case bool v: WriteBool(v); break;
            case int v: WriteInt(v); break;
            case long v: WriteLong(v); break;
            case uint v: WriteUInt(v); break;
            case ulong v: WriteULong(v); break;
            case float v: WriteFloat(v); break;
            case double v: WriteDouble(v); break;
            case string v: WriteString(v); break;
            case UsdToken v: WriteToken(v.Value); break;
            case SdfPath v: WritePath(v.Value); break;
            case UsdAssetPath v: WriteAssetPath(v); break;
            case UsdTimeCode v: WriteTimeCode(v); break;
            case Vec2f v: WriteVec2f(v); break;
            case Vec3f v: WriteVec3f(v); break;
            case Vec4f v: WriteVec4f(v); break;
            case Vec2d v: WriteVec2d(v); break;
            case Vec3d v: WriteVec3d(v); break;
            case Vec4d v: WriteVec4d(v); break;
            case Vec2i v: WriteVec2i(v); break;
            case Vec3i v: WriteVec3i(v); break;
            case Vec4i v: WriteVec4i(v); break;
            case Vec2h v: WriteVec2h(v); break;
            case Vec3h v: WriteVec3h(v); break;
            case Vec4h v: WriteVec4h(v); break;
            case Matrix2d v: WriteMatrix2d(v); break;
            case Matrix3d v: WriteMatrix3d(v); break;
            case Matrix4d v: WriteMatrix4d(v); break;
            case Matrix2f v: WriteMatrix2f(v); break;
            case Matrix3f v: WriteMatrix3f(v); break;
            case Matrix4f v: WriteMatrix4f(v); break;
            case Quatf v: WriteQuatf(v); break;
            case Quatd v: WriteQuatd(v); break;
            case Quath v: WriteQuath(v); break;
            case Range1f v: WriteRange1f(v); break;
            case Range1d v: WriteRange1d(v); break;
            case Range2f v: WriteRange2f(v); break;
            case Range2d v: WriteRange2d(v); break;
            case Range3f v: WriteRange3f(v); break;
            case Range3d v: WriteRange3d(v); break;
            case BBox3d v: WriteBBox3d(v); break;
            case Interval v: WriteInterval(v); break;
            case IReadOnlyDictionary<string, object?> v: WriteDict(v); break;
            case Array arr: WriteValueArray(arr); break;
            default:
                throw new ArgumentException(
                    $"cannot encode {value.GetType().Name} as VtValue (not supported by this layer)");
        }
    }

    private void WriteValueArray(Array arr)
    {
        Type elem = arr.GetType().GetElementType()
            ?? throw new ArgumentException("array without element type");
        Tag elemTag = ElemTagOf(elem);  // throws before writing anything
        TagB(Tag.Array);
        TagB(elemTag);
        RawU32((uint)arr.Length);

        // Typed paths: no per-element boxing. POD types memcpy the whole
        // array (see PodLayout); the rest loop over the typed array.
        switch (arr)
        {
            case int[] a when PodLayout.Ok: WritePod(a); return;
            case long[] a when PodLayout.Ok: WritePod(a); return;
            case uint[] a when PodLayout.Ok: WritePod(a); return;
            case ulong[] a when PodLayout.Ok: WritePod(a); return;
            case float[] a when PodLayout.Ok: WritePod(a); return;
            case double[] a when PodLayout.Ok: WritePod(a); return;
            case Vec2f[] a when PodLayout.Ok: WritePod(a); return;
            case Vec3f[] a when PodLayout.Ok: WritePod(a); return;
            case Vec4f[] a when PodLayout.Ok: WritePod(a); return;
            case Vec2d[] a when PodLayout.Ok: WritePod(a); return;
            case Vec3d[] a when PodLayout.Ok: WritePod(a); return;
            case Vec4d[] a when PodLayout.Ok: WritePod(a); return;
            case Vec2i[] a when PodLayout.Ok: WritePod(a); return;
            case Vec3i[] a when PodLayout.Ok: WritePod(a); return;
            case Vec4i[] a when PodLayout.Ok: WritePod(a); return;
            case Range1f[] a when PodLayout.Ok: WritePod(a); return;
            case Range1d[] a when PodLayout.Ok: WritePod(a); return;
            case Range2f[] a when PodLayout.Ok: WritePod(a); return;
            case Range2d[] a when PodLayout.Ok: WritePod(a); return;
            case Range3f[] a when PodLayout.Ok: WritePod(a); return;
            case Range3d[] a when PodLayout.Ok: WritePod(a); return;
            // bool: normalize each byte to 0/1 (no memcpy on write).
            case bool[] a: foreach (var v in a) RawByte((byte)(v ? 1 : 0)); return;
            case int[] a: foreach (var v in a) RawI32(v); return;
            case long[] a: foreach (var v in a) RawI64(v); return;
            case uint[] a: foreach (var v in a) RawU32(v); return;
            case ulong[] a: foreach (var v in a) RawU64(v); return;
            case float[] a: foreach (var v in a) RawFloat(v); return;
            case double[] a: foreach (var v in a) RawDouble(v); return;
            case string[] a:
                foreach (var v in a) Str(v ?? throw NullElem());
                return;
            case UsdToken[] a: foreach (var v in a) Str(v.Value); return;
            case SdfPath[] a: foreach (var v in a) Str(v.Value); return;
            case UsdAssetPath[] a: foreach (var v in a) Str(v.Value); return;
            case UsdTimeCode[] a: foreach (var v in a) RawDouble(v.Value); return;
            case Vec2f[] a: foreach (var v in a) { RawFloat(v.X); RawFloat(v.Y); } return;
            case Vec3f[] a: foreach (var v in a) { RawFloat(v.X); RawFloat(v.Y); RawFloat(v.Z); } return;
            case Vec4f[] a: foreach (var v in a) { RawFloat(v.X); RawFloat(v.Y); RawFloat(v.Z); RawFloat(v.W); } return;
            case Vec2d[] a: foreach (var v in a) { RawDouble(v.X); RawDouble(v.Y); } return;
            case Vec3d[] a: foreach (var v in a) { RawDouble(v.X); RawDouble(v.Y); RawDouble(v.Z); } return;
            case Vec4d[] a: foreach (var v in a) { RawDouble(v.X); RawDouble(v.Y); RawDouble(v.Z); RawDouble(v.W); } return;
            case Vec2i[] a: foreach (var v in a) { RawI32(v.X); RawI32(v.Y); } return;
            case Vec3i[] a: foreach (var v in a) { RawI32(v.X); RawI32(v.Y); RawI32(v.Z); } return;
            case Vec4i[] a: foreach (var v in a) { RawI32(v.X); RawI32(v.Y); RawI32(v.Z); RawI32(v.W); } return;
            case Vec2h[] a: foreach (var v in a) { RawFloat(v.X); RawFloat(v.Y); } return;
            case Vec3h[] a: foreach (var v in a) { RawFloat(v.X); RawFloat(v.Y); RawFloat(v.Z); } return;
            case Vec4h[] a: foreach (var v in a) { RawFloat(v.X); RawFloat(v.Y); RawFloat(v.Z); RawFloat(v.W); } return;
            case Quatf[] a: foreach (var v in a) { RawFloat(v.Real); RawFloat(v.Imaginary.X); RawFloat(v.Imaginary.Y); RawFloat(v.Imaginary.Z); } return;
            case Quatd[] a: foreach (var v in a) { RawDouble(v.Real); RawDouble(v.Imaginary.X); RawDouble(v.Imaginary.Y); RawDouble(v.Imaginary.Z); } return;
            case Quath[] a: foreach (var v in a) { RawFloat(v.Real); RawFloat(v.Imaginary.X); RawFloat(v.Imaginary.Y); RawFloat(v.Imaginary.Z); } return;
            case Range1f[] a: foreach (var v in a) { RawFloat(v.Min); RawFloat(v.Max); } return;
            case Range1d[] a: foreach (var v in a) { RawDouble(v.Min); RawDouble(v.Max); } return;
            case Range2f[] a: foreach (var v in a) { RawFloat(v.Min.X); RawFloat(v.Min.Y); RawFloat(v.Max.X); RawFloat(v.Max.Y); } return;
            case Range2d[] a: foreach (var v in a) { RawDouble(v.Min.X); RawDouble(v.Min.Y); RawDouble(v.Max.X); RawDouble(v.Max.Y); } return;
            case Range3f[] a: foreach (var v in a) { RawFloat(v.Min.X); RawFloat(v.Min.Y); RawFloat(v.Min.Z); RawFloat(v.Max.X); RawFloat(v.Max.Y); RawFloat(v.Max.Z); } return;
            case Range3d[] a: foreach (var v in a) { RawDouble(v.Min.X); RawDouble(v.Min.Y); RawDouble(v.Min.Z); RawDouble(v.Max.X); RawDouble(v.Max.Y); RawDouble(v.Max.Z); } return;
            // Matrix element type is a class: copy each Elements array.
            case Matrix2d[] a: foreach (var v in a) WriteDoubles((v ?? throw NullElem()).Elements); return;
            case Matrix3d[] a: foreach (var v in a) WriteDoubles((v ?? throw NullElem()).Elements); return;
            case Matrix4d[] a: foreach (var v in a) WriteDoubles((v ?? throw NullElem()).Elements); return;
            case Matrix2f[] a: foreach (var v in a) WriteFloats((v ?? throw NullElem()).Elements); return;
            case Matrix3f[] a: foreach (var v in a) WriteFloats((v ?? throw NullElem()).Elements); return;
            case Matrix4f[] a: foreach (var v in a) WriteFloats((v ?? throw NullElem()).Elements); return;
            default:
                // Unreachable: ElemTagOf already rejected other types.
                throw new ArgumentException($"cannot encode {elem.Name}[] as VtArray");
        }
    }

    private static ArgumentException NullElem() =>
        new("null array element");

    private static Tag ElemTagOf(Type t)
    {
        if (t == typeof(bool)) return Tag.Bool;
        if (t == typeof(int)) return Tag.Int32;
        if (t == typeof(long)) return Tag.Int64;
        if (t == typeof(uint)) return Tag.UInt32;
        if (t == typeof(ulong)) return Tag.UInt64;
        if (t == typeof(float)) return Tag.Float;
        if (t == typeof(double)) return Tag.Double;
        if (t == typeof(string)) return Tag.String;
        if (t == typeof(UsdToken)) return Tag.Token;
        if (t == typeof(SdfPath)) return Tag.Path;
        if (t == typeof(UsdAssetPath)) return Tag.AssetPath;
        if (t == typeof(UsdTimeCode)) return Tag.TimeCode;
        if (t == typeof(Vec2f)) return Tag.Vec2f;
        if (t == typeof(Vec3f)) return Tag.Vec3f;
        if (t == typeof(Vec4f)) return Tag.Vec4f;
        if (t == typeof(Vec2d)) return Tag.Vec2d;
        if (t == typeof(Vec3d)) return Tag.Vec3d;
        if (t == typeof(Vec4d)) return Tag.Vec4d;
        if (t == typeof(Vec2i)) return Tag.Vec2i;
        if (t == typeof(Vec3i)) return Tag.Vec3i;
        if (t == typeof(Vec4i)) return Tag.Vec4i;
        if (t == typeof(Vec2h)) return Tag.Vec2h;
        if (t == typeof(Vec3h)) return Tag.Vec3h;
        if (t == typeof(Vec4h)) return Tag.Vec4h;
        if (t == typeof(Matrix2d)) return Tag.Matrix2d;
        if (t == typeof(Matrix3d)) return Tag.Matrix3d;
        if (t == typeof(Matrix4d)) return Tag.Matrix4d;
        if (t == typeof(Matrix2f)) return Tag.Matrix2f;
        if (t == typeof(Matrix3f)) return Tag.Matrix3f;
        if (t == typeof(Matrix4f)) return Tag.Matrix4f;
        if (t == typeof(Quatf)) return Tag.Quatf;
        if (t == typeof(Quatd)) return Tag.Quatd;
        if (t == typeof(Quath)) return Tag.Quath;
        if (t == typeof(Range1f)) return Tag.Range1f;
        if (t == typeof(Range1d)) return Tag.Range1d;
        if (t == typeof(Range2f)) return Tag.Range2f;
        if (t == typeof(Range2d)) return Tag.Range2d;
        if (t == typeof(Range3f)) return Tag.Range3f;
        if (t == typeof(Range3d)) return Tag.Range3d;
        throw new ArgumentException($"cannot encode {t.Name}[] as VtArray");
    }
}

/// <summary>Bounds-checked reader over wire bytes in WASM linear
/// memory (round2 zero-copy: results are decoded in place from the
/// host scratch or the shim pending buffer instead of being copied to
/// a managed byte[] first). LIFETIME: the pointer is valid only while
/// the caller holds UsdRuntime.Gate and no further shim call has been
/// made; generated methods read the whole result immediately under
/// Gate, which is the only supported use. The pointer must never be
/// stored beyond that scope.</summary>
internal sealed unsafe class WireReader
{
    private readonly byte* _p;
    private readonly int _len;
    private int _pos;
    internal WireReader(byte* p, int len) { _p = p; _len = len; }
    internal WireReader(byte* p, int len, int pos)
    { _p = p; _len = len; _pos = pos; }
    internal int Position => _pos;
    internal int Remaining => _len - _pos;
    internal byte* BasePtr => _p;
    internal int Length => _len;
    private ReadOnlySpan<byte> SpanAt(int pos, int count) =>
        new(_p + pos, count);

    // Bounds checks: malformed wire data fails with InvalidDataException
    // instead of IndexOutOfRange / huge speculative allocations. Valid
    // data from the shim never trips these.
    private void Ensure(int count)
    {
        if (count < 0 || count > Remaining)
            throw new InvalidDataException(
                $"wire data truncated at {_pos}: need {count}, have {Remaining}");
    }
    private void EnsureCount(int count, int minBytesEach, string what)
    {
        if (count < 0 || (long)count * minBytesEach > Remaining)
            throw new InvalidDataException(
                $"wire {what} count {count} exceeds remaining {Remaining} bytes");
    }

    private Tag ReadTag() { Ensure(1); return (Tag)_p[_pos++]; }
    private Tag PeekTag() { Ensure(1); return (Tag)_p[_pos]; }
    private byte RawByte() { Ensure(1); return _p[_pos++]; }
    private int I32()
    {
        Ensure(4);
        int v = BinaryPrimitives.ReadInt32LittleEndian(SpanAt(_pos, 4));
        _pos += 4; return v;
    }
    private uint U32()
    {
        Ensure(4);
        uint v = BinaryPrimitives.ReadUInt32LittleEndian(SpanAt(_pos, 4));
        _pos += 4; return v;
    }
    private long I64()
    {
        Ensure(8);
        long v = BinaryPrimitives.ReadInt64LittleEndian(SpanAt(_pos, 8));
        _pos += 8; return v;
    }
    private ulong U64()
    {
        Ensure(8);
        ulong v = BinaryPrimitives.ReadUInt64LittleEndian(SpanAt(_pos, 8));
        _pos += 8; return v;
    }
    private float F32() => BitConverter.Int32BitsToSingle(I32());
    private double F64() => BitConverter.Int64BitsToDouble(I64());
    private string Str()
    {
        uint n = U32();
        if (n > (uint)Remaining)
            throw new InvalidDataException(
                $"wire string length {n} exceeds remaining {Remaining}");
        string s = Encoding.UTF8.GetString(_p + _pos, (int)n);
        _pos += (int)n;
        return s;
    }
    private double Numeric()
    {
        return ReadTag() switch
        {
            Tag.Bool => RawByte() != 0 ? 1 : 0,
            Tag.Int32 => I32(),
            Tag.Int64 => I64(),
            Tag.UInt32 => U32(),
            Tag.UInt64 => U64(),
            Tag.Float => F32(),
            Tag.Double => F64(),
            Tag.TimeCode => F64(),
            var t => throw new InvalidDataException($"expected numeric tag, got {t}"),
        };
    }
    private string StringLike()
    {
        var t = ReadTag();
        return t switch
        {
            Tag.None => "",
            Tag.String or Tag.Token or Tag.Path or Tag.AssetPath => Str(),
            _ => throw new InvalidDataException($"expected string tag, got {t}"),
        };
    }
    private void Expect(Tag expected)
    {
        var t = ReadTag();
        if (t != expected)
            throw new InvalidDataException($"expected {expected}, got {t}");
    }

    public void ReadNone() => Expect(Tag.None);
    public bool ReadBool() => Numeric() != 0;
    public char ReadChar() => (char)Numeric();
    public sbyte ReadSByte() => (sbyte)Numeric();
    public byte ReadByte() => (byte)Numeric();
    public short ReadShort() => (short)Numeric();
    public ushort ReadUShort() => (ushort)Numeric();
    public int ReadInt() => (int)Numeric();
    public uint ReadUInt() => (uint)Numeric();
    public long ReadLong() => (long)Numeric();
    public ulong ReadULong() => (ulong)Numeric();
    public float ReadFloat() => (float)Numeric();
    public double ReadDouble() => Numeric();
    public string ReadString() => StringLike();
    public string ReadToken() => StringLike();
    public string ReadPath() => StringLike();
    public UsdAssetPath ReadAssetPath() => new(StringLike());
    public UsdTimeCode ReadTimeCode() => new(Numeric());
    public int ReadHandle()
    {
        var t = ReadTag();
        if (t == Tag.None) return 0;
        if (t != Tag.Handle) throw new InvalidDataException($"expected Handle, got {t}");
        return I32();
    }

    public Vec2f ReadVec2f() { Expect(Tag.Vec2f); return new(F32(), F32()); }
    public Vec3f ReadVec3f() { Expect(Tag.Vec3f); return new(F32(), F32(), F32()); }
    public Vec4f ReadVec4f() { Expect(Tag.Vec4f); return new(F32(), F32(), F32(), F32()); }
    public Vec2d ReadVec2d() { Expect(Tag.Vec2d); return new(F64(), F64()); }
    public Vec3d ReadVec3d() { Expect(Tag.Vec3d); return new(F64(), F64(), F64()); }
    public Vec4d ReadVec4d() { Expect(Tag.Vec4d); return new(F64(), F64(), F64(), F64()); }
    public Vec2i ReadVec2i() { Expect(Tag.Vec2i); return new(I32(), I32()); }
    public Vec3i ReadVec3i() { Expect(Tag.Vec3i); return new(I32(), I32(), I32()); }
    public Vec4i ReadVec4i() { Expect(Tag.Vec4i); return new(I32(), I32(), I32(), I32()); }
    public Vec2h ReadVec2h() { Expect(Tag.Vec2h); return new(F32(), F32()); }
    public Vec3h ReadVec3h() { Expect(Tag.Vec3h); return new(F32(), F32(), F32()); }
    public Vec4h ReadVec4h() { Expect(Tag.Vec4h); return new(F32(), F32(), F32(), F32()); }
    private double[] ReadDoubles(int n) => ReadPodArray<double>(n, F64);
    private float[] ReadFloats(int n) => ReadPodArray<float>(n, F32);
    public Matrix2d ReadMatrix2d() { Expect(Tag.Matrix2d); return new(ReadDoubles(4)); }
    public Matrix3d ReadMatrix3d() { Expect(Tag.Matrix3d); return new(ReadDoubles(9)); }
    public Matrix4d ReadMatrix4d() { Expect(Tag.Matrix4d); return new(ReadDoubles(16)); }
    public Matrix2f ReadMatrix2f() { Expect(Tag.Matrix2f); return new(ReadFloats(4)); }
    public Matrix3f ReadMatrix3f() { Expect(Tag.Matrix3f); return new(ReadFloats(9)); }
    public Matrix4f ReadMatrix4f() { Expect(Tag.Matrix4f); return new(ReadFloats(16)); }
    public Quatf ReadQuatf() { Expect(Tag.Quatf); float r = F32(); return new(r, new Vec3f(F32(), F32(), F32())); }
    public Quatd ReadQuatd() { Expect(Tag.Quatd); double r = F64(); return new(r, new Vec3d(F64(), F64(), F64())); }
    public Quath ReadQuath() { Expect(Tag.Quath); float r = F32(); return new(r, new Vec3h(F32(), F32(), F32())); }
    public Range1f ReadRange1f() { Expect(Tag.Range1f); return new(F32(), F32()); }
    public Range1d ReadRange1d() { Expect(Tag.Range1d); return new(F64(), F64()); }
    public Range2f ReadRange2f() { Expect(Tag.Range2f); return new(new Vec2f(F32(), F32()), new Vec2f(F32(), F32())); }
    public Range2d ReadRange2d() { Expect(Tag.Range2d); return new(new Vec2d(F64(), F64()), new Vec2d(F64(), F64())); }
    public Range3f ReadRange3f() { Expect(Tag.Range3f); return new(new Vec3f(F32(), F32(), F32()), new Vec3f(F32(), F32(), F32())); }
    public Range3d ReadRange3d() { Expect(Tag.Range3d); return new(new Vec3d(F64(), F64(), F64()), new Vec3d(F64(), F64(), F64())); }
    public Ray ReadRay() { Expect(Tag.Ray); return new(new Vec3d(F64(), F64(), F64()), new Vec3d(F64(), F64(), F64())); }

    public BBox3d ReadBBox3d()
    {
        Expect(Tag.BBox3d);
        var range = new Range3d(new Vec3d(F64(), F64(), F64()),
                                new Vec3d(F64(), F64(), F64()));
        return new BBox3d(range, new Matrix4d(ReadDoubles(16)));
    }
    public Interval ReadInterval()
    {
        Expect(Tag.Interval);
        double mn = F64(), mx = F64();
        return new Interval(mn, mx, RawByte() != 0, RawByte() != 0);
    }
    public PurposeInfo ReadPurposeInfo()
    {
        Expect(Tag.PurposeInfo);
        string purpose = Str();
        return new PurposeInfo(purpose, RawByte() != 0);
    }
    public IReadOnlyList<T> ReadList<T>(Func<T> readElem)
    {
        var t = ReadTag();
        if (t == Tag.None) return Array.Empty<T>();
        if (t != Tag.ValueArray) throw new InvalidDataException($"expected ValueArray, got {t}");
        int n = (int)U32();
        EnsureCount(n, 1, "list");  // each element writes at least a tag
        var list = new List<T>(n);
        for (int i = 0; i < n; i++) list.Add(readElem());
        return list;
    }
    public Dictionary<K, V> ReadMap<K, V>(Func<K> readKey, Func<V> readVal)
        where K : notnull
    {
        var t = ReadTag();
        if (t == Tag.None) return new Dictionary<K, V>();
        if (t != Tag.Dict) throw new InvalidDataException($"expected Dict, got {t}");
        int n = (int)U32();
        EnsureCount(n, 2, "map");
        var d = new Dictionary<K, V>(n);
        for (int i = 0; i < n; i++) d[readKey()] = readVal();
        return d;
    }
    public (A, B) ReadPair<A, B>(Func<A> ra, Func<B> rb)
    {
        Expect(Tag.Pair);
        A a = ra();
        B b = rb();
        return (a, b);
    }
    public T? ReadOptional<T>(Func<T> read) where T : struct
    {
        if (PeekTag() == Tag.None) { _pos++; return null; }
        return read();
    }
    public Dictionary<string, object?> ReadDict()
    {
        var t = ReadTag();
        if (t == Tag.None) return new Dictionary<string, object?>();
        if (t != Tag.Dict) throw new InvalidDataException($"expected Dict, got {t}");
        int n = (int)U32();
        EnsureCount(n, 5, "dict");  // u32 key length + at least a value tag
        var d = new Dictionary<string, object?>(n);
        for (int i = 0; i < n; i++) d[Str()] = ReadValue();
        return d;
    }

    /// <summary>For the array span/pooled APIs: if the next value is a
    /// VtArray, consume its header (Array tag, elem tag, count) and
    /// report the payload location without copying it. The payload
    /// pointer has the WireReader lifetime (Gate held, before the next
    /// shim call). Returns false (consuming nothing beyond a peek)
    /// when the value is not an array. Payload byte length is
    /// count * element wire size; the caller validates it against
    /// Remaining before forming a span.</summary>
    internal bool TryReadArrayHeader(out Tag elem, out int count,
                                     out byte* payload)
    {
        elem = Tag.None; count = 0; payload = null;
        if (PeekTag() != Tag.Array) return false;
        _pos++;
        elem = ReadTag();
        uint n = U32();
        if (n > int.MaxValue)
            throw new InvalidDataException($"VtArray count {n} too large");
        count = (int)n;
        payload = _p + _pos;
        return true;
    }

    /// <summary>Decode a VtValue (object) by its concrete tag.</summary>
    public object? ReadValue()
    {
        var tag = PeekTag();
        if (tag == Tag.None) { _pos++; return null; }
        if (tag == Tag.Array)
        {
            _pos++;
            var elem = ReadTag();
            uint count = U32();
            if (count > int.MaxValue)
                throw new InvalidDataException($"VtArray count {count} too large");
            return ReadValueArray(elem, (int)count);
        }
        if (tag == Tag.Dict) return ReadDict();
        return tag switch
        {
            Tag.Bool or Tag.Int32 or Tag.Int64 or Tag.UInt32 or Tag.UInt64
                or Tag.Float or Tag.Double => ReadNumericBoxed(tag),
            Tag.String => StringLike(),
            Tag.Token => new UsdToken(StringLike()),
            Tag.Path => new SdfPath(StringLike()),
            Tag.AssetPath => ReadAssetPath(),
            Tag.TimeCode => ReadTimeCode(),
            Tag.Unknown => new UsdUnknownValue(StringLikeUnknown()),
            Tag.Vec2f => ReadVec2f(), Tag.Vec3f => ReadVec3f(), Tag.Vec4f => ReadVec4f(),
            Tag.Vec2d => ReadVec2d(), Tag.Vec3d => ReadVec3d(), Tag.Vec4d => ReadVec4d(),
            Tag.Vec2i => ReadVec2i(), Tag.Vec3i => ReadVec3i(), Tag.Vec4i => ReadVec4i(),
            Tag.Vec2h => ReadVec2h(), Tag.Vec3h => ReadVec3h(), Tag.Vec4h => ReadVec4h(),
            Tag.Matrix2d => ReadMatrix2d(), Tag.Matrix3d => ReadMatrix3d(),
            Tag.Matrix4d => ReadMatrix4d(), Tag.Matrix2f => ReadMatrix2f(),
            Tag.Matrix3f => ReadMatrix3f(), Tag.Matrix4f => ReadMatrix4f(),
            Tag.Quatf => ReadQuatf(), Tag.Quatd => ReadQuatd(), Tag.Quath => ReadQuath(),
            Tag.Range1f => ReadRange1f(), Tag.Range1d => ReadRange1d(),
            Tag.Range2f => ReadRange2f(), Tag.Range2d => ReadRange2d(),
            Tag.Range3f => ReadRange3f(), Tag.Range3d => ReadRange3d(),
            Tag.BBox3d => ReadBBox3d(), Tag.Interval => ReadInterval(),
            _ => throw new InvalidDataException($"unknown VtValue tag {tag}"),
        };
    }

    private string StringLikeUnknown()
    {
        Expect(Tag.Unknown);
        return Str();
    }

    private object ReadNumericBoxed(Tag tag)
    {
        _pos++; // consume tag, read payload with exact type
        return tag switch
        {
            Tag.Bool => RawByte() != 0,
            Tag.Int32 => I32(),
            Tag.Int64 => I64(),
            Tag.UInt32 => U32(),
            Tag.UInt64 => U64(),
            Tag.Float => F32(),
            Tag.Double => F64(),
            _ => throw new InvalidDataException("numeric tag"),
        };
    }

    // POD array read: one memcpy when layout/endian allow (see PodLayout),
    // preserving exact bits (NaN payloads included). The fallback reads
    // element by element through `readOne`.
    private T[] ReadPodArray<T>(int count, Func<T> readOne) where T : unmanaged
    {
        if (PodLayout.Ok)
        {
            long bytes = (long)count * Unsafe.SizeOf<T>();
            if (bytes > Remaining)
                throw new InvalidDataException(
                    $"VtArray of {count} x {typeof(T).Name} exceeds remaining {Remaining} bytes");
            var a = new T[count];
            SpanAt(_pos, (int)bytes)
              .CopyTo(MemoryMarshal.AsBytes(a.AsSpan()));
            _pos += (int)bytes;
            return a;
        }
        EnsureCount(count, 1, "array");
        var arr = new T[count];
        for (int i = 0; i < count; i++) arr[i] = readOne();
        return arr;
    }

    private Array ReadValueArray(Tag elem, int count)
    {
        switch (elem)
        {
            // bool read memcpy: the shim (like our writer) emits normalized
            // 0/1 bytes, so the byte image is a valid bool[] image.
            case Tag.Bool:
                if (PodLayout.Ok)
                {
                    Ensure(count);
                    var a = new bool[count];
                    SpanAt(_pos, count)
                      .CopyTo(MemoryMarshal.AsBytes(a.AsSpan()));
                    _pos += count;
                    return a;
                }
                { var a = new bool[count]; for (int i = 0; i < count; i++) a[i] = RawByte() != 0; return a; }
            case Tag.Int32: return ReadPodArray(count, I32);
            case Tag.Int64: return ReadPodArray(count, I64);
            case Tag.UInt32: return ReadPodArray(count, U32);
            case Tag.UInt64: return ReadPodArray(count, U64);
            case Tag.Float: return ReadPodArray(count, F32);
            case Tag.Double: return ReadPodArray(count, F64);
            case Tag.String: EnsureCount(count, 4, "array"); { var a = new string[count]; for (int i = 0; i < count; i++) a[i] = Str(); return a; }
            case Tag.Token: EnsureCount(count, 4, "array"); { var a = new UsdToken[count]; for (int i = 0; i < count; i++) a[i] = new UsdToken(Str()); return a; }
            case Tag.Path: EnsureCount(count, 4, "array"); { var a = new SdfPath[count]; for (int i = 0; i < count; i++) a[i] = new SdfPath(Str()); return a; }
            case Tag.AssetPath: EnsureCount(count, 4, "array"); { var a = new UsdAssetPath[count]; for (int i = 0; i < count; i++) a[i] = new UsdAssetPath(Str()); return a; }
            case Tag.TimeCode: return ReadElemArray(count, () => new UsdTimeCode(F64()));
            case Tag.Vec2f: return ReadPodArray(count, () => new Vec2f(F32(), F32()));
            case Tag.Vec3f: return ReadPodArray(count, () => new Vec3f(F32(), F32(), F32()));
            case Tag.Vec4f: return ReadPodArray(count, () => new Vec4f(F32(), F32(), F32(), F32()));
            case Tag.Vec2d: return ReadPodArray(count, () => new Vec2d(F64(), F64()));
            case Tag.Vec3d: return ReadPodArray(count, () => new Vec3d(F64(), F64(), F64()));
            case Tag.Vec4d: return ReadPodArray(count, () => new Vec4d(F64(), F64(), F64(), F64()));
            case Tag.Vec2i: return ReadPodArray(count, () => new Vec2i(I32(), I32()));
            case Tag.Vec3i: return ReadPodArray(count, () => new Vec3i(I32(), I32(), I32()));
            case Tag.Vec4i: return ReadPodArray(count, () => new Vec4i(I32(), I32(), I32(), I32()));
            case Tag.Vec2h: return ReadElemArray(count, () => new Vec2h(F32(), F32()));
            case Tag.Vec3h: return ReadElemArray(count, () => new Vec3h(F32(), F32(), F32()));
            case Tag.Vec4h: return ReadElemArray(count, () => new Vec4h(F32(), F32(), F32(), F32()));
            case Tag.Matrix2d: return ReadElemArray(count, () => new Matrix2d(ReadDoubles(4)));
            case Tag.Matrix3d: return ReadElemArray(count, () => new Matrix3d(ReadDoubles(9)));
            case Tag.Matrix4d: return ReadElemArray(count, () => new Matrix4d(ReadDoubles(16)));
            case Tag.Matrix2f: return ReadElemArray(count, () => new Matrix2f(ReadFloats(4)));
            case Tag.Matrix3f: return ReadElemArray(count, () => new Matrix3f(ReadFloats(9)));
            case Tag.Matrix4f: return ReadElemArray(count, () => new Matrix4f(ReadFloats(16)));
            case Tag.Quatf: return ReadElemArray(count, () => { float r = F32(); return new Quatf(r, new Vec3f(F32(), F32(), F32())); });
            case Tag.Quatd: return ReadElemArray(count, () => { double r = F64(); return new Quatd(r, new Vec3d(F64(), F64(), F64())); });
            case Tag.Quath: return ReadElemArray(count, () => { float r = F32(); return new Quath(r, new Vec3h(F32(), F32(), F32())); });
            case Tag.Range1f: return ReadPodArray(count, () => new Range1f(F32(), F32()));
            case Tag.Range1d: return ReadPodArray(count, () => new Range1d(F64(), F64()));
            case Tag.Range2f: return ReadPodArray(count, () => new Range2f(new Vec2f(F32(), F32()), new Vec2f(F32(), F32())));
            case Tag.Range2d: return ReadPodArray(count, () => new Range2d(new Vec2d(F64(), F64()), new Vec2d(F64(), F64())));
            case Tag.Range3f: return ReadPodArray(count, () => new Range3f(new Vec3f(F32(), F32(), F32()), new Vec3f(F32(), F32(), F32())));
            case Tag.Range3d: return ReadPodArray(count, () => new Range3d(new Vec3d(F64(), F64(), F64()), new Vec3d(F64(), F64(), F64())));
            default: throw new InvalidDataException($"unknown VtArray elem tag {elem}");
        }
    }

    private T[] ReadElemArray<T>(int count, Func<T> read)
    {
        EnsureCount(count, 1, "array");
        var a = new T[count];
        for (int i = 0; i < count; i++) a[i] = read();
        return a;
    }
}
