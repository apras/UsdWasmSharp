// ParallelPool: UsdRuntimePool で独立した作業を並列処理する。
//
// ポイント:
// - WASM モジュール自体は単一スレッドなので、1つのランタイムへの
//   呼び出しは直列化される。並列化は「インスタンスを複数持つ」形
// - コンパイル済みモジュールは共有されるので、プール作成は安い
//   (インスタンス化のみ、1つ数ms)
// - ハンドルは作成したインスタンス専用。リースの外や別リースで
//   使うと InvalidOperationException になる (Dispose だけは例外)
// - メモリはインスタンス数に比例する。コア数を超えても得はない
using UsdWasmSharp.Samples;

return SampleHost.Run("ParallelPool", args, () =>
{
    // 読み取り対象のバイト列はホスト側で用意して各ジョブで共有する。
    // (dataDir のミラーはインスタンスごとに独立するので、並列作業では
    //  OpenBuffer か、インスタンスごとの別ディレクトリが素直)
    string? dataArg = null;
    for (int i = 0; i + 1 < args.Length; i++)
        if (args[i] == "--data") dataArg = args[i + 1];
    string dataDir = dataArg
        ?? Environment.GetEnvironmentVariable("USDWASM_SAMPLE_DATA")
        ?? Path.Combine(Directory.GetCurrentDirectory(),
                        "samples", "work", "preopen");
    byte[] scene = File.ReadAllBytes(
        Path.Combine(dataDir, "read-scene.usda"));

    using var pool = UsdRuntimePool.Create(4);
    Console.WriteLine(
        $"pool instances: {pool.Count}, startup ms: " +
        string.Join(",", pool.InstanceStartupMilliseconds));

    // 16 件の独立ジョブを 4 インスタンスで並列実行する。
    // pool.Run の中では通常の API がそのまま使える。
    var results = new (int Prims, double CubeSize)[16];
    Parallel.For(0, results.Length, i =>
    {
        results[i] = pool.Run(() =>
        {
            using var stage = UsdStage.OpenBuffer(scene, "usda");
            var batch = stage.ReadBatch();
            double cubeSize = batch.Attributes
                .Where(a => a.Name == "size" && a.Value is double)
                .Select(a => (double)a.Value!)
                .First();
            return (batch.Prims.Count, cubeSize);
        });
    });
    SampleCheck.That(
        results.All(r => r.Prims == 4 && r.CubeSize == 2.5),
        "all parallel jobs agree");
    Console.WriteLine(
        $"parallel jobs: {results.Length}, prims/job={results[0].Prims}, " +
        $"Cube.size={results[0].CubeSize}");

    // リースを明示的に取る形。リース中はそのインスタンスが
    // 「現在のランタイム」になる。
    UsdStage? leaked;
    using (var lease = pool.Lease())
    {
        leaked = UsdStage.OpenBuffer(scene, "usda");
        SampleCheck.That(lease.LiveHandleCount > 0,
                         "lease has live handles");
    }
    // リースの外 (デフォルトランタイム) で使うと例外になる。
    bool threw = false;
    try { leaked!.ReadBatch(); }
    catch (InvalidOperationException) { threw = true; }
    SampleCheck.That(threw, "cross-runtime handle use throws");
    leaked!.Dispose();  // Dispose はどこからでも可
    Console.WriteLine("cross-runtime guard: ok");
});
