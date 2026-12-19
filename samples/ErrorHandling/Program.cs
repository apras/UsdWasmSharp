// ErrorHandling: 失敗の形を知っておくためのサンプル。
//
// ポイント:
// - 存在しない prim / 属性は例外ではなく IsValid() == false で返る
// - Dispose 済みラッパーの使用は ObjectDisposedException
// - C++ 側の例外は UsdException に変換され、プロセスは生き続ける
// - 未対応の値型は UsdUnknownValue に劣化し、クラッシュしない
using UsdWasmSharp.Samples;

return SampleHost.Run("ErrorHandling", args, () =>
{
    // 後続の操作がまだ動くことを確認する小さなヘルパー。
    bool StageStillWorks()
    {
        using var stage = UsdStage.CreateInMemory();
        using var cube = UsdGeomCube.Define(stage, "/World/Cube");
        using var size = cube.CreateSizeAttr();
        return size.Set(2.0) && SampleUtil.GetRequired<double>(size) == 2.0;
    }

    // 1) Dispose 済みラッパー: 二重 Dispose は無害、使用は例外。
    using (var stage = UsdStage.CreateInMemory())
    {
        var prim = stage.DefinePrim("/World/X", "Xform");
        prim.Dispose();
        prim.Dispose(); // no-op
        try
        {
            prim.GetPath();
            throw new InvalidOperationException("expected ObjectDisposedException");
        }
        catch (ObjectDisposedException)
        {
            Console.WriteLine("disposed prim use -> ObjectDisposedException");
        }
    }

    using (var stage = UsdStage.CreateInMemory())
    {
        // 2) 存在しない prim / 属性は invalid ハンドルで返る。
        using var missingPrim = stage.GetPrimAtPath("/Nope/Nothing");
        SampleCheck.That(!missingPrim.IsValid(), "missing prim is invalid");
        Console.WriteLine("missing prim -> IsValid() == false");

        using var prim = stage.DefinePrim("/World/X", "Xform");
        using var missingAttr = prim.GetAttribute("nope");
        SampleCheck.That(!missingAttr.IsValid(), "missing attr is invalid");
        SampleCheck.That(!missingAttr.Get(out object? missingValue) &&
                         missingValue is null,
                         "missing attr Get returns false");
        Console.WriteLine("missing attribute -> IsValid() == false, " +
                          "Get() == false");

        // 3) 型違いの Set は失敗し、元の値は変わらない。
        using var score = SampleUtil.CreateAttribute(prim, "score", "double");
        SampleCheck.That(score.Set(1.5), "score Set");
        bool wrongTypeAccepted;
        try { wrongTypeAccepted = score.Set(new UsdToken("nope")); }
        catch (UsdException) { wrongTypeAccepted = false; }
        SampleCheck.That(!wrongTypeAccepted, "wrong-type Set rejected");
        SampleCheck.Near(1.5, SampleUtil.GetRequired<double>(score),
                         "score unchanged after wrong-type Set");
        Console.WriteLine("wrong-type Set -> rejected, value unchanged");
    }

    // 4) C++ 例外は UsdException になり、その後も普通に使える。
    try
    {
        SdfValueTypeName.FromToken("definitelyNotAType").Dispose();
        throw new InvalidOperationException("expected UsdException");
    }
    catch (UsdException)
    {
        Console.WriteLine("unknown type token -> UsdException");
    }
    SampleCheck.That(StageStillWorks(), "runtime works after UsdException");

    try
    {
        UsdStage.OpenWasi("does-not-exist.usdc").Dispose();
        throw new InvalidOperationException("expected UsdException");
    }
    catch (UsdException)
    {
        Console.WriteLine("missing file -> UsdException");
    }
    SampleCheck.That(StageStillWorks(), "runtime works after missing file");

    // 5) 未対応型 (uchar) は UsdUnknownValue、half は float で読める。
    using (var stage = UsdStage.OpenWasi("types.usda"))
    {
        using var prim = stage.GetPrimAtPath("/Types");
        using var half = prim.GetAttribute("halfVal");
        SampleCheck.That(half.Get(out object? halfValue), "half Get");
        SampleCheck.That(halfValue is float f && f == 1.5f,
                         "half reads as float 1.5");
        Console.WriteLine($"halfVal -> {SampleUtil.FormatValue(halfValue)} " +
                          "(float)");

        using var uchar = prim.GetAttribute("ucharVal");
        SampleCheck.That(uchar.Get(out object? ucharValue), "uchar Get");
        SampleCheck.That(ucharValue is UsdUnknownValue,
                         "uchar degrades to UsdUnknownValue");
        Console.WriteLine($"ucharVal -> {SampleUtil.FormatValue(ucharValue)}");
    }

    SampleCheck.That(StageStillWorks(), "runtime works at end");
    Console.WriteLine("runtime still works after every failure above");
});
