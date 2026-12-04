// SPDX-License-Identifier: 0BSD

using System.Buffers;

namespace LzmaNet;

/// <summary>
/// Options for XZ decompression, controlling threading and resource limits.
/// </summary>
public sealed class XzDecompressOptions
{
    /// <summary>
    /// Number of threads for parallel block decoding.
    /// <list type="bullet">
    /// <item><description><c>0</c> = use all available CPUs (<see cref="Environment.ProcessorCount"/>).</description></item>
    /// <item><description><c>1</c> = single-threaded (default).</description></item>
    /// <item><description><c>N</c> = use up to N threads.</description></item>
    /// </list>
    /// Parallelism applies per XZ block, so it only helps for multi-block streams.
    /// </summary>
    public int Threads { get; set; } = 1;

    /// <summary>
    /// Maximum total number of decompressed bytes to produce before throwing
    /// <see cref="LzmaMemoryLimitException"/>. Protects against decompression
    /// bombs: a malicious file can claim enormous output sizes that would
    /// otherwise be allocated before any data is validated.
    /// Default is <see cref="long.MaxValue"/> (unlimited).
    /// For <see cref="XzSeekableStream"/> the limit applies per block.
    /// </summary>
    public long MaxOutputSize { get; set; } = long.MaxValue;

    /// <summary>
    /// Optional progress sink. Reports the cumulative number of uncompressed
    /// bytes decoded so far, once per decoded XZ block (per LZMA2 chunk for blocks
    /// decoded through the streaming window). Reports are made from the
    /// reading thread.
    /// </summary>
    public IProgress<long>? Progress { get; set; }

    /// <summary>
    /// Pool that decoded block buffers (and copies of compressed blocks) are rented
    /// from and returned to. Default is <see cref="ArrayPool{T}.Shared"/>.
    /// </summary>
    /// <remarks>
    /// <para>The shared pool reuses buffers across streams, which suits a server that
    /// decodes many files. Its large arrays stay resident after the streams are
    /// disposed, until later gen-2 collections trim them.</para>
    /// <para>An application that wants nothing kept after decoding can pass a pool of
    /// its own and drop it when done, for example
    /// <c>ArrayPool&lt;byte&gt;.Create(maxArrayLength: 64 &lt;&lt; 20, maxArraysPerBucket: threads + 1)</c>.
    /// The default <c>maxArrayLength</c> of <see cref="ArrayPool{T}.Create()"/> is 1 MiB, so
    /// with it larger buffers are allocated rather than pooled.</para>
    /// <para>With <see cref="Threads"/> above 1 the pool is used from several threads at
    /// once. Every array rented from it is returned to it exactly once, by the end of
    /// the stream, a failed read, or Dispose. <see cref="XzSeekableStream"/> keeps the
    /// last block it decoded whole until Dispose.</para>
    /// </remarks>
    public ArrayPool<byte> BufferPool { get; set; } = ArrayPool<byte>.Shared;

    // Internal so tests can force the streaming paths; worth making public (e.g. MaxBlockBufferSize).
    // XzDecompressStream decodes blocks larger than this (unsized ones once their chunks pass it),
    // filtered or not, through a dictionary-sized window instead of one buffer per block.
    internal long StreamingThreshold { get; set; } = 256L << 20;

    // Internal so tests can force the streamed path. XzSeekableStream caches blocks up to this size
    // whole and decodes larger ones forward through a dictionary-sized window. A public option
    // (e.g. MaxCachedBlockSize) would bound memory, at the cost of re-decoding on seeks back and
    // of returning data before its block's check is verified.
    internal long MaxCachedBlockSize { get; set; } = Compatibility.Portable.ArrayMaxLength;

    /// <summary>
    /// Returns a default options instance (single-threaded, no output limit).
    /// </summary>
    public static XzDecompressOptions Default => new();

    /// <summary>
    /// Validates all option values.
    /// </summary>
    public void Validate()
    {
        if (Threads < 0)
            throw new ArgumentOutOfRangeException(nameof(Threads), "Threads must be >= 0.");
        if (MaxOutputSize < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxOutputSize), "MaxOutputSize must be positive.");
        if (BufferPool == null)
            throw new ArgumentNullException(nameof(BufferPool));
    }

    internal int ResolvedThreads => Threads == 0 ? Environment.ProcessorCount : Threads;
}
