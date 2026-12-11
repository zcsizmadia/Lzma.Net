// SPDX-License-Identifier: 0BSD

using System.Runtime.ExceptionServices;

using LzmaNet.Compatibility;
using LzmaNet.Lzma;
using LzmaNet.Lzma2;
using LzmaNet.Xz;

namespace LzmaNet;

/// <summary>
/// A write-only stream that compresses data into the XZ (.xz) format.
/// Data written to this stream is compressed and written to the underlying output stream.
/// Dispose the stream to finalize the XZ output, or call <see cref="Abort"/> first to abandon it.
/// </summary>
/// <remarks>
/// <para>Usage example:</para>
/// <code>
/// using var output = File.Create("data.xz");
/// using (var xzStream = new XzCompressStream(output))
/// {
///     xzStream.Write(data);
/// }
/// </code>
/// </remarks>
public sealed class XzCompressStream : Stream
#if NETSTANDARD2_0
    // netstandard2.0's Stream does not implement IAsyncDisposable.
    , IAsyncDisposable
#endif
{
    private readonly Stream _baseStream;
    private readonly bool _leaveOpen;
    private readonly int _checkType;
    private Lzma2Encoder? _encoder;
    private int _encoderDictionarySize = -1;
    private readonly LzmaEncoderProperties _props;
    private readonly bool _dictionaryExplicit;
    private readonly MemoryStream _inputBuffer;
    private readonly int _blockSize;
    private readonly int _threads;
    private readonly List<(long unpaddedSize, long uncompressedSize)> _indexRecords;
    private readonly ulong _filterId;
    private readonly byte[]? _filterProps;
    private readonly IProgress<long>? _progress;
    private long _totalUncompressed;
    private bool _headerWritten;
    private bool _finished;
    private bool _disposed;

    /// <summary>
    /// Initializes a new <see cref="XzCompressStream"/> that writes compressed data
    /// to the specified output stream using the given options.
    /// </summary>
    /// <param name="stream">The output stream to write compressed data to.</param>
    /// <param name="options">Compression options. When <c>null</c>, uses default settings (preset 6, CRC64, single-threaded).</param>
    /// <param name="leaveOpen">If <c>true</c>, the underlying stream is not closed when this stream is disposed.</param>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is <c>null</c>.</exception>
    public XzCompressStream(Stream stream, XzCompressOptions? options = null, bool leaveOpen = false)
    {
        _baseStream = stream ?? throw new ArgumentNullException(nameof(stream));
        var opts = options ?? XzCompressOptions.Default;
        opts.Validate();

        _leaveOpen = leaveOpen;
        _checkType = opts.CheckTypeValue;
        _threads = opts.ResolvedThreads;

        var props = LzmaEncoderProperties.FromPreset(opts.Preset, opts.Extreme);
        if (opts.DictionarySize.HasValue)
            props.DictionarySize = opts.DictionarySize.Value;
        _props = props;
        _dictionaryExplicit = opts.DictionarySize.HasValue;
        _inputBuffer = new MemoryStream();
        _blockSize = opts.BlockSize ?? Math.Max(props.DictionarySize * 2, 1 << 20);
        (_filterId, _filterProps) = opts.ResolvedFilter;
        _progress = opts.Progress;
        _indexRecords = new List<(long, long)>();
    }

    /// <inheritdoc/>
    public override bool CanRead => false;

    /// <inheritdoc/>
    public override bool CanSeek => false;

    /// <inheritdoc/>
    public override bool CanWrite => true;

    /// <inheritdoc/>
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc/>
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <inheritdoc/>
    public override void Write(byte[] buffer, int offset, int count)
    {
        Write(buffer.AsSpan(offset, count));
    }

    /// <inheritdoc/>
#if !NETSTANDARD2_0
    public override void Write(ReadOnlySpan<byte> buffer)
#else
    public void Write(ReadOnlySpan<byte> buffer)
#endif
    {
        ThrowIfUnwritable();
        if (_aborted)
            return;
        try
        {
            EnsureHeader();

            CompactInput();
            _inputBuffer.Write(buffer);

            // Flush blocks when buffer exceeds block size
            if (_threads == 1)
            {
                while (PendingInput >= _blockSize)
                {
                    FlushBlock();
                }
            }
            else
            {
                // Pipeline: start encoding each block as soon as it is complete;
                // the in-flight bound blocks on (and writes out) the oldest block,
                // overlapping writing with encoding.
                while (PendingInput >= _blockSize)
                {
                    EnqueueBlock();
                }
            }
        }
        catch (Exception e)
        {
            _failure ??= ExceptionDispatchInfo.Capture(e);
            throw;
        }
    }

    // Set when a write fails or is cancelled. The output may then lack data
    // the caller handed over, so Dispose leaves it unterminated (no index, no footer)
    // instead of sealing it into a valid-looking .xz, and later writes rethrow it.
    private ExceptionDispatchInfo? _failure;

    private void ThrowIfUnwritable()
    {
        Portable.ThrowIfDisposed(_disposed, this);
        if (_finished)
            throw new InvalidOperationException("Stream has been finalized.");
        _failure?.Throw();
    }

    /// <summary>
    /// Abandons the output, so that <see cref="Stream.Dispose()"/> and <see cref="DisposeAsync"/>
    /// release this stream without writing the remaining blocks, the index or the footer.
    /// Call it when your own loop fails (the source read throws, the user cancels) before the
    /// stream is disposed. Otherwise disposing seals what was written so far into a valid .xz
    /// that no reader can tell from a complete one.
    /// </summary>
    /// <remarks>
    /// <para>The output is left unterminated, so readers report it as truncated; delete it if
    /// it is a file. Disposing still waits for block encodes in flight and disposes the
    /// underlying stream unless the stream was created with <c>leaveOpen</c>.</para>
    /// <para>Abort only marks the stream: it writes nothing and does not wait, so it needs no
    /// async variant, and the <c>using</c> or <c>await using</c> that follows does the
    /// release. Later writes are discarded and flushes do nothing, so a wrapper that writes or
    /// flushes from its own Dispose (a <see cref="StreamWriter"/>, a <see cref="BufferedStream"/>)
    /// does not replace your exception with one of its own. If a write had already failed,
    /// later writes and flushes still rethrow that failure. Once the stream is disposed, Abort
    /// has no effect: the output is final by then.</para>
    /// <para>Abort is not synchronized. Call it from the code that owns the writes, such as the
    /// copy loop's <c>catch</c> block, never concurrently with Write, Flush or Dispose: a
    /// Dispose already running on another thread may still seal the output.</para>
    /// <code>
    /// using var xz = new XzCompressStream(File.Create(path));
    /// try
    /// {
    ///     source.CopyTo(xz);
    /// }
    /// catch
    /// {
    ///     xz.Abort();
    ///     throw;
    /// }
    /// </code>
    /// </remarks>
    public void Abort() => _aborted = true;

    private bool _aborted;

    /// <summary>
    /// Flushes the base stream. Input is compressed in whole blocks, when a block fills
    /// and on dispose, so data written since the last full block stays buffered: ending
    /// a block on every flush would reset the dictionary each time.
    /// After a failed or cancelled write, rethrows that write's exception, like a later
    /// write does: the output will be left unterminated, so a flush must not look successful.
    /// After <see cref="Abort"/>, does nothing.
    /// </summary>
    public override void Flush()
    {
        Portable.ThrowIfDisposed(_disposed, this);
        _failure?.Throw();
        if (_aborted)
            return;
        _baseStream.Flush();
    }

    /// <inheritdoc cref="Flush"/>
    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        Portable.ThrowIfDisposed(_disposed, this);
        _failure?.Throw();
        if (_aborted)
            return;
        await _baseStream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public override async Task WriteAsync(byte[] buffer, int offset, int count,
        CancellationToken cancellationToken)
    {
        await WriteAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
#if !NETSTANDARD2_0
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default)
#else
    public async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default)
#endif
    {
        ThrowIfUnwritable();
        if (_aborted)
            return;
        cancellationToken.ThrowIfCancellationRequested(); // nothing done yet: no need to fault
        try
        {
            await EnsureHeaderAsync(cancellationToken).ConfigureAwait(false);

            CompactInput();
            _inputBuffer.Write(buffer.Span);

            if (_threads == 1)
            {
                while (PendingInput >= _blockSize)
                {
                    await FlushBlockAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                while (PendingInput >= _blockSize)
                {
                    await EnqueueBlockAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (Exception e)
        {
            _failure ??= ExceptionDispatchInfo.Capture(e);
            throw;
        }
    }

    private void EnsureHeader()
    {
        if (!_headerWritten)
        {
            Span<byte> header = stackalloc byte[XzConstants.StreamHeaderSize];
            XzHeader.WriteStreamHeader(header, _checkType);
            _baseStream.Write(header);
            _headerWritten = true;
        }
    }

    private async Task EnsureHeaderAsync(CancellationToken cancellationToken)
    {
        if (!_headerWritten)
        {
            byte[] header = new byte[XzConstants.StreamHeaderSize];
            XzHeader.WriteStreamHeader(header, _checkType);
            await _baseStream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
            _headerWritten = true;
        }
    }

    private void FlushBlock()
    {
        if (PendingInput == 0) return;

        // Flush at most one block's worth of data so BlockSize is honored
        // (blocks are the unit of parallel decompression and random access).
        int len = Math.Min(PendingInput, _blockSize);
        var data = _inputBuffer.GetBuffer().AsMemory(_inputStart, len);

        var (unpaddedSize, uncompressedSize) = XzBlock.WriteBlock(
            _baseStream, data, EncoderForBlock(PropsForBlock(len)),
            _checkType, _filterId, _filterProps);

        _indexRecords.Add((unpaddedSize, uncompressedSize));
        ShiftInputBuffer(len);
        ReportProgress(uncompressedSize);
    }

    private async Task FlushBlockAsync(CancellationToken cancellationToken)
    {
        if (PendingInput == 0) return;

        int len = Math.Min(PendingInput, _blockSize);
        var data = _inputBuffer.GetBuffer().AsMemory(_inputStart, len);

        var (unpaddedSize, uncompressedSize) = await XzBlock.WriteBlockAsync(
            _baseStream, data, EncoderForBlock(PropsForBlock(len)),
            _checkType, _filterId, _filterProps,
            cancellationToken).ConfigureAwait(false);

        _indexRecords.Add((unpaddedSize, uncompressedSize));
        ShiftInputBuffer(len);
        ReportProgress(uncompressedSize);
    }

    /// <summary>
    /// Encoder properties for a block of the given length. Every XZ block starts
    /// with a dictionary reset, so a block can never match further back than its
    /// own length — a dictionary larger than the block is unusable, and capping
    /// it costs nothing in ratio while saving match-finder memory proportional to
    /// the dictionary (~650 MB at preset 9). Only the block header's dictionary
    /// size byte changes. An explicitly configured dictionary is left alone.
    /// </summary>
    private LzmaEncoderProperties PropsForBlock(int blockLength)
    {
        if (_dictionaryExplicit)
            return _props;

        int capped = (int)Portable.Clamp((long)blockLength, 4096, _props.DictionarySize);
        if (capped >= _props.DictionarySize)
            return _props;

        var props = _props.Clone();
        props.DictionarySize = capped;
        return props;
    }

    /// <summary>
    /// The shared single-threaded encoder, rebuilt when the block's effective
    /// dictionary differs from the one it was created with (only the final,
    /// short block normally differs).
    /// </summary>
    private Lzma2Encoder EncoderForBlock(LzmaEncoderProperties props)
    {
        if (_encoder is null || _encoderDictionarySize != props.DictionarySize)
        {
            _encoder?.Dispose();
            _encoder = new Lzma2Encoder(props);
            _encoderDictionarySize = props.DictionarySize;
        }
        return _encoder;
    }

    private void ReportProgress(long uncompressedBytes)
    {
        _totalUncompressed += uncompressedBytes;
        _progress?.Report(_totalUncompressed);
    }

    // Start of the unconsumed input in _inputBuffer. Blocks are consumed by
    // advancing it rather than by moving the rest of the buffer down, which
    // was quadratic for a large write (Compress on 212 MB at preset 0, with
    // 1 MB blocks, moved ~20 GB); the leftover is compacted on the next write.
    private int _inputStart;

    private int PendingInput => (int)_inputBuffer.Length - _inputStart;

    private void ShiftInputBuffer(int consumed)
    {
        _inputStart += consumed;
        if (_inputStart == _inputBuffer.Length)
        {
            _inputBuffer.SetLength(0);
            _inputStart = 0;
        }
    }

    /// <summary>
    /// Moves the unconsumed input (less than one block after a write's block
    /// loop) to the start of the buffer before more is appended.
    /// </summary>
    private void CompactInput()
    {
        if (_inputStart == 0)
            return;
        int remaining = PendingInput;
        var buffer = _inputBuffer.GetBuffer();
        Buffer.BlockCopy(buffer, _inputStart, buffer, 0, remaining);
        _inputBuffer.SetLength(remaining);
        _inputBuffer.Position = remaining;
        _inputStart = 0;
    }

    // ── Multi-threaded pipeline ─────────────────────────────────────
    // Each full block is copied out of the input buffer and encoded on a
    // worker task; at most _threads encodes are in flight. When the bound is
    // reached, the OLDEST block is awaited and written out while the newer
    // ones keep encoding, so writing overlaps encoding and blocks stream out
    // in order. Output is byte-identical to single-threaded compression.

    private readonly List<Task<EncodedBlock>> _inFlight = new();

    private readonly record struct EncodedBlock(
        MemoryStream Data, long UnpaddedSize, long UncompressedSize);

    private Task<EncodedBlock> StartBlockEncode()
    {
        int len = Math.Min(PendingInput, _blockSize);
        byte[] rented = System.Buffers.ArrayPool<byte>.Shared.Rent(len);
        _inputBuffer.GetBuffer().AsSpan(_inputStart, len).CopyTo(rented);
        ShiftInputBuffer(len);

        var props = PropsForBlock(len);
        int checkType = _checkType;
        ulong filterId = _filterId;
        byte[]? filterProps = _filterProps;

        return Task.Run(() =>
        {
            try
            {
                using var encoder = new Lzma2Encoder(props);
                var blockStream = new MemoryStream();
                var (unpaddedSize, uncompressedSize) = XzBlock.WriteBlock(
                    blockStream, rented.AsMemory(0, len), encoder, checkType,
                    filterId, filterProps);
                return new EncodedBlock(blockStream, unpaddedSize, uncompressedSize);
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(rented);
            }
        });
    }

    private void EnqueueBlock()
    {
        if (_inFlight.Count >= _threads)
            CompleteOldestBlock();
        _inFlight.Add(StartBlockEncode());
    }

    private async Task EnqueueBlockAsync(CancellationToken cancellationToken)
    {
        if (_inFlight.Count >= _threads)
            await CompleteOldestBlockAsync(cancellationToken).ConfigureAwait(false);
        _inFlight.Add(StartBlockEncode());
    }

    private void CompleteOldestBlock()
    {
        Task<EncodedBlock> task = _inFlight[0];
        _inFlight.RemoveAt(0);
        EncodedBlock block = task.GetAwaiter().GetResult();
        using MemoryStream data = block.Data;
        _baseStream.Write(data.GetBuffer(), 0, (int)data.Length);
        _indexRecords.Add((block.UnpaddedSize, block.UncompressedSize));
        ReportProgress(block.UncompressedSize);
    }

    private async Task CompleteOldestBlockAsync(CancellationToken cancellationToken)
    {
        Task<EncodedBlock> task = _inFlight[0];
        _inFlight.RemoveAt(0);
        EncodedBlock block = await task.ConfigureAwait(false);
        using MemoryStream data = block.Data;
        await _baseStream.WriteAsync(data.GetBuffer().AsMemory(0, (int)data.Length),
            cancellationToken).ConfigureAwait(false);
        _indexRecords.Add((block.UnpaddedSize, block.UncompressedSize));
        ReportProgress(block.UncompressedSize);
    }

    private void Finalize_()
    {
        if (_finished) return;
        _finished = true;

        EnsureHeader();

        // Flush remaining data: enqueue any remaining full blocks, drain the
        // pipeline in order, then write the final partial block.
        if (_threads > 1)
        {
            while (PendingInput >= _blockSize)
                EnqueueBlock();
            while (_inFlight.Count > 0)
                CompleteOldestBlock();
        }
        while (PendingInput > 0)
            FlushBlock();

        // Write index
        long indexSize = XzIndex.WriteIndex(_baseStream, _indexRecords);

        // Write stream footer
        Span<byte> footer = stackalloc byte[XzConstants.StreamFooterSize];
        XzHeader.WriteStreamFooter(footer, _checkType, indexSize);
        _baseStream.Write(footer);

        _baseStream.Flush();
    }

    private async Task FinalizeAsync(CancellationToken cancellationToken)
    {
        if (_finished) return;
        _finished = true;

        await EnsureHeaderAsync(cancellationToken).ConfigureAwait(false);

        // Flush remaining data: enqueue any remaining full blocks, drain the
        // pipeline in order, then write the final partial block.
        if (_threads > 1)
        {
            while (PendingInput >= _blockSize)
                await EnqueueBlockAsync(cancellationToken).ConfigureAwait(false);
            while (_inFlight.Count > 0)
                await CompleteOldestBlockAsync(cancellationToken).ConfigureAwait(false);
        }
        while (PendingInput > 0)
            await FlushBlockAsync(cancellationToken).ConfigureAwait(false);

        // Write index
        long indexSize = await XzIndex.WriteIndexAsync(_baseStream, _indexRecords, cancellationToken)
            .ConfigureAwait(false);

        // Write stream footer
        byte[] footer = new byte[XzConstants.StreamFooterSize];
        XzHeader.WriteStreamFooter(footer, _checkType, indexSize);
        await _baseStream.WriteAsync(footer, cancellationToken).ConfigureAwait(false);

        await _baseStream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
#if !NETSTANDARD2_0
    public override async ValueTask DisposeAsync()
#else
    public async ValueTask DisposeAsync()
#endif
    {
        if (!_disposed)
        {
            _disposed = true;
            bool finalizeThrew = true;
            try
            {
                if (_failure == null && !_aborted)
                    await FinalizeAsync(CancellationToken.None).ConfigureAwait(false);
                finalizeThrew = false;
            }
            finally
            {
                await AbandonInFlightAsync().ConfigureAwait(false);
                _encoder?.Dispose();
                _inputBuffer.Dispose();
                if (!_leaveOpen)
                {
                    try
                    {
                        await _baseStream.DisposeAsync().ConfigureAwait(false);
                    }
                    catch when (finalizeThrew || _aborted || _failure != null)
                    {
                        // Keep the finalize exception, which names the real cause, over
                        // the base stream's own failure to flush on dispose. After Abort or
                        // a failed write this Dispose only releases, while the caller's
                        // exception is usually still propagating: do not replace it.
                    }
                }
            }
        }
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Waits for encodes still in flight after a failure and drops their output,
    /// so no worker outlives the stream.
    /// </summary>
    private void AbandonInFlight()
    {
        foreach (var task in _inFlight)
        {
            try
            {
                task.GetAwaiter().GetResult().Data.Dispose();
            }
            catch
            {
                // The stream already failed; this block's own error adds nothing.
            }
        }
        _inFlight.Clear();
    }

    /// <inheritdoc cref="AbandonInFlight"/>
    /// <remarks>Awaits the encodes instead of blocking a thread on them.</remarks>
    private async ValueTask AbandonInFlightAsync()
    {
        foreach (var task in _inFlight)
        {
            try
            {
                (await task.ConfigureAwait(false)).Data.Dispose();
            }
            catch
            {
                // The stream already failed; this block's own error adds nothing.
            }
        }
        _inFlight.Clear();
    }

    /// <inheritdoc/>
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <inheritdoc/>
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc/>
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;
            if (disposing)
            {
                bool finalizeThrew = true;
                try
                {
                    if (_failure == null && !_aborted)
                        Finalize_();
                    finalizeThrew = false;
                }
                finally
                {
                    // Release the base stream even when finalizing failed, so the
                    // caller can delete the partial output.
                    AbandonInFlight();
                    _encoder?.Dispose();
                    _inputBuffer.Dispose();
                    if (!_leaveOpen)
                    {
                        try
                        {
                            _baseStream.Dispose();
                        }
                        catch when (finalizeThrew || _aborted || _failure != null)
                        {
                            // Keep the finalize exception, which names the real cause, over
                            // the base stream's own failure to flush on dispose. After Abort or
                            // a failed write this Dispose only releases, while the caller's
                            // exception is usually still propagating: do not replace it.
                        }
                    }
                }
            }
        }
        base.Dispose(disposing);
    }
}
