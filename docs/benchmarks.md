# Benchmarks

> The facade table below is the pre-optimization measurement
> (2026-12-19). Post-optimization numbers and the native C++
> comparison are in the second half of this file.

Same-machine comparison against a pythonnet-based typed facade over the
same OpenUSD 26.11, measured 2026-12-19 on the development machine,
.NET 8.0.124. Seven interleaved rounds (AB/BA alternating, fresh process
per round, a preparatory run + forced GC), medians below. Checksums matched across
both implementations (and raw pxr reference) for every workload.

| Workload | Facade (pythonnet) | UsdWasmSharp | Ratio | pxr direct (ref) |
|---|---:|---:|---:|---:|
| startup_init [ms] | 359.9 | **216.6** | 1.66× faster | — |
| open_small [ms/op] | **0.195** | 0.342 | 1.75× slower | 0.143 |
| open_big [ms/op] | **4.35** | 16.25 | 3.7× slower | 5.28 |
| micro_get [ns/op] | 2,480 | **1,105** | 2.24× faster | 1,479 |
| get_prim [ns/op] | 5,429 | **2,233** | 2.43× faster | 1,667 |
| bulk [ms/iter] | 229.0 | **49.1** | 4.67× faster | 60.4 |
| array_points [ms/iter] | 39.3 | **1.64** | 23.9× faster | 22.4 |

First startup with no serialized-module cache: about 19–22 s (module
compile + cache write). With cache: about 217 ms.

Notes:

- Workloads: micro_get = 200k attribute Gets; get_prim = 100k
  GetPrimAtPath+GetTypeName (UsdWasmSharp includes Dispose per call);
  bulk = traverse big scene (2,002 prims) reading path/type and every
  attribute; array_points = read 50,000 Vec3f points and sum x.
- API-shape differences are included as-is (list traversal + Dispose vs
  range enumeration + GC). OpenUSD internal composition may use TBB
  parallelism on the native side; the WASM module is single-threaded.
- These numbers are for this machine and workload set only.

## Native C++ comparison (post-optimization round 2, 2026-12-20)

Measured on the development machine (.NET 8.0.124), interleaved rounds,
fresh process per round, medians, checksums matched. Round-2
values: 5 rounds, load ~1.1; native column quoted from the
previous 7-round measurement (load ~1.0). Native = same OpenUSD
v26.11.1 C++ core build (Release, shared libraries, no
imaging/Python; TBB-parallel composition). WASM is
single-threaded. Module: 15,841,297 bytes (shim -Oz, /data mirror,
batch/fast/write/pending/reserve-cap exports, 12,900 total).

| Workload | Native C++ | UsdWasmSharp | Ratio |
|---|---:|---:|---:|
| startup_init, cached [ms] | immediate | ~90 | — |
| open_big [ms] | 10.5 | 13.9 | 1.3× |
| micro_get fast [ns] | 228 | 570 | 2.5× |
| micro_set fast [ns] | 2,529 | 4,176 | 1.7× |
| prim info [ns] | 233 | 1,561 | 6.7× |
| bulk batch [ms] | 12.3 | 25.0 (struct 22.9) | 2.0× |
| traverse batch [ms] | 0.137 | 0.72 | 5.3× |
| array_points read 50k [ms] | 0.038 | 0.44 (span 0.15) | 12× (span 4×) |
| array_write 50k [ms] | 0.087 | 0.39 | 4.5× |
| chess set open [ms] | 0.84 | 1.98 | 2.4× |
| chess bulk [ms] | 3.98 | 15.7 old API+POD (batch 18.8) | 3.9× |
| author_define 2000 Cube [ms] | 180–232 | 243.2 (WriteBatch) | ~1.1–1.4× |
| open_big RSS | ~62 MiB | ~118 MiB | ~2.0× |
| chess bulk RSS | ~62 MiB | ~160 MiB | ~2.7× |

Guidance: scalar-heavy bulk reads favor `ReadBatch` /
`ReadBatchStruct`; array-heavy scenes favor the generated API
with POD memcpy or `TryGetArraySpan<T>` (chess bulk batch
18.8 ms vs old-API 15.7 ms). Bulk authoring favors `WriteBatch`
(~8% over per-call; OpenUSD authoring itself dominates), while
repeated updates through held handles favor the fast scalar
setters. First-time compile with no cache ~16.5 s; cached startup ~90 ms (includes
dataDir mirror). Memory (Linux x64, cache hit): after-init RSS
~112 MiB, open_big ~118 MiB, chess bulk (big_test still open)
~160 MiB. RSS includes ~37 MiB of shared clean pages, so PSS is
lower. SdfPath node-pool virtual reservations (256 MiB + 320 MiB)
are capped at 32 MiB backing each by default
(`UsdRuntime.SetVirtualMemoryReserveCap`); without the cap RSS
was ~710 MiB. Lowering the cap does not reduce RSS and exceeding
it corrupts the guest heap and traps, leaving the instance
unusable. Single machine / single dataset; do not generalize
beyond it.
