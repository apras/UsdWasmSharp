// TimeSamples: 時刻付き属性を書き、補間込みで読み戻す。
//
// ポイント:
// - Set(value, new UsdTimeCode(t)) で時刻サンプルを打つ
// - Get(out value, timeCode) で任意時刻の値を読む
// - 補間は linear (1) と held (0)。enum は int で渡す
using UsdWasmSharp.Samples;

return SampleHost.Run("TimeSamples", args, () =>
{
    using var stage = UsdStage.CreateInMemory();
    stage.SetStartTimeCode(0);
    stage.SetEndTimeCode(20);
    stage.SetTimeCodesPerSecond(24);
    stage.SetInterpolationType(UsdInterpolationType.UsdInterpolationTypeLinear);

    using var prim = stage.DefinePrim("/Animated", "Xform");
    using var height = SampleUtil.CreateAttribute(prim, "height", "double");
    SampleCheck.That(height.Set(0.0, new UsdTimeCode(0)), "height@0");
    SampleCheck.That(height.Set(100.0, new UsdTimeCode(10)), "height@10");
    SampleCheck.That(height.Set(50.0, new UsdTimeCode(20)), "height@20");

    double HeightAt(double time)
    {
        SampleCheck.That(height.Get(out object? value, new UsdTimeCode(time)),
                         $"height at {time} has value");
        return Convert.ToDouble(value);
    }

    // 線形補間: 0→100→50 の途中が読める。範囲外は端の値に張り付く。
    foreach (var (time, expected) in new[]
             { (-5.0, 0.0), (0.0, 0.0), (5.0, 50.0), (10.0, 100.0),
               (15.0, 75.0), (20.0, 50.0), (25.0, 50.0) })
    {
        double actual = HeightAt(time);
        SampleCheck.Near(expected, actual, $"height at {time}");
        Console.WriteLine($"height @ {time,4:0} = {actual:0.0}");
    }

    height.GetTimeSamples(out var times);
    SampleCheck.Sequence(new[] { 0.0, 10.0, 20.0 }, times, "time samples");
    SampleCheck.Equal(3L, (long)height.GetNumTimeSamples(), "num time samples");
    SampleCheck.That(height.ValueMightBeTimeVarying(),
                     "height might be time varying");

    // token のような離散値は、補間しても直前のサンプルが返る。
    using var state = SampleUtil.CreateAttribute(prim, "state", "token");
    SampleCheck.That(state.Set(new UsdToken("idle"), new UsdTimeCode(0)),
                     "state@0");
    SampleCheck.That(state.Set(new UsdToken("jump"), new UsdTimeCode(10)),
                     "state@10");
    SampleCheck.That(state.Get(out object? at5, new UsdTimeCode(5)),
                     "state at 5 has value");
    SampleCheck.Equal(new UsdToken("idle"), (UsdToken)at5!, "state at 5");
    Console.WriteLine("state @ 5 = idle (discrete values hold)");

    // held 補間に切り替えると、数値も直前のサンプルになる。
    stage.SetInterpolationType(UsdInterpolationType.UsdInterpolationTypeHeld);
    SampleCheck.Near(0, HeightAt(5), "held height at 5");
    Console.WriteLine("held interpolation: height @ 5 = 0.0");
});
