// ReadScene: USD ファイルを開き、prim ツリーと属性値を表示する。
//
// ポイント:
// - UsdStage.OpenWasi は、初期化時に渡した dataDir の相対パスで開く
// - TraverseAll が返す prim はすべて using で破棄する
// - 属性値は object? で受け取り、型で振り分けるのが基本形
using UsdWasmSharp.Samples;

return SampleHost.Run("ReadScene", args, () =>
{
    using var stage = UsdStage.OpenWasi("read-scene.usda");
    SampleCheck.That(stage.IsValid(), "stage opened");

    var paths = new List<string>();
    foreach (UsdPrim prim in stage.TraverseAll())
    {
        using (prim)
        {
            string path = prim.GetPath();
            paths.Add(path);

            // パスの深さでインデントしてツリーらしく表示する。
            int depth = path.Count(c => c == '/') - 1;
            Console.WriteLine(
                $"{new string(' ', depth * 2)}{path} ({prim.GetTypeName()})");

            // GetAuthoredAttributes はファイルに書かれた属性だけを返す。
            // (GetAttributes はスキーマのフォールバック属性も含む)
            // 属性名順にそろえると、出力が毎回同じ順序になる。
            var attrs = prim.GetAuthoredAttributes()
                .Select(attr => (Name: attr.GetName(), Attr: attr))
                .OrderBy(x => x.Name, StringComparer.Ordinal)
                .ToList();
            foreach (var (name, attr) in attrs)
            {
                using (attr)
                using (var typeName = attr.GetTypeName())
                {
                    bool hasValue = attr.Get(out object? value);
                    Console.WriteLine(
                        $"{new string(' ', depth * 2 + 2)}{name}" +
                        $" <{typeName.GetAsToken()}> = " +
                        (hasValue ? SampleUtil.FormatValue(value) : "<no value>"));
                }
            }
        }
    }

    SampleCheck.Sequence(
        new[] { "/World", "/World/Cube", "/World/Sphere", "/World/Quad" },
        paths, "prim paths");

    // 型付きで読む場合は Get<T>() が使える。
    using var cubePrim = stage.GetPrimAtPath("/World/Cube");
    using var cube = new UsdGeomCube(cubePrim);
    using var size = cube.GetSizeAttr();
    SampleCheck.Near(2.5, SampleUtil.GetRequired<double>(size), "Cube.size");

    using var score = cubePrim.GetAttribute("score");
    SampleCheck.Near(12.5, SampleUtil.GetRequired<double>(score),
                     "Cube.score (custom attribute)");
    using var label = cubePrim.GetAttribute("label");
    SampleCheck.Equal(new UsdToken("hero-cube"),
                      SampleUtil.GetRequired<UsdToken>(label), "Cube.label");

    Console.WriteLine("Cube.size = 2.5, score = 12.5, label = hero-cube");
});
