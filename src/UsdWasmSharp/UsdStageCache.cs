// Hand-written partial (not generated): cache-bound Open overloads
// for the generated UsdStageCache class.
//
// The generated bindings include UsdStageCache itself (construction,
// Size, Find, Erase, Clear, ...), but UsdStageCacheContext -- the
// scoped object that binds a cache so UsdStage::Open consults it --
// is not generatable (non-copyable RAII), so a generated cache could
// never be populated by opening through it. The overloads below
// close that gap: each one binds the cache in the shim for the
// duration of the open (usd_stage_cache_open* exports).
namespace UsdWasmSharp;

/// <summary>
/// Cache-bound open overloads for <see cref="UsdStageCache"/> (the
/// generated class provides construction, <c>Size</c>, <c>Find</c>,
/// <c>Erase</c>, <c>Clear</c> and the rest of the USD surface).
///
/// <para><b>Why:</b> opening a stage in this library is dominated by
/// composition (85--98% of open+traverse time on large scenes), and a
/// cache hit skips composition entirely: repeat opens of the same
/// request measured ~650 ms -&gt; ~2 ms on a 12k-prim scene and
/// ~2.3 s -&gt; ~30 ms on a 114k-prim scene (production module). The
/// pattern this serves is "the same file opened repeatedly"
/// (per-request server work, iterative tooling, preview re-opens).
/// It does nothing for "many different files" -- that is what
/// <see cref="UsdRuntimePool"/> is for. The two compose, but a cache
/// lives inside one runtime instance's memory, so pool instances
/// cannot share one: create the cache inside the lease that uses
/// it.</para>
///
/// <para><b>Identity:</b> a cache hit returns the same underlying
/// stage object. As everywhere in this library, each open still
/// hands out a distinct <see cref="UsdStage"/> wrapper with its own
/// handle (cf. calling <see cref="UsdStage.GetPrimAtPath"/> twice);
/// sameness of the stage is observable through stage state, not
/// wrapper identity: load state set through one wrapper is in
/// effect on the other, <see cref="UsdStageCache.Contains"/> accepts
/// both, and the cache's <c>Size</c> does not grow on a repeat open.
/// A stage opened <em>outside</em> a cache is always a distinct
/// stage, even for the same file. Disposing one wrapper releases
/// only its handle; the stage stays alive in the cache.</para>
///
/// <para><b>Matching and load sets:</b> requests match on the root
/// layer (plus session layer / resolver context, which these
/// overloads do not vary), exactly as in USD. The
/// <see cref="UsdStageInitialLoadSet"/> argument is <em>not</em>
/// part of matching: it takes effect when the stage is first
/// manufactured; on a cache hit the cached stage is returned with
/// whatever load state it currently has. Load state is mutable
/// stage state, shared by everyone holding the stage.</para>
///
/// <para><b>Ownership:</b> the cache keeps its stages alive until
/// they are erased, the cache is cleared, or the cache itself is
/// disposed (which drops only the cache's references -- stages
/// already handed out stay usable). There is no persistence: the
/// cache is in-memory only and dies with its runtime
/// instance.</para>
/// </summary>
public sealed partial class UsdStageCache
{
    /// <summary>Open a stage by guest path (a path inside the WASM
    /// filesystem, e.g. "/data/scene.usda" -- the same path semantics
    /// as <see cref="UsdStage.Open(string)"/>) through this cache.
    /// Repeat opens of the same request return the cached
    /// stage.</summary>
    public UsdStage Open(string filePath) =>
        Open(filePath, UsdStageInitialLoadSet.LoadAll);

    /// <summary>Open a stage by guest path through this cache, with
    /// an initial load set. The load set takes effect only when the
    /// stage is first manufactured; on a cache hit it is ignored
    /// (see the class remarks).</summary>
    public UsdStage Open(string filePath, UsdStageInitialLoadSet load)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(filePath);
        return new UsdStage(UsdRuntime.StageCacheOpenHandle(
            Handle, filePath, (int)load));
    }

    /// <summary>Open a stage from the WASI-preopened data directory
    /// by relative path (the same resolution as
    /// <see cref="UsdStage.OpenWasi"/>) through this cache.</summary>
    public UsdStage OpenWasi(string relativePath) =>
        OpenWasi(relativePath, UsdStageInitialLoadSet.LoadAll);

    /// <summary>Open a stage from the data directory through this
    /// cache, with an initial load set (first open only; see
    /// <see cref="Open(string, UsdStageInitialLoadSet)"/>).</summary>
    public UsdStage OpenWasi(string relativePath,
                             UsdStageInitialLoadSet load)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(relativePath);
        return new UsdStage(UsdRuntime.StageCacheOpenWasiHandle(
            Handle, relativePath, (int)load));
    }

    /// <summary>Open a stage from in-memory USD bytes through this
    /// cache. Identical bytes map to the same content-addressed
    /// backing file, so repeat opens of the same bytes hit the
    /// cache.</summary>
    public UsdStage OpenBuffer(byte[] data, string extension = "usdc") =>
        OpenBuffer(data, extension, UsdStageInitialLoadSet.LoadAll);

    /// <summary>Open a stage from in-memory USD bytes through this
    /// cache, with an initial load set (first open only; see
    /// <see cref="Open(string, UsdStageInitialLoadSet)"/>).</summary>
    public UsdStage OpenBuffer(byte[] data, string extension,
                               UsdStageInitialLoadSet load)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(extension);
        return new UsdStage(UsdRuntime.StageCacheOpenBufferHandle(
            Handle, data, extension, (int)load));
    }
}
