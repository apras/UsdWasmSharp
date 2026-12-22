// ImagingRuntime: Wasmtime host for the optional imaging module
// (native/usd_imaging.wasm). The module is WASI-only -- the two
// Emscripten hooks the spike had to stub on the host are defined
// inside the guest (see native/imaging/hdx_shim.cpp) -- so this host
// defines no env imports at all; if a future module regresses to
// importing env.*, instantiation fails loudly instead of silently
// acquiring host behavior.
//
// The native side keeps one global stage + extraction state, so all
// calls are serialized on one gate and ImagingStage instances are
// extracted one at a time. This mirrors the spike ABI deliberately:
// extraction is a batch operation, not a live binding.
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Wasmtime;

namespace UsdWasmSharp.Imaging;

/// <summary>Imaging モジュールの初期化オプション。</summary>
public sealed class ImagingOptions
{
    /// <summary>usd_imaging.wasm の明示パス。null のときは環境変数
    /// USD_WASM_SHARP_IMAGING_WASM_PATH と標準配置を探索する。</summary>
    public string? WasmPath { get; set; }

    /// <summary>シリアライズ済みモジュールキャッシュの明示パス。</summary>
    public string? ModuleCachePath { get; set; }

    /// <summary>キャッシュ置き場のディレクトリ上書き。</summary>
    public string? CacheDirectory { get; set; }

    /// <summary>モジュールキャッシュを使うか (既定: true)。</summary>
    public bool EnableModuleCache { get; set; } = true;
}

/// <summary>Imaging モジュールの失敗 (モジュール不在、guest エラー)。</summary>
public sealed class ImagingException(string message) : Exception(message);

/// <summary>Imaging ランタイムの入口と状態。</summary>
public static class ImagingRuntime
{
    public const string WasmPathEnvironmentVariable =
        "USD_WASM_SHARP_IMAGING_WASM_PATH";
    public const string CacheDirectoryEnvironmentVariable =
        "USD_WASM_SHARP_CACHE_DIR";
    public const string DisableCacheEnvironmentVariable =
        "USD_WASM_SHARP_NO_CACHE";

    private static readonly object InitGate = new();
    private static ImagingInstance? _instance;
    private static Engine? _engine;
    private static Module? _module;

    public static bool IsInitialized
    {
        get { lock (InitGate) return _instance != null; }
    }

    public static string? ResolvedModulePath { get; private set; }
    public static string? ModuleCacheFilePath { get; private set; }
    public static bool UsedModuleCache { get; private set; }
    public static long ModuleLoadMs { get; private set; }

    /// <summary>既定の探索で初期化する (冪等)。</summary>
    public static void Initialize() => InitializeCore(null, idempotent: true);

    /// <summary>オプション付きで初期化する。</summary>
    public static void Initialize(ImagingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        InitializeCore(options, idempotent: false);
    }

    private static void InitializeCore(ImagingOptions? options, bool idempotent)
    {
        options ??= new ImagingOptions();
        lock (InitGate)
        {
            if (_instance != null)
            {
                if (idempotent) return;
                throw new InvalidOperationException(
                    "UsdWasmSharp.Imaging is already initialized; call " +
                    "ImagingRuntime.Shutdown() before initializing again.");
            }
            string wasmPath = MaterializeBrotliModule(
                ResolveModulePath(options), options);
            string hash;
            using (var fs = File.OpenRead(wasmPath))
                hash = Convert.ToHexString(SHA256.HashData(fs))
                    .ToLowerInvariant()[..32];
            string? cachePath = ResolveCachePath(options, hash);
            ResolvedModulePath = wasmPath;
            ModuleCacheFilePath = cachePath;
            UsedModuleCache = false;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                // Same engine configuration as the core runtime
                // (unwind info off except on Windows, where
                // Wasmtime requires it for Wasm exceptions).
                var config = new Config().WithParallelCompilation(true);
                if (!OperatingSystem.IsWindows())
                    config.WithUnwindInfo(false);
                _engine = new Engine(config);
                _module = LoadModule(_engine, wasmPath, cachePath);
                ModuleLoadMs = sw.ElapsedMilliseconds;
                _instance = new ImagingInstance(_engine, _module);
            }
            catch
            {
                _instance?.Dispose();
                _instance = null;
                _module?.Dispose();
                _engine?.Dispose();
                _module = null; _engine = null;
                throw;
            }
        }
    }

    /// <summary>ランタイムを解放する。進行中の抽出がない状態で呼ぶ。</summary>
    public static void Shutdown()
    {
        lock (InitGate)
        {
            _instance?.Dispose();
            _instance = null;
            _module?.Dispose();
            _engine?.Dispose();
            _module = null; _engine = null;
        }
    }

    internal static ExtractedScene Extract(byte[] stageBytes, string extension)
    {
        lock (InitGate)
        {
            if (_instance == null)
                InitializeCore(null, idempotent: true);
            return _instance!.Extract(stageBytes, extension);
        }
    }

    private static string ResolveModulePath(ImagingOptions options)
    {
        if (!string.IsNullOrEmpty(options.WasmPath))
        {
            string p = Path.GetFullPath(options.WasmPath);
            if (!File.Exists(p))
                throw new FileNotFoundException(
                    $"imaging module not found: {p}", p);
            return p;
        }
        string? env = Environment.GetEnvironmentVariable(
            WasmPathEnvironmentVariable);
        if (!string.IsNullOrEmpty(env) && File.Exists(env))
            return Path.GetFullPath(env);

        var candidates = new List<string>();
        string baseDir = AppContext.BaseDirectory;
        candidates.Add(Path.Combine(baseDir, "usd_imaging.wasm"));
        candidates.Add(Path.Combine(baseDir, "runtimes", "any", "native",
                                    "usd_imaging.wasm"));
        // Brotli form bundled in the UsdWasmSharp.Imaging NuGet
        // package; decompressed by MaterializeBrotliModule below.
        candidates.Add(Path.Combine(baseDir, "usd_imaging.wasm.br"));
        candidates.Add(Path.Combine(baseDir, "runtimes", "any", "native",
                                    "usd_imaging.wasm.br"));
        // 開発ツリー: 実行ディレクトリから上方向に native/ を探す。
        string? dir = Directory.GetCurrentDirectory();
        for (int i = 0; i < 6 && dir != null; i++)
        {
            candidates.Add(Path.Combine(dir, "native", "usd_imaging.wasm"));
            candidates.Add(Path.Combine(dir, "native", "usd_imaging.wasm.br"));
            dir = Path.GetDirectoryName(dir);
        }
        foreach (string c in candidates)
            if (File.Exists(c)) return Path.GetFullPath(c);
        throw new FileNotFoundException(
            "usd_imaging.wasm not found; build it with " +
            "scripts/build-imaging-module.sh, fetch it with " +
            "scripts/fetch-imaging-module.sh, pass ImagingOptions.WasmPath, " +
            $"or set {WasmPathEnvironmentVariable}.");
    }

    // Core ランタイムと同じ方式: .wasm.br (NuGet 同梱形式) は
    // ユーザーキャッシュへ展開し、隣に .wasm.sha256 があれば照合する。
    private static string MaterializeBrotliModule(string resolvedPath,
                                                  ImagingOptions options)
    {
        if (!resolvedPath.EndsWith(".br", StringComparison.OrdinalIgnoreCase))
            return resolvedPath;
        string brHash;
        using (var fs = File.OpenRead(resolvedPath))
            brHash = Convert.ToHexString(SHA256.HashData(fs))
                .ToLowerInvariant();
        string cacheRoot = !string.IsNullOrEmpty(options.CacheDirectory)
            ? Path.GetFullPath(options.CacheDirectory)
            : Environment.GetEnvironmentVariable(CacheDirectoryEnvironmentVariable)
                  is { Length: > 0 } envDir
                ? Path.GetFullPath(envDir)
                : DefaultCacheDirectory();
        string dir = Path.Combine(cacheRoot, "brotli-modules");
        Directory.CreateDirectory(dir);
        string moduleName = Path.GetFileNameWithoutExtension(resolvedPath);
        string outPath = Path.Combine(dir, $"{moduleName}-{brHash[..32]}.wasm");
        string? expectedHash = null;
        string shaPath = resolvedPath[..^3] + ".sha256";
        if (File.Exists(shaPath))
            expectedHash = File.ReadAllText(shaPath)
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault()?.ToLowerInvariant();
        if (File.Exists(outPath) && expectedHash != null)
        {
            using var fs = File.OpenRead(outPath);
            if (Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant()
                != expectedHash)
                File.Delete(outPath);
        }
        if (!File.Exists(outPath))
        {
            string tmpPath = outPath + $".tmp-{Environment.ProcessId}";
            using (var input = File.OpenRead(resolvedPath))
            using (var brotli = new BrotliStream(input, CompressionMode.Decompress))
            using (var output = File.Create(tmpPath))
                brotli.CopyTo(output);
            if (expectedHash != null)
            {
                using var fs = File.OpenRead(tmpPath);
                if (Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant()
                    != expectedHash)
                {
                    File.Delete(tmpPath);
                    throw new ImagingException(
                        $"Brotli module {resolvedPath} failed its " +
                        $"SHA-256 check against {shaPath}; reinstall " +
                        "the package or re-fetch the module.");
                }
            }
            try { File.Move(tmpPath, outPath); }
            catch (IOException) when (File.Exists(outPath))
            { File.Delete(tmpPath); }
        }
        return outPath;
    }

    private static string? ResolveCachePath(ImagingOptions options, string hash)
    {
        if (!string.IsNullOrEmpty(options.ModuleCachePath))
            return Path.GetFullPath(options.ModuleCachePath);
        string? disable = Environment.GetEnvironmentVariable(
            DisableCacheEnvironmentVariable);
        if (!options.EnableModuleCache || disable is "1" ||
            string.Equals(disable, "true", StringComparison.OrdinalIgnoreCase))
            return null;

        string dir = !string.IsNullOrEmpty(options.CacheDirectory)
            ? Path.GetFullPath(options.CacheDirectory)
            : Environment.GetEnvironmentVariable(CacheDirectoryEnvironmentVariable)
                  is { Length: > 0 } envDir
                ? Path.GetFullPath(envDir)
                : DefaultCacheDirectory();
        string os = OperatingSystem.IsWindows() ? "win"
            : OperatingSystem.IsMacOS() ? "osx"
            : OperatingSystem.IsLinux() ? "linux" : "other";
        string arch = System.Runtime.InteropServices.RuntimeInformation
            .ProcessArchitecture.ToString().ToLowerInvariant();
        return Path.Combine(dir,
            $"usd_imaging-v1-{hash}-wasmtime{WasmtimeVersion()}-{os}-{arch}.cwasm");
    }

    private static string WasmtimeVersion()
    {
        var asm = typeof(Engine).Assembly;
        string? v = System.Reflection.CustomAttributeExtensions
            .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(asm)
            ?.InformationalVersion;
        if (!string.IsNullOrEmpty(v))
        {
            int plus = v.IndexOf('+');
            if (plus >= 0) v = v[..plus];
            return v;
        }
        return asm.GetName().Version?.ToString() ?? "unknown";
    }

    private static string DefaultCacheDirectory()
    {
        string? root = null;
        if (!OperatingSystem.IsWindows())
        {
            string? xdg = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
            if (!string.IsNullOrEmpty(xdg)) root = xdg;
            else
            {
                string home = Environment.GetFolderPath(
                    Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrEmpty(home))
                    root = OperatingSystem.IsMacOS()
                        ? Path.Combine(home, "Library", "Caches")
                        : Path.Combine(home, ".cache");
            }
        }
        if (string.IsNullOrEmpty(root))
            root = Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(root)) root = Path.GetTempPath();
        return Path.Combine(root, "UsdWasmSharp", "module-cache");
    }

    private static Module LoadModule(Engine engine, string wasmPath,
                                     string? cachePath)
    {
        if (cachePath != null && File.Exists(cachePath))
        {
            try
            {
                var m = Module.DeserializeFile(engine, "usd_imaging",
                                               cachePath);
                UsedModuleCache = true;
                return m;
            }
            catch
            {
                // 古い / 壊れたキャッシュは捨てて通常コンパイルへ。
            }
        }
        var module = Module.FromFile(engine, wasmPath);
        if (cachePath != null) TryWriteCacheAtomic(cachePath, module);
        return module;
    }

    private static void TryWriteCacheAtomic(string cachePath, Module module)
    {
        string? tempPath = null;
        try
        {
            string dir = Path.GetDirectoryName(cachePath) ?? ".";
            Directory.CreateDirectory(dir);
            tempPath = Path.Combine(dir,
                $".{Path.GetFileName(cachePath)}.tmp-" +
                $"{Environment.ProcessId}-{Guid.NewGuid():N}");
            File.WriteAllBytes(tempPath, module.Serialize());
            File.Move(tempPath, cachePath, overwrite: true);
            tempPath = null;
        }
        catch
        {
            // キャッシュは最適化であり、失敗しても抽出は続行する。
        }
        finally
        {
            if (tempPath != null)
            {
                try { File.Delete(tempPath); } catch { /* ignore */ }
            }
        }
    }
}

/// <summary>1 つの WASM インスタンスと hdx_* ABI の薄いラッパー。</summary>
internal sealed class ImagingInstance : IDisposable
{
    private readonly Store _store;
    private readonly Instance _instance;
    private readonly Memory _memory;
    private readonly Func<int, int> _malloc;
    private readonly Action<int> _free;
    private readonly Func<int> _init;
    private readonly Func<int, int, int, int> _openBuffer;
    private readonly Func<int> _extract;
    private readonly Func<int, int, int> _summaryJson;
    private readonly Func<int, int, int, int> _meshPoints;
    private readonly Func<int, int, int, int> _meshNormals;
    private readonly Func<int, int, int, int> _meshIndices;
    private readonly Func<int, int, int, int> _meshFaceCounts;
    private readonly Func<int, int, int> _lastError;

    internal ImagingInstance(Engine engine, Module module)
    {
        _store = new Store(engine);
        _store.SetWasiConfiguration(new WasiConfiguration()
            .WithInheritedStandardOutput()
            .WithInheritedStandardError());
        using var linker = new Linker(engine);
        linker.DefineWasi();
        // env import は定義しない: imaging モジュールは WASI-only が
        // 契約であり、env.* を要求するモジュールはここで失敗する。
        _instance = linker.Instantiate(_store, module);
        _memory = _instance.GetMemory("memory")
            ?? throw new ImagingException("imaging module exports no memory");
        _instance.GetFunction("_initialize")?.Invoke();

        _malloc = Req<Func<int, int>>("malloc");
        _free = Req<Action<int>>("free");
        _init = Req<Func<int>>("hdx_init");
        _openBuffer = Req<Func<int, int, int, int>>("hdx_open_buffer");
        _extract = Req<Func<int>>("hdx_extract");
        _summaryJson = Req<Func<int, int, int>>("hdx_summary_json");
        _meshPoints = Req<Func<int, int, int, int>>("hdx_mesh_points");
        _meshNormals = Req<Func<int, int, int, int>>("hdx_mesh_normals");
        _meshIndices = Req<Func<int, int, int, int>>("hdx_mesh_indices");
        _meshFaceCounts = Req<Func<int, int, int, int>>("hdx_mesh_face_counts");
        _lastError = Req<Func<int, int, int>>("hdx_last_error");
        if (_init.Invoke() != 0)
            throw new ImagingException($"hdx_init failed: {LastError()}");
    }

    private T Req<T>(string name) where T : Delegate
    {
        // Wasmtime's typed GetFunction overloads take the signature as
        // type arguments (last = return type), not a delegate type.
        Delegate? fn;
        if (typeof(T) == typeof(Action<int>))
            fn = _instance.GetAction<int>(name);
        else if (typeof(T) == typeof(Func<int>))
            fn = _instance.GetFunction<int>(name);
        else if (typeof(T) == typeof(Func<int, int>))
            fn = _instance.GetFunction<int, int>(name);
        else if (typeof(T) == typeof(Func<int, int, int>))
            fn = _instance.GetFunction<int, int, int>(name);
        else if (typeof(T) == typeof(Func<int, int, int, int>))
            fn = _instance.GetFunction<int, int, int, int>(name);
        else
            throw new ImagingException($"unsupported signature for {name}");
        return (T?)fn
            ?? throw new ImagingException($"imaging module lacks export {name}");
    }

    public void Dispose() => _store.Dispose();

    /// <summary>Span over guest memory at a wasm32 address. Guest
    /// addresses are int bit patterns of wasm32 addresses (the
    /// imaging module is also linked for up to 4 GiB of linear
    /// memory), so zero-extend via uint before Wasmtime widens the
    /// address to Int64 — same rule as UsdRuntime.MemSpan.</summary>
    private Span<byte> MemSpan(int address, int length) =>
        _memory.GetSpan((uint)address, length);

    internal ExtractedScene Extract(byte[] stageBytes, string extension)
    {
        int dataPtr = 0, extPtr = 0;
        try
        {
            dataPtr = _malloc.Invoke(stageBytes.Length);
            stageBytes.CopyTo(MemSpan(dataPtr, stageBytes.Length));
            byte[] extBytes = Encoding.ASCII.GetBytes(extension + "\0");
            extPtr = _malloc.Invoke(extBytes.Length);
            extBytes.CopyTo(MemSpan(extPtr, extBytes.Length));
            if (_openBuffer.Invoke(dataPtr, stageBytes.Length, extPtr) != 1)
                throw new ImagingException(
                    $"stage open failed: {LastError()}");
        }
        finally
        {
            if (dataPtr != 0) _free.Invoke(dataPtr);
            if (extPtr != 0) _free.Invoke(extPtr);
        }
        if (_extract.Invoke() != 0)
            throw new ImagingException($"extract failed: {LastError()}");

        string json = ReadStringExport(_summaryJson);
        using var doc = JsonDocument.Parse(json);
        return SceneParser.Parse(doc.RootElement, this);
    }

    private string LastError()
    {
        int n = _lastError.Invoke(0, 0);
        if (n <= 0) return "";
        int ptr = _malloc.Invoke(n);
        try
        {
            _lastError.Invoke(ptr, n);
            return Encoding.UTF8.GetString(MemSpan(ptr, n));
        }
        finally { _free.Invoke(ptr); }
    }

    private string ReadStringExport(Func<int, int, int> fn)
    {
        int n = fn.Invoke(0, 0);
        if (n <= 0) return "";
        int ptr = _malloc.Invoke(n);
        try
        {
            fn.Invoke(ptr, n);
            return Encoding.UTF8.GetString(MemSpan(ptr, n));
        }
        finally { _free.Invoke(ptr); }
    }

    internal ImagingVec3[] ReadVec3Buffer(
        Func<int, int, int, int> fn, int meshIndex, int expectedCount)
    {
        int n = fn.Invoke(meshIndex, 0, 0);
        if (n < 0)
            throw new ImagingException($"mesh buffer read failed ({meshIndex})");
        if (n == 0) return Array.Empty<ImagingVec3>();
        if (expectedCount >= 0 && n != expectedCount * 3)
            throw new ImagingException(
                $"mesh buffer size mismatch: got {n} floats, " +
                $"expected {expectedCount * 3}");
        int ptr = _malloc.Invoke(n * sizeof(float));
        try
        {
            fn.Invoke(meshIndex, ptr, n);
            var span = MemSpan(ptr, n * sizeof(float));
            var floats = new float[n];
            System.Runtime.InteropServices.MemoryMarshal
                .Cast<byte, float>(span).CopyTo(floats.AsSpan());
            var outp = new ImagingVec3[n / 3];
            for (int i = 0; i < outp.Length; i++)
                outp[i] = new ImagingVec3(floats[3 * i], floats[3 * i + 1],
                                          floats[3 * i + 2]);
            return outp;
        }
        finally { _free.Invoke(ptr); }
    }

    internal int[] ReadIntBuffer(
        Func<int, int, int, int> fn, int meshIndex, int expectedCount)
    {
        int n = fn.Invoke(meshIndex, 0, 0);
        if (n < 0)
            throw new ImagingException($"mesh buffer read failed ({meshIndex})");
        if (n == 0) return Array.Empty<int>();
        if (expectedCount >= 0 && n != expectedCount)
            throw new ImagingException(
                $"mesh buffer size mismatch: got {n} ints, " +
                $"expected {expectedCount}");
        int ptr = _malloc.Invoke(n * sizeof(int));
        try
        {
            fn.Invoke(meshIndex, ptr, n);
            var span = MemSpan(ptr, n * sizeof(int));
            var outp = new int[n];
            System.Runtime.InteropServices.MemoryMarshal
                .Cast<byte, int>(span).CopyTo(outp.AsSpan());
            return outp;
        }
        finally { _free.Invoke(ptr); }
    }

    internal ImagingVec3[] Points(int i, int count) =>
        ReadVec3Buffer(_meshPoints, i, count);
    internal ImagingVec3[] Normals(int i, int count) =>
        ReadVec3Buffer(_meshNormals, i, count);
    internal int[] Indices(int i, int count) =>
        ReadIntBuffer(_meshIndices, i, count);
    internal int[] FaceCounts(int i, int count) =>
        ReadIntBuffer(_meshFaceCounts, i, count);
}
