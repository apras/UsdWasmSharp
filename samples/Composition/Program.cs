// Composition: sublayer / reference / payload / variant の解決を見る。
//
// data/composition/root.usda が各 arc を持つ:
// - sublayer (sub.usda): SubPrim が追加される。Shared は root 側の
//   意見 (value=1) が sublayer (value=22) より強いので 1 のまま
// - reference (ref.usda): RefPrim 以下に RefChild が現れる
// - payload (payload.usda): Unload/Load で子 prim が消えたり現れたりする
// - variant "detail": low/high で value と子の有無が変わる
using UsdWasmSharp.Samples;

return SampleHost.Run("Composition", args, () =>
{
    // 相対パス参照を解決させるため、ゲスト側の絶対パスで開く。
    using var stage = UsdStage.Open("/data/composition/root.usda");
    SampleCheck.That(stage.IsValid(), "composition stage opened");

    double ReadValue(string primPath)
    {
        using var prim = stage.GetPrimAtPath(primPath);
        SampleCheck.That(prim.IsValid(), $"{primPath} exists");
        using var attr = prim.GetAttribute("value");
        return SampleUtil.GetRequired<double>(attr);
    }

    bool PrimExists(string primPath)
    {
        using var prim = stage.GetPrimAtPath(primPath);
        return prim.IsValid();
    }

    // sublayer と reference の解決結果。
    SampleCheck.Near(11, ReadValue("/World/SubPrim"), "sublayer SubPrim");
    SampleCheck.Near(1, ReadValue("/World/Shared"),
                     "local opinion beats sublayer");
    SampleCheck.Near(33, ReadValue("/World/RefPrim"), "reference root");
    SampleCheck.Near(44, ReadValue("/World/RefPrim/RefChild"),
                     "reference child");
    Console.WriteLine("sublayer: SubPrim=11, Shared=1 (local wins)");
    Console.WriteLine("reference: RefPrim=33, RefChild=44");

    // payload は最初ロード済み。Unload すると子が消える。
    using var payloadPrim = stage.GetPrimAtPath("/World/PayloadPrim");
    SampleCheck.That(payloadPrim.HasAuthoredPayloads(), "payload authored");
    SampleCheck.That(payloadPrim.IsLoaded(), "payload loaded initially");
    SampleCheck.Near(66, ReadValue("/World/PayloadPrim/PayloadChild"),
                     "payload child");
    stage.Unload("/World/PayloadPrim");
    SampleCheck.That(!payloadPrim.IsLoaded(), "payload unloaded");
    SampleCheck.That(!PrimExists("/World/PayloadPrim/PayloadChild"),
                     "payload child gone after Unload");
    using (var loaded = stage.Load("/World/PayloadPrim", 0))
        SampleCheck.Equal("/World/PayloadPrim", loaded.GetPath(),
                          "Load returns payload prim");
    SampleCheck.That(payloadPrim.IsLoaded(), "payload loaded again");
    SampleCheck.That(PrimExists("/World/PayloadPrim/PayloadChild"),
                     "payload child back after Load");
    Console.WriteLine("payload: unload hides PayloadChild, load restores it");

    // variant 選択で解決値と子の有無が切り替わる。
    using var variantPrim = stage.GetPrimAtPath("/World/VariantPrim");
    using var variantSets = variantPrim.GetVariantSets();
    using var detail = variantSets.GetVariantSet("detail");
    SampleCheck.Sequence(new[] { "high", "low" },
        detail.GetVariantNames().OrderBy(s => s, StringComparer.Ordinal),
        "variant names");

    SampleCheck.That(detail.SetVariantSelection("low"), "select low");
    SampleCheck.Near(77, ReadValue("/World/VariantPrim"), "variant low");
    SampleCheck.That(!PrimExists("/World/VariantPrim/HighChild"),
                     "HighChild absent in low");
    SampleCheck.That(detail.SetVariantSelection("high"), "select high");
    SampleCheck.Near(88, ReadValue("/World/VariantPrim"), "variant high");
    SampleCheck.Near(99, ReadValue("/World/VariantPrim/HighChild"),
                     "HighChild value");
    Console.WriteLine("variant detail: low=77 (no HighChild), " +
                      "high=88 (HighChild=99)");
});
