# Agent Guide

Instructions for AI coding agents working on this codebase.

## Project Overview

Pure managed C# implementation of the XZ/LZMA2/LZMA compression format, ported from [XZ Utils 5.8.5](https://github.com/tukaani-project/xz). No native binaries, no P/Invoke.

## Build & Test

```shell
# Build (net11.0 and both netstandard targets; CI adds net8.0 and net10.0)
dotnet build -c Release

# Run all tests
dotnet test -c Release

# Run tests on a single TFM (faster iteration)
dotnet test -c Release --framework net11.0

# Run benchmarks (net11.0 only)
dotnet run --project LzmaNet.Benchmark -c Release
```

The SDK is .NET 11. In CI, the tests run across the `net8.0`, `net10.0`, and `net11.0` targets; locally only `net11.0` is built.
The library also builds `netstandard2.0` and `netstandard2.1` (locally and in CI)
for consumers that are not on .NET 8+; see **Portable targets** below.

## Solution Structure

```
Lzma.Net.slnx                    # XML-format solution (not classic .sln)
LzmaNet/                          # Main library
  Check/                          # CRC32, CRC64 implementations
  Compatibility/                  # netstandard shims (see Portable targets)
  Filters/                        # BCJ/Delta filters (X86, ARM, ARM64, etc.)
  LZ/                             # LZ77 match finders (HC4 hash chain, BT4 binary tree)
  Lzma/                           # LZMA encoder/decoder
  Lzma2/                          # LZMA2 chunked wrapper
  RangeCoder/                     # Range encoder/decoder
  Xz/                             # XZ container (header, block, index, footer)
  XzCompressor.cs                 # One-shot compress/decompress API (sync + async)
  XzCompressStream.cs             # Streaming compression (sync + async + IAsyncDisposable)
  XzDecompressStream.cs           # Streaming decompression (sync + async)
  XzCompressOptions.cs            # Options + XzCheckType enum
  LzmaException.cs                # Exception types
LzmaNet.Tests/                    # TUnit tests
LzmaNet.Tests.Portable20/         # Same tests, run against the netstandard2.0 asset
LzmaNet.Tests.Portable21/         # Same tests, run against the netstandard2.1 asset
LzmaNet.Tests.NetFx/              # Targeted suite on .NET Framework (not in the solution)
LzmaNet.Benchmark/                # Benchmark (not in solution, net11.0 only)
```

## Key Conventions

### Language & Framework
- **C# latest**, file-scoped namespaces (`namespace LzmaNet.Xz;`)
- **Nullable** enabled, **implicit usings** enabled
- **AllowUnsafeBlocks** enabled — use unsafe code when needed for performance
- Namespaces follow folder structure: `LzmaNet.{FolderName}`

### Zero-Copy Design
This is a core design principle. Always prefer:
- `Span<T>` / `ReadOnlySpan<T>` for buffer parameters
- `ArrayPool<byte>.Shared` for temporary buffers (always return in `finally`). Decode buffers (block outputs, copies of compressed blocks, the `.lzma` output) are the exception: they come from the stream's `XzDecompressOptions.BufferPool` (Shared by default) and go back to that pool, never to Shared directly. Shared trims arrays idle for about a minute on later gen-2 collections (sooner under memory pressure), so its large arrays stay resident in between; the option lets an application use a pool it can drop
- `stackalloc` for small fixed-size buffers
- Avoid `byte[]` allocations in hot paths

### Performance-Critical Code (hot loops)
- `RangeDecoder` is a **ref struct** over `ReadOnlySpan<byte>` — it cannot be stored in fields, captured in lambdas, or live across `await`; pass it by `ref`
- The LZMA decoder uses **output-as-window**: the block's output buffer is the dictionary (XZ blocks always start with a dict reset), so there is no separate sliding-window buffer (`OutputWindow` was removed)
- Hot-loop state (range, code, LZMA state, rep distances) is hoisted into locals and written back once per chunk — keep it that way
- **Decoder register budget**: the decode loop wants more than x64's 16 registers, so what stays a local is chosen deliberately. Range coder state is lifted out of the `ref RangeDecoder` into the local `Rc` struct (fields of a by-ref struct live in memory). Every bit, tree, length and distance decode must be `AggressiveInlining`, and the truncation throw helper must NOT be `NoInlining` (a NoInlining call makes the JIT spill range/code around every normalization). All decoder probabilities live in ONE array (`_probs`, fixed `k*` offsets) so the loop holds one base reference; rep1..rep3 and the lc/lp/pb masks are read from fields. Check spills with `DOTNET_JitDisasm=DecodeCore` before and after any change to the loop
- Decoder bits inside trees use `TreeBit` (mask arithmetic, no data-dependent branch); decision bits use `Bit`. Ternaries do NOT become `cmov` here — the JIT does not if-convert inside loops. `TreeBit` takes the probability value from the caller: `BitTree`/`ReverseBitTree` load both children of the node (one 32-bit read) before the bit is known and select by the bit mask, so the next probability load is off the range-coder dependency chain (liblzma does the same). The probability update is liblzma's one-expression form (`p -= (p + (mask0 & kBitModelOffset)) >> 5`). `Bit` returns constants from each branch so the caller's test folds into the compare
- Measured and rejected for the decoder (keep them rejected unless the loop changes shape): preloading in the matched-literal loop (two non-adjacent candidates spill registers, ~1% slower), unrolling the 8 literal bits (−5%, even fully inlined), a lookup table for the literal state update (neutral), 16-byte match copies (neutral), `AggressiveOptimization` on `DecodeCore` (first decode 8% faster, steady state 3% slower — PGO shapes this loop's layout)
- Measure decoder changes with default tiering (dynamic PGO on): PGO-shaped Tier-1 code differed by ±20% from `TieredCompilation=0` code for the same source (a checked/unchecked generic split of the loop was faster without PGO and slower with it, so it was not kept)
- Parallel decoding (`XzDecompressStream`, threads > 1) is a sliding window of in-flight block decodes (`_inFlight`), not batches: batches left threads idle behind each batch's slowest block (2× slower at 64 threads)
- Probability arrays are accessed via `MemoryMarshal.GetArrayDataReference` + `Unsafe.Add` to skip bounds checks; the index invariants are established by array construction — don't change sizes without checking indices
- CRC32/CRC64 use PCLMULQDQ carry-less-multiply folding (slicing-by-8 fallback). Folding constants are DERIVED from the polynomial at startup in `CrcFolding` — the reflected-CLMUL exponent convention is D+width-1 (low half) / D+width-65 (high half) for fold distance D; don't "fix" these without re-running the CRC reference tests
- The match finder uses power-of-two masked chain slots and SIMD match comparison (`Vector256` 32-byte steps, 8-byte word fallback)
- The `Lzma2Encoder` carries the dictionary ACROSS chunks within a block (first chunk 0xE0, continuation chunks 0x80, state reset 0xA0/0xC0 after stored-uncompressed chunks). `LzmaEncoder.ResetState()` and `ResetDictionary()` are separate on purpose — dictionary resets happen once per XZ block, state resets whenever LZMA2 requires them
- The match finder's window is the full dictionary; its buffer slides by multiples of the power-of-two cyclic size and rebases the hash/chain tables so slot mapping stays valid — don't change the slide granularity without revisiting that invariant
- An LZMA2 chunk ends at 2 MiB of input or just short of 64 KiB of output, as in liblzma. The parsers stop at `kFastChunkStop` / `kOptimalChunkStop`, whose margins cover the most they can encode after the check: revisit them if `kNumOpts` or the check points change. A chunk larger than 64 KiB would be written with a truncated size
- `LzmaEncoder.EncodeLzma2Chunk` aborts (returns -1) when a chunk is expanding; the caller stores it uncompressed (at most 64 KiB) and must reset state before the next chunk (LZMA2 requires this anyway)
- The hash-chain finder is fed the block in 64 KiB pieces from inside the parser (`FeedAhead`), because its window slides only on append
- Presets follow xz's `lzma_lzma_preset` exactly (dictionary, match finder, nice_len, depth). Presets 0–3 (and any non-`OptimalParse` properties) use `EncodeChunkFast`, a direct port of liblzma's `lzma_lzma_optimum_fast`; keep its decisions identical to liblzma's. Its lookahead relies on a strict invariant: the match finder sits at `pos` with its hash inserted whenever the lookahead's matches carry over — see the comment on `EncodeChunkFast`. Presets 4–9 use BT4 + `EncodeChunkOptimal`. (Presets 4–6 were a hash chain with a home-grown lazy parser until 2026-11: ~2× faster than xz but 11–16% bigger, and preset 6 lost to `xz -3` on both size and speed, so it was dropped)
- The optimal parser (`RelaxFrom`) records only price and edge per node; a node's state and reps are derived from its final edge when the parse reaches it (`DeriveNodeState`), and nodes are reset to unreached only as far as edges reach (`EnsureOptReset`), both as liblzma does. Length prices are exact per window; distance/align prices are refreshed on liblzma's schedule (128 matches / 16 align uses)
- `XzCompressStream` consumes its input buffer by offset (`_inputStart`); never move the remaining input after each block — that was quadratic for a large `Write` and throttled the multi-threaded pipeline (2.2× at preset 0, 64 threads)
- Measured and rejected for the encoder: stale length prices (+3% speed, +0.2% size at presets 6–9), unchecked `Price`/`PriceLiteral`/`PriceDistCached` array access (−5% at preset 6: worse JIT layout), a separate `RelaxLengths` loop helper (0 inlined, −2% not), BT4 child prefetch, caching `PrefetchHashHead` hashes, inlined HC `Skip` (all 0%). The optimal parser runs ~1.8× liblzma's instructions, but they hide under cache-miss stalls; instruction cuts alone have not moved encode time
- `XzDecompressOptions.MaxOutputSize` must be enforced BEFORE output allocation (decompression-bomb protection); the checks live in `XzBlock` where claimed sizes are first known
- MT compression is a bounded pipeline (`_inFlight` in `XzCompressStream`): blocks must be completed/written strictly in order (oldest first) — XZ requires sequential block order and the index records must match
- The CRC `Fold` helper dispatches PCLMULQDQ (x86/x64) vs PMULL (ARM64) at JIT time; `CrcFolding.IsSupported` is the single gate — keep both paths mathematically identical
- **BT4 invariant (critical)**: `LzmaEncoder.BeginLzma2Block` appends the WHOLE block to the binary-tree match finder before encoding any chunk. The binary-tree finder's early subtree adoption assumes its length limit never grows for later insertions; per-chunk feeding shrinks/regrows the limit at every chunk tail and CORRUPTS the tree (false matches). Symbol lengths are capped at chunk boundaries at use time instead
- `ThreadedMatchFinder` (`XzCompressOptions.MatchFinderThread`) runs the BT4 finder over the whole block on its own thread and queues every position's matches. Output is identical only because the finder's results never depend on the parser: keep `FindMatches` + `MovePos` and a plain `MovePos` leaving the same tree. Every `BeginLzma2Block` needs an `EndLzma2Block` in a `finally`, or a failed encode leaves the thread waiting forever. `FinderThreadBudget` decides who gets one: a finder thread keeps its CPU until its block ends, so CPUs are lent only when no block can need them later. Encodes ask at every LZMA2 chunk, so a block can switch to a finder thread midway, never back
- The optimal parser (`EncodeChunkOptimal`) is a forward DP: node[cur] must be final before `RelaxFrom(cur)` runs (all edges go forward). Node rep/state tracking mirrors the emission methods' updates exactly — if `EncodeRepMatch`/`EncodeMatch` rotation logic changes, `RotateReps`/state transitions in the parser must change with it
- Prices (`RangeCoder/Price.cs`) are 1/16-bit estimates from the reference LZMA table; they affect only ratio, never correctness

### Portable targets

The library ships `netstandard2.0` and `netstandard2.1` alongside
`net8.0`/`net10.0`/`net11.0`, so it runs where .NET 8 is not available. Four rules
keep those targets working.

- **Anything newer than the target goes through `Compatibility/`.** APIs added
  after netstandard2.1 — `Array.MaxLength`, `ObjectDisposedException.ThrowIf`,
  `SHA256.HashData`, the single-argument `Array.Clear`, generic `Enum.IsDefined`
  — and the ones netstandard2.0 also lacks — `Array.Fill`, `Math.Clamp` — are
  called via `Portable`, which forwards to the real framework method on .NET 8+
  and supplies an equivalent otherwise. `BitOperations`, `IsExternalInit`,
  `Index` and `Range` are declared in the framework's own namespaces for the
  builds that need them, so those call sites need no change.
  `MemoryMarshal.GetArrayDataReference` is reached through a per-file alias
  (`Compatibility/MemoryMarshal.cs`) so the decoder's hot loops stay identical.
- **Hardware intrinsics live behind `#if NET8_0_OR_GREATER`.** Neither
  netstandard target can reference `System.Runtime.Intrinsics`, so the CRC
  folding path and the `Vector256`/`Vector128` match comparison are not compiled
  there; `CrcFolding.IsSupported` is hard-false and everything falls through to
  slicing-by-8 and the 64-bit word compare.
- **Use `#if NETSTANDARD2_0`, not `#if NET8_0_OR_GREATER`, for Stream shape.**
  netstandard2.1 *does* have the span and memory overloads of `Stream` and
  `DisposeAsync`; only netstandard2.0 lacks them. Gating those on the wrong
  symbol silently turns the overrides into hiding members on netstandard2.1, so
  a `Stream`-typed caller would reach the base implementation instead of ours.
  The compiler warns (CS0114) — do not suppress it.
- **netstandard2.0 calls other streams through `StreamCompat`.** The library
  hands arbitrary caller-supplied streams a `Span`/`Memory`, which that target's
  `Stream` cannot take, so extension methods rent a pooled array and use the
  `byte[]` overloads. This costs a copy, and it is why the netstandard2.0 build
  is the slowest of the five.

Every `Portable` member is `AggressiveInlining` and picks the same framework
overload the code used before, so the .NET 8+ targets keep their original code:
apart from preprocessor directives, the only change to the hot files is
`Array.Fill` becoming `Portable.Fill`, which inlines back to `Array.Fill` there.

`LzmaNet.Tests.Portable20` and `LzmaNet.Tests.Portable21` compile the whole test
suite again against each netstandard asset — `SetTargetFramework` on their
project references is what forces that, and `PortableAssetTests` asserts the
exact framework name it loaded, so dropping the setting or pointing both at one
asset fails. Compiling a portable target proves nothing on its own; only those
runs exercise the shims.

One test, `DecompressStream_ReadAsync_UsesUnderlyingAsyncIo`, is excluded from
the netstandard2.0 run. That build cannot see `Stream.ReadAsync(Memory<byte>, …)`
and calls the `byte[]` overload, whose .NET default ends in a synchronous read —
visible only because the test host runs that asset on .NET 11. Real consumers of
it are on .NET Framework, where the array overload is itself the async path.

`LzmaNet.Tests.NetFx` runs a targeted suite on .NET Framework 4.7.2, which is
what the netstandard2.0 asset actually ships to — the Portable20 project runs
that same asset on .NET 11, a different BCL. It is **not** in the solution,
because net472 cannot run on the Linux and macOS CI jobs; the
`test (.NET Framework)` workflow job invokes it, and locally:

```shell
dotnet test LzmaNet.Tests.NetFx/LzmaNet.Tests.NetFx.csproj -c Release
```

It is a focused suite rather than the shared sources: those are written against
`Array.Fill`, `Array.MaxLength`, span `Stream.Write` and `Process.WaitForExitAsync`,
so compiling them for net472 would need a second compat layer running through
shared test code. Instead each test drives one shim through the public API.
Nothing needs installing — Windows ships the 4.8 runtime, and
`Microsoft.NETFramework.ReferenceAssemblies` supplies the reference assemblies,
so the project builds even where no targeting pack exists. TUnit needs one
shim of its own (`ModuleInitializerAttribute`, in `Shims.cs`).

Known limit, measured rather than assumed: breaking `BitOperations.TrailingZeroCount`
so the error survives the caller's `>> 3` fails two of these tests, but returning
half from `RoundUpToPowerOf2` does not fail any — preset dictionary sizes are
already powers of two, so that member is close to inert. Do not read a green run
as proof that every shim is exercised.

### Adding a new target

Roslyn stops reporting method-body errors while declaration-level errors are
outstanding, so the first build of a new target under-reports what is missing.
Fix the missing types and bad overrides, build again, and expect a second wave.

### Testing
- **TUnit** — the test project requires `<OutputType>Exe</OutputType>` and `<IsTestProject>true</IsTestProject>`
- Uses Microsoft.Testing.Platform runner (configured via `global.json`)
- Tests can access internals via `InternalsVisibleTo`
- The `xz` CLI is available at `/usr/bin/xz` (WSL) for interop tests
- Use `await Assert.That(...)` for assertions (TUnit assertions are async)
- For byte array equality, use `.SequenceEqual(expected)).IsTrue()` (not `.IsEqualTo()` which does reference equality)

### BCJ Filters
The filters in `LzmaNet/Filters/` are ported from liblzma C source. When modifying:
- Preserve algorithmic fidelity to the C originals
- Watch for C-to-C# pitfalls: `uint` array indexing (needs cast to `int`), bitwise AND as bool (`& mask` needs `!= 0`), signed/unsigned arithmetic differences
- Filters implement `IBcjFilter` with `Encode`/`Decode` methods
- `FilterFactory` creates filter instances by filter ID

### Public API Surface
- Public types: `XzCompressor`, `XzCompressStream`, `XzDecompressStream`, `XzSeekableStream`, `XzCompressOptions`, `XzDecompressOptions`, `XzCheckType`, `XzFilterType`, `LzmaAloneCompressStream`, `LzmaAloneDecompressStream`, `LzmaException`, `LzmaDataErrorException`, `LzmaFormatException`, `LzmaMemoryLimitException`
- Everything else is `internal`
- XML documentation is generated (`GenerateDocumentationFile`)
- Async variants use `ReadOnlyMemory<byte>` instead of `ReadOnlySpan<byte>` (spans cannot cross `await` boundaries)

## Architecture

```
XzCompressor / XzCompressStream / XzDecompressStream   (public API)
  └─ XZ container    (XzHeader, XzBlock, XzIndex — header/block/index/footer)
       └─ BCJ/Delta filters   (X86, ARM, ARM64, IA64, PowerPC, SPARC, RISC-V, ARM-Thumb, Delta)
            └─ LZMA2 codec    (chunked wrapper with dictionary resets)
                 └─ LZMA codec   (LZ77 + adaptive range coding)
                      ├─ HC4 and BT4 match finders
                      ├─ Range encoder / decoder
                      └─ CRC32 / CRC64
```

## Common Pitfalls

1. **TUnit assertions are async** — always `await Assert.That(...)`, not `Assert.Equal(...)`
2. **Byte array equality** — use `a.SequenceEqual(b)).IsTrue()`, not `.IsEqualTo()` (reference equality) or `.IsEquivalentTo()` (O(n²) set comparison)
3. **Multi-TFM builds** — errors may appear in one TFM but not others; always check all of them (CI builds five)
4. **ArrayPool returns** — every `Rent()` must have a matching `Return()` in a `finally` block, to the pool it came from
5. **OutputWindow.TotalPos is `long`** — supports >2GB single blocks; callers must cast appropriately
6. **XZ spec compliance** — the decoder handles concatenated streams, validates backward size, and cross-validates index records against decoded blocks
7. **ReadOnlySpan in async** — cannot use `ReadOnlySpan<byte>` across `await` boundaries; use `ReadOnlyMemory<byte>` or `byte[]` instead

## License

[0BSD](https://opensource.org/license/0bsd)
