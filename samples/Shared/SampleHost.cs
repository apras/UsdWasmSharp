using System.Collections;
using System.Globalization;

namespace UsdWasmSharp.Samples;

/// <summary>
/// 全サンプル共通の入口。WASM モジュールの初期化、失敗時の終了コード、
/// ハンドルのリーク確認だけを担当し、USD の操作は各サンプルに任せる。
/// </summary>
internal static class SampleHost
{
    internal static int Run(string name, string[] args, Action body)
    {
        // 小数点などの表示を環境によらず一定にする。
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

        string wasm = Option(args, "--wasm")
            ?? Environment.GetEnvironmentVariable("USDWASM_SAMPLE_WASM")
            ?? FindDefaultWasm()
            ?? throw new InvalidOperationException(
                "WASM module not found; pass --wasm <path> or set " +
                "USDWASM_SAMPLE_WASM (see samples/README.md)");
        string dataDir = Option(args, "--data")
            ?? Environment.GetEnvironmentVariable("USDWASM_SAMPLE_DATA")
            ?? Path.Combine(Directory.GetCurrentDirectory(),
                            "samples", "work", "preopen");
        string? cache = Option(args, "--cache")
            ?? Environment.GetEnvironmentVariable("USDWASM_SAMPLE_CACHE");

        Console.WriteLine($"== {name} ==");
        try
        {
            // dataDir はゲスト側では /data として見える。
            // UsdStage.OpenWasi("read-scene.usda") や
            // UsdStage.Open("/data/composition/root.usda") で使う。
            UsdRuntime.Initialize(new UsdOptions
            { WasmPath = wasm, DataDirectory = dataDir, ModuleCachePath = cache });
            body();

            // using を漏らしたラッパーがあれば、ここで気付ける。
            GC.Collect();
            GC.WaitForPendingFinalizers();
            SampleCheck.Equal(0, UsdRuntime.LiveHandleCount,
                              "live handle count after sample");
            Console.WriteLine($"PASS {name}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"FAIL {name}: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
        finally
        {
            UsdRuntime.Shutdown();
        }
    }

    private static string? Option(string[] args, string name)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    private static string? FindDefaultWasm()
    {
        string[] candidates =
        {
            // 開発ツリー: usd-wasm-fullapi/samples から見た v7 モジュール
            "../size-exp/v7-shim-oz-mirror.wasm",
            "../../size-exp/v7-shim-oz-mirror.wasm",
            // 公開リポジトリ: samples から見た配置先
            "../native/usd_fullapi.wasm",
            "../../native/usd_fullapi.wasm",
        };
        return candidates.Select(Path.GetFullPath).FirstOrDefault(File.Exists);
    }
}

/// <summary>サンプル内の期待値チェック。失敗したら例外で即座に止める。</summary>
internal static class SampleCheck
{
    internal static void That(bool condition, string what)
    {
        if (!condition)
            throw new InvalidOperationException($"check failed: {what}");
    }

    internal static void Equal<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException(
                $"check failed: {what}: expected <{expected}>, got <{actual}>");
    }

    internal static void Near(double expected, double actual, string what,
                              double tolerance = 1e-9)
    {
        if (Math.Abs(expected - actual) > tolerance)
            throw new InvalidOperationException(
                $"check failed: {what}: expected {expected}, got {actual}");
    }

    internal static void Sequence<T>(IEnumerable<T> expected,
                                     IEnumerable<T> actual, string what)
    {
        T[] e = expected.ToArray();
        T[] a = actual.ToArray();
        if (!e.SequenceEqual(a))
            throw new InvalidOperationException(
                $"check failed: {what}: expected [{string.Join(", ", e)}], " +
                $"got [{string.Join(", ", a)}]");
    }
}

/// <summary>サンプルで繰り返す小さな操作をまとめた補助関数。</summary>
internal static class SampleUtil
{
    /// <summary>型トークン ("double", "token", "float3[]" など) から属性を作る。</summary>
    internal static UsdAttribute CreateAttribute(
        UsdPrim prim, string name, string typeToken, bool custom = false)
    {
        using var typeName = SdfValueTypeName.FromToken(typeToken);
        return prim.CreateAttribute(name, typeName, custom);
    }

    /// <summary>値があるはずの属性を型付きで読む。</summary>
    internal static T GetRequired<T>(UsdAttribute attr)
    {
        SampleCheck.That(attr.Get(out object? value) && value is not null,
                         $"{attr.GetPath()} has a value");
        return value is T typed
            ? typed
            : (T)Convert.ChangeType(value!, typeof(T),
                                    CultureInfo.InvariantCulture);
    }

    /// <summary>属性値を表示用に整形する (配列・辞書・未知型にも対応)。</summary>
    internal static string FormatValue(object? value) => value switch
    {
        null => "<none>",
        string s => $"\"{s}\"",
        UsdUnknownValue unknown => $"<unknown type: {unknown.TypeName}>",
        Vec2f v => $"({v.X}, {v.Y})",
        Vec3f v => $"({v.X}, {v.Y}, {v.Z})",
        Vec4f v => $"({v.X}, {v.Y}, {v.Z}, {v.W})",
        Vec2d v => $"({v.X}, {v.Y})",
        Vec3d v => $"({v.X}, {v.Y}, {v.Z})",
        Vec4d v => $"({v.X}, {v.Y}, {v.Z}, {v.W})",
        Vec2i v => $"({v.X}, {v.Y})",
        Vec3i v => $"({v.X}, {v.Y}, {v.Z})",
        Vec4i v => $"({v.X}, {v.Y}, {v.Z}, {v.W})",
        Vec2h v => $"({v.X}, {v.Y})",
        Vec3h v => $"({v.X}, {v.Y}, {v.Z})",
        Vec4h v => $"({v.X}, {v.Y}, {v.Z}, {v.W})",
        IEnumerable<KeyValuePair<string, object?>> dict => "{" +
            string.Join(", ", dict
                .OrderBy(e => e.Key, StringComparer.Ordinal)
                .Select(e => $"{e.Key}={FormatValue(e.Value)}")) + "}",
        IDictionary dict => "{" + string.Join(", ",
            dict.Cast<DictionaryEntry>()
                .OrderBy(e => Convert.ToString(e.Key), StringComparer.Ordinal)
                .Select(e => $"{e.Key}={FormatValue(e.Value)}")) + "}",
        IEnumerable seq => "[" + string.Join(", ",
            seq.Cast<object?>().Select(FormatValue)) + "]",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
    };
}
