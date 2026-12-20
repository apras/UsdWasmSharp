// MaterialsAndLights: UsdShade のマテリアル網と UsdLux のライト。
//
// ポイント:
// - Shader の id に "UsdPreviewSurface" を入れ、入力に値を設定する
// - Material の surface 出力を Shader の surface 出力へ接続する
// - テクスチャ Shader の出力を入力へ接続することもできる
// - MaterialBindingAPI でジオメトリへマテリアルを割り当てる
using UsdWasmSharp.Samples;

return SampleHost.Run("MaterialsAndLights", args, () =>
{
    using var stage = UsdStage.CreateInMemory();
    using var world = stage.DefinePrim("/World", "Xform");

    // 割り当て先のジオメトリ。
    using (var cube = UsdGeomCube.Define(stage, "/World/Cube"))
    using (var size = cube.CreateSizeAttr())
        SampleCheck.That(size.Set(2.0), "Cube.size Set");

    using var material = UsdShadeMaterial.Define(stage, "/World/Mat");
    using var shader = UsdShadeShader.Define(stage, "/World/Mat/Shader");
    using var texture = UsdShadeShader.Define(stage, "/World/Mat/Tex");

    using (var id = shader.CreateIdAttr())
        SampleCheck.That(id.Set(new UsdToken("UsdPreviewSurface")),
                         "shader id Set");
    using (var texId = texture.CreateIdAttr())
        SampleCheck.That(texId.Set(new UsdToken("UsdUVTexture")),
                         "texture id Set");

    // 入力は型トークン付きで作る。color3f は Vec3f で渡す。
    using var colorType = SdfValueTypeName.FromToken("color3f");
    using var diffuse = shader.CreateInput("diffuseColor", colorType);
    SampleCheck.That(diffuse.Set(new Vec3f(0.8f, 0.2f, 0.1f)),
                     "diffuseColor Set");
    using var floatType = SdfValueTypeName.FromToken("float");
    using var roughness = shader.CreateInput("roughness", floatType);
    SampleCheck.That(roughness.Set(0.35f), "roughness Set");

    // テクスチャの rgb 出力を specularColor 入力へ接続する。
    using var float3Type = SdfValueTypeName.FromToken("float3");
    using var texRgb = texture.CreateOutput("rgb", float3Type);
    using var specular = shader.CreateInput("specularColor", colorType);
    SampleCheck.That(specular.ConnectToSource(texRgb),
                     "specularColor connect to texture");
    bool hasSpecular = specular.GetConnectedSource(
        out UsdShadeConnectableAPI specularSource,
        out string specularName, out UsdShadeAttributeType specularType);
    using (specularSource)
    {
        SampleCheck.That(hasSpecular, "specularColor has source");
        using var sourcePrim = specularSource.GetPrim();
        SampleCheck.Equal("/World/Mat/Tex", sourcePrim.GetPath(),
                          "specular source prim");
        SampleCheck.Equal("rgb", specularName, "specular source name");
        // UsdShadeAttributeType: Input=1, Output=2 (enum は int で返る)
        SampleCheck.Equal(UsdShadeAttributeType.Output, specularType, "specular source type is Output");
    }

    // Material の surface 出力を Shader へつなぐ。
    using var tokenType = SdfValueTypeName.FromToken("token");
    using var shaderSurface = shader.CreateOutput("surface", tokenType);
    using var materialSurface = material.CreateSurfaceOutput();
    SampleCheck.That(materialSurface.ConnectToSource(shaderSurface),
                     "material surface connect");
    bool hasSurface = materialSurface.GetConnectedSource(
        out UsdShadeConnectableAPI surfaceSource,
        out string surfaceName, out UsdShadeAttributeType surfaceType);
    using (surfaceSource)
    {
        SampleCheck.That(hasSurface, "material surface has source");
        using var sourcePrim = surfaceSource.GetPrim();
        SampleCheck.Equal("/World/Mat/Shader", sourcePrim.GetPath(),
                          "surface source prim");
        SampleCheck.Equal("surface", surfaceName, "surface source name");
        SampleCheck.Equal(UsdShadeAttributeType.Output, surfaceType, "surface source type is Output");
    }

    // Cube へマテリアルを割り当て、解決結果を読み戻す。
    using var cubePrim = stage.GetPrimAtPath("/World/Cube");
    using var binding = UsdShadeMaterialBindingAPI.Apply(cubePrim);
    SampleCheck.That(binding.Bind(material), "bind material to Cube");
    using (var bound = binding.ComputeBoundMaterial())
    using (var boundPrim = bound.GetPrim())
        SampleCheck.Equal("/World/Mat", boundPrim.GetPath(),
                          "bound material path");

    // 入力値を読み戻す (GetAttr で通常の属性として読める)。
    using (var diffuseAttr = diffuse.GetAttr())
        SampleCheck.Equal(new Vec3f(0.8f, 0.2f, 0.1f),
                          SampleUtil.GetRequired<Vec3f>(diffuseAttr),
                          "diffuseColor read back");
    using (var roughnessAttr = roughness.GetAttr())
        SampleCheck.Near(0.35, SampleUtil.GetRequired<float>(roughnessAttr),
                         "roughness read back", 1e-6);
    Console.WriteLine("material: /World/Mat bound to /World/Cube");
    Console.WriteLine("diffuseColor=(0.8, 0.2, 0.1), roughness=0.35, " +
                      "specularColor <- Tex.rgb");

    // UsdLux の球ライト。共通項目は LightAPI からも触れる。
    using var light = UsdLuxSphereLight.Define(stage, "/World/KeyLight");
    using (var intensity = light.CreateIntensityAttr())
        SampleCheck.That(intensity.Set(2.5f), "light intensity Set");
    using (var color = light.CreateColorAttr())
        SampleCheck.That(color.Set(new Vec3f(1.0f, 0.8f, 0.6f)),
                         "light color Set");
    using (var radius = light.CreateRadiusAttr())
        SampleCheck.That(radius.Set(0.5f), "light radius Set");
    using (var api = light.LightAPI())
    using (var exposure = api.CreateExposureAttr())
        SampleCheck.That(exposure.Set(1.5f), "light exposure Set");

    using (var intensity = light.GetIntensityAttr())
        SampleCheck.Near(2.5, SampleUtil.GetRequired<float>(intensity),
                         "light intensity read back", 1e-6);
    Console.WriteLine("light: /World/KeyLight intensity=2.5, " +
                      "color=(1, 0.8, 0.6), radius=0.5, exposure=1.5");
});
