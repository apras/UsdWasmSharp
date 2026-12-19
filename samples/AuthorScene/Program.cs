// AuthorScene: メモリ上でシーンを作り、USDA に書き出して読み直す。
//
// ポイント:
// - スキーマクラス (UsdGeomCube など) の Define で prim を作る
// - Create*Attr で属性を作って Set する
// - スキーマに無い属性は CreateAttribute で custom 属性として足せる
// - Export 先はゲスト側パス (/data/...)。ホストへ戻すには
//   UsdRuntime.SyncDataDir() を呼ぶ
using UsdWasmSharp.Samples;

return SampleHost.Run("AuthorScene", args, () =>
{
    using (var stage = UsdStage.CreateInMemory())
    {
        using var world = UsdGeomXform.Define(stage, "/World");
        using var worldPrim = world.GetPrim();
        stage.SetDefaultPrim(worldPrim);

        // Xform の移動は XformCommonAPI が手軽。
        using (var xform = new UsdGeomXformCommonAPI(worldPrim))
            SampleCheck.That(xform.SetTranslate(new Vec3d(1, 2, 3)),
                             "SetTranslate");

        using (var cube = UsdGeomCube.Define(stage, "/World/Cube"))
        {
            using (var size = cube.CreateSizeAttr())
                SampleCheck.That(size.Set(3.5), "Cube.size Set");
            using (var extent = cube.CreateExtentAttr())
                SampleCheck.That(extent.Set(new[]
                {
                    new Vec3f(-1.75f, -1.75f, -1.75f),
                    new Vec3f(1.75f, 1.75f, 1.75f),
                }), "Cube.extent Set");

            using var cubePrim = cube.GetPrim();
            using var score = SampleUtil.CreateAttribute(
                cubePrim, "score", "double", custom: true);
            SampleCheck.That(score.IsCustom(), "score is custom");
            SampleCheck.That(score.Set(42.5), "score Set");
            using var label = SampleUtil.CreateAttribute(
                cubePrim, "label", "token", custom: true);
            SampleCheck.That(label.Set(new UsdToken("authored-cube")),
                             "label Set");
        }

        using (var sphere = UsdGeomSphere.Define(stage, "/World/Sphere"))
        using (var radius = sphere.CreateRadiusAttr())
            SampleCheck.That(radius.Set(1.25), "Sphere.radius Set");

        using (var mesh = UsdGeomMesh.Define(stage, "/World/Quad"))
        {
            using (var points = mesh.CreatePointsAttr())
                SampleCheck.That(points.Set(new[]
                {
                    new Vec3f(0, 0, 0), new Vec3f(2, 0, 0),
                    new Vec3f(2, 1, 0), new Vec3f(0, 1, 0),
                }), "Mesh.points Set");
            using (var counts = mesh.CreateFaceVertexCountsAttr())
                SampleCheck.That(counts.Set(new[] { 4 }),
                                 "Mesh.faceVertexCounts Set");
            using (var indices = mesh.CreateFaceVertexIndicesAttr())
                SampleCheck.That(indices.Set(new[] { 0, 1, 2, 3 }),
                                 "Mesh.faceVertexIndices Set");
            using (var extent = mesh.CreateExtentAttr())
                SampleCheck.That(extent.Set(new[]
                {
                    new Vec3f(0, 0, 0), new Vec3f(2, 1, 0),
                }), "Mesh.extent Set");
            SampleCheck.Equal(1L, (long)mesh.GetFaceCount(), "Mesh face count");
        }

        // 文字列として取り出すこともできる。
        SampleCheck.That(stage.ExportToString(out string usda),
                         "ExportToString");
        SampleCheck.That(usda.Contains("authored-cube"),
                         "exported USDA contains label");

        // ファイルへ書き出し、ホスト側 dataDir へ同期する。
        SampleCheck.That(stage.Export("/data/work/authored.usda"),
                         "Export USDA file");
        int synced = UsdRuntime.SyncDataDir();
        SampleCheck.That(synced >= 1, $"SyncDataDir wrote files ({synced})");
        Console.WriteLine("authored: /World/Cube, /World/Sphere, /World/Quad");
        Console.WriteLine("exported: work/authored.usda");
    }

    // 書き出したファイルを読み直して値を確認する。
    using var reopened = UsdStage.OpenWasi("work/authored.usda");
    using var cubePrim2 = reopened.GetPrimAtPath("/World/Cube");
    using var cube2 = new UsdGeomCube(cubePrim2);
    using var size2 = cube2.GetSizeAttr();
    SampleCheck.Near(3.5, SampleUtil.GetRequired<double>(size2),
                     "reopened Cube.size");
    using var score2 = cubePrim2.GetAttribute("score");
    SampleCheck.Near(42.5, SampleUtil.GetRequired<double>(score2),
                     "reopened Cube.score");
    using var spherePrim = reopened.GetPrimAtPath("/World/Sphere");
    using var sphere2 = new UsdGeomSphere(spherePrim);
    using var radius2 = sphere2.GetRadiusAttr();
    SampleCheck.Near(1.25, SampleUtil.GetRequired<double>(radius2),
                     "reopened Sphere.radius");
    Console.WriteLine("reopened: Cube.size = 3.5, score = 42.5, " +
                      "Sphere.radius = 1.25");
});
