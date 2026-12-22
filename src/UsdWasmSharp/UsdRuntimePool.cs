// Multi-instance parallelism: a pool of independent WASM runtime
// instances sharing one compiled module. See UsdRuntimePool docs.
using System.Collections.Concurrent;

namespace UsdWasmSharp;

/// <summary>Options for <see cref="UsdRuntimePool.Create"/>.</summary>
public sealed class UsdRuntimePoolOptions
{
    /// <summary>Optional host directory preopened as guest "/data" in
    /// every pool instance (for UsdStage.OpenWasi inside leases).
    /// Each instance mirrors the directory into its own WASM
    /// filesystem at creation; guest writes are per-instance until
    /// that instance's SyncDataDir, so concurrent instances writing
    /// the same paths can overwrite each other on sync. Prefer
    /// OpenBuffer / distinct directories for parallel work.</summary>
    public string? DataDirectory { get; set; }

    /// <summary>USD plugin directories to register in every pool
    /// instance — in particular codeless schema plugins. Same
    /// semantics as UsdOptions.PluginPaths: each entry is a plugin
    /// directory (the directory that itself contains plugInfo.json),
    /// resolved against <see cref="DataDirectory"/> and exposed via
    /// PXR_PLUGINPATH_NAME.</summary>
    public IReadOnlyList<string>? PluginPaths { get; set; }

    /// <summary>Extra environment variables set in the guest (WASI
    /// environment) of every pool instance. Same semantics as
    /// UsdOptions.EnvironmentVariables.</summary>
    public IReadOnlyDictionary<string, string>? EnvironmentVariables
    { get; set; }

    /// <summary>Restrict every pool instance's Initialize-time
    /// mirror of <see cref="DataDirectory"/> to the listed files
    /// (lazy / on-demand mirroring). Same semantics as
    /// UsdOptions.InitialMirrorFiles: each instance starts from
    /// the listed files only, and payload subtrees are copied into
    /// that instance later via its lease's SyncFile /
    /// SyncDirectory. Null (the default) = mirror everything,
    /// exactly the previous behavior.</summary>
    public IReadOnlyList<string>? InitialMirrorFiles { get; set; }

    /// <summary>Honor a "_mirror_init.txt" init-mirror manifest
    /// placed in the <see cref="DataDirectory"/> root for every
    /// pool instance. Same semantics as
    /// UsdOptions.UseDataDirectoryMirrorManifest: default false =
    /// a found manifest is ignored and the whole tree is mirrored
    /// into each instance.</summary>
    public bool UseDataDirectoryMirrorManifest { get; set; }

    /// <summary>Serve every pool instance's
    /// <see cref="DataDirectory"/> directly from the host instead
    /// of mirroring it per instance (Route C; experimental).
    /// Same semantics as UsdOptions.HostFileAccess — note that
    /// this also removes the mirror's write isolation: guest
    /// writes from any instance land in the shared host directory
    /// immediately. Null-valued combination rules match
    /// UsdOptions (requires a DataDirectory, conflicts with
    /// InitialMirrorFiles).</summary>
    public bool HostFileAccess { get; set; }

    /// <summary>Virtual-memory reserve cap applied to every pool
    /// instance at creation (see
    /// UsdRuntime.SetVirtualMemoryReserveCap). Null = shim default
    /// (32 MiB per reservation).</summary>
    public int? VirtualMemoryReserveCapBytes { get; set; }

    /// <summary>Low-memory mode for every pool instance (see
    /// UsdOptions.LowMemory): aggressive pending-buffer release,
    /// 1 MiB batch hint clamp, lower scratch thresholds. The
    /// reserve cap is unchanged (lowering it does not reduce
    /// RSS; see UsdRuntime.SetVirtualMemoryReserveCap).</summary>
    public bool LowMemory { get; set; }
}

/// <summary>
/// A pool of independent UsdWasmSharp runtime instances for parallel
/// throughput. The WASM module itself is single-threaded (WASM
/// threads are not hostable on the current Wasmtime stack), so one
/// runtime serializes all calls; a pool runs N instances — each with
/// its own Store, linear memory and handle table — sharing the one
/// compiled module, so independent stages/files process truly in
/// parallel across cores.
///
/// Thread-safety contract:
/// <list type="bullet">
/// <item>One runtime (default or leased) serializes its calls;
/// calling its API from several threads is safe but not parallel.</item>
/// <item>Different leases run in parallel. Lease a runtime per unit
/// of independent work (per file / per stage).</item>
/// <item>Handles belong to the runtime that created them. Using a
/// handle under a different runtime (e.g. a stage opened in one
/// lease, read in another or outside any lease) throws
/// InvalidOperationException. Dispose is exempt: it releases on the
/// owning runtime from any context.</item>
/// <item>Memory scales with instance count: the compiled module
/// is shared, and each additional instance with a large stage open
/// and batch-read added roughly 15-20 MB RSS in measurement.
/// Holding many more instances than the work needs still adds up,
/// so size the pool to the actual parallelism.</item>
/// </list>
///
/// Requires Usd.Initialize() first (the pool shares its compiled
/// module; compile/cache cost is paid once). Dispose the pool before
/// Usd.Shutdown(). Pool size beyond the core count only adds memory.
/// </summary>
/// <example><code>
/// Usd.Initialize();
/// using var pool = UsdRuntimePool.Create(4);
/// var results = files.AsParallel().Select(f => pool.Run(() =>
/// {
///     using var stage = UsdStage.OpenBuffer(File.ReadAllBytes(f));
///     return stage.ReadBatch().Prims.Count;
/// })).ToArray();
/// </code></example>
public sealed class UsdRuntimePool : IDisposable
{
    private readonly BlockingCollection<RuntimeInstance> _idle;
    private readonly RuntimeInstance[] _all;
    private int _disposed;
    private int _outstanding;

    /// <summary>Number of runtime instances in the pool.</summary>
    public int Count => _all.Length;

    /// <summary>Per-instance creation time (instantiate + usd_init,
    /// sharing the compiled module), in creation order.</summary>
    public IReadOnlyList<long> InstanceStartupMilliseconds { get; }

    private UsdRuntimePool(RuntimeInstance[] instances, long[] startupMs)
    {
        _all = instances;
        InstanceStartupMilliseconds = startupMs;
        _idle = new BlockingCollection<RuntimeInstance>(
            new ConcurrentQueue<RuntimeInstance>());
        foreach (var inst in instances) _idle.Add(inst);
    }

    /// <summary>Create a pool of <paramref name="count"/> instances.
    /// Usd.Initialize() must have completed first.</summary>
    public static UsdRuntimePool Create(int count,
                                        UsdRuntimePoolOptions? options = null)
    {
        if (count < 1)
            throw new ArgumentOutOfRangeException(
                nameof(count), "pool size must be >= 1");
        options ??= new UsdRuntimePoolOptions();
        var (instances, startup) = UsdRuntime.CreatePoolInstances(
            count, options.DataDirectory,
            options.VirtualMemoryReserveCapBytes, options.LowMemory,
            options.PluginPaths, options.EnvironmentVariables,
            options.InitialMirrorFiles, options.HostFileAccess,
            options.UseDataDirectoryMirrorManifest);
        return new UsdRuntimePool(instances, startup);
    }

    /// <summary>Lease a runtime instance, blocking until one is free.
    /// The lease makes that instance the ambient runtime for the
    /// current async context until disposed; all UsdWasmSharp calls
    /// inside then run on it. Dispose the lease (and everything
    /// created under it) to return the instance to the pool.</summary>
    public UsdRuntimeLease Lease()
    {
        ThrowIfDisposed();
        var inst = _idle.Take();
        return Checkout(inst);
    }

    /// <summary>Lease a runtime instance if one becomes free within
    /// <paramref name="timeout"/>; returns null on timeout.</summary>
    public UsdRuntimeLease? TryLease(TimeSpan timeout)
    {
        ThrowIfDisposed();
        return _idle.TryTake(out var inst, timeout)
            ? Checkout(inst)
            : null;
    }

    private UsdRuntimeLease Checkout(RuntimeInstance inst)
    {
        UsdRuntime.BumpLeaseEpoch();
        Interlocked.Increment(ref _outstanding);
        if (Volatile.Read(ref _disposed) != 0)
        {
            Return(inst);
            throw new ObjectDisposedException(nameof(UsdRuntimePool));
        }
        return new UsdRuntimeLease(this, inst);
    }

    internal void Return(RuntimeInstance inst)
    {
        UsdRuntime.BumpLeaseEpoch();
        Interlocked.Decrement(ref _outstanding);
        if (Volatile.Read(ref _disposed) != 0)
        {
            lock (inst.Gate) { inst.DisposeStore(); }
            MaybeReleasePool();
        }
        else
        {
            _idle.Add(inst);
        }
    }

    private void MaybeReleasePool()
    {
        // ReleasePool exactly once: when disposed and the last
        // outstanding lease returns (or immediately in Dispose when
        // none are outstanding). The _disposed flag transition in
        // Dispose owns the "immediate" case; here we only fire when
        // outstanding reaches 0 after disposal, guarded by _released.
        if (Volatile.Read(ref _outstanding) == 0
            && Interlocked.Exchange(ref _released, 1) == 0)
            UsdRuntime.ReleasePool();
    }
    private int _released;

    /// <summary>Run <paramref name="work"/> on a leased instance
    /// (blocking until one is free) and return its result. If the
    /// current context already holds a lease from this pool, the work
    /// runs inline on that instance instead of deadlocking on a
    /// second lease.</summary>
    public T Run<T>(Func<T> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (UsdRuntime.AmbientOrDefault is { } ambient
            && Array.IndexOf(_all, ambient) >= 0)
            return work();
        using var lease = Lease();
        return work();
    }

    /// <summary>Run <paramref name="work"/> on a leased instance.</summary>
    public void Run(Action work)
    {
        ArgumentNullException.ThrowIfNull(work);
        Run<object?>(() => { work(); return null; });
    }

    /// <summary>Run <paramref name="work"/> on a leased instance on a
    /// thread-pool thread. The lease wait is asynchronous, so the
    /// caller thread is not blocked while all instances are busy;
    /// the work itself runs synchronously on its instance.</summary>
    public async Task<T> RunAsync<T>(Func<T> work,
                                     CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        ThrowIfDisposed();
        RuntimeInstance inst;
        while (!_idle.TryTake(out inst!))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(1, cancellationToken).ConfigureAwait(false);
        }
        UsdRuntime.BumpLeaseEpoch();
        Interlocked.Increment(ref _outstanding);
        try
        {
            // Ambient is set inside the Task.Run delegate so it is
            // active on the thread that runs the work (AsyncLocal
            // would also flow in, but explicit is clearer) and never
            // leaks into the caller's context.
            return await Task.Run(() =>
            {
                var prev = UsdRuntime.SwapAmbient(inst);
                UsdRuntime.SetThreadAmbient(inst);
                try { return work(); }
                finally
                {
                    UsdRuntime.SwapAmbient(prev);
                    UsdRuntime.SetThreadAmbient(prev);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally { Return(inst); }
    }

    /// <summary>Dispose the pool: idle instances are released now,
    /// leased instances when their lease is disposed. New leases
    /// throw ObjectDisposedException. Usd.Shutdown() becomes legal
    /// once every lease has been returned.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        while (_idle.TryTake(out var inst))
            lock (inst.Gate) { inst.DisposeStore(); }
        _idle.Dispose();
        MaybeReleasePool();
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(UsdRuntimePool));
    }
}

/// <summary>A leased pool runtime. While the lease is alive, the
/// leased instance is the ambient runtime for this async context:
/// generated bindings, OpenBuffer/OpenWasi, ReadBatch, SyncDataDir
/// and LiveHandleCount all act on it. Dispose returns the instance
/// to the pool; dispose objects created under the lease first (their
/// handles are meaningless on other instances).</summary>
public sealed class UsdRuntimeLease : IDisposable
{
    private readonly UsdRuntimePool _pool;
    private readonly RuntimeInstance _instance;
    private readonly RuntimeInstance? _previousAmbient;
    private int _disposed;

    internal UsdRuntimeLease(UsdRuntimePool pool, RuntimeInstance instance)
    {
        _pool = pool;
        _instance = instance;
        _previousAmbient = UsdRuntime.SwapAmbient(instance);
        UsdRuntime.SetThreadAmbient(instance);
    }

    /// <summary>Instance id (0 is the default runtime; pool instances
    /// are numbered from 1 in creation order across pools).</summary>
    public int InstanceId => _instance.Id;

    /// <summary>Live WASM-side handles on this instance.</summary>
    public int LiveHandleCount => _instance.LiveHandleCount;

    /// <summary>Write back this instance's guest "/data" changes to
    /// the pool's data directory.</summary>
    public int SyncDataDir() => _instance.SyncDataDir();

    /// <summary>Mirror one data-directory file into this
    /// instance's guest "/data" mid-session (lazy mirroring).</summary>
    public int SyncFile(string relativePath) =>
        _instance.SyncFile(relativePath);

    /// <summary>Mirror a whole data-directory subtree into this
    /// instance's guest "/data" mid-session (lazy mirroring).
    /// Returns the number of files copied.</summary>
    public int SyncDirectory(string relativePath) =>
        _instance.SyncDirectory(relativePath);

    /// <summary>Mirror the transitive file-dependency closure of
    /// a root layer into this instance's guest "/data" (lazy
    /// mirroring). See <see cref="UsdRuntime.SyncDependencies"/>
    /// for the semantics.</summary>
    public IReadOnlyList<string> SyncDependencies(
        string rootRelativePath) =>
        _instance.SyncDependencies(rootRelativePath);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        UsdRuntime.SwapAmbient(_previousAmbient);
        _pool.Return(_instance);
        UsdRuntime.SetThreadAmbient(_previousAmbient);
    }
}
