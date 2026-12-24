# LzmaNet API Reference

LzmaNet is a **native C# implementation** of XZ/LZMA2 compression with no native dependencies. All types are in the `LzmaNet` namespace.

---

## XzCompressor

```csharp
public static class XzCompressor
```

Static helper for one-shot compression and decompression of byte buffers. Internally wraps `XzCompressStream` / `XzDecompressStream`.

### Methods

#### Compress

```csharp
public static byte[] Compress(ReadOnlySpan<byte> data, XzCompressOptions? options = null)
```

Compresses `data` into XZ format and returns the compressed bytes.

| Parameter | Type | Description |
|-----------|------|-------------|
| `data` | `ReadOnlySpan<byte>` | The uncompressed data. |
| `options` | `XzCompressOptions?` | Compression options. `null` uses defaults (preset 6, CRC64, single-threaded). |

**Returns:** `byte[]` — the XZ compressed output.

**Exceptions:**

| Exception | Condition |
|-----------|-----------|
| `LzmaException` | The compressed output does not fit in one array (about 2 GiB). Use `XzCompressStream`. |

**Example:**

```csharp
byte[] compressed = XzCompressor.Compress(data);
byte[] compressed = XzCompressor.Compress(data, new XzCompressOptions { Preset = 9 });
```

---

#### CompressAsync

```csharp
public static Task<byte[]> CompressAsync(
    ReadOnlyMemory<byte> data,
    XzCompressOptions? options = null,
    CancellationToken cancellationToken = default)
```

Asynchronously compresses `data` into XZ format. Uses `ReadOnlyMemory<byte>` instead of `ReadOnlySpan<byte>` since spans cannot cross `await` boundaries.

| Parameter | Type | Description |
|-----------|------|-------------|
| `data` | `ReadOnlyMemory<byte>` | The uncompressed data. |
| `options` | `XzCompressOptions?` | Compression options. `null` uses defaults. |
| `cancellationToken` | `CancellationToken` | Token to cancel the operation. |

**Returns:** `Task<byte[]>` — the XZ compressed output.

**Exceptions:**

| Exception | Condition |
|-----------|-----------|
| `LzmaException` | The compressed output does not fit in one array (about 2 GiB). Use `XzCompressStream`. |

**Example:**

```csharp
byte[] compressed = await XzCompressor.CompressAsync(data);
byte[] compressed = await XzCompressor.CompressAsync(data, new XzCompressOptions { Preset = 9 });
```

---

#### Decompress (to byte array)

```csharp
public static byte[] Decompress(ReadOnlySpan<byte> compressedData)
public static byte[] Decompress(ReadOnlySpan<byte> compressedData, int threads)
public static byte[] Decompress(ReadOnlySpan<byte> compressedData, XzDecompressOptions? options)
```

Decompresses XZ data and returns the result as a new byte array.

The `threads` overload decodes XZ blocks in parallel. Parallelism applies per XZ
block, so it only helps for multi-block streams (e.g., produced with
`XzCompressOptions.Threads > 1` or a small `XzCompressOptions.BlockSize`);
single-block streams decode serially.

| Parameter | Type | Description |
|-----------|------|-------------|
| `compressedData` | `ReadOnlySpan<byte>` | The XZ compressed data. |
| `threads` | `int` | Decoder threads: `0` = all CPUs, `1` = single-threaded, `N` = up to N threads. |

**Returns:** `byte[]` — the decompressed data.

**Exceptions:**

| Exception | Condition |
|-----------|-----------|
| `LzmaFormatException` | Data is not in valid XZ format. |
| `LzmaDataErrorException` | Compressed data is corrupt or integrity check failed. |
| `LzmaException` | The decompressed data does not fit in one array (about 2 GiB), or a block's dictionary is too large to stream (see [Large Blocks](#large-blocks)). |

**Example:**

```csharp
byte[] restored = XzCompressor.Decompress(compressed);
byte[] restored = XzCompressor.Decompress(compressed, threads: 0); // parallel block decode
```

---

#### DecompressAsync

```csharp
public static Task<byte[]> DecompressAsync(
    ReadOnlyMemory<byte> compressedData,
    CancellationToken cancellationToken = default)
```

Asynchronously decompresses XZ data and returns the result as a new byte array.

| Parameter | Type | Description |
|-----------|------|-------------|
| `compressedData` | `ReadOnlyMemory<byte>` | The XZ compressed data. |
| `cancellationToken` | `CancellationToken` | Token to cancel the operation. |

**Returns:** `Task<byte[]>` — the decompressed data.

**Exceptions:**

| Exception | Condition |
|-----------|-----------|
| `LzmaFormatException` | Data is not in valid XZ format. |
| `LzmaDataErrorException` | Compressed data is corrupt or integrity check failed. |
| `LzmaException` | The decompressed data does not fit in one array (about 2 GiB), or a block's dictionary is too large to stream (see [Large Blocks](#large-blocks)). |

---

#### Decompress (into buffer)

```csharp
public static int Decompress(ReadOnlySpan<byte> compressedData, Span<byte> output)
```

Decompresses XZ data into a caller-provided buffer.

| Parameter | Type | Description |
|-----------|------|-------------|
| `compressedData` | `ReadOnlySpan<byte>` | The XZ compressed data. |
| `output` | `Span<byte>` | Destination buffer. |

**Returns:** `int` — number of decompressed bytes written.

**Exceptions:**

| Exception | Condition |
|-----------|-----------|
| `LzmaFormatException` | Data is not in valid XZ format. |
| `LzmaDataErrorException` | Compressed data is corrupt. |
| `LzmaException` | The decompressed data does not fit in one array (about 2 GiB), or a block's dictionary is too large to stream (see [Large Blocks](#large-blocks)). |
| `ArgumentException` | `output` is too small for the decompressed data. |

---

#### MaxCompressedSize

```csharp
public static long MaxCompressedSize(long uncompressedSize)
```

Returns the worst-case compressed size for the given input size. Useful for pre-allocating buffers.

| Parameter | Type | Description |
|-----------|------|-------------|
| `uncompressedSize` | `long` | Size of the uncompressed data in bytes. |

**Returns:** `long` — maximum possible compressed size including XZ overhead.

---

## XzCompressStream

```csharp
public sealed class XzCompressStream : Stream
```

A **write-only** stream that compresses data into XZ format on the fly. Written bytes are LZMA2-compressed and emitted to the underlying output stream. Disposing the stream finalizes the XZ container (writes index and footer).

This is a native C# `Stream` implementation — no native code is invoked.

### Constructor

```csharp
public XzCompressStream(Stream stream, XzCompressOptions? options = null, bool leaveOpen = false)
```

| Parameter | Type | Description |
|-----------|------|-------------|
| `stream` | `Stream` | The output stream to write compressed data to. |
| `options` | `XzCompressOptions?` | Compression options. `null` uses defaults. |
| `leaveOpen` | `bool` | If `true`, the underlying stream is not closed on dispose. |

**Exceptions:**

| Exception | Condition |
|-----------|-----------|
| `ArgumentNullException` | `stream` is `null`. |
| `ArgumentOutOfRangeException` | Options contain invalid values. |

**Example:**

```csharp
using var output = File.Create("data.xz");
using (var xz = new XzCompressStream(output))
{
    xz.Write(data);
}
```

**Async example:**

```csharp
using var output = File.Create("data.xz");
await using (var xz = new XzCompressStream(output))
{
    await xz.WriteAsync(data);
}
```

**Multi-threaded compression:**

```csharp
var opts = new XzCompressOptions { Preset = 6, Threads = 4 };
using var output = File.Create("data.xz");
using (var xz = new XzCompressStream(output, opts))
{
    input.CopyTo(xz);
}
```

### Async Support

`XzCompressStream` implements `IAsyncDisposable` and supports the following async methods:

- `WriteAsync(ReadOnlyMemory<byte>, CancellationToken)` — writes and compresses data asynchronously
- `WriteAsync(byte[], int, int, CancellationToken)` — array-based overload
- `FlushAsync(CancellationToken)` — flushes the underlying stream. Input is compressed in whole blocks (when a block fills, and on dispose), so data written since the last full block is not yet in the output
- `DisposeAsync()` — finalizes the XZ stream and disposes resources asynchronously

If a `Write`/`WriteAsync` call throws or is cancelled, the stream is marked failed: later writes and flushes rethrow the original exception, and `Dispose`/`DisposeAsync` release resources without writing the index and footer. The output is then a truncated .xz that readers reject, rather than a valid-looking file that may be missing data. Disposing does not throw in this case, so don't treat the output as complete after catching a write exception.

### Abort

```csharp
public void Abort()
```

The stream cannot see a failure in the caller's own loop. If the source read throws or the user cancels, a `using` block still disposes the stream, and disposing seals what was written so far into a valid .xz that passes `xz -t`. Call `Abort()` before the stream is disposed to prevent that: `Dispose`/`DisposeAsync` then wait for block encodes in flight and release resources (and the underlying stream, unless `leaveOpen`) without writing the remaining blocks, the index or the footer. Readers then reject the output as truncated.

`Abort` writes nothing and does not wait, so there is no async variant: the `using` or `await using` that follows does the release. Once the stream is disposed, `Abort` has no effect.

After `Abort`, writes are discarded and flushes do nothing. A wrapper that writes or flushes into the stream from its own `Dispose`, such as a `StreamWriter` or a `BufferedStream`, therefore does not replace your exception with one of its own. If a write had already failed, later writes and flushes still rethrow that failure.

`Abort` is not synchronized. Call it from the code that owns the writes, such as the copy loop's `catch` block, never concurrently with `Write`, `Flush` or `Dispose`: a `Dispose` already running on another thread may still seal the output.

```csharp
await using var output = File.Create(path);
await using var xz = new XzCompressStream(output);
try
{
    await source.CopyToAsync(xz, cancellationToken);
}
catch
{
    xz.Abort();
    throw;
}
```

Use `await using` instead of `using` for async disposal:

```csharp
await using var xz = new XzCompressStream(output);
```

### Stream Properties

| Property | Value |
|----------|-------|
| `CanRead` | `false` |
| `CanWrite` | `true` |
| `CanSeek` | `false` |

---

## XzDecompressStream

```csharp
public sealed class XzDecompressStream : Stream
```

A **read-only** stream that decompresses XZ data on the fly. Reads from the underlying stream, decompresses one XZ block at a time, and returns decompressed bytes to the caller.

This is a native C# `Stream` implementation — no native code is invoked.

### Constructors

```csharp
public XzDecompressStream(Stream stream, bool leaveOpen = false)
public XzDecompressStream(Stream stream, int threads, bool leaveOpen = false)
public XzDecompressStream(Stream stream, XzDecompressOptions? options, bool leaveOpen = false)
```

| Parameter | Type | Description |
|-----------|------|-------------|
| `stream` | `Stream` | The stream containing XZ compressed data. |
| `threads` | `int` | Decoder threads: `0` = all CPUs, `1` = single-threaded (default), `N` = up to N threads. |
| `leaveOpen` | `bool` | If `true`, the underlying stream is not closed on dispose. |

When `threads > 1`, XZ blocks are read sequentially but decoded in parallel, in
both the synchronous and asynchronous read paths: up to `threads` blocks decode
at once, and the next one starts as soon as the oldest is handed out.
Parallelism applies per XZ block, so multi-block streams are required to
benefit; up to `threads` + 1 decoded blocks are held in memory at a time, so
peak memory use grows with the thread count and block size.

**Exceptions:**

| Exception | Condition |
|-----------|-----------|
| `ArgumentNullException` | `stream` is `null`. |
| `ArgumentOutOfRangeException` | `threads` is negative. |

**Read exceptions** (`Read`, `ReadAsync`, `CopyTo`):

| Exception | Condition |
|-----------|-----------|
| `LzmaFormatException` | The data is not in XZ format. |
| `LzmaDataErrorException` | The data is corrupt or truncated, or an integrity check failed. |
| `LzmaMemoryLimitException` | The output would exceed `MaxOutputSize`. Only that configured limit throws it. |
| `LzmaException` | Valid input this implementation cannot handle: a block whose dictionary is too large to stream (see [Large Blocks](#large-blocks)), or an unsupported filter. Raising `MaxOutputSize` does not help. |

**Example:**

```csharp
using var input = File.OpenRead("data.xz");
using var xz = new XzDecompressStream(input);
using var output = File.Create("data.bin");
xz.CopyTo(output);
```

**Async example:**

```csharp
using var input = File.OpenRead("data.xz");
using var xz = new XzDecompressStream(input);
using var output = File.Create("data.bin");
await xz.CopyToAsync(output);
```

### Async Support

`XzDecompressStream` supports the following async methods. When `Threads > 1`,
the async read path decodes blocks in parallel just like the sync path (raw
blocks are read with async I/O; decoding runs on worker threads).

- `ReadAsync(Memory<byte>, CancellationToken)` — reads decompressed data asynchronously
- `ReadAsync(byte[], int, int, CancellationToken)` — array-based overload

### Concatenated Streams

`XzDecompressStream` supports reading **concatenated XZ streams** — multiple XZ streams appended back-to-back, optionally separated by null-byte padding (multiples of 4 bytes). This is compatible with `xz --keep` and `cat file1.xz file2.xz > combined.xz`.

### Large Blocks

Blocks that decode to at most 256 MiB are decoded whole, so their integrity check is verified before any of their data is returned. Larger blocks, with or without BCJ/Delta filters, are decoded a chunk at a time through a window of about twice the dictionary size, so memory stays bounded however large the block is. This is the case for single-threaded `xz` output (`xz -T1`, older xz versions), which stores a whole file in one block. Like `xz -d`, such a block's data is returned as it is decoded, and corruption is reported by an `LzmaDataErrorException` at the end of the block, after earlier data was returned.

The streaming window keeps a full dictionary of history, and it is one array. A block larger than about 2 GiB whose header declares a dictionary of 2 GiB or more (the format allows up to 4 GiB − 1) therefore cannot be decoded. It fails with `LzmaException`. If its uncompressed size is known (from the block header, or for `XzSeekableStream` from the index), it fails before any output. If not, it fails when decoding reaches about 2 GiB, after that data was returned.

### Stream Properties

| Property | Value |
|----------|-------|
| `CanRead` | `true` |
| `CanWrite` | `false` |
| `CanSeek` | `false` |

---

## XzCompressOptions

```csharp
public sealed class XzCompressOptions
```

Configuration object for XZ compression. All properties have sensible defaults matching `xz -6`.

### Properties

#### Preset

```csharp
public int Preset { get; set; } = 6;
```

Compression level from 0 (fastest, largest) to 9 (slowest, smallest). Controls dictionary size, match-finder choice, and parsing strategy: as in xz, presets 0–3 use the fast-mode parser with the hash-chain finder, and 4–9 use the BT4 binary-tree finder with price-based optimal parsing (smaller output at substantially lower speed). Output is at most about 1.4% larger than `xz`'s at the same level.

| Preset | Dictionary Size |
|--------|----------------|
| 0 | 256 KB |
| 1 | 1 MB |
| 2 | 2 MB |
| 3–4 | 4 MB |
| 5–6 | 8 MB |
| 7 | 16 MB |
| 8 | 32 MB |
| 9 | 64 MB |

---

#### Extreme

```csharp
public bool Extreme { get; set; } = false;
```

When `true`, the encoder spends significantly more CPU time searching for better matches, improving the compression ratio without increasing memory usage. Equivalent to `xz --extreme` / `xz -e`.

---

#### Threads

```csharp
public int Threads { get; set; } = 1;
```

Number of threads for parallel block compression:

- `0` — use all available CPUs (`Environment.ProcessorCount`)
- `1` — single-threaded (default)
- `N` — use exactly N threads

When using multiple threads, the input is split into blocks that are compressed in parallel. The output is a standard XZ stream fully compatible with single-threaded decoders.

---

#### MatchFinderThread

```csharp
public bool MatchFinderThread { get; set; } = false;
```

When `true`, a second thread searches for matches while each block is encoded. It applies to presets 4–9 and to `Extreme`; presets 0–3 ignore it. The output is the same byte for byte.

Use it when there are fewer blocks than CPUs: for input that fits in one block, or with a large `BlockSize`. `Threads` alone can't speed up a single block. On 40 MB of the Silesia corpus with two CPUs, it compressed about 1.6× as fast at preset 4, 1.7× at preset 6 and 1.8× at preset 9, for up to about 20% more CPU time in total. Very repetitive data, such as logs, gains almost nothing.

It comes on top of `Threads`. Finder threads only use CPUs (`Environment.ProcessorCount`) that no block needs:

- When `Threads` × 2 is at most the CPU count, every block gets one from its start.
- With more threads, such as `Threads = 0`, blocks get one once the last full block has started, usually when the stream is disposed. Blocks already running pick up idle CPUs then, and more as other blocks finish. This helps when there are fewer blocks than CPUs, and at the end of longer input.
- With one CPU there are none, and the last 64 KiB of a block never start one.

Each finder thread's queue takes 2 MB. A thread ends with its block, also when compression fails.

---

#### CheckType

```csharp
public XzCheckType CheckType { get; set; } = XzCheckType.Crc64;
```

The integrity check stored in the XZ stream. See [`XzCheckType`](#xzchecktype).

---

#### DictionarySize

```csharp
public int? DictionarySize { get; set; } = null;
```

Override the preset's dictionary size (in bytes). Must be at least 4096 (4 KB). When `null`, determined automatically by `Preset`. Larger dictionaries improve compression of data with long-range repetitions but increase memory usage during both compression and decompression.

When `null` and the full input size is known up front (one-shot `XzCompressor.Compress`/`CompressAsync`, or `.lzma` compression, which buffers its input), the effective dictionary is additionally **capped at the input size** — a larger dictionary cannot improve compression but costs proportional match-finder memory (roughly 10× the dictionary at presets 7–9). Setting `DictionarySize` explicitly disables the cap.

---

#### BlockSize

```csharp
public int? BlockSize { get; set; } = null;
```

XZ block size in bytes. Must be between 4096 (4 KB) and `XzCompressOptions.MaxBlockSize`, 273 bytes below the longest array the runtime allows (2,147,483,318 bytes on .NET), because a block's input is buffered in one array until the block is full. Writes of any size are taken a block at a time. When `null`, defaults to `max(dictionarySize × 2, 1 MB)`. Smaller blocks reduce peak memory and enable parallel decompression and fine-grained random access (`XzSeekableStream`); larger blocks can improve compression ratio.

---

#### Filter

```csharp
public XzFilterType Filter { get; set; } = XzFilterType.None;
```

Optional BCJ/Delta pre-compression filter applied before LZMA2 (see [XzFilterType](#xzfiltertype)). BCJ filters substantially improve the compression ratio on machine code; use the variant matching the target architecture.

---

#### DeltaDistance

```csharp
public int DeltaDistance { get; set; } = 1;
```

Byte distance (1–256) for the `Delta` filter. Ignored for other filters.

---

#### Progress

```csharp
public IProgress<long>? Progress { get; set; }
```

Optional progress sink. Reports the cumulative number of uncompressed bytes
compressed, once per completed XZ block, from the writing thread.
(`XzDecompressOptions` has the equivalent property for decompression.)

---

### Static Properties

#### Default

```csharp
public static XzCompressOptions Default { get; }
```

Returns a new instance with all defaults — equivalent to `xz -6`.

---

### Methods

#### Validate

```csharp
public void Validate()
```

Validates all option values. Throws `ArgumentOutOfRangeException` if any are invalid:

- `Preset` must be 0–9
- `Threads` must be ≥ 0
- `DictionarySize` (if set) must be ≥ 4096
- `BlockSize` (if set) must be 4096 to `MaxBlockSize` (about 2 GiB)
- `Filter` must be a defined `XzFilterType` value
- `DeltaDistance` must be 1–256 when `Filter` is `Delta`
- `CheckType` must be a defined `XzCheckType` value

---

## XzSeekableStream

```csharp
public sealed class XzSeekableStream : Stream
```

A **read-only, seekable** stream providing random access to XZ compressed data.
The XZ index is parsed once from the end of the file; a `Seek`/`Position` change
followed by `Read` decodes only the block containing the requested position (the
most recent block is cached). Random-access granularity is the XZ block size, so
files produced with a small `XzCompressOptions.BlockSize` seek most efficiently.
Concatenated streams (with padding) are supported. Not thread-safe.

A block is cached whole when both its decoded and its compressed size are at most
`Array.MaxLength` (2,147,483,591 bytes); its integrity check is verified before any
of its data is returned. A larger block is decoded forward through a window of about
twice the dictionary size instead, so memory stays bounded. Its data is returned
before its check is verified, and corruption is reported by an `LzmaDataErrorException`
at the end of the block. A seek back within the data the window still holds (at least
one dictionary, unless the data resets it; for a BCJ/Delta-filtered block, the current
chunk of up to 2 MiB) is served from it; a seek further back decodes the block again
from its start. A read that throws leaves `Position` where it was.

### Constructor

```csharp
public XzSeekableStream(Stream stream, XzDecompressOptions? options = null, bool leaveOpen = false)
```

| Parameter | Type | Description |
|-----------|------|-------------|
| `stream` | `Stream` | A **readable, seekable** stream containing XZ data. |
| `options` | `XzDecompressOptions?` | `MaxOutputSize` applies per block. `null` = defaults. |
| `leaveOpen` | `bool` | If `true`, the underlying stream is not closed on dispose. |

**Exceptions:** `ArgumentNullException`, `ArgumentException` (not readable/seekable),
`LzmaFormatException`, `LzmaDataErrorException` (corrupt index/footer).

**Read exceptions:**

| Exception | Condition |
|-----------|-----------|
| `LzmaDataErrorException` | A block is corrupt or does not match the index. |
| `LzmaMemoryLimitException` | A block would exceed `MaxOutputSize`. Only that configured limit throws it. |
| `LzmaException` | Valid input this implementation cannot handle: a streamed block whose dictionary is too large for its window (see [Large Blocks](#large-blocks)), or an unsupported filter. Raising `MaxOutputSize` does not help. |

### Members

- `long Length` — total uncompressed size (from the index; no decoding needed)
- `long Position` / `Seek(long, SeekOrigin)` — position in **uncompressed** coordinates
- `int BlockCount` — number of XZ blocks (the granularity of random access)
- `Read(Span<byte>)` / `Read(byte[], int, int)` — decodes only the necessary block(s)

**Example:**

```csharp
using var xz = new XzSeekableStream(File.OpenRead("large.xz"));
xz.Position = 100_000_000;
byte[] slice = new byte[4096];
xz.ReadExactly(slice);
```

---

## XzDecompressOptions

```csharp
public sealed class XzDecompressOptions
```

Configuration for XZ decompression.

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `Threads` | `int` | `1` | `0` = all CPUs, `1` = single-threaded, `N` = up to N threads. Parallelism applies per XZ block. |
| `MaxOutputSize` | `long` | `long.MaxValue` | Maximum total decompressed bytes before `LzmaMemoryLimitException` is thrown. Enforced **before** any allocation — protects against decompression bombs. For `XzSeekableStream`, applies per block. |
| `Progress` | `IProgress<long>?` | `null` | Reports cumulative decompressed bytes, once per decoded block. |
| `BufferPool` | `ArrayPool<byte>` | `ArrayPool<byte>.Shared` | Pool that block buffers are rented from and returned to. `null` is rejected by `Validate`. See below. |

Used by `XzCompressor.Decompress(data, options)`, `new XzDecompressStream(stream, options, leaveOpen)`, `XzSeekableStream` and `LzmaAloneDecompressStream`.

### BufferPool

A block decoded whole is held in one buffer of its uncompressed size, up to `Threads + 1` of them at a time. A block decoded a chunk at a time (see [Large Blocks](#large-blocks)) uses a window that is not pooled.

- **`ArrayPool<byte>.Shared` (default)** reuses these buffers across streams, which suits a server that decodes many files. Its large arrays stay resident after the streams are disposed, until later gen-2 collections trim them (arrays idle for about a minute; sooner under memory pressure).
- **A pool of your own** keeps nothing once you drop it. Use one per decode, or one per batch, when a long-lived application should not keep the memory:

```csharp
var pool = ArrayPool<byte>.Create(maxArrayLength: 64 << 20, maxArraysPerBucket: threads + 1);
using (var xz = new XzDecompressStream(input,
           new XzDecompressOptions { Threads = threads, BufferPool = pool }))
    xz.CopyTo(output);
// pool and its arrays are collected once unreferenced
```

`ArrayPool<byte>.Create()` without arguments pools arrays up to 1 MiB only, so larger buffers would be allocated and dropped for every block. Without reuse across streams, every decode allocates its own buffers: decoding many files this way allocates far more than with the shared pool.

The pool is used from several threads at once when `Threads` is above 1. Every array rented from it is returned to it exactly once: when the data has been read, when a read fails, or on Dispose. `XzSeekableStream` keeps the last block it decoded whole until Dispose.

---

## LzmaAloneCompressStream / LzmaAloneDecompressStream

```csharp
public sealed class LzmaAloneCompressStream : Stream    // write-only
public sealed class LzmaAloneDecompressStream : Stream  // read-only
```

Support for the **legacy `.lzma` ("LZMA-alone") format** — a 13-byte header
(properties, dictionary size, uncompressed size) followed by a single raw LZMA
stream. Compatible with 7-Zip and `xz --format=lzma`, including unknown-size
streams terminated by the end marker. Prefer the XZ format for new applications:
`.lzma` has no blocks, no integrity check, and no parallelism, so both streams
process the whole payload in memory.

```csharp
public LzmaAloneCompressStream(Stream stream, int preset = 6, bool leaveOpen = false)
public LzmaAloneDecompressStream(Stream stream, XzDecompressOptions? options = null, bool leaveOpen = false)
```

`XzDecompressOptions.MaxOutputSize` is honored (recommended for untrusted
input); `Threads` is ignored (the format has no blocks).

`LzmaAloneCompressStream` writes everything when it is disposed, so a `using`
block that exits on an exception would still produce a valid `.lzma` file of the
input buffered so far. Call `Abort()` before it is disposed to write nothing
instead; later writes are discarded. A failed write (such as the
`LzmaException` that `Write` throws past `MaxInputSize`; up to 5.8.5.2, an
`LzmaMemoryLimitException`) also makes disposing write nothing, and
later writes and flushes rethrow it. Disposing does not throw then, so don't
treat the output as complete after catching a write exception. (Up to 5.8.5.2,
disposing after a failed write wrote a valid file of the input accepted before it.)

**Example:**

```csharp
using var input = File.OpenRead("archive.lzma");
using var dec = new LzmaAloneDecompressStream(input,
    new XzDecompressOptions { MaxOutputSize = 1L << 30 });
using var output = File.Create("archive.bin");
dec.CopyTo(output);
```

**`LzmaAloneDecompressStream` read exceptions:**

| Exception | Condition |
|-----------|-----------|
| `LzmaFormatException` | The properties byte is invalid. |
| `LzmaDataErrorException` | The data is corrupt or truncated. |
| `LzmaMemoryLimitException` | The output would exceed `MaxOutputSize`. Only that configured limit throws it. |
| `LzmaException` | Valid input this implementation cannot handle: a compressed payload or an output that does not fit in one array (about 2 GiB). Raising `MaxOutputSize` does not help. |

---

## MicroLzma

```csharp
public static class MicroLzma
```

Support for the **MicroLZMA format**, the LZMA1 variant used by the EROFS file
system and produced by liblzma's `lzma_microlzma_encoder`. A frame is a raw LZMA1
range-coded stream whose first byte (always `0x00` in plain LZMA) is replaced with
the bitwise negation of the LZMA properties byte (lc/lp/pb). It has no header, no
size fields and no end marker: the frame length, the uncompressed size and the
dictionary size are stored by the caller, as EROFS does in its metadata.

#### Encode

```csharp
public static int Encode(ReadOnlySpan<byte> input, Span<byte> output,
                         MicroLzmaOptions? options, out int bytesConsumed)
```

Encodes as much of `input` as fits in `output` as one frame and returns the frame
length; `bytesConsumed` is how much of `input` the frame holds. Same behavior as
[`MicroLzmaEncoder.Encode`](#microlzmaencoder), which it calls with a throwaway
encoder: for many frames, keep a `MicroLzmaEncoder` instead.

#### Decode

```csharp
public static int Decode(ReadOnlySpan<byte> input, Span<byte> output,
                         int dictionarySize, bool exactSize = true)
```

Decodes one frame into `output` and returns the number of bytes written, which
on success is always `output.Length`. `output` also serves as the dictionary
window, so no separate dictionary buffer is allocated.

| Parameter | Description |
|-----------|-------------|
| `input` | The whole frame: exactly the bytes the encoder produced, no more. |
| `output` | Receives the decoded data. Its length is the uncompressed size to decode. |
| `dictionarySize` | The dictionary size the frame was encoded with. A match reaching further back is a data error. As in liblzma, values below 4096 count as 4096 and others are rounded up to a multiple of 16. The frame doesn't record it, so store it elsewhere (EROFS keeps it in the superblock). If it isn't known, the uncompressed size is a safe value. |
| `exactSize` | `true` (default): `output.Length` is the frame's exact uncompressed size, and the frame must decode to exactly that many bytes and end exactly at the end of `input`. `false`: the frame may decode to more; decoding stops once `output` is full and the rest of the frame is not read (liblzma's `uncomp_size_is_exact = false`, the kernel's partial decoding in EROFS). |

**Throws:** `LzmaDataErrorException` if the frame is corrupt or truncated, its
properties byte is invalid (lc + lp must be at most 4, pb at most 4), a match
reaches beyond the dictionary size, or, with `exactSize`, the frame does not
decode to exactly `output.Length` bytes or has bytes left over.
`ArgumentOutOfRangeException` if `dictionarySize` is negative.

**Example:**

```csharp
// One EROFS pcluster: the compressed frame and the sizes from the metadata.
byte[] frame = ReadPcluster(...);
var output = new byte[decodedLength];
MicroLzma.Decode(frame, output, dictionarySize: 1 << 16);

// Only the first 4 KiB of a frame that decodes to more (partial decoding).
var head = new byte[4096];
MicroLzma.Decode(frame, head, dictionarySize: 1 << 16, exactSize: false);
```

---

## MicroLzmaEncoder

```csharp
public sealed class MicroLzmaEncoder : IDisposable
```

Encodes MicroLZMA frames into a fixed-size output, like liblzma's
`lzma_microlzma_encoder`, reusing its match finder, probability tables and
buffers between calls. Not thread-safe: use one instance per thread.

```csharp
public MicroLzmaEncoder(MicroLzmaOptions? options = null)
public MicroLzmaOptions Options { get; set; }
public int Encode(ReadOnlySpan<byte> input, Span<byte> output, out int bytesConsumed)
public void Dispose()
```

`Options` is read and validated at every `Encode` call, so it can change between
calls. Calls whose options select the same encoder settings reuse everything;
changing the dictionary size, lc/lp/pb, or to a preset with a different match
finder or parser reallocates.

**`Encode`** fills `output` with one frame holding as much of `input` as fits,
and returns the frame length:

- `output.Length` is the size limit (for example the EROFS pcluster size). It
  must be at least 6 bytes, as in liblzma; shorter throws `ArgumentException`.
- `bytesConsumed` is exact: decoding the frame gives `input[..bytesConsumed]`.
- "Output filled, input partly consumed" and "all input consumed, output not
  filled" are both normal results. When the output fills, a few bytes may stay
  unused because the next symbol would not fit. If no input fits at all, the
  result is a valid 5-byte frame with `bytesConsumed` 0.
- Each call is independent and deterministic: the same input, options and output
  length always give the same frame and `bytesConsumed`, so binary-searching
  input spans against a frame size is well-defined.
- `bytesConsumed` is the span the encoder chose, not necessarily the longest
  that could fit. Encoding stops before the first symbol that would not fit, and
  a shorter input can end in a smaller symbol, so `input[..(bytesConsumed + 1)]`
  may still fit in the same output. liblzma behaves the same way. To find the
  longest span, probe neighboring lengths as well.
- The whole `input` is read into the encoder's window even when only part fits,
  so pass no more than you want considered.

**Example:**

```csharp
var options = new MicroLzmaOptions { Preset = 9, Extreme = true, DictionarySize = 1 << 16 };
using var encoder = new MicroLzmaEncoder(options);

var pcluster = new byte[4096];
int pos = 0;
while (pos < data.Length)
{
    int frameLength = encoder.Encode(data.AsSpan(pos), pcluster, out int consumed);
    WriteFrame(pcluster.AsSpan(0, frameLength), uncompressedSize: consumed);
    pos += consumed;
}
```

---

## MicroLzmaOptions

```csharp
public sealed class MicroLzmaOptions
```

| Property | Default | Description |
|----------|---------|-------------|
| `Preset` | 6 | 0-9, as in xz: selects the match finder and parser. Unlike `XzCompressOptions.Preset`, it does not set the dictionary size. |
| `Extreme` | false | Slower, better matches (`xz -e`). erofs-utils' level 109 is `Preset = 9, Extreme = true`. |
| `Lc` | 3 | Literal context bits, 0-4. |
| `Lp` | 0 | Literal position bits, 0-4; `Lc + Lp` must be at most 4. |
| `Pb` | 2 | Position bits, 0-4. |
| `DictionarySize` | 8 MB | 4 KB to 512 MB. Matches never reach further back. Not stored in the frame: keep it and pass it to `MicroLzma.Decode`. EROFS's limit is 8 MB. |

`Validate()` throws `ArgumentOutOfRangeException` for a setting out of range.
The defaults are the EROFS ones (3/0/2, 8 MB).

Each `Encode` call resets the match finder, whose tables grow with the
dictionary, as liblzma's do. For small frames a dictionary near the input size
is much faster: with 4 KiB frames, an 8 MB dictionary makes each call several
times slower than 64 KB, for the same output.

---

## XzFilterType

```csharp
public enum XzFilterType
```

Optional pre-compression filter applied before LZMA2 (set via `XzCompressOptions.Filter`).
BCJ filters convert relative branch addresses in machine code to absolute ones,
substantially improving the ratio on executables. All filter types are supported
for both encoding and decoding.

| Member | Filter |
|--------|--------|
| `None` | No filter (default). |
| `Delta` | Byte-wise delta with configurable distance (`XzCompressOptions.DeltaDistance`, 1–256). |
| `X86` | BCJ for x86/x64 machine code. |
| `PowerPc` | BCJ for PowerPC (big endian). |
| `Ia64` | BCJ for IA-64 (Itanium). |
| `Arm` | BCJ for ARM (32-bit). |
| `ArmThumb` | BCJ for ARM-Thumb. |
| `Sparc` | BCJ for SPARC. |
| `Arm64` | BCJ for ARM64 (AArch64). |
| `RiscV` | BCJ for RISC-V. |

---

## XzCheckType

```csharp
public enum XzCheckType
```

Integrity check type written into the XZ stream.

| Member | Value | Description |
|--------|-------|-------------|
| `None` | `0` | No integrity check. |
| `Crc32` | `1` | CRC32 (4 bytes). Fast but less robust. |
| `Crc64` | `4` | CRC64 (8 bytes). Good balance of speed and integrity. **Default.** |
| `Sha256` | `10` | SHA-256 (32 bytes). Strongest integrity check. |

---

## Exception Types

All exceptions inherit from `LzmaException`, which inherits from `System.Exception`.

### LzmaException

```csharp
public class LzmaException : Exception
```

Base exception for all LZMA/XZ errors. Thrown as itself for valid input this implementation cannot handle: a block whose dictionary is too large to stream; a `.lzma` payload or output, `.lzma` compression input past `LzmaAloneCompressStream.MaxInputSize`, or an `XzCompressor.Decompress` result that does not fit in one array; or an unsupported filter. Raising `MaxOutputSize` does not help there.

### LzmaDataErrorException

```csharp
public class LzmaDataErrorException : LzmaException
```

Thrown when compressed data is corrupt or an integrity check fails.

### LzmaFormatException

```csharp
public class LzmaFormatException : LzmaException
```

Thrown when data is not in a recognized XZ/LZMA format (e.g., bad magic bytes).

### LzmaMemoryLimitException

```csharp
public class LzmaMemoryLimitException : LzmaException
```

Thrown when decompression would exceed `XzDecompressOptions.MaxOutputSize`.
Typically indicates a decompression bomb or a corrupt size field; the limit is
checked before output buffers are allocated.

It is thrown only for that configured limit. A fixed limit throws an `LzmaException`: a size this
implementation cannot buffer, or input past `LzmaAloneCompressStream.MaxInputSize`. So a caller can
raise `MaxOutputSize` and retry without looping on a limit that cannot move.
