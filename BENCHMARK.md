# Benchmarks

Performance comparison of **LzmaNet** (pure managed C#) against the native **xz** CLI (liblzma, C).

## Methodology

- **Scenarios**: the [Silesia corpus](https://sun.aei.polsl.pl/~sdeor/index.php?page=silesia) (211.9 MB, the standard real-world compressor benchmark), a synthetic 16 MB small-file case (repeating patterns + random bytes), and 32 MB of incompressible random data.
- **Timing**: median of 3 timed runs for the large inputs, 5 for the small one, after JIT warmup.
- **Compression**: every implementation runs its own defaults at 1 thread and at 64 threads. On the 16 MB scenario both additionally run a matched 1 MiB block size, because at that input size *both* implementations' default block sizes leave a single block and no parallelism (xz defaults to 3× dictionary = 24 MiB blocks; LzmaNet to `max(2× dictionary, 1 MB)` = 16 MB).
- **Decompression is cross-decode**: all decoders decode the *same* two reference files — one produced by `xz -T64` with its default block size (24 MiB blocks: nine on Silesia, one on the 16 MB input, two on the 32 MB one) and one with 1 MiB blocks — so the decode columns measure decoder speed, not the shape of each encoder's own output. Every decode is byte-verified against the original.
- **Multi-threading**: LzmaNet compression runs a bounded pipeline — each block starts encoding as soon as it is complete, at most N encodes are in flight, and finished blocks stream out in order while newer ones encode. Decompression keeps up to N block decodes in flight, starting the next block as soon as the oldest is handed out, in both the sync and async read paths. Multi-threaded output is byte-identical to single-threaded output.
- **Memory**: compression rows report managed bytes allocated during the median run (Alloc column; n/a for the out-of-process CLI), and the benchmark prints its peak working set at the end. Block-parallel modes hold up to N blocks in flight.
- **Caveats**: the xz CLI numbers include process spawn and pipe overhead (amortized on the large inputs, visible on the small ones).
- **Platform**: .NET 11.0.0, Ubuntu (Linux 5.15), 2× AMD EPYC 7543. The whole run is pinned to one socket with `numactl --cpunodebind=0 --membind=0` (64 logical CPUs, `DOTNET_PROCESSOR_COUNT=64`), and the corpus and temporary files live in tmpfs. xz 5.8.4 built from the release tarball with its default build flags. Preset 6 unless stated.

Percentages are relative to the xz CLI at the same thread count.

## Silesia corpus — 211.9 MB, real-world mix

### Compression

| Implementation | Config | MB/s | % of xz | Ratio | Size | Alloc |
|---|---|---:|---:|---:|---:|---:|
| **LzmaNet** | 1T defaults | 3.0 | 88% | 23.5% | 49,836,212 | 196 MB |
| **LzmaNet** | 64T defaults | 19.5 | 89% | 23.5% | 49,836,212 | 1,916 MB |
| xz CLI — *baseline* | 1T defaults | 3.4 | 100% | 23.2% | 49,211,276 | n/a |
| xz CLI — *baseline* | 64T defaults | 22.0 | 100% | 23.4% | 49,495,408 | n/a |

LzmaNet's 1- and 64-thread outputs are byte-identical: blocks are encoded
deterministically and independently, so only the degree of parallelism differs.

The 64-thread Alloc figure is for a repeated compression in one process. A stream
hands one encoder's match-finder tables back to the shared pool and leaves the
others to the GC, so nothing large stays resident after it, but each
multi-threaded stream allocates its other encoders again.

### Decompression (shared xz-produced references)

| Implementation | Config | 24 MiB blocks MB/s | % of xz | 1 MiB blocks MB/s | % of xz |
|---|---|---:|---:|---:|---:|
| **LzmaNet** | 1T | 105.7 | 79% | 94.6 | 79% |
| **LzmaNet** | 64T | 613.4 | 99% | **1,864.1** | **137%** |
| xz CLI — *baseline* | 1T | 133.5 | 100% | 120.5 | 100% |
| xz CLI — *baseline* | 64T | 621.2 | 100% | 1,360.0 | 100% |

## Synthetic 16 MB — patterns + random bytes

### Compression

| Implementation | Config | MB/s | % of xz | Ratio | Size | Alloc |
|---|---|---:|---:|---:|---:|---:|
| **LzmaNet** | 1T defaults | 13.3 | 120% | 22.9% | 3,844,660 | 41 MB |
| **LzmaNet** | 64T defaults | 13.2 | 117% | 22.9% | 3,844,660 | 57 MB |
| **LzmaNet** | 64T BlockSize=1MiB | 130.7 | 168% | 22.6% | 3,796,164 | 312 MB |
| xz CLI — *baseline* | 1T defaults | 11.1 | 100% | 22.9% | 3,843,916 | n/a |
| xz CLI — *baseline* | 64T defaults | 11.3 | 100% | 22.9% | 3,843,924 | n/a |
| xz CLI — *baseline* | 64T --block-size=1MiB | 78.0 | 100% | 22.6% | 3,792,704 | n/a |

Neither implementation parallelizes 16 MB at default block sizes (a single block has
nothing to split); with matched 1 MiB blocks both scale.

### Decompression (shared xz-produced references)

| Implementation | Config | 24 MiB blocks MB/s | % of xz | 1 MiB blocks MB/s | % of xz |
|---|---|---:|---:|---:|---:|
| **LzmaNet** | 1T | 132.5 | 83% | 132.8 | 78% |
| **LzmaNet** | 64T | 121.8 | 80% | 1,325.1 | 147% |
| xz CLI — *baseline* | 1T | 158.9 | 100% | 169.3 | 100% |
| xz CLI — *baseline* | 64T | 152.7 | 100% | 899.2 | 100% |

## Incompressible 32 MB — random bytes

### Compression

| Implementation | Config | MB/s | % of xz | Ratio | Alloc |
|---|---|---:|---:|---:|---:|
| **LzmaNet** | 1T defaults | 8.4 | 263% | 100.0% | 212 MB |
| **LzmaNet** | 64T defaults | 16.7 | 398% | 100.0% | 391 MB |
| xz CLI — *baseline* | 1T defaults | 3.2 | 100% | 100.0% | n/a |
| xz CLI — *baseline* | 64T defaults | 4.2 | 100% | 100.0% | n/a |

### Decompression (shared xz-produced references)

| Implementation | Config | 24 MiB blocks MB/s | % of xz | 1 MiB blocks MB/s | % of xz |
|---|---|---:|---:|---:|---:|
| **LzmaNet** | 1T | 5,097.2 | 525% | 7,102.3 | 607% |
| **LzmaNet** | 64T | 979.6 | 177% | 1,886.4 | 272% |
| xz CLI — *baseline* | 1T | 971.5 | 100% | 1,170.5 | 100% |
| xz CLI — *baseline* | 64T | 552.5 | 100% | 694.4 | 100% |

Incompressible data is stored in uncompressed LZMA2 chunks, so decoding is close
to a memory copy for the in-process library; the xz CLI is bounded by pipe I/O.
The 64-thread LzmaNet figures vary up to 2.5× between benchmark runs: each decode
takes only tens of milliseconds, and the first few in a process are slower.

## Every preset — Silesia, 1 thread

All ten levels follow xz's `lzma_lzma_preset`: the same dictionary sizes, match
finder, nice length and search depth. Presets 0–3 use xz's fast-mode parser over
a hash chain; 4–9 use the BT4 binary-tree match finder with price-based optimal
parsing. One run each, with up to eight runs in parallel on separate CCDs of the
same socket.

| Preset | LzmaNet time | LzmaNet size | xz time | xz size | Size vs xz | Speed vs xz |
|---:|---:|---:|---:|---:|---:|---:|
| 0 | 11.1 s | 61,351,172 | 9.6 s | 62,587,880 | −2.0% | 86% |
| 1 | 11.4 s | 59,252,836 | 10.6 s | 58,416,876 | +1.4% | 93% |
| 2 | 15.8 s | 57,471,032 | 15.3 s | 56,717,256 | +1.3% | 97% |
| 3 | 21.3 s | 56,303,420 | 22.8 s | 55,754,164 | +1.0% | 107% |
| 4 | 47.7 s | 52,001,172 | 36.1 s | 52,120,204 | −0.2% | 76% |
| 5 | 58.4 s | 50,365,084 | 51.1 s | 49,978,320 | +0.8% | 87% |
| 6 | 67.0 s | 49,836,212 | 58.8 s | 49,211,276 | +1.3% | 88% |
| 7 | 71.3 s | 49,421,616 | 63.2 s | 48,934,844 | +1.0% | 89% |
| 8 | 76.8 s | 49,025,516 | 66.1 s | 48,787,284 | +0.5% | 86% |
| 9 | 79.9 s | 48,974,336 | 68.3 s | 48,755,320 | +0.4% | 86% |

Decoding speed relative to xz depends little on the preset: LzmaNet decodes every level's
`xz -N` output at 68–78% of xz's single-threaded speed in this setup.

## Silesia corpus — preset 9 (BT4 match finder + optimal parser)

One timed run each (these are slow by design).

| Implementation | Config | MB/s | % of xz | Ratio | Size | Alloc |
|---|---|---:|---:|---:|---:|---:|
| **LzmaNet** | preset 9, 1T | 2.6 | 90% | 23.1% | 48,974,336 | 1,224 MB |
| **LzmaNet** | preset 9, 64T | 2.6 | 87% | 23.1% | 48,974,336 | 456 MB |
| xz CLI — *baseline* | -9, 1T | 2.9 | 100% | 23.0% | 48,755,320 | n/a |
| xz CLI — *baseline* | -9, 64T | 3.0 | 100% | 23.0% | 48,772,064 | n/a |

**Ratio parity**: LzmaNet's preset-9 output is within 0.5% of `xz -9`'s size on
real-world data, at 86–90% of its speed. Preset 9 gains nothing from threads at
this input size — its default 128 MB blocks leave little to parallelize on
212 MB (use a smaller `BlockSize` to trade a little ratio for scaling).

The BT4 match finder sizes its hash table like liblzma (2^24 entries at a 64 MiB
dictionary), uses xz's search depth (`16 + nice_len / 2`), and prefetches the
hash slot, tree node and buffer bytes the next positions will read. Like
liblzma's nice_len limit, it searches and orders the tree on prefixes of
`max(nice_len, 64)` bytes and extends only the longest match to full length:
walking to the full 273 bytes made repetitive data encode about 2× slower,
while the limit costs 0.2–0.3% output size on Silesia.

### Match finder thread

`XzCompressOptions.MatchFinderThread` searches for matches on a second thread within
each block, for input with fewer blocks than CPUs. It is off by default, and every
other figure on this page is without it. The output is the same byte for byte. All of
Silesia, one or two runs each:

| Config | Off | On | Speedup |
|---|---:|---:|---:|
| preset 9, `Threads = 1` | 79.3 s | 57.2 s | 1.4× |
| preset 6, `Threads = 1` | 66.4 s | 41.2 s | 1.6× |
| preset 6, `Threads = 4` | 21.1–21.3 s | 13.7–14.5 s | 1.5× |
| preset 6, `Threads = 0`, 64 CPUs | 10.7 s | 7.1–7.5 s | 1.5× |
| preset 6, `Threads = 0`, 8 CPUs | 18.0–18.5 s | 14.0–15.6 s | 1.2× |

It takes up to about 20% more CPU time in total. With enough blocks to keep every CPU
busy, or on very repetitive data, it gains nothing.

### Optimal-parser encode throughput

`dotnet run --project LzmaNet.Benchmark -c Release -- optimal` isolates the
parser on 8 MB of text-like data with a fixed 4 MB dictionary, single-threaded
(median of 3). It exists to measure parser changes without the Silesia
download, and reports output size alongside speed so a speedup can be checked
against an unchanged ratio.

| Config | MB/s | Size |
|---|---:|---:|
| preset 7 | 2.16 | 985,948 |
| preset 9 | 2.16 | 985,948 |
| preset 9 `--extreme` | 2.17 | 985,852 |

Length and distance prices are cached per dynamic-programming window (see
`EnsureLenPrices` and `PriceDistCached`). Nothing is emitted between the
window's relaxation passes, so the coder probabilities cannot change while it
runs and the cached prices are exactly the ones a per-edge computation would
produce.

## Key Takeaways

- **Compression ratio**: every preset follows xz's parameters and lands within **−2.0% to +1.4%** of `xz -N`'s output size on Silesia (preset 9: within 0.5%). The default preset 6 compresses Silesia to 23.5% (xz: 23.2%).
- **Compression speed**: 76–107% of native xz single-threaded on Silesia depending on the preset (88% at the default), 89% at 64 threads. On repetitive data (the 16 MB synthetic scenario) LzmaNet is faster than xz: 120% at the default preset, 168% with matched 1 MiB blocks at 64 threads.
- **Decompression**: single-threaded, native xz decodes real-world data about 1.25× faster (LzmaNet 79% on Silesia). At 64 threads, LzmaNet is faster on 1 MiB-block Silesia: **137% of xz** (1.9 GB/s; an earlier run measured 1.5 GB/s), and level with xz on its default 24 MiB blocks (99%).
- **Incompressible data**: LzmaNet detects expanding chunks early and stores them raw — 2.6–4× faster than xz to compress, and **multi-GB/s to decompress** in-process (stored blocks decode as memcpy + CLMUL CRC).
- **Memory**: the Alloc column shows the throughput trades — parallel modes allocate roughly one block's working set per in-flight encoder, and the BT4 tables of presets 4–9 are large (like xz's).
- **Interoperability**: every decompression figure above is LzmaNet decoding files produced by the native xz encoder, byte-verified.

## How the managed implementation stays close to C

The decoder applies the same disciplines liblzma uses, expressed in C#:

- **Span-based range decoder** — the coder reads from a cached `ReadOnlySpan<byte>`; there is no `Memory<T>.Span` conversion or stream call per normalization.
- **Register discipline** — `range`, `code`, position, LZMA state, and rep0 live in locals inside one decode loop and are written back once per chunk; all probability models sit in one array so the loop holds a single base reference.
- **Preloaded bit trees** — like liblzma's x86-64 assembly, each bit-tree step loads both child probabilities (one 32-bit read) before the current bit is decoded and selects one with the bit mask, so the next probability load is off the range coder's dependency chain. Bits inside trees are decoded without data-dependent branches.
- **No bounds checks on probability models** — probability arrays are accessed via `MemoryMarshal.GetArrayDataReference` + `Unsafe.Add`, mirroring liblzma's pointer arithmetic.
- **Output-as-window** — every XZ block starts with a dictionary reset, so the block's output buffer *is* the dictionary. Each decoded byte is written once, match copies are straight in-buffer copies with a geometric overlap strategy, and no circular-buffer arithmetic runs in the hot loop.
- **Carry-less-multiply CRC32/CRC64** — integrity checks use PCLMULQDQ folding on x86/x64 and PMULL on ARM64 (slicing-by-8 fallback elsewhere), with constants derived from the polynomial at startup.

The encoder carries the **dictionary across LZMA2 chunks** within a block (like xz), uses SIMD match comparison (32 bytes per step with `Vector256`, 8-byte word fallback), a buffered branch-free range encoder, and early abort on expanding (incompressible) chunks. Presets 0–3 use a hash-chain match finder with a port of **xz's fast-mode parser**; presets 4–9 use a **BT4 binary-tree match finder with price-based optimal parsing** — the same split xz makes.

### CRC micro-benchmark

256 MB of random data, median of 5 runs (`dotnet run --project LzmaNet.Benchmark -- crc`):

| | Slicing-by-8 (table) | CLMUL folding | Speedup |
|---|---:|---:|---:|
| CRC32 | 1.62 GB/s | **12.53 GB/s** | 7.7× |
| CRC64 | 1.69 GB/s | **12.50 GB/s** | 7.4× |

The CRC64 check runs over all uncompressed bytes in both directions, so this
shows up directly in decompression throughput — most dramatically on
stored-uncompressed (incompressible) blocks, whose decoding is essentially
memcpy + CRC.

## Running the benchmarks

```shell
dotnet run --project LzmaNet.Benchmark -c Release
```

Requires the `xz` CLI in `PATH` (or at `/usr/bin/xz`) for the native comparison and
for producing the cross-decode reference files. The Silesia corpus (~68 MB download)
is fetched and cached automatically on first run.

To reproduce the figures above on a dual-socket machine, pin the run to one socket:

```shell
DOTNET_PROCESSOR_COUNT=64 numactl --cpunodebind=0 --membind=0 \
  dotnet run --project LzmaNet.Benchmark -c Release
```
