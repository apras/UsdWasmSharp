// Hosting + generic generated-export call protocol.
// All Wasmtime types stay internal; the public surface is the generated
// typed classes (UsdStage, UsdPrim, ...) plus Usd.Initialize() /
// UsdRuntime.Initialize(...).
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Wasmtime;

namespace UsdWasmSharp;

public class UsdException : Exception
{
    public UsdException(string message) : base(message) { }
    public UsdException(string message, Exception inner)
        : base(message, inner) { }
}

/// <summary>The guest module trapped (WASM trap: out-of-bounds,
/// unreachable, allocation failure inside the guest, ...). The trap
/// is wrapped so Wasmtime's own exception types never appear on the
/// public surface. A trap is unrecoverable for the runtime instance
/// that raised it: the instance is marked dead and every further
/// call on it throws <see cref="InvalidOperationException"/>; shut
/// down (or dispose the pool) and initialize again to recover.</summary>
public sealed class UsdTrapException(string message, Exception inner)
    : UsdException(message)
{
    /// <summary>The original Wasmtime trap exception.</summary>
    public Exception Trap => inner;
}

/// <summary>Options for <see cref="Usd.Initialize(UsdOptions)"/> /
/// <see cref="UsdRuntime.Initialize(UsdOptions)"/>. All properties are
/// optional; the parameterless defaults auto-discover the WASM module
/// and use a persistent per-user compiled-module cache.</summary>
public sealed class UsdOptions
{
    /// <summary>Explicit path to the WASM module (usd_fullapi.wasm).
    /// When set, no auto-discovery happens and a missing file is an
    /// error. When null, the USD_WASM_SHARP_WASM_PATH environment
    /// variable  and then the standard search
    /// locations are tried; see the discovery order below.</summary>
    public string? WasmPath { get; set; }

    /// <summary>Optional host directory preopened as guest "/data"
    /// (WASI fd 3) for UsdStage.OpenWasi.</summary>
    public string? DataDirectory { get; set; }

    /// <summary>USD plugin directories to register in the guest —
    /// in particular codeless schema plugins (a directory containing
    /// plugInfo.json plus resources/generatedSchema.usda, as emitted
    /// by usdGenSchema or authored by hand). Each entry names one
    /// plugin directory — the directory that itself contains
    /// plugInfo.json; parent directories are NOT scanned. Entries are
    /// resolved against <see cref="DataDirectory"/> (which is
    /// therefore required): a relative path is taken relative to it,
    /// an absolute host path must lie under it, and an entry starting
    /// with "/data/" is used as the guest path directly. The resolved
    /// guest paths are exposed to USD's standard plugin search via
    /// the PXR_PLUGINPATH_NAME environment variable (plugin paths
    /// first, then any PXR_PLUGINPATH_NAME supplied through
    /// <see cref="EnvironmentVariables"/>). Host-resolved entries are
    /// validated at Initialize: the directory and its plugInfo.json
    /// must exist. Registration itself is lazy (USD's Plug search
    /// runs at the first schema-registry query, after the data
    /// directory has been mirrored into the guest), so plugin files
    /// placed in the data directory are seen. Null/empty = no plugin
    /// registration, exactly the previous behavior.</summary>
    public IReadOnlyList<string>? PluginPaths { get; set; }

    /// <summary>MaterialX library directories to make visible to
    /// the core module's usdMtlx support, beyond the standard
    /// library embedded in the module: directories containing .mtlx
    /// library files (custom nodedefs) directly in them. Each entry
    /// names one library directory and is resolved against
    /// <see cref="DataDirectory"/> (which is therefore required),
    /// in exactly the forms <see cref="PluginPaths"/> accepts: a
    /// relative path is taken relative to the data directory, an
    /// absolute host path must lie under it, and an entry starting
    /// with "/data/" is used as the guest path directly.
    /// Host-resolved entries are validated at Initialize: the
    /// directory must exist and contain at least one .mtlx file.
    /// The resolved guest paths are exposed to usdMtlx through the
    /// PXR_MTLX_PLUGIN_SEARCH_PATHS environment variable (these
    /// paths first, then any PXR_MTLX_PLUGIN_SEARCH_PATHS supplied
    /// through <see cref="EnvironmentVariables"/>), which usdMtlx
    /// reads once when it builds its global library document, so
    /// the libraries are available from the first .mtlx open.
    /// Libraries bundled with a single asset need no option at
    /// all: a .mtlx document can pull them in with xi:include.
    /// Null/empty = only the embedded standard library, exactly
    /// the previous behavior.</summary>
    public IReadOnlyList<string>? MaterialXLibraryPaths { get; set; }

    /// <summary>Extra environment variables set in the guest (WASI
    /// environment) for every runtime instance created from these
    /// options. This is the general passthrough behind
    /// <see cref="PluginPaths"/>; e.g. setting PXR_PLUGINPATH_NAME
    /// directly (guest paths, colon-separated) also works, and
    /// TF_DEBUG-style USD settings can be passed the same way. Null =
    /// no extra variables.</summary>
    public IReadOnlyDictionary<string, string>? EnvironmentVariables
    { get; set; }

    /// <summary>Restrict the Initialize-time mirror of
    /// <see cref="DataDirectory"/> to the listed files (lazy /
    /// on-demand mirroring). The data directory is mirrored into
    /// the guest "/data" tree at Initialize because WASMFS cannot
    /// see the WASI preopen directly; by default the whole tree is
    /// copied, so resident memory grows with the tree's total size
    /// (a multi-GB scene tree cannot be mirrored at all). Listing
    /// only the files a stage needs to OPEN — root layers and
    /// sublayers — keeps the init mirror tiny; heavy payload
    /// subtrees are copied in later, when actually needed, with
    /// <see cref="UsdRuntime.SyncFile"/> /
    /// <see cref="UsdRuntime.SyncDirectory"/> (or
    /// UsdStage.LoadOnDemand). This mirrors USD's own payload
    /// model: open the skeleton, load on demand. Entries are
    /// '/'-separated paths relative to the data directory (files
    /// only; directories are always created). Null (the default) =
    /// mirror everything, exactly the previous behavior. An empty
    /// list mirrors nothing at init. The same set can also be
    /// declared data-side, without code, as a "_mirror_init.txt"
    /// file in the data directory root (one relative path per
    /// line, '#' comments), but only when
    /// <see cref="UseDataDirectoryMirrorManifest"/> is set; this
    /// option wins over that file either way.
    /// Requires a DataDirectory.</summary>
    public IReadOnlyList<string>? InitialMirrorFiles { get; set; }

    /// <summary>Honor a "_mirror_init.txt" init-mirror manifest
    /// placed in the <see cref="DataDirectory"/> root (one
    /// '/'-separated relative path per line, '#' comments): when
    /// true, Initialize restricts the init mirror to the files
    /// the manifest lists, exactly like listing them in
    /// <see cref="InitialMirrorFiles"/>. Default false: a manifest
    /// file found in the data directory is IGNORED and the whole
    /// tree is mirrored. This is a deliberate behavior change:
    /// earlier versions applied a found manifest automatically,
    /// with no signal to the caller, so opening a prepared tree
    /// the ordinary way could silently under-resolve payload
    /// trees whose files the manifest had not listed (the missing
    /// files are only discovered inside composition, and a failed
    /// payload composes nothing without throwing). Opt in only
    /// for trees whose manifest you control. An explicit
    /// <see cref="InitialMirrorFiles"/> (or a
    /// USD_WASM_SHARP_MIRROR_INIT value supplied through
    /// <see cref="EnvironmentVariables"/>) takes precedence over
    /// the file in both modes. Whether the manifest was applied,
    /// and how many files the init mirror copied, is reported by
    /// <see cref="UsdRuntime.InitialMirrorManifestApplied"/> and
    /// <see cref="UsdRuntime.InitialMirrorFileCount"/>. Requires
    /// a DataDirectory; meaningless with
    /// <see cref="HostFileAccess"/> (there is no mirror).</summary>
    public bool UseDataDirectoryMirrorManifest { get; set; }

    /// <summary>Serve the <see cref="DataDirectory"/> directly
    /// from the host instead of mirroring it into the guest at
    /// Initialize (Route C; experimental; default false). By
    /// default the whole data directory is copied into the guest
    /// "/data" tree at Initialize, so resident guest memory grows
    /// with the tree's TOTAL size before any stage opens. With
    /// host file access, the guest "/data" is backed by the WASI
    /// preopen itself (a WASMFS custom backend in the module):
    /// file content is read and written on demand through the
    /// preopen, so only what a stage actually opens occupies
    /// guest memory, and guest writes (layer edits, Export) land
    /// in the host directory immediately —
    /// <see cref="UsdRuntime.SyncDataDir"/> and the SyncFile /
    /// SyncDirectory copy-ins become no-ops returning 0.
    /// Requires a DataDirectory, and cannot be combined with
    /// <see cref="InitialMirrorFiles"/> (there is no mirror to
    /// restrict). Two honest caveats: guest-visible metadata is
    /// the backend's (permission bits are synthesized, timestamps
    /// are not the host files'), and the mode is per-Initialize —
    /// it applies to the default runtime and, via
    /// UsdRuntimePoolOptions.HostFileAccess, to pool instances.
    /// Default false = the mirror, exactly the previous
    /// behavior.</summary>
    public bool HostFileAccess { get; set; }

    /// <summary>Explicit file for the serialized (precompiled) module
    /// cache. When set it wins over <see cref="CacheDirectory"/> and
    /// <see cref="EnableModuleCache"/>. When null and caching is
    /// enabled, a content-hash-keyed file under
    /// <see cref="CacheDirectory"/> (or the default per-user cache
    /// directory) is used.</summary>
    public string? ModuleCachePath { get; set; }

    /// <summary>Directory for the default compiled-module cache.
    /// Null = USD_WASM_SHARP_CACHE_DIR environment variable
    ///  if set, else the per-user cache directory
    /// (XDG_CACHE_HOME / ~/.cache on Linux, ~/Library/Caches on
    /// macOS, LocalApplicationData on Windows) under
    /// "UsdWasmSharp/module-cache".</summary>
    public string? CacheDirectory { get; set; }

    /// <summary>Use the persistent compiled-module cache (default
    /// true): first run compiles the WASM module (tens of seconds)
    /// and writes the cache best-effort; later runs deserialize it.
    /// Set false (or USD_WASM_SHARP_NO_CACHE=1) to always compile,
    /// e.g. in hermetic CI. An explicit <see cref="ModuleCachePath"/>
    /// still wins over this flag.</summary>
    public bool EnableModuleCache { get; set; } = true;

    /// <summary>Low-memory mode for the default runtime (default
    /// false). Bundles, for this runtime instance: aggressive
    /// release of large shim result buffers after decode (pending
    /// threshold 64 KiB instead of 1 MiB), a 1 MiB clamp on the
    /// batch-read reserve hint (instead of 8 MiB, so a small batch
    /// after a large one cannot pin a large Writer buffer), lower
    /// scratch-buffer shrink thresholds, and the host-allocator
    /// trim after Initialize (forced on). It deliberately does
    /// NOT lower the virtual-memory reserve cap: the cap backing
    /// is untouched until used, so lowering it does not reduce
    /// RSS, it only shrinks linear-memory footprint and the
    /// scene-size capacity (see
    /// UsdRuntime.SetVirtualMemoryReserveCap). Pool instances
    /// have their own flag (UsdRuntimePoolOptions.LowMemory).</summary>
    public bool LowMemory { get; set; }

    /// <summary>After Initialize, ask the host C allocator to
    /// return free arena memory to the OS (Linux/glibc
    /// malloc_trim(0); a no-op elsewhere). Module deserialize /
    /// compile leaves ~18 MiB (cache hit) to ~600 MiB (first-run
    /// compile) of free-but-retained arena memory in the process;
    /// trimming after Initialize reclaims most of it and the
    /// saving persists. Default true. Set false if the host
    /// application manages its allocator arenas itself and does
    /// not want a library to trim them. Ignored (forced on) when
    /// <see cref="LowMemory"/> is true. Note a first-run compile
    /// process still stays ~110 MiB above a cache-hit process
    /// after trimming; generating the module cache in a
    /// subprocess (or restarting after first run) avoids that.</summary>
    public bool TrimHostAllocatorAfterInitialize { get; set; } = true;
}

/// <summary>Entry point. The one-liner for applications:</summary>
/// <example><code>
/// using UsdWasmSharp;
/// Usd.Initialize();
/// using var stage = UsdStage.CreateInMemory();
/// </code></example>
public static class Usd
{
    /// <summary>Initialize with defaults: auto-discover the WASM
    /// module and use the persistent per-user module cache.
    /// Idempotent and thread-safe: calling it again after a
    /// successful initialization (by any overload) is a no-op, so
    /// libraries/plugins may each call it defensively. To initialize
    /// with non-default options after initialization, call
    /// <see cref="Shutdown"/> first.</summary>
    public static void Initialize() => UsdRuntime.InitializeCore(null, idempotent: true);

    /// <summary>Initialize with explicit options. Throws
    /// <see cref="InvalidOperationException"/> if already
    /// initialized (unlike the parameterless overload), so a
    /// conflicting configuration is not silently ignored.</summary>
    public static void Initialize(UsdOptions options) => UsdRuntime.Initialize(options);

    /// <summary>Write back files created/changed under guest "/data"
    /// to the host data directory. See
    /// <see cref="UsdRuntime.SyncDataDir"/>.</summary>
    public static int SyncDataDir() => UsdRuntime.SyncDataDir();

    /// <summary>Mirror one data-directory file into guest "/data"
    /// mid-session (lazy mirroring). See
    /// <see cref="UsdRuntime.SyncFile"/>.</summary>
    public static int SyncFile(string relativePath) =>
        UsdRuntime.SyncFile(relativePath);

    /// <summary>Mirror a whole data-directory subtree into guest
    /// "/data" mid-session (lazy mirroring). See
    /// <see cref="UsdRuntime.SyncDirectory"/>.</summary>
    public static int SyncDirectory(string relativePath) =>
        UsdRuntime.SyncDirectory(relativePath);

    /// <summary>Mirror the transitive file-dependency closure of
    /// a root layer into guest "/data" (lazy mirroring). See
    /// <see cref="UsdRuntime.SyncDependencies"/>.</summary>
    public static IReadOnlyList<string> SyncDependencies(
        string rootRelativePath) =>
        UsdRuntime.SyncDependencies(rootRelativePath);

    /// <summary>Release retained result/scratch buffers on the
    /// ambient runtime and trim the host allocator. See
    /// <see cref="UsdRuntime.TrimBuffers"/>.</summary>
    public static void TrimBuffers() => UsdRuntime.TrimBuffers();

    /// <summary>Release the runtime. Dispose all USD objects first;
    /// not safe to call concurrently with other API calls.</summary>
    public static void Shutdown() => UsdRuntime.Shutdown();
}

/// <summary>
/// Static facade over the ambient <see cref="RuntimeInstance"/>.
/// Without a pool there is exactly one (default) runtime, created by
/// Initialize; every API call is serialized on its Gate, exactly as
/// before multi-instance support. Inside a
/// <see cref="UsdRuntimePool"/> lease the ambient runtime is the
/// leased instance, so the same generated bindings run in parallel on
/// independent WASM instances. Handles belong to the runtime that
/// created them and must not be used under a different runtime
/// (guarded: cross-runtime use throws InvalidOperationException).
/// </summary>
public static class UsdRuntime
{
    private static readonly object InitGate = new();
    private static readonly object FallbackGate = new();
    private static readonly AsyncLocal<RuntimeInstance?> Ambient = new();
    private static Engine? _engine;
    private static Module? _module;
    private static RuntimeInstance? _default;
    private static bool _initialized;

    /// <summary>Module API version this library build pairs with.
    /// The shim reports its version via the usd_module_api_version
    /// export and Initialize refuses a module whose reported version
    /// differs (or which has no such export, i.e. predates the
    /// handshake). Bump together with the shim when the wire protocol
    /// or the required-export set changes incompatibly.</summary>
    internal const int ExpectedModuleApiVersion = 1;
    private static int _activePools;
    private static int _nextInstanceId = 1;

    /// <summary>Lock serializing calls on the ambient runtime.
    /// Generated bindings lock this; it resolves to the leased pool
    /// instance's gate inside a lease and to the default runtime's
    /// gate otherwise.</summary>
    // Fast path: until the first pool is created there is only the
    // default runtime, and Gate/ambient resolution must cost exactly
    // what the pre-pool static fields cost (measured: AsyncLocal or
    // ThreadStatic lookups per call regress micro calls 20-100%).
    private static volatile bool _poolsEverCreated;
    private static object? _defaultGate;

    internal static bool PoolsEverCreated
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _poolsEverCreated;
    }

    internal static object Gate
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => !_poolsEverCreated
            ? _defaultGate ?? FallbackGate
            : AmbientOrDefault?.Gate ?? FallbackGate;
    }

    // ThreadStatic cache of the ambient resolution: generated calls
    // are synchronous, and an AsyncLocal lookup per lock + per call
    // cost ~20% on micro calls. The cache is validated by a global
    // epoch bumped on every pool checkout/return, so a stale entry
    // (async continuation on another thread, lease disposed
    // elsewhere) falls back to the AsyncLocal exactly once.
    private static volatile int _leaseEpoch;
    [ThreadStatic] private static RuntimeInstance? _tsAmbient;
    [ThreadStatic] private static int _tsEpoch;
    [ThreadStatic] private static bool _tsValid;

    internal static RuntimeInstance? AmbientOrDefault
    {
        get
        {
            if (!_poolsEverCreated) return _default;
            if (_tsValid && _tsEpoch == _leaseEpoch)
                return _tsAmbient ?? _default;
            var ambient = Ambient.Value;
            _tsAmbient = ambient;
            _tsEpoch = _leaseEpoch;
            _tsValid = true;
            return ambient ?? _default;
        }
    }

    internal static void BumpLeaseEpoch() =>
        Interlocked.Increment(ref _leaseEpoch);

    /// <summary>Set this thread's ambient cache directly (lease
    /// checkout/dispose on the owning thread).</summary>
    internal static void SetThreadAmbient(RuntimeInstance? ambient)
    {
        _tsAmbient = ambient;
        _tsEpoch = _leaseEpoch;
        _tsValid = true;
    }

    internal static RuntimeInstance Current
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get =>
        (!_poolsEverCreated ? _default : AmbientOrDefault)
        ?? throw new InvalidOperationException(
            "UsdWasmSharp is not initialized; call Usd.Initialize() first");
    }

    internal static RuntimeInstance? SwapAmbient(RuntimeInstance? next)
    {
        var prev = Ambient.Value;
        Ambient.Value = next;
        return prev;
    }

    internal enum FastStatus { Value, NoValueOrMismatch, Unavailable }

    internal static UsdException MissingExport(string name) =>
        new($"module has no {name} export (rebuild the shim with the " +
            "fast/batch exports to use this API)");

    // ------------------------------------------------------- constants
    /// <summary>Environment variable: explicit WASM module path,
    /// overriding auto-discovery (but not UsdOptions.WasmPath).</summary>
    public const string WasmPathEnvironmentVariable = "USD_WASM_SHARP_WASM_PATH";
    /// <summary>Environment variable: default module-cache directory.</summary>
    public const string CacheDirectoryEnvironmentVariable = "USD_WASM_SHARP_CACHE_DIR";
    /// <summary>Environment variable: set to 1/true to disable the
    /// default module cache (an explicit ModuleCachePath still wins).</summary>
    public const string DisableCacheEnvironmentVariable = "USD_WASM_SHARP_NO_CACHE";

    private static readonly string[] ModuleFileNames =
        { "usd_fullapi.wasm", "UsdWasmSharp.wasm" };

    // Bump when the Engine configuration or cache layout changes in a
    // way that makes previously serialized modules incompatible; part
    // of the default cache file name.
    // v2: parallel-compilation Engine config
    // v3: WithUnwindInfo(false) Engine config except on Windows
    //     (serialized module ~2.4 MB smaller, RSS ~3 MiB lower,
    //     speed unchanged; trap backtraces were already nameless.
    //     Windows keeps unwind info: Wasmtime requires it for
    //     Wasm exceptions there and rejects the config otherwise)
    private const int CacheFormatVersion = 3;

    /// <summary>Wall time to compile (or deserialize) the WASM module.</summary>
    public static long ModuleLoadMs { get; private set; }
    /// <summary>True when the serialized-module cache was used.</summary>
    public static bool UsedModuleCache { get; private set; }
    /// <summary>Resolved WASM module path after Initialize; null before.</summary>
    public static string? ResolvedModulePath { get; private set; }
    /// <summary>Module-cache file in effect after Initialize (whether
    /// it was read, written, or both); null when caching is disabled.</summary>
    public static string? ModuleCacheFilePath { get; private set; }

    /// <summary>True when the default runtime's Initialize-time
    /// mirror was gated by a "_mirror_init.txt" manifest found in
    /// the data directory (only possible with
    /// UsdOptions.UseDataDirectoryMirrorManifest set). False when
    /// the init mirror was unrestricted, gated by
    /// UsdOptions.InitialMirrorFiles or a caller-supplied
    /// USD_WASM_SHARP_MIRROR_INIT environment value, or there was
    /// no mirror (no DataDirectory, or HostFileAccess).</summary>
    public static bool InitialMirrorManifestApplied { get; private set; }

    /// <summary>Number of files the default runtime's
    /// Initialize-time mirror copied into the guest "/data",
    /// computed host-side from the same inputs the shim's gate
    /// sees (the shim does not surface its own count). 0 when
    /// there was no mirror. Reset by Shutdown.</summary>
    public static int InitialMirrorFileCount { get; private set; }
    /// <summary>True after a successful Initialize, until Shutdown.</summary>
    public static bool IsInitialized
    {
        get { lock (InitGate) { return _initialized; } }
    }

    // ------------------------------------------------------ initialize
    /// <summary>Initialize with defaults (auto-discovery + persistent
    /// per-user module cache). Idempotent: a no-op if already
    /// initialized. Equivalent to <see cref="Usd.Initialize()"/>.</summary>
    public static void Initialize() => InitializeCore(null, idempotent: true);

    /// <summary>Initialize with explicit options. Throws
    /// <see cref="InvalidOperationException"/> if already initialized.</summary>
    public static void Initialize(UsdOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        InitializeCore(options, idempotent: false);
    }

    /// <summary>Engine configuration shared by every instance.
    /// Unwind info is disabled where Wasmtime allows it (smaller
    /// serialized module, lower RSS); on Windows Wasmtime requires
    /// unwind info for Wasm exception handling and rejects the
    /// configuration outright ("the configuration is not valid"),
    /// so it stays enabled there.</summary>
    internal static Config CreateEngineConfig()
    {
        var config = new Config().WithParallelCompilation(true);
        if (!OperatingSystem.IsWindows())
            config.WithUnwindInfo(false);
        return config;
    }

    internal static void InitializeCore(UsdOptions? options, bool idempotent)
    {
        options ??= new UsdOptions();
        lock (InitGate)
        {
            if (_initialized)
            {
                if (idempotent) return;
                throw new InvalidOperationException(
                    "UsdWasmSharp is already initialized; call " +
                    "Usd.Shutdown() before initializing with different options.");
            }
            string wasmPath = MaterializeBrotliModule(
                ResolveModulePath(options), options);
            string? dataDir = options.DataDirectory;
            if (dataDir != null && !Directory.Exists(dataDir))
                throw new DirectoryNotFoundException(
                    $"UsdOptions.DataDirectory does not exist: {dataDir}");
            var guestEnvironment = ComposeGuestEnvironment(
                dataDir, options.PluginPaths,
                options.EnvironmentVariables,
                options.InitialMirrorFiles, nameof(UsdOptions),
                options.MaterialXLibraryPaths, options.HostFileAccess,
                options.UseDataDirectoryMirrorManifest);
            var initMirror = AnalyzeInitMirror(
                dataDir, options.InitialMirrorFiles,
                options.UseDataDirectoryMirrorManifest,
                options.EnvironmentVariables, options.HostFileAccess);

            string moduleHash;
            using (var fs = File.OpenRead(wasmPath))
                moduleHash = Convert.ToHexString(SHA256.HashData(fs))
                    .ToLowerInvariant()[..32];
            string? cachePath = ResolveCachePath(options, moduleHash);
            ResolvedModulePath = wasmPath;
            ModuleCacheFilePath = cachePath;
            UsedModuleCache = false;

            var sw = Stopwatch.StartNew();
            try
            {
                _engine = new Engine(CreateEngineConfig());
                _module = LoadModule(_engine, wasmPath, cachePath);
                ModuleLoadMs = sw.ElapsedMilliseconds;
                _default = new RuntimeInstance(
                    _engine, _module, dataDir, id: 0, name: "default",
                    lowMemory: options.LowMemory,
                    environment: guestEnvironment,
                    hostFileAccess: options.HostFileAccess);
                _defaultGate = _default.Gate;
                InitialMirrorManifestApplied = initMirror.ManifestApplied;
                InitialMirrorFileCount = initMirror.FileCount;
                _initialized = true;
                // Deserialize/compile leaves free arena memory
                // retained by glibc (~18 MiB cache-hit, ~600 MiB
                // after a first-run compile); return it to the OS.
                // malloc_trim is thread-safe, so running it under
                // InitGate (concurrent API calls may already
                // proceed) is safe. No-op off Linux/glibc.
                if (options.TrimHostAllocatorAfterInitialize
                    || options.LowMemory)
                    HostAllocator.TryTrim();
            }
            catch
            {
                _default?.DisposeStore();
                _default = null;
                _module?.Dispose();
                _engine?.Dispose();
                _module = null; _engine = null;
                throw;
            }
        }
    }

    /// <summary>Release the default runtime, engine and module.
    /// Dispose all USD objects and all <see cref="UsdRuntimePool"/>s
    /// first; throws if a pool is still alive. Not safe to call
    /// concurrently with other API calls.</summary>
    public static void Shutdown()
    {
        lock (InitGate)
        {
            if (_activePools > 0)
                throw new InvalidOperationException(
                    "cannot Shutdown while UsdRuntimePool instances " +
                    "are alive; dispose the pools first");
            _initialized = false;
            _poolsEverCreated = false;
            _defaultGate = null;
            if (_default != null)
            {
                lock (_default.Gate) { _default.DisposeStore(); }
                _default = null;
            }
            _module?.Dispose();
            _engine?.Dispose();
            _module = null; _engine = null;
            ResolvedModulePath = null;
            ModuleCacheFilePath = null;
            UsedModuleCache = false;
            ModuleLoadMs = 0;
            InitialMirrorManifestApplied = false;
            InitialMirrorFileCount = 0;
        }
    }

    /// <summary>Compose the guest (WASI) environment for a runtime
    /// instance from the user's extra environment variables plus the
    /// plugin search paths: PluginPaths entries are resolved to
    /// guest paths and joined into PXR_PLUGINPATH_NAME (plugin paths
    /// first, then any PXR_PLUGINPATH_NAME from the user's own
    /// variables), MaterialXLibraryPaths entries are resolved the
    /// same way and joined into PXR_MTLX_PLUGIN_SEARCH_PATHS (same
    /// merge order), and InitialMirrorFiles entries are validated and
    /// joined into USD_WASM_SHARP_MIRROR_INIT (the shim's init-mirror
    /// manifest); when the caller did not opt into a data-side
    /// "_mirror_init.txt" (useDataDirectoryMirrorManifest) but one
    /// is present in the data directory, the full file list of the
    /// tree is joined into USD_WASM_SHARP_MIRROR_INIT instead,
    /// which the shim prioritizes over the file, so the gate
    /// admits everything (a full mirror); and HostFileAccess
    /// becomes USD_WASM_SHARP_HOSTFS=1
    /// (the shim mounts the HostFs backend at "/data" instead of
    /// mirroring). Returns null when there is nothing to set, so
    /// instances created without these options get exactly the
    /// previous environment. Throws on unresolvable plugin paths
    /// (see UsdOptions.PluginPaths for the accepted forms) and on
    /// malformed mirror entries.</summary>
    internal static IReadOnlyDictionary<string, string>?
        ComposeGuestEnvironment(
            string? dataDir, IReadOnlyList<string>? pluginPaths,
            IReadOnlyDictionary<string, string>? environment,
            IReadOnlyList<string>? initialMirrorFiles,
            string optionsName,
            IReadOnlyList<string>? materialXLibraryPaths,
            bool hostFileAccess = false,
            bool useDataDirectoryMirrorManifest = false)
    {
        Dictionary<string, string>? env = null;
        if (environment != null)
            foreach (var (key, value) in environment)
                (env ??= new Dictionary<string, string>())[key] = value;

        if (pluginPaths is { Count: > 0 })
        {
            if (dataDir == null)
                throw new InvalidOperationException(
                    $"{optionsName}.PluginPaths requires a " +
                    "DataDirectory: plugin directories are registered " +
                    "from the mirrored guest \"/data\" tree.");
            var guestPaths = new List<string>(pluginPaths.Count);
            foreach (string entry in pluginPaths)
                guestPaths.Add(
                    PluginEntryToGuestPath(dataDir, entry, optionsName));
            string joined = string.Join(":", guestPaths);
            if (env != null
                && env.TryGetValue("PXR_PLUGINPATH_NAME",
                                   out string? userValue)
                && !string.IsNullOrEmpty(userValue))
                joined += ":" + userValue;
            (env ??= new Dictionary<string, string>())
                ["PXR_PLUGINPATH_NAME"] = joined;
        }

        if (materialXLibraryPaths is { Count: > 0 })
        {
            if (dataDir == null)
                throw new InvalidOperationException(
                    $"{optionsName}.MaterialXLibraryPaths requires " +
                    "a DataDirectory: library directories are " +
                    "registered from the mirrored guest \"/data\" " +
                    "tree.");
            var guestPaths =
                new List<string>(materialXLibraryPaths.Count);
            foreach (string entry in materialXLibraryPaths)
                guestPaths.Add(MaterialXEntryToGuestPath(
                    dataDir, entry, optionsName));
            string joined = string.Join(":", guestPaths);
            if (env != null
                && env.TryGetValue("PXR_MTLX_PLUGIN_SEARCH_PATHS",
                                   out string? userValue)
                && !string.IsNullOrEmpty(userValue))
                joined += ":" + userValue;
            (env ??= new Dictionary<string, string>())
                ["PXR_MTLX_PLUGIN_SEARCH_PATHS"] = joined;
        }

        if (initialMirrorFiles != null)
        {
            if (dataDir == null)
                throw new InvalidOperationException(
                    $"{optionsName}.InitialMirrorFiles requires a " +
                    "DataDirectory: the init mirror set names files " +
                    "inside the preopened data directory.");
            var entries = new List<string>(initialMirrorFiles.Count);
            foreach (string entry in initialMirrorFiles)
                entries.Add(ValidateMirrorPath(
                    entry, $"{optionsName}.InitialMirrorFiles"));
            (env ??= new Dictionary<string, string>())
                ["USD_WASM_SHARP_MIRROR_INIT"] =
                string.Join("\n", entries);
        }

        if (initialMirrorFiles == null
            && !useDataDirectoryMirrorManifest
            && !hostFileAccess
            && dataDir != null
            && !(environment?.ContainsKey(
                     "USD_WASM_SHARP_MIRROR_INIT") ?? false)
            && File.Exists(Path.Combine(
                   dataDir, MirrorManifestFileName)))
        {
            // A data-side "_mirror_init.txt" the caller did not
            // opt into (UsdOptions.UseDataDirectoryMirrorManifest):
            // the shim gives USD_WASM_SHARP_MIRROR_INIT priority
            // over the file, so hand it the tree's full file list;
            // the gate then admits everything, i.e. exactly the
            // full mirror the caller gets by not opting in.
            (env ??= new Dictionary<string, string>())
                ["USD_WASM_SHARP_MIRROR_INIT"] =
                string.Join("\n", EnumerateDataFiles(dataDir));
        }

        if (hostFileAccess)
        {
            if (dataDir == null)
                throw new InvalidOperationException(
                    $"{optionsName}.HostFileAccess requires a " +
                    "DataDirectory: host file access serves the " +
                    "preopened data directory.");
            if (initialMirrorFiles != null)
                throw new InvalidOperationException(
                    $"{optionsName}.HostFileAccess cannot be combined " +
                    "with InitialMirrorFiles: host file access does " +
                    "not mirror the data directory, so there is no " +
                    "init mirror to restrict.");
            (env ??= new Dictionary<string, string>())
                ["USD_WASM_SHARP_HOSTFS"] = "1";
        }
        return env;
    }

    /// <summary>Name of the data-side init-mirror manifest file
    /// in the data directory root.</summary>
    internal const string MirrorManifestFileName = "_mirror_init.txt";

    /// <summary>Every file under <paramref name="dataDir"/> as a
    /// '/'-separated path relative to it, in ordinal order. Used
    /// to defeat an unrequested "_mirror_init.txt" (see
    /// ComposeGuestEnvironment) and to count unrestricted
    /// mirrors.</summary>
    internal static List<string> EnumerateDataFiles(string dataDir)
    {
        var files = new List<string>();
        var opts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = 0,
        };
        foreach (string f in Directory.EnumerateFiles(
                     dataDir, "*", opts))
            files.Add(Path.GetRelativePath(dataDir, f)
                          .Replace('\\', '/'));
        files.Sort(StringComparer.Ordinal);
        return files;
    }

    /// <summary>Parse a mirror list (a "_mirror_init.txt" body or
    /// a USD_WASM_SHARP_MIRROR_INIT value) with the shim's rules:
    /// one relative path per line, trailing CR / spaces / tabs
    /// trimmed, empty lines and '#' comments skipped.</summary>
    internal static List<string> ParseMirrorList(string text)
    {
        var entries = new List<string>();
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r', ' ', '\t');
            if (line.Length == 0 || line[0] == '#') continue;
            entries.Add(line);
        }
        return entries;
    }

    private static int CountExistingFiles(
        string dataDir, IEnumerable<string> entries)
    {
        int n = 0;
        foreach (string e in entries)
            if (File.Exists(Path.Combine(
                    dataDir,
                    e.Replace('/', Path.DirectorySeparatorChar))))
                n++;
        return n;
    }

    /// <summary>What the Initialize-time mirror will do, computed
    /// host-side so Initialize can report it (the shim does not
    /// surface whether it applied a manifest, nor its copy count):
    /// whether the gate comes from a data-side "_mirror_init.txt",
    /// and how many files the init mirror copies. Follows the
    /// decision logic of ComposeGuestEnvironment exactly:
    /// InitialMirrorFiles wins, then a caller-supplied
    /// USD_WASM_SHARP_MIRROR_INIT environment value, then (only
    /// when opted in) the manifest file; with no gate at all the
    /// whole tree is copied.</summary>
    internal static (bool ManifestApplied, int FileCount)
        AnalyzeInitMirror(
            string? dataDir,
            IReadOnlyList<string>? initialMirrorFiles,
            bool useDataDirectoryMirrorManifest,
            IReadOnlyDictionary<string, string>? environment,
            bool hostFileAccess)
    {
        if (dataDir == null || hostFileAccess) return (false, 0);
        if (initialMirrorFiles != null)
            return (false, CountExistingFiles(
                dataDir, initialMirrorFiles));
        if (environment != null
            && environment.TryGetValue(
                   "USD_WASM_SHARP_MIRROR_INIT",
                   out string? userList))
            return (false, CountExistingFiles(
                dataDir, ParseMirrorList(userList)));
        string manifestPath = Path.Combine(
            dataDir, MirrorManifestFileName);
        if (File.Exists(manifestPath))
        {
            if (useDataDirectoryMirrorManifest)
                return (true, CountExistingFiles(
                    dataDir, ParseMirrorList(
                        File.ReadAllText(manifestPath))));
            // Not opted in: ComposeGuestEnvironment defeats the
            // manifest with the full file list.
            return (false, EnumerateDataFiles(dataDir).Count);
        }
        return (false, EnumerateDataFiles(dataDir).Count);
    }

    /// <summary>Validate one lazy-mirror path (an InitialMirrorFiles
    /// entry or a SyncFile/SyncDirectory argument) and normalize it
    /// to '/'-separated form: it must be a non-empty relative path
    /// with no empty, "." or ".." components. The shim enforces the
    /// same rules on its side.</summary>
    internal static string ValidateMirrorPath(
        string path, string paramName)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException(
                $"{paramName}: path must not be empty");
        string p = path.Replace('\\', '/');
        if (p.StartsWith('/') || (p.Length > 1 && p[1] == ':'))
            throw new ArgumentException(
                $"{paramName}: '{path}' must be a relative path " +
                "inside the data directory");
        foreach (string comp in p.Split('/'))
            if (comp.Length == 0 || comp == "." || comp == "..")
                throw new ArgumentException(
                    $"{paramName}: '{path}' contains an empty, " +
                    "'.' or '..' path component");
        return p;
    }

    /// <summary>Resolve one PluginPaths entry to its guest path.
    /// Accepted forms: "/data/..." is used as the guest path
    /// directly; a relative path is taken relative to the data
    /// directory; an absolute host path must lie under the data
    /// directory. Every form is validated against the host data
    /// directory: the plugin directory must exist and contain
    /// plugInfo.json (USD's plugin search reads
    /// &lt;path&gt;/plugInfo.json only — parent directories are not
    /// scanned).</summary>
    private static string PluginEntryToGuestPath(
        string dataDir, string entry, string optionsName)
        => DataEntryToGuestPath(dataDir, entry, optionsName,
            nameof(UsdOptions.PluginPaths), "plugin directories",
            ValidatePluginDirectory);

    /// <summary>Resolve one MaterialXLibraryPaths entry to its
    /// guest path. Same accepted forms as
    /// <see cref="PluginEntryToGuestPath"/>; the directory must
    /// exist and contain at least one .mtlx file directly in it
    /// (usdMtlx discovers library files in the listed directories
    /// themselves, not in subdirectories).</summary>
    private static string MaterialXEntryToGuestPath(
        string dataDir, string entry, string optionsName)
        => DataEntryToGuestPath(dataDir, entry, optionsName,
            nameof(UsdOptions.MaterialXLibraryPaths),
            "MaterialX library directories",
            ValidateMaterialXLibraryDirectory);

    /// <summary>Shared resolution for the data-directory-bound
    /// option lists (PluginPaths, MaterialXLibraryPaths): "/data/..."
    /// is used as the guest path directly; a relative path is taken
    /// relative to the data directory; an absolute host path must
    /// lie under the data directory. Every form is validated
    /// against the host data directory by
    /// <paramref name="validate"/>.</summary>
    private static string DataEntryToGuestPath(
        string dataDir, string entry, string optionsName,
        string propertyName, string nounPlural,
        Action<string, string, string> validate)
    {
        if (string.IsNullOrWhiteSpace(entry))
            throw new ArgumentException(
                $"{optionsName}.{propertyName} contains an empty " +
                "entry");
        string dataFull = Path.GetFullPath(dataDir);
        if (entry.StartsWith("/data/", StringComparison.Ordinal)
            || entry == "/data")
        {
            string rel = entry["/data".Length..]
                .TrimStart('/', '\\');
            string hostPath = rel.Length == 0
                ? dataFull
                : Path.GetFullPath(Path.Combine(dataFull, rel));
            validate(hostPath, entry, optionsName);
            return "/data" + (rel.Length == 0
                ? "" : "/" + rel.Replace('\\', '/'));
        }
        string hostFull = Path.IsPathFullyQualified(entry)
            ? Path.GetFullPath(entry)
            : Path.GetFullPath(Path.Combine(dataFull, entry));
        string prefix = dataFull.EndsWith(Path.DirectorySeparatorChar)
            ? dataFull : dataFull + Path.DirectorySeparatorChar;
        if (hostFull != dataFull
            && !hostFull.StartsWith(prefix, StringComparison.Ordinal))
            throw new ArgumentException(
                $"{optionsName}.{propertyName} entry '{entry}' " +
                $"resolves outside the DataDirectory ('{dataDir}'); " +
                $"{nounPlural} must live under the data directory " +
                "so they are mirrored into the guest \"/data\" " +
                "tree.");
        validate(hostFull, entry, optionsName);
        string relGuest = Path.GetRelativePath(dataFull, hostFull)
            .Replace('\\', '/');
        return relGuest == "." ? "/data" : "/data/" + relGuest;
    }

    private static void ValidateMaterialXLibraryDirectory(
        string hostPath, string entry, string optionsName)
    {
        if (!Directory.Exists(hostPath))
            throw new DirectoryNotFoundException(
                $"{optionsName}.MaterialXLibraryPaths entry " +
                $"'{entry}': library directory does not exist: " +
                hostPath);
        if (!Directory.EnumerateFiles(hostPath, "*.mtlx").Any())
            throw new FileNotFoundException(
                $"{optionsName}.MaterialXLibraryPaths entry " +
                $"'{entry}': no .mtlx library files in the " +
                "directory; each entry must be a directory " +
                "containing .mtlx library files directly in it " +
                "(subdirectories are not searched).",
                hostPath);
    }

    private static void ValidatePluginDirectory(
        string hostPath, string entry, string optionsName)
    {
        if (!Directory.Exists(hostPath))
            throw new DirectoryNotFoundException(
                $"{optionsName}.PluginPaths entry '{entry}': plugin " +
                $"directory does not exist: {hostPath}");
        if (!File.Exists(Path.Combine(hostPath, "plugInfo.json")))
            throw new FileNotFoundException(
                $"{optionsName}.PluginPaths entry '{entry}': no " +
                "plugInfo.json in the plugin directory; each entry " +
                "must be the directory that itself contains " +
                "plugInfo.json (parent directories are not scanned).",
                Path.Combine(hostPath, "plugInfo.json"));
    }

    // ------------------------------------------------------------ pool
    /// <summary>Create <paramref name="count"/> additional runtime
    /// instances sharing the already-compiled module. Called by
    /// <see cref="UsdRuntimePool.Create"/>.</summary>
    internal static (RuntimeInstance[] Instances, long[] StartupMs)
        CreatePoolInstances(int count, string? dataDir,
                            int? reserveCapBytes, bool lowMemory = false,
                            IReadOnlyList<string>? pluginPaths = null,
                            IReadOnlyDictionary<string, string>? environment
                                = null,
                            IReadOnlyList<string>? initialMirrorFiles
                                = null,
                            bool hostFileAccess = false,
                            bool useDataDirectoryMirrorManifest = false)
    {
        lock (InitGate)
        {
            if (!_initialized || _engine == null || _module == null)
                throw new InvalidOperationException(
                    "UsdWasmSharp is not initialized; call " +
                    "Usd.Initialize() before creating a UsdRuntimePool");
            if (dataDir != null && !Directory.Exists(dataDir))
                throw new DirectoryNotFoundException(
                    $"pool DataDirectory does not exist: {dataDir}");
            var guestEnvironment = ComposeGuestEnvironment(
                dataDir, pluginPaths, environment,
                initialMirrorFiles, nameof(UsdRuntimePoolOptions),
                materialXLibraryPaths: null,
                hostFileAccess: hostFileAccess,
                useDataDirectoryMirrorManifest:
                    useDataDirectoryMirrorManifest);
            var instances = new RuntimeInstance[count];
            var startup = new long[count];
            int made = 0;
            try
            {
                for (int i = 0; i < count; i++)
                {
                    var sw = Stopwatch.StartNew();
                    int id = _nextInstanceId++;
                    instances[i] = new RuntimeInstance(
                        _engine, _module, dataDir, id, $"pool-{id}",
                        lowMemory: lowMemory,
                        environment: guestEnvironment,
                        hostFileAccess: hostFileAccess);
                    if (reserveCapBytes is { } cap)
                        instances[i].SetVirtualMemoryReserveCap(cap);
                    startup[i] = sw.ElapsedMilliseconds;
                    made++;
                }
            }
            catch
            {
                for (int i = 0; i < made; i++)
                    instances[i].DisposeStore();
                throw;
            }
            _activePools++;
            _poolsEverCreated = true;
            return (instances, startup);
        }
    }

    internal static void ReleasePool()
    {
        lock (InitGate) { _activePools--; }
    }

    // ------------------------------------------- ambient dispatchers
    // Generated bindings and convenience APIs call these; each one
    // forwards to the ambient runtime instance. Caller-side locking
    // (lock (UsdRuntime.Gate)) already resolved the same instance.

    internal static int CallGeneration => AmbientOrDefault?.CallGeneration ?? 0;

    internal static int LastBatchResponseBytes
    {
        get => Current.LastBatchResponseBytes;
        set => Current.LastBatchResponseBytes = value;
    }

    /// <summary>Reserve hint actually sent to the shim for the
    /// next batch read: the previous response size clamped to
    /// 8 MiB (1 MiB in low-memory mode). An unclamped hint makes
    /// the shim Writer allocate the full previous size even when
    /// the next result is small, and that buffer is then retained
    /// (up to 64 MiB) alongside the pending buffer -- a ~55 MB
    /// double pin after a large-then-small batch sequence. The
    /// clamp caps the retained pin at the clamp size; genuinely
    /// large results just grow geometrically past it.</summary>
    internal static int BatchResponseHintBytes =>
        Math.Clamp(Current.LastBatchResponseBytes, 0,
                   Current.BatchHintCapBytes);

    internal static void ReleasePendingAfterDecode(
        RuntimeInstance.RawResult raw) =>
        Current.ReleasePendingAfterDecode(raw);

    internal static WireReader Call(string export, int selfHandle,
                                    byte[] args) =>
        Current.Call(export, selfHandle, args);

    internal static RuntimeInstance.RawResult CallBegin(
        string export, int selfHandle, ReadOnlySpan<byte> args) =>
        Current.CallBegin(export, selfHandle, args);

    internal static RuntimeInstance.RawResult BatchReadBegin(
        int stageHandle, ReadOnlySpan<byte> request) =>
        Current.BatchReadBegin(stageHandle, request);

    internal static byte[] BatchWriteRaw(int stageHandle,
                                         ReadOnlySpan<byte> request) =>
        Current.BatchWriteRaw(stageHandle, request);

    internal static RuntimeInstance.RawResult FastPrimInfoBegin(
        int stageHandle, ReadOnlySpan<byte> pathUtf8) =>
        Current.FastPrimInfoBegin(stageHandle, pathUtf8);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static FastStatus FastGetDouble(int attr, UsdTimeCode time,
                                             out double value) =>
        Current.FastGetDouble(attr, time, out value);
    internal static FastStatus FastGetFloat(int attr, UsdTimeCode time,
                                            out float value) =>
        Current.FastGetFloat(attr, time, out value);
    internal static FastStatus FastGetInt32(int attr, UsdTimeCode time,
                                            out int value) =>
        Current.FastGetInt32(attr, time, out value);
    internal static FastStatus FastGetInt64(int attr, UsdTimeCode time,
                                            out long value) =>
        Current.FastGetInt64(attr, time, out value);
    internal static FastStatus FastGetBool(int attr, UsdTimeCode time,
                                           out bool value) =>
        Current.FastGetBool(attr, time, out value);
    internal static bool FastSetDouble(int attr, UsdTimeCode time, double v) =>
        Current.FastSetDouble(attr, time, v);
    internal static bool FastSetFloat(int attr, UsdTimeCode time, float v) =>
        Current.FastSetFloat(attr, time, v);
    internal static bool FastSetInt32(int attr, UsdTimeCode time, int v) =>
        Current.FastSetInt32(attr, time, v);
    internal static bool FastSetInt64(int attr, UsdTimeCode time, long v) =>
        Current.FastSetInt64(attr, time, v);
    internal static bool FastSetBool(int attr, UsdTimeCode time, bool v) =>
        Current.FastSetBool(attr, time, v);

    internal static int OpenBufferHandle(byte[] data, string extension) =>
        Current.OpenBufferHandle(data, extension);
    internal static int StageCacheOpenHandle(
        int cacheHandle, string guestPath, int loadSet) =>
        Current.StageCacheOpen(cacheHandle, guestPath, loadSet);
    internal static int StageCacheOpenWasiHandle(
        int cacheHandle, string relativePath, int loadSet) =>
        Current.StageCacheOpenWasi(cacheHandle, relativePath, loadSet);
    internal static int StageCacheOpenBufferHandle(
        int cacheHandle, byte[] data, string extension, int loadSet) =>
        Current.StageCacheOpenBuffer(
            cacheHandle, data, extension, loadSet);
    internal static int OpenWasiHandle(string relativePath) =>
        Current.OpenWasiHandle(relativePath);
    internal static int ValueTypeNameHandle(string token) =>
        Current.ValueTypeNameHandle(token);

    internal static void Release(int handle) =>
        AmbientOrDefault?.Release(handle);

    /// <summary>Live WASM-side handles on the ambient runtime
    /// (the leased pool instance inside a lease, else the default);
    /// 0 after everything created there is disposed.</summary>
    public static int LiveHandleCount => Current.LiveHandleCount;

    /// <summary>Write back files created/changed under guest "/data"
    /// on the ambient runtime. See the pool lease notes: each pool
    /// instance mirrors its data directory independently.</summary>
    public static int SyncDataDir() => Current.SyncDataDir();

    /// <summary>Mirror one data-directory file into the ambient
    /// runtime's guest "/data" mid-session (lazy mirroring: the
    /// file counterpart of <see cref="SyncDataDir"/>'s write-back).
    /// Use after an Initialize that mirrored only part of the data
    /// directory (see UsdOptions.InitialMirrorFiles) to fetch a
    /// payload file just before it is loaded. The copied file is
    /// registered exactly like an init-mirrored file, so later
    /// edits are written back by SyncDataDir. Re-syncing a file
    /// picks up host-side edits; the mirror is additive only (no
    /// deletion propagation). <paramref name="relativePath"/> is
    /// '/'-separated, relative to the data directory. Returns 0.
    /// Throws <see cref="UsdException"/> when the file cannot be
    /// copied (e.g. it does not exist in the data directory).</summary>
    public static int SyncFile(string relativePath) =>
        Current.SyncFile(relativePath);

    /// <summary>Mirror a whole data-directory subtree into the
    /// ambient runtime's guest "/data" mid-session. This is the
    /// practical granularity for payloads: a payload file's own
    /// references (e.g. instance.usda -&gt; geometry.usda) live in
    /// the same subtree. Returns the number of files copied
    /// (re-copied files count). See <see cref="SyncFile"/> for the
    /// semantics.</summary>
    public static int SyncDirectory(string relativePath) =>
        Current.SyncDirectory(relativePath);

    /// <summary>Mirror the transitive file-dependency closure of
    /// a root layer into the ambient runtime's guest "/data", so a
    /// plain stage Open afterwards resolves the whole tree even
    /// when the Initialize-time mirror was gated
    /// (UsdOptions.InitialMirrorFiles, or a manifest opted into
    /// via UsdOptions.UseDataDirectoryMirrorManifest). Starting
    /// from <paramref name="rootRelativePath"/> ('/'-separated,
    /// relative to the data directory), each layer is mirrored
    /// with <see cref="SyncFile"/> and read back in the guest
    /// (SdfLayer.GetExternalReferences): sublayers, references and
    /// payloads — including payloads inside variant sets, which
    /// are collected for ALL variants, not just the selected one
    /// (variant selection happens at composition, after the files
    /// must already be present) — are resolved against the
    /// referencing layer's directory and followed to the fixpoint.
    /// Referenced files that do not exist in the data directory
    /// are skipped (composition reports them as usual); referenced
    /// files that are not openable layers (textures, packages'
    /// internals) are mirrored but not followed further. Returns
    /// the closure: the files mirrored by this call, root first,
    /// in discovery order. Call BEFORE opening the stage: a stage
    /// that already failed to compose a payload caches that miss
    /// in its prim index, and mirroring the file afterwards does
    /// not heal it (close and reopen the stage, or use
    /// UsdStage.LoadOnDemand per prim). With
    /// UsdOptions.HostFileAccess there is no mirror, so this
    /// returns an empty list. Throws
    /// <see cref="FileNotFoundException"/> when the root layer
    /// itself is not in the data directory.</summary>
    public static IReadOnlyList<string> SyncDependencies(
        string rootRelativePath) =>
        Current.SyncDependencies(rootRelativePath);

    /// <summary>Explicitly release retained buffers on the
    /// ambient runtime: the shim pending result buffer (any
    /// size), oversized host scratch buffers, and free host
    /// allocator arena memory (Linux/glibc malloc_trim; no-op
    /// elsewhere). Large results are already released
    /// automatically after decode / on the next small call; call
    /// this after a large batch or stage disposal when the
    /// process is about to idle or open a different scene, so
    /// the freed guest heap is reused instead of growing linear
    /// memory. Linear memory itself never shrinks, so RSS may
    /// not drop immediately -- the win is avoiding future
    /// growth. Invalidates any outstanding array span lease
    /// (like any other API call).</summary>
    public static void TrimBuffers() => Current.TrimBuffers();

    /// <summary>Cap the backing allocation for large PROT_NONE
    /// virtual-memory reservations on the ambient runtime (shim
    /// default 32 MiB per reservation; 0 disables capping). Call
    /// after Initialize / inside a lease, before opening stages.
    /// Returns the previous cap in bytes.
    /// Warning: the cap is a capacity limit, not a memory
    /// saving. The backing is untouched until the pools commit
    /// spans, so lowering the cap does not reduce RSS (measured:
    /// 32 -&gt; 8/4 MiB, RSS unchanged); it only shrinks the
    /// linear-memory footprint, at the cost of scene capacity
    /// (roughly cap/16 prim-path nodes and cap/20 property-path
    /// nodes per reservation). Exceeding the cap is not a clean
    /// error: the pool writes past the backing, corrupting the
    /// guest heap and trapping, and the instance is unusable
    /// afterwards. Keep the 32 MiB default unless linear-memory
    /// footprint (e.g. many pool instances) forces a lower cap
    /// and scene sizes are known to fit.</summary>
    public static int SetVirtualMemoryReserveCap(int bytes) =>
        Current.SetVirtualMemoryReserveCap(bytes);

    // ------------------------------------------------ module discovery
    /// <summary>Resolve the WASM module path. Order: explicit
    /// UsdOptions.WasmPath, then the USD_WASM_SHARP_WASM_PATH
    /// environment variable (both are authoritative: set-but-missing
    /// is an error, never a silent fallback), then auto-discovery
    /// over, in order: AppContext.BaseDirectory and this assembly's
    /// directory, the current directory, then ancestors of the base
    /// and current directories (for running from a repo/build tree).
    /// Each directory is probed directly and under
    /// runtimes/any/native and runtimes/&lt;rid&gt;/native.</summary>
    private static string ResolveModulePath(UsdOptions options)
    {
        if (!string.IsNullOrEmpty(options.WasmPath))
        {
            string p = Path.GetFullPath(options.WasmPath);
            if (File.Exists(p)) return p;
            throw new FileNotFoundException(
                $"UsdOptions.WasmPath does not exist: {p} " +
                "(explicit path given, so auto-discovery was not tried)", p);
        }
        string? env = Environment.GetEnvironmentVariable(WasmPathEnvironmentVariable);
        if (!string.IsNullOrEmpty(env))
        {
            string p = Path.GetFullPath(env);
            if (File.Exists(p)) return p;
            throw new FileNotFoundException(
                $"{WasmPathEnvironmentVariable} is set but the file does " +
                $"not exist: {p} (unset it to use auto-discovery)", p);
        }

        var searched = new List<string>();
        var seenDirs = new HashSet<string>(StringComparer.Ordinal);
        string? assemblyDir = Path.GetDirectoryName(
            typeof(UsdRuntime).Assembly.Location);
        string baseDir = AppContext.BaseDirectory;
        string currentDir = Environment.CurrentDirectory;

        // Phase 1: application base / assembly directory.
        foreach (string? dir in new[] { baseDir, assemblyDir })
            if (ProbeDirectory(dir, searched, seenDirs) is { } hit1) return hit1;
        // Phase 2: current directory.
        if (ProbeDirectory(currentDir, searched, seenDirs) is { } hit2) return hit2;
        // Phase 3: upward from base, then from current directory.
        foreach (string start in new[] { baseDir, currentDir })
        {
            var dir = new DirectoryInfo(Path.GetFullPath(start)).Parent;
            for (int depth = 0; dir != null && depth < 8; depth++, dir = dir.Parent)
                if (ProbeDirectory(dir.FullName, searched, seenDirs) is { } hit3)
                    return hit3;
        }

        throw new FileNotFoundException(
            "Could not find the UsdWasmSharp WASM module " +
            $"({string.Join(" or ", ModuleFileNames)}). Searched:\n  " +
            string.Join("\n  ", searched) +
            $"\nSet {WasmPathEnvironmentVariable} or UsdOptions.WasmPath " +
            "to the module path, or place the module next to the " +
            "application (or under runtimes/any/native).");
    }

    /// <summary>Probe one directory and its runtimes/*/native
    /// subdirectories; records every candidate file path in
    /// <paramref name="searched"/> for the error message.</summary>
    private static string? ProbeDirectory(string? dir, List<string> searched,
                                          HashSet<string> seenDirs)
    {
        if (string.IsNullOrEmpty(dir)) return null;
        string rid = RuntimeInformation.RuntimeIdentifier;
        foreach (string sub in new[]
                 { "", "runtimes/any/native", $"runtimes/{rid}/native" })
        {
            // Trim trailing separators (AppContext.BaseDirectory has
            // one) so the same directory dedupes in seenDirs.
            string candidateDir = Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(sub.Length == 0 ? dir : Path.Combine(dir, sub)));
            if (!seenDirs.Add(candidateDir)) continue;
            foreach (string name in ModuleFileNames)
            {
                string candidate = Path.Combine(candidateDir, name);
                searched.Add(candidate);
                if (File.Exists(candidate)) return candidate;
            }
            // Brotli-compressed form, as shipped in the NuGet package
            // (and in GitHub Release assets): decompressed on demand
            // by MaterializeBrotliModule. Raw files win when both
            // are present.
            foreach (string name in ModuleFileNames)
            {
                string candidate = Path.Combine(candidateDir, name + ".br");
                searched.Add(candidate);
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    /// <summary>Return a loadable .wasm path for a resolved module
    /// path. A raw .wasm is returned unchanged. A brotli-compressed
    /// module (path ending in .wasm.br, the form bundled in the
    /// NuGet packages) is decompressed once into the per-user cache
    /// directory, keyed by the compressed file's SHA-256, and the
    /// decompressed path is returned. When a sibling .wasm.sha256
    /// file sits next to the .br (the package layout), the
    /// decompressed bytes are verified against it and a mismatch is
    /// an error, never a silent load. The module-version handshake
    /// in RuntimeInstance still applies to the decompressed module,
    /// exactly as for a raw module.</summary>
    private static string MaterializeBrotliModule(string resolvedPath,
                                                  UsdOptions options)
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

        // Optional integrity record shipped next to the .br:
        // "<sha256>  <basename>" for the decompressed module.
        string? expectedHash = null;
        string shaPath = resolvedPath[..^3] + ".sha256";
        if (File.Exists(shaPath))
            expectedHash = File.ReadAllText(shaPath)
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault()?.ToLowerInvariant();

        if (File.Exists(outPath) && expectedHash != null &&
            HashFile(outPath) != expectedHash)
            File.Delete(outPath); // stale/corrupt cache entry: rebuild below
        if (!File.Exists(outPath))
        {
            string tmpPath = outPath + $".tmp-{Environment.ProcessId}";
            using (var input = File.OpenRead(resolvedPath))
            using (var brotli = new BrotliStream(input, CompressionMode.Decompress))
            using (var output = File.Create(tmpPath))
                brotli.CopyTo(output);
            if (expectedHash != null && HashFile(tmpPath) != expectedHash)
            {
                File.Delete(tmpPath);
                throw new UsdException(
                    $"Brotli module {resolvedPath} decompressed but its " +
                    $"SHA-256 does not match {shaPath}; the package or " +
                    "download is corrupt. Reinstall the package or " +
                    "re-fetch the module.");
            }
            try { File.Move(tmpPath, outPath); }
            catch (IOException) when (File.Exists(outPath))
            { File.Delete(tmpPath); } // a concurrent Initialize won
        }
        return outPath;
    }

    private static string HashFile(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    // --------------------------------------------------- module cache
    /// <summary>Cache file to use, or null when caching is disabled.
    /// Precedence: explicit ModuleCachePath, then
    /// EnableModuleCache=false / USD_WASM_SHARP_NO_CACHE, then a
    /// content-hash-keyed file in CacheDirectory / the env override /
    /// the default per-user cache directory.</summary>
    private static string? ResolveCachePath(UsdOptions options, string hash)
    {
        if (!string.IsNullOrEmpty(options.ModuleCachePath))
            return Path.GetFullPath(options.ModuleCachePath);
        if (!options.EnableModuleCache || EnvFlagSet(DisableCacheEnvironmentVariable))
            return null;

        string dir = !string.IsNullOrEmpty(options.CacheDirectory)
            ? Path.GetFullPath(options.CacheDirectory)
            : Environment.GetEnvironmentVariable(CacheDirectoryEnvironmentVariable)
                  is { Length: > 0 } envDir
                ? Path.GetFullPath(envDir)
                : DefaultCacheDirectory();

        // Keyed by module content + Wasmtime version + OS/architecture
        // (+ cache-format version), so a rebuilt module, a Wasmtime
        // upgrade, or a different machine never collides with a stale
        // serialized module.
        string os = OperatingSystem.IsWindows() ? "win"
            : OperatingSystem.IsMacOS() ? "osx"
            : OperatingSystem.IsLinux() ? "linux" : "other";
        string arch = RuntimeInformation.ProcessArchitecture
            .ToString().ToLowerInvariant();
        string fileName =
            $"usd_fullapi-v{CacheFormatVersion}-{hash}" +
            $"-wasmtime{WasmtimeVersion()}-{os}-{arch}.cwasm";
        return Path.Combine(dir, fileName);
    }

    private static bool EnvFlagSet(string name)
    {
        string? v = Environment.GetEnvironmentVariable(name);
        return v is "1" || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);
    }

    private static string WasmtimeVersion()
    {
        var asm = typeof(Engine).Assembly;
        // Fully qualified: importing System.Reflection would make
        // "Module" ambiguous with Wasmtime.Module.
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

    /// <summary>Per-user cache directory (provisional layout:
    /// .../UsdWasmSharp/module-cache). Note GetFolderPath(
    /// LocalApplicationData) is the *data* dir on Linux
    /// (~/.local/share), so XDG_CACHE_HOME / ~/.cache is used there
    /// explicitly.</summary>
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
        if (string.IsNullOrEmpty(root))
            root = Path.GetTempPath();
        return Path.Combine(root, "UsdWasmSharp", "module-cache");
    }

    private static Module LoadModule(Engine engine, string wasmPath,
                                     string? cachePath)
    {
        if (cachePath != null && File.Exists(cachePath))
        {
            try
            {
                // DeserializeFile maps the cache file directly instead
                // of materializing it as a ~61 MB managed byte[] first.
                var m = Module.DeserializeFile(engine, "usd_fullapi",
                                               cachePath);
                UsedModuleCache = true;
                return m;
            }
            catch
            {
                // Stale/incompatible/corrupt cache: fall through to a
                // full compile and rewrite the cache below.
            }
        }
        var module = Module.FromFile(engine, wasmPath);
        if (cachePath != null)
            TryWriteCacheAtomic(cachePath, module);
        return module;
    }

    /// <summary>Best-effort atomic cache write: serialize to a unique
    /// temp file in the same directory, then move over the target, so
    /// a concurrent first run never observes a torn cache file (last
    /// writer wins; readers see either complete file). Failures
    /// (read-only home, full disk, ...) are ignored: the cache is an
    /// optimization, never a requirement.</summary>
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
            // cache is best-effort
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

/// <summary>Best-effort return of free host C-allocator arena
/// memory to the OS. Linux/glibc only (malloc_trim); musl and
/// other platforms have no equivalent in this form and are a
/// no-op. Never throws: trimming is an optimization, and the
/// host process may use a non-glibc allocator.</summary>
internal static class HostAllocator
{
    [DllImport("libc", EntryPoint = "malloc_trim")]
    private static extern int MallocTrim(nuint pad);

    internal static bool TryTrim()
    {
        if (!OperatingSystem.IsLinux()) return false;
        try { return MallocTrim(0) >= 0; }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }
}

/// <summary>One WASM instance: its own Wasmtime Store + Instance +
/// linear memory + handle table, serialized by its own Gate. The
/// compiled Module and Engine are shared with the default runtime and
/// sibling pool instances, so the compile/cache cost is paid once.
/// All generated bindings dispatch to the ambient instance (the
/// default runtime, or the pool lease active on this async context).
/// </summary>
internal sealed class RuntimeInstance
{
    internal readonly object Gate = new();
    internal int Id { get; }
    internal string Name { get; }
    private readonly string? _dataDir;
    private readonly bool _hostFileAccess;
    private Store? _store;
    private Instance? _instance;
    private Memory? _memory;
    private bool _alive;
    internal bool IsAlive => _alive;
    // Set when a guest call traps: the instance is dead from then on
    // (see UsdTrapException). EnsureAlive() reports it; DisposeStore
    // remains allowed so shutdown/pool disposal can proceed.
    private bool _trapped;
    private string? _trapMessage;
    internal bool IsTrapped => _trapped;

    /// <summary>Record a trap and produce the public exception for
    /// it. The first trap wins; later ones (e.g. from cleanup paths)
    /// keep the original message.</summary>
    private UsdTrapException MarkTrapped(TrapException ex)
    {
        if (!_trapped)
        {
            _trapped = true;
            _trapMessage = ex.Message;
        }
        return new UsdTrapException(
            $"WASM module trapped in runtime '{Name}': {_trapMessage} " +
            "The runtime instance is dead; shut down (or dispose the " +
            "pool) and initialize again.", ex);
    }

    /// <summary>Invoke guest code, translating a Wasmtime trap into
    /// the public trap contract (see UsdTrapException).</summary>
    private T Guard<T>(Func<T> call)
    {
        try { return call(); }
        catch (TrapException ex) { throw MarkTrapped(ex); }
    }

    /// <summary>Void-returning counterpart of Guard.</summary>
    private void GuardV(Action call)
    {
        try { call(); }
        catch (TrapException ex) { throw MarkTrapped(ex); }
    }

    /// <summary>Free guest memory from a finally/cleanup path: after
    /// a trap even free may fail, and that secondary failure must not
    /// mask the primary one, so traps here are recorded and
    /// swallowed.</summary>
    private void FreeQuiet(int ptr)
    {
        if (ptr == 0 || _free == null) return;
        try { _free.Invoke(ptr); }
        catch (TrapException ex) { _ = MarkTrapped(ex); }
    }
    internal int LastBatchResponseBytes;


    private Func<int, int> _malloc = null!;
    private Action<int> _free = null!;
    private Func<int, int> _release = null!;
    private Func<int> _handleCount = null!;
    private Func<int, int, int> _lastError = null!;
    private Func<int, int, int> _fetchPending = null!;
    private Func<int, int, int, int> _stageOpenBuffer = null!;
    private Func<int, int> _stageOpenWasi = null!;
    private Func<int, int> _valueTypeNameFromToken = null!;
    private Func<int>? _syncData;
    private Func<int, int>? _mirrorFile;
    private Func<int, int>? _mirrorDir;
    private Func<int, int, int, int>? _stageCacheOpen;
    private Func<int, int, int, int>? _stageCacheOpenWasi;
    private Func<int, int, int, int, int, int>? _stageCacheOpenBuffer;

    private readonly Dictionary<string, Func<int, int, int, int, int, int>>
        _exports = new();

    // Optional fast/batch exports (shim_fast). Resolved lazily on first
    // use so a module built without them still initializes and serves the
    // generated API; only the new APIs then fail, with a clear message.
    // Signatures (see UsdConvenience.cs for the public wrappers):
    //   usd_batch_read(stage, in, inLen, out, outCap) -> bytes | -1
    //     (same pending protocol as generated exports)
    //   usd_fast_attr_get_*(attr, time, outPtr) -> 1 value | 0 no value
    //     or type mismatch | -1 error; outPtr receives the scalar
    //     (double/float/int32/int64 little-endian, bool as one byte)
    //   usd_fast_attr_set_*(attr, time, value) -> 1 | 0 | -1
    //     (bool value passed as int 0/1)
    //   usd_fast_stage_prim_info(stage, pathPtr, pathLen, outPtr, outCap)
    //     -> bytes needed | -1 (pending protocol as generated exports)
    private Func<int, int, int, int, int, int>? _batchRead;
    private Func<int, int, int, int, int, int>? _batchWrite;
    private Func<int, int>? _setReserveCap;
    private Func<int, double, int, int>? _fastGetDouble;
    private Func<int, double, int, int>? _fastGetFloat;
    private Func<int, double, int, int>? _fastGetInt32;
    private Func<int, double, int, int>? _fastGetInt64;
    private Func<int, double, int, int>? _fastGetBool;
    private Func<int, double, double, int>? _fastSetDouble;
    private Func<int, double, float, int>? _fastSetFloat;
    private Func<int, double, int, int>? _fastSetInt32;
    private Func<int, double, long, int>? _fastSetInt64;
    private Func<int, double, int, int>? _fastSetBool;
    private Func<int, int, int, int, int, int>? _fastPrimInfo;
    // Round2 zero-copy pending access. Optional like the fast/batch
    // exports: against an older module these stay null and results use
    // the round1 fetch-to-scratch path (still decoded in place from
    // scratch, just with the finish/fetch copy for large results).
    private Func<int>? _pendingPtr;
    private Func<int>? _pendingClear;
    // Results up to this size are copied by the shim into host scratch
    // (no extra invoke); larger results stay in the shim pending buffer
    // and are decoded in place via usd_pending_ptr (one extra invoke,
    // no finish/fetch/byte[] copies). 64 KiB = scratch floor.
    private const int PendingThreshold = 65536;
    // Pending results larger than this are released back to the
    // guest heap after decode (batch APIs) or on the next small
    // call (generated APIs, via EnsureScratch). Releasing does
    // not shrink linear memory or RSS immediately; it lets later
    // allocations reuse the space instead of growing linear
    // memory (measured: prevents +25.6 MB growth in a
    // dispose/reopen sequence; no effect in a steady batch loop).
    // Low-memory mode releases every pending result.
    private readonly int _pendingClearThreshold;
    // Clamp for the batch reserve hint (see
    // UsdRuntime.BatchResponseHintBytes).
    internal int BatchHintCapBytes { get; }
    // Size of the result currently parked in the shim pending
    // buffer, 0 when none/unknown-small. A small result does not
    // clear the shim pending buffer, so this is only updated when
    // a new pending result is parked or the buffer is released.
    private int _pendingBytes;
    // Incremented before every shim invocation that could overwrite
    // scratch/pending or grow linear memory. Array span leases capture
    // it and refuse to hand out a span after it changes.
    private int _callGeneration;
    internal int CallGeneration => _callGeneration;
    internal void BumpGeneration() => _callGeneration++;
    // Names already known to be absent, so lazy resolution does not
    // repeat the export lookup on every call against an old module.
    private readonly HashSet<string> _missingExports = new();

    // Reused scratch buffers in WASM memory (all calls serialized by Gate).
    // Growth is geometric (at least doubling, 64 KiB floor). Shrink: when
    // a buffer exceeds ScratchShrinkThreshold and the previous call's
    // actual use was at most ScratchSmallUse, a later small call frees it
    // back down instead of pinning the high-water mark (e.g. after a
    // 67 MB export). The shrink check runs before invoking the export,
    // when no pending result can be outstanding (pending is always
    // fetched synchronously inside the call that produced it), so it
    // cannot break a pending fetch. Repeated large calls never shrink:
    // their previous use was large.
    private const int ScratchFloor = 65536;
    // Instance fields (not consts) so low-memory mode can lower
    // them: default shrink threshold 1 MiB / small use 256 KiB,
    // low-memory 256 KiB / 64 KiB.
    private readonly int _scratchShrinkThreshold;
    private readonly int _scratchSmallUse;
    // Guest addresses (_inPtr/_outPtr and every pointer returned by
    // _malloc or a shim export) are int BIT PATTERNS of wasm32
    // addresses, not signed quantities: with the module linked for
    // up to 4 GiB of linear memory an address may have the top bit
    // set. Handles and lengths are plain ints. The two meet only in
    // MemSpan, which zero-extends the bit pattern for Wasmtime.
    private int _inPtr, _inCap, _outPtr, _outCap;
    private int _inLastUsed, _outLastUsed;


    internal RuntimeInstance(Engine engine, Module module,
                             string? dataDir, int id, string name,
                             bool lowMemory = false,
                             IReadOnlyDictionary<string, string>? environment
                                 = null,
                             bool hostFileAccess = false)
    {
        Id = id;
        Name = name;
        _dataDir = dataDir;
        _hostFileAccess = hostFileAccess;
        _pendingClearThreshold = lowMemory
            ? PendingThreshold : 1024 * 1024;
        BatchHintCapBytes = lowMemory
            ? 1024 * 1024 : 8 * 1024 * 1024;
        _scratchShrinkThreshold = lowMemory
            ? 256 * 1024 : 1024 * 1024;
        _scratchSmallUse = lowMemory
            ? 64 * 1024 : 256 * 1024;
        try
        {
            _store = new Store(engine);
            var wasi = new WasiConfiguration()
                .WithInheritedStandardOutput()
                .WithInheritedStandardError();
            if (environment != null)
                foreach (var (key, value) in environment)
                    wasi = wasi.WithEnvironmentVariable(key, value);
            if (dataDir != null)
                wasi = wasi.WithPreopenedDirectory(dataDir, "/data", true);
            _store.SetWasiConfiguration(wasi);

            using var linker = new Linker(engine);
            linker.DefineWasi();
            _instance = linker.Instantiate(_store, module);
            _memory = _instance.GetMemory("memory")
                ?? throw new UsdException("no exported memory");
            GuardV(() => _instance.GetFunction("_initialize")?.Invoke());

            _malloc = _instance.GetFunction<int, int>("malloc")
                ?? _instance.GetFunction<int, int>("usd_mem_malloc")
                ?? throw new UsdException("no malloc export");
            _free = _instance.GetAction<int>("free")
                ?? _instance.GetAction<int>("usd_mem_free")
                ?? throw new UsdException("no free export");
            _release = Req<Func<int, int>>("usd_release");
            _handleCount = Req<Func<int>>("usd_handle_count");
            _lastError = Req<Func<int, int, int>>("usd_last_error");
            _fetchPending = Req<Func<int, int, int>>("usd_fetch_pending");
            _stageOpenBuffer = Req<Func<int, int, int, int>>("usd_stage_open_buffer");
            _stageOpenWasi = Req<Func<int, int>>("usd_stage_open_wasi");
            _valueTypeNameFromToken =
                Req<Func<int, int>>("usd_sdf_value_type_name_from_token");
            _syncData = _instance.GetFunction<int>("usd_sync_data");

            var init = Req<Func<int>>("usd_init");
            if (Guard(() => init.Invoke()) != 0) throw new UsdException("usd_init failed");
            VerifyModuleApiVersion();
            _alive = true;
        }
        catch
        {
            DisposeStore();
            throw;
        }
    }

    /// <summary>Library/module pairing handshake: the module must
    /// report the API version this library build expects (see
    /// UsdRuntime.ExpectedModuleApiVersion). A missing export means
    /// the module predates the handshake; a different value means
    /// the pairing is off. Either way the error names the remedy
    /// instead of surfacing later as a missing-export failure.
    /// Runs once per instance (default and each pool instance).</summary>
    private void VerifyModuleApiVersion()
    {
        var fn = _instance!.GetFunction<int>("usd_module_api_version");
        if (fn == null)
            throw new UsdException(
                "the WASM module has no usd_module_api_version export: " +
                "it predates the library/module version handshake and " +
                "cannot be paired with this UsdWasmSharp build. Use " +
                "the module built for this library version (rebuild " +
                "with scripts/build-module.sh, or fetch the matching " +
                "release module with scripts/fetch-module.sh).");
        int reported = Guard(() => fn.Invoke());
        if (reported != UsdRuntime.ExpectedModuleApiVersion)
            throw new UsdException(
                $"WASM module API version mismatch: this UsdWasmSharp " +
                $"build expects module API version " +
                $"{UsdRuntime.ExpectedModuleApiVersion}, but the module " +
                $"reports {reported}. Use the module built for this " +
                "library version (rebuild with " +
                "scripts/build-module.sh, or fetch the matching " +
                "release module with scripts/fetch-module.sh).");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void EnsureAlive()
    {
        if (_trapped)
            throw new InvalidOperationException(
                $"UsdWasmSharp runtime '{Name}' trapped and is dead " +
                $"(trap: {_trapMessage}); shut down (or dispose the " +
                "pool) and call Usd.Initialize() again before further " +
                "use");
        if (!_alive)
            throw new InvalidOperationException(
                $"UsdWasmSharp runtime '{Name}' is not initialized " +
                "(or has been shut down / its pool disposed); call " +
                "Usd.Initialize() first");
    }

    /// <summary>Dispose the Store (and with it the Instance and linear
    /// memory). Engine/Module are shared and owned by UsdRuntime.
    /// Caller must hold Gate or guarantee no concurrent calls.</summary>
    internal void DisposeStore()
    {
        _alive = false;
        _exports.Clear();
        ResetOptionalExports();
        _callGeneration++;
        _store?.Dispose();
        _store = null;
        _instance = null;
        _memory = null;
        _inPtr = _outPtr = _inCap = _outCap = 0;
        _inLastUsed = _outLastUsed = 0;
        _pendingBytes = 0;
        LastBatchResponseBytes = 0;
    }

    /// <summary>Write back files created/changed under guest "/data"
    /// (e.g. UsdStage.Export("/data/...")) to the host data directory.
    /// The preopen tree is mirrored into the WASM filesystem at init
    /// because WASMFS cannot see the WASI preopen directly; exports land
    /// in the mirror until synced. Returns files written. With
    /// HostFileAccess there is no mirror and writes already reached
    /// the host, so this returns 0.</summary>
    public int SyncDataDir()
    {
        lock (Gate)
        {
            if (_syncData == null)
                throw new UsdException(
                    "module has no usd_sync_data export (rebuild shim)");
            _callGeneration++;
            int n = Guard(() => _syncData.Invoke());
            if (n < 0) throw new UsdException(LastError());
            return n;
        }
    }


    /// <summary>Mirror one data-directory file into this
    /// instance's guest "/data" mid-session (lazy mirroring). See
    /// <see cref="UsdRuntime.SyncFile"/> for the semantics.</summary>
    public int SyncFile(string relativePath)
    {
        string rel = UsdRuntime.ValidateMirrorPath(
            relativePath, nameof(relativePath));
        lock (Gate)
        {
            EnsureAlive();
            _mirrorFile ??= _instance!.GetFunction<int, int>(
                "usd_mirror_file")
                ?? throw new UsdException(
                    "module has no usd_mirror_file export " +
                    "(rebuild shim)");
            return InvokeMirrorExport(_mirrorFile, rel);
        }
    }

    /// <summary>Mirror a whole data-directory subtree into this
    /// instance's guest "/data" mid-session (lazy mirroring). See
    /// <see cref="UsdRuntime.SyncDirectory"/> for the semantics.
    /// A trailing '/' on <paramref name="relativePath"/> is
    /// accepted.</summary>
    public int SyncDirectory(string relativePath)
    {
        string rel = UsdRuntime.ValidateMirrorPath(
            relativePath?.TrimEnd('/', '\\') ?? "",
            nameof(relativePath));
        lock (Gate)
        {
            EnsureAlive();
            _mirrorDir ??= _instance!.GetFunction<int, int>(
                "usd_mirror_dir")
                ?? throw new UsdException(
                    "module has no usd_mirror_dir export " +
                    "(rebuild shim)");
            return InvokeMirrorExport(_mirrorDir, rel);
        }
    }

    /// <summary>Mirror the transitive file-dependency closure of
    /// a root layer into this instance's guest "/data". See
    /// <see cref="UsdRuntime.SyncDependencies"/> for the
    /// semantics.</summary>
    public IReadOnlyList<string> SyncDependencies(
        string rootRelativePath)
    {
        string root = UsdRuntime.ValidateMirrorPath(
            rootRelativePath, nameof(rootRelativePath));
        if (_dataDir == null)
            throw new InvalidOperationException(
                "SyncDependencies requires a DataDirectory: the " +
                "dependency closure is discovered in the host " +
                "data directory.");
        if (!File.Exists(HostPath(root)))
            throw new FileNotFoundException(
                "SyncDependencies root layer not found in the " +
                $"data directory: {root}", HostPath(root));
        if (_hostFileAccess)
            return Array.Empty<string>();

        var mirrored = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            string rel = queue.Dequeue();
            if (!seen.Add(rel)) continue;
            // A referenced file that does not exist host-side
            // cannot be mirrored; composition reports it at
            // stage open, exactly as without this call.
            if (!File.Exists(HostPath(rel))) continue;
            SyncFile(rel);
            mirrored.Add(rel);
            foreach (string dep in ReadLayerDependencies(rel))
            {
                string? target = ResolveDependencyPath(rel, dep);
                if (target != null && !seen.Contains(target))
                    queue.Enqueue(target);
            }
        }
        return mirrored;
    }

    private string HostPath(string rel) => Path.Combine(
        _dataDir!,
        rel.Replace('/', Path.DirectorySeparatorChar));

    // External asset references of one mirrored layer, read in
    // the guest via SdfLayer (sublayers, references, payloads —
    // payloads inside variant sets are reported for every
    // variant). A file that is not an openable layer (a texture,
    // a package-internal path, an unreadable file) is a leaf:
    // genuinely broken layers are still reported by USD's own
    // composition when the stage opens.
    private IReadOnlyList<string> ReadLayerDependencies(string rel)
    {
        if (!IsLayerFileName(rel)) return Array.Empty<string>();
        try
        {
            using var layer = SdfLayer.FindOrOpen("/data/" + rel);
            if (layer == null) return Array.Empty<string>();
            return layer.GetExternalReferences();
        }
        catch (UsdException)
        {
            return Array.Empty<string>();
        }
    }

    private static bool IsLayerFileName(string rel) =>
        rel.EndsWith(".usd", StringComparison.OrdinalIgnoreCase)
        || rel.EndsWith(".usda", StringComparison.OrdinalIgnoreCase)
        || rel.EndsWith(".usdc", StringComparison.OrdinalIgnoreCase)
        || rel.EndsWith(".usdz", StringComparison.OrdinalIgnoreCase);

    // Resolve one asset path from a layer's external references
    // to a '/'-separated path relative to the data directory, or
    // null when it cannot name a file inside the data directory
    // (empty, or escaping the root via ".."). Relative paths
    // resolve against the referencing layer's directory (the USD
    // asset-resolution rule for layer-relative paths); a leading
    // '/' is anchored at the data directory root.
    private static string? ResolveDependencyPath(
        string layerRel, string assetPath)
    {
        if (string.IsNullOrWhiteSpace(assetPath)) return null;
        string p = assetPath.Trim().Replace('\\', '/');
        string combined;
        if (p.StartsWith('/'))
        {
            combined = p.TrimStart('/');
        }
        else
        {
            int slash = layerRel.LastIndexOf('/');
            string dir = slash >= 0 ? layerRel[..slash] : "";
            combined = dir.Length == 0 ? p : dir + "/" + p;
        }
        var parts = new List<string>();
        foreach (string seg in combined.Split('/'))
        {
            if (seg.Length == 0 || seg == ".") continue;
            if (seg == "..")
            {
                if (parts.Count == 0) return null;
                parts.RemoveAt(parts.Count - 1);
            }
            else parts.Add(seg);
        }
        return parts.Count == 0 ? null : string.Join("/", parts);
    }

    // Marshal a relative path into guest memory and invoke a
    // mirror export. Caller holds Gate. Throws UsdException with
    // the shim's error text on a negative return.
    private int InvokeMirrorExport(Func<int, int> export, string rel)
    {
        _callGeneration++;
        byte[] bytes = Encoding.UTF8.GetBytes(rel + "\0");
        int ptr = Guard(() => _malloc.Invoke(bytes.Length));
        try
        {
            bytes.CopyTo(MemSpan(ptr, bytes.Length));
            int rc = Guard(() => export.Invoke(ptr));
            if (rc < 0) throw new UsdException(LastError());
            return rc;
        }
        finally { FreeQuiet(ptr); }
    }

    /// <summary>Cap the backing allocation for large PROT_NONE virtual
    /// memory reservations (SdfPath node pools reserve 256 MiB + 320 MiB
    /// of address space and commit only the spans they use; under
    /// Emscripten an uncapped reservation becomes fully resident linear
    /// memory). The shim default is 32 MiB per reservation; pass 0 to
    /// disable capping. Call after Initialize, before opening stages.
    /// Returns the previous cap in bytes. Requires a shim linked with
    /// -Wl,--wrap,mmap/munmap/mprotect and the
    /// usd_mem_set_reserve_cap export.</summary>
    public int SetVirtualMemoryReserveCap(int bytes)
    {
        lock (Gate)
        {
            EnsureAlive();
            _setReserveCap ??= _instance!.GetFunction<int, int>(
                "usd_mem_set_reserve_cap")
                ?? throw new UsdException(
                    "module has no usd_mem_set_reserve_cap export " +
                    "(rebuild the shim with the reserve-cap interposition)");
            return Guard(() => _setReserveCap.Invoke(bytes));
        }
    }

    private void ResetOptionalExports()
    {
        _syncData = null;
        _mirrorFile = null;
        _mirrorDir = null;
        _stageCacheOpen = null;
        _stageCacheOpenWasi = null;
        _stageCacheOpenBuffer = null;
        _missingExports.Clear();
        _batchRead = null;
        _batchWrite = null;
        _setReserveCap = null;
        _fastGetDouble = _fastGetFloat = _fastGetInt32 = null;
        _fastGetInt64 = _fastGetBool = null;
        _fastSetDouble = null; _fastSetFloat = null;
        _fastSetInt32 = null; _fastSetInt64 = null; _fastSetBool = null;
        _fastPrimInfo = null;
        _pendingPtr = null; _pendingClear = null;
    }

    private T Req<T>(string name) where T : Delegate
    {
        var f = name switch
        {
            _ when typeof(T) == typeof(Func<int>) =>
                (Delegate?)_instance!.GetFunction<int>(name),
            _ when typeof(T) == typeof(Func<int, int>) =>
                (Delegate?)_instance!.GetFunction<int, int>(name),
            _ when typeof(T) == typeof(Func<int, int, int>) =>
                (Delegate?)_instance!.GetFunction<int, int, int>(name),
            _ when typeof(T) == typeof(Func<int, int, int, int>) =>
                (Delegate?)_instance!.GetFunction<int, int, int, int>(name),
            _ => throw new NotSupportedException(typeof(T).Name),
        };
        return (T)(f ?? throw new UsdException($"no export {name}"));
    }

    /// <summary>Release the runtime. Dispose all USD objects first;
    /// not safe to call concurrently with other API calls.</summary>
    /// <summary>Live WASM-side handles; 0 after everything is disposed.</summary>
    public int LiveHandleCount
    {
        get { lock (Gate) { EnsureAlive(); _callGeneration++; return Guard(() => _handleCount.Invoke()); } }
    }

    internal void Release(int handle)
    {
        lock (Gate)
        {
            if (!_alive || _trapped || handle == 0) return;
            _callGeneration++;
            try { _release.Invoke(handle); }  // double release is a safe no-op in shim
            catch (TrapException ex) { _ = MarkTrapped(ex); }
        }
    }

    internal string LastError()
    {
        int cap = 8192;
        int ptr = Guard(() => _malloc.Invoke(cap));
        try
        {
            int len = Math.Min(Guard(() => _lastError.Invoke(ptr, cap)), cap);
            return Encoding.UTF8.GetString(MemSpan(ptr, len));
        }
        finally { FreeQuiet(ptr); }
    }

    private void EnsureScratch(ref int ptr, ref int cap, int needed,
                                      int lastUsed)
    {
        // Release a stale large pending buffer on a small call.
        // This used to live only in the scratch-shrink branch
        // below, which normal operation never reaches (out
        // scratch stays at the 64 KiB floor on the pending path),
        // so large pending buffers were pinned indefinitely.
        // Safe here: every EnsureScratch caller holds Gate and
        // has already bumped _callGeneration for the new call, so
        // no decode is in flight and any array span lease into
        // the pending buffer has already expired by contract.
        if (needed <= _scratchSmallUse)
            MaybeClearLargePending();
        if (ptr != 0 && cap >= needed)
        {
            // Shrink an oversized buffer on a later small call (see the
            // threshold notes at the field declarations). No pending
            // result can be outstanding at this point.
            if (cap <= _scratchShrinkThreshold
                || lastUsed > _scratchSmallUse
                || needed > _scratchSmallUse)
                return;
            FreeQuiet(ptr);
            ptr = 0;
            cap = 0;
        }
        if (ptr != 0) FreeQuiet(ptr);
        long grown = Math.Max((long)needed,
                              Math.Max(ScratchFloor, (long)cap * 2));
        cap = (int)Math.Min(grown, int.MaxValue);
        int want = cap;
        ptr = Guard(() => _malloc.Invoke(want));
        if (ptr == 0) throw new UsdException("wasm malloc failed");
    }

    /// <summary>A shim result located in linear memory, decoded in
    /// place. Valid only while Gate is held and before the next shim
    /// call (see WireReader lifetime). Pending=true means the bytes
    /// live in the shim pending buffer (large result, zero copy);
    /// otherwise they are in host scratch.</summary>
    internal unsafe struct RawResult
    {
        public byte* Ptr;
        public int Len;
        public bool Pending;
    }

    private Func<int>? ResolvePendingPtr() =>
        _pendingPtr ?? ResolveOptional(ref _pendingPtr, "usd_pending_ptr",
            n => _instance!.GetFunction<int>(n));

    private Func<int>? ResolvePendingClear() =>
        _pendingClear ?? ResolveOptional(ref _pendingClear, "usd_pending_clear",
            n => _instance!.GetFunction<int>(n));

    /// <summary>Release the shim pending buffer if it holds a
    /// result larger than the clear threshold. Caller must hold
    /// Gate and guarantee no decode/span lease into the pending
    /// buffer is live (generation already bumped for a new call,
    /// or decode just finished synchronously).</summary>
    private void MaybeClearLargePending()
    {
        if (_pendingBytes <= _pendingClearThreshold) return;
        GuardV(() => ResolvePendingClear()?.Invoke());
        _pendingBytes = 0;
    }

    /// <summary>After a synchronous decode of <paramref name="raw"/>
    /// (batch / prim-info APIs, whose results are managed copies
    /// and cannot back a span lease): release a large pending
    /// buffer immediately instead of pinning it until the next
    /// call. Caller holds Gate.</summary>
    internal void ReleasePendingAfterDecode(RawResult raw)
    {
        if (raw.Pending && raw.Len > _pendingClearThreshold
            && _pendingBytes == raw.Len)
        {
            GuardV(() => ResolvePendingClear()?.Invoke());
            _pendingBytes = 0;
        }
    }

    /// <summary>See UsdRuntime.TrimBuffers. Guest buffers are
    /// released under Gate; the host allocator trim runs after
    /// Gate is released (it is process-wide, not per-instance).</summary>
    internal void TrimBuffers()
    {
        lock (Gate)
        {
            EnsureAlive();
            _callGeneration++;  // expire span leases
            if (_pendingBytes > 0)
            {
                GuardV(() => ResolvePendingClear()?.Invoke());
                _pendingBytes = 0;
            }
            if (_inCap > ScratchFloor && _inPtr != 0)
            {
                FreeQuiet(_inPtr);
                _inPtr = 0; _inCap = 0; _inLastUsed = 0;
            }
            if (_outCap > ScratchFloor && _outPtr != 0)
            {
                FreeQuiet(_outPtr);
                _outPtr = 0; _outCap = 0; _outLastUsed = 0;
            }
        }
        HostAllocator.TryTrim();
    }

    /// <summary>Span over guest memory at a wasm32 address.
    /// Wasmtime's Memory.GetSpan takes an Int64 address, so the int
    /// bit pattern must be zero-extended via uint: a plain (long)
    /// conversion sign-extends, and every address at or above 2 GiB
    /// would go negative and throw ArgumentOutOfRangeException.
    /// All guest-memory reads/writes in this class go through here.
    /// </summary>
    private Span<byte> MemSpan(int address, int length) =>
        _memory!.GetSpan((uint)address, length);

    private unsafe byte* SpanPtr(Span<byte> span) =>
        (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(span));

    /// <summary>
    /// Call a generated export. Caller must hold Gate (generated methods
    /// do) and read the whole result before releasing it / calling
    /// again; the reader points into linear memory, not a copy.
    /// </summary>
    internal WireReader Call(string export, int selfHandle, byte[] args)
    {
        EnsureAlive();
        if (!_exports.TryGetValue(export, out var fn))
        {
            fn = _instance!.GetFunction<int, int, int, int, int, int>(export)
                ?? throw new UsdException($"no export {export}");
            _exports[export] = fn;
        }
        var raw = CallRawBegin(fn, selfHandle, args);
        unsafe { return new WireReader(raw.Ptr, raw.Len); }
    }

    /// <summary>Call a named generated export and return the raw
    /// result location (array span/pooled APIs). Caller must hold
    /// Gate and finish reading before the next shim call.</summary>
    internal RawResult CallBegin(string export, int selfHandle,
                                        ReadOnlySpan<byte> args)
    {
        EnsureAlive();
        if (!_exports.TryGetValue(export, out var fn))
        {
            fn = _instance!.GetFunction<int, int, int, int, int, int>(export)
                ?? throw new UsdException($"no export {export}");
            _exports[export] = fn;
        }
        return CallRawBegin(fn, selfHandle, args);
    }

    /// <summary>
    /// Raw in/out-scratch call, shared by generated exports and
    /// usd_batch_read. Caller must hold Gate and finish decoding the
    /// result before the next shim call. Small results (at most
    /// PendingThreshold) arrive in host scratch; larger results stay in
    /// the shim pending buffer when usd_pending_ptr exists (zero copy),
    /// else they are fetch-copied into scratch as in round1. The
    /// pending buffer cannot be cleared here (the caller decodes
    /// after return, and a span lease may point into it); large
    /// pending buffers are released after decode by the batch
    /// APIs, on the next small call via EnsureScratch, or by
    /// TrimBuffers.
    /// </summary>
    internal RawResult CallRawBegin(
        Func<int, int, int, int, int, int> fn,
        int selfHandle, ReadOnlySpan<byte> args)
    {
        EnsureAlive();
        _callGeneration++;
        EnsureScratch(ref _inPtr, ref _inCap, Math.Max(1, args.Length),
                      _inLastUsed);
        EnsureScratch(ref _outPtr, ref _outCap, ScratchFloor, _outLastUsed);
        args.CopyTo(MemSpan(_inPtr, args.Length));
        _inLastUsed = args.Length;
        int argsLen = args.Length;
        var pendingPtr = ResolvePendingPtr();
        int cap = pendingPtr != null
            ? Math.Min(_outCap, PendingThreshold) : _outCap;
        int rc = Guard(() => fn.Invoke(selfHandle, _inPtr, argsLen, _outPtr, cap));
        if (rc < 0) throw new UsdException(LastError());
        if (rc > cap)
        {
            if (pendingPtr != null && rc > PendingThreshold)
            {
                // Parked in the shim pending slot; decode in place.
                int ptr = Guard(() => pendingPtr.Invoke());
                if (ptr == 0)
                    throw new UsdException("pending result has null ptr");
                _outLastUsed = PendingThreshold;
                _pendingBytes = rc;
                unsafe
                {
                    return new RawResult
                    {
                        Ptr = SpanPtr(MemSpan(ptr, rc)),
                        Len = rc,
                        Pending = true,
                    };
                }
            }
            // Round1 path (old module): fetch without re-executing.
            EnsureScratch(ref _outPtr, ref _outCap, rc, _outLastUsed);
            int got = Guard(() => _fetchPending.Invoke(_outPtr, _outCap));
            if (got != rc) throw new UsdException("pending fetch mismatch");
            _pendingBytes = 0;  // fetched (shim clears/releases it)
        }
        _outLastUsed = rc;
        unsafe
        {
            return new RawResult
            {
                Ptr = SpanPtr(MemSpan(_outPtr, Math.Max(1, rc))),
                Len = rc,
                Pending = false,
            };
        }
    }

    // -------------------------------------- fast / batch export plumbing
    // All of these require the caller to hold Gate.

    private T? ResolveOptional<T>(ref T? field, string name,
                                         Func<string, T?> get)
        where T : Delegate
    {
        if (field != null) return field;
        if (_missingExports.Contains(name)) return null;
        field = get(name);
        if (field == null) _missingExports.Add(name);
        return field;
    }



    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private UsdRuntime.FastStatus FastGetCore(
        Func<int, double, int, int>? fn, string name, int attrHandle,
        UsdTimeCode time, out ReadOnlySpan<byte> scalar)
    {
        scalar = default;
        if (fn == null) return UsdRuntime.FastStatus.Unavailable;
        EnsureAlive();
        _callGeneration++;
        EnsureScratch(ref _outPtr, ref _outCap, ScratchFloor, _outLastUsed);
        int rc = Guard(() => fn.Invoke(attrHandle, time.Value, _outPtr));
        if (rc < 0) throw new UsdException(LastError());
        if (rc == 0) return UsdRuntime.FastStatus.NoValueOrMismatch;
        if (rc != 1)
            throw new UsdException($"{name} returned unexpected status {rc}");
        _outLastUsed = 8;
        scalar = MemSpan(_outPtr, 8);
        return UsdRuntime.FastStatus.Value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal UsdRuntime.FastStatus FastGetDouble(int attr, UsdTimeCode time,
                                             out double value)
    {
        var fn = _fastGetDouble ?? ResolveOptional(ref _fastGetDouble,
            "usd_fast_attr_get_double",
            n => _instance!.GetFunction<int, double, int, int>(n));
        var st = FastGetCore(fn, "usd_fast_attr_get_double", attr, time,
                             out var s);
        value = st == UsdRuntime.FastStatus.Value
            ? BitConverter.Int64BitsToDouble(
                BinaryPrimitives.ReadInt64LittleEndian(s))
            : default;
        return st;
    }

    internal UsdRuntime.FastStatus FastGetFloat(int attr, UsdTimeCode time,
                                            out float value)
    {
        var fn = _fastGetFloat ?? ResolveOptional(ref _fastGetFloat,
            "usd_fast_attr_get_float",
            n => _instance!.GetFunction<int, double, int, int>(n));
        var st = FastGetCore(fn, "usd_fast_attr_get_float", attr, time,
                             out var s);
        value = st == UsdRuntime.FastStatus.Value
            ? BitConverter.Int32BitsToSingle(
                BinaryPrimitives.ReadInt32LittleEndian(s))
            : default;
        return st;
    }

    internal UsdRuntime.FastStatus FastGetInt32(int attr, UsdTimeCode time,
                                            out int value)
    {
        var fn = _fastGetInt32 ?? ResolveOptional(ref _fastGetInt32,
            "usd_fast_attr_get_int32",
            n => _instance!.GetFunction<int, double, int, int>(n));
        var st = FastGetCore(fn, "usd_fast_attr_get_int32", attr, time,
                             out var s);
        value = st == UsdRuntime.FastStatus.Value
            ? BinaryPrimitives.ReadInt32LittleEndian(s) : default;
        return st;
    }

    internal UsdRuntime.FastStatus FastGetInt64(int attr, UsdTimeCode time,
                                            out long value)
    {
        var fn = _fastGetInt64 ?? ResolveOptional(ref _fastGetInt64,
            "usd_fast_attr_get_int64",
            n => _instance!.GetFunction<int, double, int, int>(n));
        var st = FastGetCore(fn, "usd_fast_attr_get_int64", attr, time,
                             out var s);
        value = st == UsdRuntime.FastStatus.Value
            ? BinaryPrimitives.ReadInt64LittleEndian(s) : default;
        return st;
    }

    internal UsdRuntime.FastStatus FastGetBool(int attr, UsdTimeCode time,
                                           out bool value)
    {
        var fn = _fastGetBool ?? ResolveOptional(ref _fastGetBool,
            "usd_fast_attr_get_bool",
            n => _instance!.GetFunction<int, double, int, int>(n));
        var st = FastGetCore(fn, "usd_fast_attr_get_bool", attr, time,
                             out var s);
        value = st == UsdRuntime.FastStatus.Value && s[0] != 0;
        return st;
    }

    private bool FastSetCore(int rc, string name) => rc switch
    {
        1 => true,
        0 => false,
        < 0 => throw new UsdException(LastError()),
        _ => throw new UsdException($"{name} returned unexpected status {rc}"),
    };

    internal bool FastSetDouble(int attr, UsdTimeCode time, double v)
    {
        EnsureAlive();
        var fn = _fastSetDouble ?? ResolveOptional(ref _fastSetDouble,
            "usd_fast_attr_set_double",
            n => _instance!.GetFunction<int, double, double, int>(n))
            ?? throw UsdRuntime.MissingExport("usd_fast_attr_set_double");
        _callGeneration++; return FastSetCore(Guard(() => fn.Invoke(attr, time.Value, v)),
                           "usd_fast_attr_set_double");
    }

    internal bool FastSetFloat(int attr, UsdTimeCode time, float v)
    {
        EnsureAlive();
        var fn = _fastSetFloat ?? ResolveOptional(ref _fastSetFloat,
            "usd_fast_attr_set_float",
            n => _instance!.GetFunction<int, double, float, int>(n))
            ?? throw UsdRuntime.MissingExport("usd_fast_attr_set_float");
        _callGeneration++; return FastSetCore(Guard(() => fn.Invoke(attr, time.Value, v)),
                           "usd_fast_attr_set_float");
    }

    internal bool FastSetInt32(int attr, UsdTimeCode time, int v)
    {
        EnsureAlive();
        var fn = _fastSetInt32 ?? ResolveOptional(ref _fastSetInt32,
            "usd_fast_attr_set_int32",
            n => _instance!.GetFunction<int, double, int, int>(n))
            ?? throw UsdRuntime.MissingExport("usd_fast_attr_set_int32");
        _callGeneration++; return FastSetCore(Guard(() => fn.Invoke(attr, time.Value, v)),
                           "usd_fast_attr_set_int32");
    }

    internal bool FastSetInt64(int attr, UsdTimeCode time, long v)
    {
        EnsureAlive();
        var fn = _fastSetInt64 ?? ResolveOptional(ref _fastSetInt64,
            "usd_fast_attr_set_int64",
            n => _instance!.GetFunction<int, double, long, int>(n))
            ?? throw UsdRuntime.MissingExport("usd_fast_attr_set_int64");
        _callGeneration++; return FastSetCore(Guard(() => fn.Invoke(attr, time.Value, v)),
                           "usd_fast_attr_set_int64");
    }

    internal bool FastSetBool(int attr, UsdTimeCode time, bool v)
    {
        EnsureAlive();
        var fn = _fastSetBool ?? ResolveOptional(ref _fastSetBool,
            "usd_fast_attr_set_bool",
            n => _instance!.GetFunction<int, double, int, int>(n))
            ?? throw UsdRuntime.MissingExport("usd_fast_attr_set_bool");
        _callGeneration++; return FastSetCore(Guard(() => fn.Invoke(attr, time.Value, v ? 1 : 0)),
                           "usd_fast_attr_set_bool");
    }

    /// <summary>usd_batch_read via the shared raw-call helper.
    /// Caller must hold Gate and parse before the next shim call.</summary>
    internal RawResult BatchReadBegin(int stageHandle,
                                             ReadOnlySpan<byte> request)
    {
        EnsureAlive();
        var fn = _batchRead ?? ResolveOptional(ref _batchRead, "usd_batch_read",
            n => _instance!.GetFunction<int, int, int, int, int, int>(n))
            ?? throw UsdRuntime.MissingExport("usd_batch_read");
        return CallRawBegin(fn, stageHandle, request);
    }

    // Profile hook (internal): copies the raw batch response to a
    // byte[] so decomposition harnesses can time invoke separately
    // from BatchProtocol.Parse. Not public API; the copy here is the
    // round1 copy-out cost, kept measurable on purpose.
    internal byte[] BatchReadRawBytes(int stageHandle, byte[] request)
    {
        var raw = BatchReadBegin(stageHandle, request);
        try
        {
            unsafe { return new ReadOnlySpan<byte>(raw.Ptr, raw.Len).ToArray(); }
        }
        finally { ReleasePendingAfterDecode(raw); }
    }

    /// <summary>usd_batch_write via the shared raw-call helper
    /// (same signature/protocol as usd_batch_read). Caller must hold
    /// Gate. Throws UsdException naming the missing export against a
    /// module built without it; nothing is applied in that case.
    /// The (small) response is copied out so the caller can parse it
    /// after releasing Gate.</summary>
    internal byte[] BatchWriteRaw(int stageHandle,
                                         ReadOnlySpan<byte> request)
    {
        EnsureAlive();
        var fn = _batchWrite ?? ResolveOptional(ref _batchWrite, "usd_batch_write",
            n => _instance!.GetFunction<int, int, int, int, int, int>(n))
            ?? throw UsdRuntime.MissingExport("usd_batch_write");
        var raw = CallRawBegin(fn, stageHandle, request);
        try
        {
            unsafe { return new ReadOnlySpan<byte>(raw.Ptr, raw.Len).ToArray(); }
        }
        finally { ReleasePendingAfterDecode(raw); }
    }

    /// <summary>usd_fast_stage_prim_info. Caller must hold Gate and
    /// parse before the next shim call.</summary>
    internal RawResult FastPrimInfoBegin(int stageHandle,
                                                ReadOnlySpan<byte> pathUtf8)
    {
        EnsureAlive();
        var fn = _fastPrimInfo ?? ResolveOptional(ref _fastPrimInfo,
            "usd_fast_stage_prim_info",
            n => _instance!.GetFunction<int, int, int, int, int, int>(n))
            ?? throw UsdRuntime.MissingExport("usd_fast_stage_prim_info");
        return CallRawBegin(fn, stageHandle, pathUtf8);
    }

    // ------------------------------------------- hand-written convenience
    internal int OpenBufferHandle(byte[] data, string extension)
    {
        lock (Gate)
        {
            EnsureAlive();
            _callGeneration++;
            int dataPtr = Guard(() => _malloc.Invoke(Math.Max(1, data.Length)));
            byte[] extBytes = Encoding.UTF8.GetBytes(extension + "\0");
            int extPtr = Guard(() => _malloc.Invoke(extBytes.Length));
            try
            {
                data.CopyTo(MemSpan(dataPtr, data.Length));
                extBytes.CopyTo(MemSpan(extPtr, extBytes.Length));
                int h = Guard(() => _stageOpenBuffer.Invoke(dataPtr, data.Length, extPtr));
                if (h == 0) throw new UsdException(LastError());
                return h;
            }
            finally
            {
                FreeQuiet(dataPtr);
                FreeQuiet(extPtr);
            }
        }
    }

    internal int ValueTypeNameHandle(string token)
    {
        lock (Gate)
        {
            EnsureAlive();
            _callGeneration++;
            byte[] bytes = Encoding.UTF8.GetBytes(token + "\0");
            int ptr = Guard(() => _malloc.Invoke(bytes.Length));
            try
            {
                bytes.CopyTo(MemSpan(ptr, bytes.Length));
                int h = Guard(() => _valueTypeNameFromToken.Invoke(ptr));
                if (h == 0) throw new UsdException(LastError());
                return h;
            }
            finally { FreeQuiet(ptr); }
        }
    }

    internal int OpenWasiHandle(string relativePath)
    {
        lock (Gate)
        {
            EnsureAlive();
            _callGeneration++;
            byte[] bytes = Encoding.UTF8.GetBytes(relativePath + "\0");
            int ptr = Guard(() => _malloc.Invoke(bytes.Length));
            try
            {
                bytes.CopyTo(MemSpan(ptr, bytes.Length));
                int h = Guard(() => _stageOpenWasi.Invoke(ptr));
                if (h == 0) throw new UsdException(LastError());
                return h;
            }
            finally { FreeQuiet(ptr); }
        }
    }

    // --------------------------------------------- stage cache
    // Hand-written exports backing UsdStageCache (see
    // UsdStageCache.cs). Resolved lazily, like the mirror exports:
    // a module built without them still initializes and serves the
    // rest of the API; only the cache APIs then fail, with a clear
    // message.

    internal int StageCacheOpen(int cacheHandle, string guestPath,
                                int loadSet)
    {
        lock (Gate)
        {
            EnsureAlive();
            _callGeneration++;
            _stageCacheOpen ??= _instance!
                .GetFunction<int, int, int, int>(
                    "usd_stage_cache_open")
                ?? throw new UsdException(
                    "module has no usd_stage_cache_open export " +
                    "(rebuild shim)");
            byte[] bytes = Encoding.UTF8.GetBytes(guestPath + "\0");
            int ptr = Guard(() => _malloc.Invoke(bytes.Length));
            try
            {
                bytes.CopyTo(MemSpan(ptr, bytes.Length));
                int h = Guard(() => _stageCacheOpen.Invoke(
                    cacheHandle, ptr, loadSet));
                if (h == 0) throw new UsdException(LastError());
                return h;
            }
            finally { FreeQuiet(ptr); }
        }
    }

    internal int StageCacheOpenWasi(int cacheHandle,
                                    string relativePath, int loadSet)
    {
        lock (Gate)
        {
            EnsureAlive();
            _callGeneration++;
            _stageCacheOpenWasi ??= _instance!
                .GetFunction<int, int, int, int>(
                    "usd_stage_cache_open_wasi")
                ?? throw new UsdException(
                    "module has no usd_stage_cache_open_wasi export " +
                    "(rebuild shim)");
            byte[] bytes = Encoding.UTF8.GetBytes(relativePath + "\0");
            int ptr = Guard(() => _malloc.Invoke(bytes.Length));
            try
            {
                bytes.CopyTo(MemSpan(ptr, bytes.Length));
                int h = Guard(() => _stageCacheOpenWasi.Invoke(
                    cacheHandle, ptr, loadSet));
                if (h == 0) throw new UsdException(LastError());
                return h;
            }
            finally { FreeQuiet(ptr); }
        }
    }

    internal int StageCacheOpenBuffer(int cacheHandle, byte[] data,
                                      string extension, int loadSet)
    {
        lock (Gate)
        {
            EnsureAlive();
            _callGeneration++;
            _stageCacheOpenBuffer ??= _instance!
                .GetFunction<int, int, int, int, int, int>(
                    "usd_stage_cache_open_buffer")
                ?? throw new UsdException(
                    "module has no usd_stage_cache_open_buffer " +
                    "export (rebuild shim)");
            int dataPtr = Guard(() =>
                _malloc.Invoke(Math.Max(1, data.Length)));
            byte[] extBytes = Encoding.UTF8.GetBytes(extension + "\0");
            int extPtr = Guard(() => _malloc.Invoke(extBytes.Length));
            try
            {
                data.CopyTo(MemSpan(dataPtr, data.Length));
                extBytes.CopyTo(MemSpan(
                    extPtr, extBytes.Length));
                int h = Guard(() => _stageCacheOpenBuffer.Invoke(
                    cacheHandle, dataPtr, data.Length, extPtr,
                    loadSet));
                if (h == 0) throw new UsdException(LastError());
                return h;
            }
            finally
            {
                FreeQuiet(dataPtr);
                FreeQuiet(extPtr);
            }
        }
    }

}

/// <summary>Base for handle-owning typed wrappers. Dispose releases the
/// WASM-side object; double Dispose is a no-op. A finalizer releases as a
/// safety net, but explicit Dispose (using) is the intended pattern.
/// Note: the same underlying USD object obtained via different paths is a
/// different wrapper/handle (identity is by e.g. prim Path, not reference).
/// A wrapper belongs to the runtime instance that created it (the
/// default runtime, or a pool instance while leased): using it under a
/// different runtime throws InvalidOperationException, because handle
/// ids are only meaningful inside their own WASM instance. Dispose may
/// be called from any context; it releases on the owning runtime.</summary>
public abstract class UsdHandleObject : IDisposable
{
    internal int Handle { get; private set; }
    internal RuntimeInstance? Owner { get; private set; }
    private bool _disposed;

    protected UsdHandleObject() => Owner = UsdRuntime.AmbientOrDefault;

    protected UsdHandleObject(int handle)
    {
        Handle = handle;
        Owner = UsdRuntime.AmbientOrDefault;
    }

    protected void SetHandle(int handle)
    {
        Handle = handle;
        Owner ??= UsdRuntime.AmbientOrDefault;
    }

    /// <summary>False for a null/invalid handle (e.g. null RefPtr return).
    /// Generated classes with a C++ IsValid() hide this with the real
    /// USD validity check.</summary>
    public bool IsValid() => Handle != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ThrowIfDisposed()
    {
        // Hot path: not disposed and no pool ever created (the
        // single-runtime default) needs no affinity check.
        if (!_disposed && !UsdRuntime.PoolsEverCreated) return;
        ThrowIfDisposedCold();
    }

    private void ThrowIfDisposedCold()
    {
        if (_disposed) throw new ObjectDisposedException(GetType().Name);
        if (!UsdRuntime.PoolsEverCreated) return;
        var ambient = UsdRuntime.AmbientOrDefault;
        if (Owner != null && ambient != null && !ReferenceEquals(Owner, ambient))
            throw new InvalidOperationException(
                $"{GetType().Name} belongs to runtime '{Owner.Name}' " +
                $"but the current runtime is '{ambient.Name}'; handles " +
                "must not cross runtime instances (use the object " +
                "inside the lease that created it, or re-open/re-fetch " +
                "it on the other runtime)");
    }

    /// <summary>Affinity check for passing this handle as an argument
    /// to a call on the ambient runtime (WireWriter.WriteHandle).</summary>
    internal void ThrowIfForeign()
    {
        if (!UsdRuntime.PoolsEverCreated) return;
        var ambient = UsdRuntime.AmbientOrDefault;
        if (Owner != null && ambient != null && !ReferenceEquals(Owner, ambient))
            throw new InvalidOperationException(
                $"{GetType().Name} belongs to runtime '{Owner.Name}' " +
                $"but the current runtime is '{ambient.Name}'; handles " +
                "must not cross runtime instances");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        (Owner ?? UsdRuntime.AmbientOrDefault)?.Release(Handle);
        GC.SuppressFinalize(this);
    }

    ~UsdHandleObject()
    {
        if (!_disposed)
        {
            try { (Owner ?? UsdRuntime.AmbientOrDefault)?.Release(Handle); }
            catch { /* best effort */ }
        }
    }
}
