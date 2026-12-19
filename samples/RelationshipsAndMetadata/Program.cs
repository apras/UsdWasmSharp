// RelationshipsAndMetadata: relationship の target とメタデータ。
//
// ポイント:
// - relationship は値ではなく「他の prim への参照」を保持する
// - AddTarget / RemoveTarget / SetTargets で編集し、GetTargets で読む
// - prim メタデータ (comment など) と customData は別物
// - レイヤー全体の情報は customLayerData に入れられる
using UsdWasmSharp.Samples;

return SampleHost.Run("RelationshipsAndMetadata", args, () =>
{
    using var stage = UsdStage.CreateInMemory();
    using var root = stage.DefinePrim("/Scene", "Xform");
    foreach (string name in new[] { "Hero", "Prop", "Backdrop" })
        stage.DefinePrim("/Scene/" + name, "Xform").Dispose();

    using var holder = stage.DefinePrim("/Scene/Holder", "Scope");
    using var rel = holder.CreateRelationship("focusTargets");

    string[] Targets()
    {
        rel.GetTargets(out var targets);
        return targets.ToArray();
    }

    SampleCheck.That(rel.AddTarget("/Scene/Hero"), "AddTarget Hero");
    SampleCheck.That(rel.AddTarget("/Scene/Prop"), "AddTarget Prop");
    SampleCheck.Sequence(new[] { "/Scene/Hero", "/Scene/Prop" }, Targets(),
                         "targets after add");
    SampleCheck.That(rel.RemoveTarget("/Scene/Hero"), "RemoveTarget Hero");
    SampleCheck.Sequence(new[] { "/Scene/Prop" }, Targets(),
                         "targets after remove");
    SampleCheck.That(rel.SetTargets(new[] { "/Scene/Backdrop", "/Scene/Hero" }),
                     "SetTargets");
    SampleCheck.Sequence(new[] { "/Scene/Backdrop", "/Scene/Hero" },
                         Targets(), "targets after set");
    SampleCheck.That(rel.HasAuthoredTargets(), "has authored targets");
    Console.WriteLine("focusTargets = [/Scene/Backdrop, /Scene/Hero]");

    // prim メタデータ: comment は標準メタデータ、customData は自由な辞書。
    SampleCheck.That(holder.SetMetadata("comment", "camera focus group"),
                     "SetMetadata comment");
    holder.SetCustomDataByKey("owner", "layout-team");
    holder.SetCustomDataByKey("priority", 3L);
    holder.SetCustomDataByKey("reviewed", true);

    SampleCheck.That(holder.GetMetadata("comment", out object? comment),
                     "GetMetadata comment");
    SampleCheck.Equal("camera focus group", (string)comment!, "comment");
    var customData = holder.GetCustomData();
    SampleCheck.Equal("layout-team", (string)customData["owner"]!,
                      "customData owner");
    SampleCheck.Equal(3L, Convert.ToInt64(customData["priority"]),
                      "customData priority");
    SampleCheck.Equal(true, (bool)customData["reviewed"]!,
                      "customData reviewed");
    Console.WriteLine("Holder comment = \"camera focus group\"");
    // GetCustomData() にはスキーマ由来の項目も混ざるため、
    // ここでは自分で入れたキーだけを表示する。
    Console.WriteLine(
        $"Holder customData owner={customData["owner"]}, " +
        $"priority={customData["priority"]}, " +
        $"reviewed={customData["reviewed"]}");

    // ステージ (ルートレイヤー) 側のメタデータ。
    SampleCheck.That(stage.SetMetadata("comment", "sample stage"),
                     "stage SetMetadata comment");
    SampleCheck.That(stage.GetMetadata("comment", out object? stageComment),
                     "stage GetMetadata comment");
    SampleCheck.Equal("sample stage", (string)stageComment!, "stage comment");

    using var layer = stage.GetRootLayer();
    layer.SetCustomLayerData(new Dictionary<string, object?>
    {
        ["author"] = "UsdWasmSharp samples",
        ["version"] = 1L,
    });
    var layerData = layer.GetCustomLayerData();
    SampleCheck.Equal("UsdWasmSharp samples", (string)layerData["author"]!,
                      "customLayerData author");
    SampleCheck.Equal(1L, Convert.ToInt64(layerData["version"]),
                      "customLayerData version");
    Console.WriteLine("customLayerData = " +
                      SampleUtil.FormatValue(layerData));
});
