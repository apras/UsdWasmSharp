// ImagingStage: the public entry point. A stage is held as bytes on
// the host and extracted in one batch call; there is no live object
// graph shared with the core UsdWasmSharp runtime (the imaging module
// is a separate WASM instance with its own stage).
using System.Text.Json;

namespace UsdWasmSharp.Imaging;

/// <summary>Imaging モジュールで開いたステージ。抽出は
/// <see cref="Extract"/> の一括呼び出しで行う。</summary>
public sealed class ImagingStage
{
    private readonly byte[] _bytes;
    private readonly string _extension;

    private ImagingStage(byte[] bytes, string extension)
    {
        _bytes = bytes;
        _extension = extension;
    }

    /// <summary>ファイルからステージを開く (.usda / .usdc / .usd)。
    /// 単一ファイル形式が対象で、外部参照を含むステージは参照先が
    /// 解決できず open に失敗するか未解決として返る。</summary>
    public static ImagingStage Open(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        string ext = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        if (ext.Length == 0)
            throw new ArgumentException(
                "stage path needs an extension (.usda/.usdc/.usd)", nameof(path));
        return new ImagingStage(File.ReadAllBytes(path), ext);
    }

    /// <summary>メモリ上のステージバイト列を開く。</summary>
    public static ImagingStage OpenBytes(byte[] bytes, string extension)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        ArgumentException.ThrowIfNullOrEmpty(extension);
        return new ImagingStage(bytes,
                                extension.TrimStart('.').ToLowerInvariant());
    }

    /// <summary>Hydra 経由でシーンを抽出する。抽出対象外の prim は
    /// 結果の <see cref="ExtractedScene.Unsupported"/> に理由付きで入る
    /// (黙って落とすことはしない)。</summary>
    public ExtractedScene Extract() =>
        ImagingRuntime.Extract(_bytes, _extension);
}

/// <summary>抽出結果に対する型付きの見方 (生成モデルの partial 拡張)。</summary>
public sealed partial record ExtractedCamera
{
    /// <summary>焦点距離 (mm)。抽出値は Hydra のシーン単位なので
    /// USD の authored 値 (mm) へ戻したもの。</summary>
    public double FocalLengthMillimeters => FocalLength * 10.0;

    /// <summary>水平アパーチャ (mm)。</summary>
    public double HorizontalApertureMillimeters => HorizontalAperture * 10.0;

    /// <summary>垂直アパーチャ (mm)。</summary>
    public double VerticalApertureMillimeters => VerticalAperture * 10.0;
}

/// <summary>マテリアルの UsdPreviewSurface パラメータ (型付きビュー)。
/// 値が無い項目は null で、推測で埋めることはしない。</summary>
public sealed record PreviewSurfaceParameters(
    double[]? DiffuseColor,
    double[]? EmissiveColor,
    double[]? SpecularColor,
    double? Roughness,
    double? Metallic,
    double? Opacity,
    double? OpacityThreshold,
    double? Ior,
    double? Clearcoat,
    double? ClearcoatRoughness,
    double? Displacement);

/// <summary>抽出結果への便利アクセサ。</summary>
public static class ImagingConvenience
{
    /// <summary>マテリアルから UsdPreviewSurface ノードを探し、
    /// パラメータを型付きで返す。ノードが無ければ null。</summary>
    public static PreviewSurfaceParameters? PreviewSurface(
        this ExtractedMaterial material)
    {
        ArgumentNullException.ThrowIfNull(material);
        foreach (var network in material.Networks.Values)
        foreach (var node in network.Nodes)
        {
            if (node.Identifier != "UsdPreviewSurface") continue;
            var p = node.Parameters;
            return new PreviewSurfaceParameters(
                DiffuseColor: Vec(p, "diffuseColor"),
                EmissiveColor: Vec(p, "emissiveColor"),
                SpecularColor: Vec(p, "specularColor"),
                Roughness: Num(p, "roughness"),
                Metallic: Num(p, "metallic"),
                Opacity: Num(p, "opacity"),
                OpacityThreshold: Num(p, "opacityThreshold"),
                Ior: Num(p, "ior"),
                Clearcoat: Num(p, "clearcoat"),
                ClearcoatRoughness: Num(p, "clearcoatRoughness"),
                Displacement: Num(p, "displacement"));
        }
        return null;
    }

    /// <summary>パスでマテリアルを引く (無ければ null)。</summary>
    public static ExtractedMaterial? FindMaterial(
        this ExtractedScene scene, string path) =>
        scene.Materials.FirstOrDefault(m => m.Path == path);

    private static double[]? Vec(
        IReadOnlyDictionary<string, JsonElement> p, string name) =>
        p.TryGetValue(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Select(x => x.GetDouble()).ToArray()
            : null;

    private static double? Num(
        IReadOnlyDictionary<string, JsonElement> p, string name) =>
        p.TryGetValue(name, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetDouble() : null;
}
