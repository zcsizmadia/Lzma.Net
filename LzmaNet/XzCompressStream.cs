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
/// Dispose the stream to finalize the XZ output.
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
        try
        {
            EnsureHeader();

            CompactInput();
            // Appended up to the next block boundary at a time, with blocks cut in between,
            // so the input buffer never holds more than one block, however large the write.
            while (!buffer.IsEmpty)
            {
                int take = Math.Min(buffer.Length, Math.Max(_blockSize - PendingInput, 0));
                _inputBuffer.Write(buffer.Slice(0, take));
                buffer = buffer.Slice(take);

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
    /// Flushes the base stream. Input is compressed in whole blocks, when a block fills
    /// and on dispose, so data written since the last full block stays buffered: ending
    /// a block on every flush would reset the dictionary each time.
    /// After a failed or cancelled write, rethrows that write's exception, like a later
    /// write does: the output will be left unterminated, so a flush must not look successful.
    /// </summary>
    public override void Flush()
    {
        Portable.ThrowIfDisposed(_disposed, this);
        _failure?.Throw();
        _baseStream.Flush();
    }

    /// <inheritdoc cref="Flush"/>
    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        Portable.ThrowIfDisposed(_disposed, this);
        _failure?.Throw();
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
        cancellationToken.ThrowIfCancellationRequested(); // nothing done yet: no need to fault
        try
        {
            await EnsureHeaderAsync(cancellationToken).ConfigureAwait(false);

            CompactInput();
            // A block at a time, as in Write.
            while (!buffer.IsEmpty)
            {
                int take = Math.Min(buffer.Length, Math.Max(_blockSize - PendingInput, 0));
                _inputBuffer.Write(buffer.Span.Slice(0, take));
                buffer = buffer.Slice(take);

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
            _checkType, _filterId, _filterProps, _blockOutput ??= NewBlockOutput(len));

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
            _checkType, _filterId, _filterProps, _blockOutput ??= NewBlockOutput(len),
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
            _encoder = null; // the constructor rents MiBs and may throw: never keep a disposed one
            _encoder = new Lzma2Encoder(props);
            _encoderDictionarySize = props.DictionarySize;
        }
        return _encoder;
    }

    // Output buffer for blocks encoded on the caller's thread, reused for every block.
    private XzBlock.BlockOutput? _blockOutput;

    /// <summary>
    /// A block output buffer that starts at 64 KiB (less for a smaller block) and grows
    /// only as far as the blocks written into it need.
    /// </summary>
    private XzBlock.BlockOutput NewBlockOutput(int blockLength)
        => new((int)Math.Min(64 * 1024, XzBlock.MaxEncodedBlockSize(blockLength, _checkType)));

    /// <summary>Capacity of the output buffers held for reuse. Exposed for tests.</summary>
    internal long OutputBufferBytes
        => (_blockOutput?.Buffer.Length ?? 0) + _idleSlots.Sum(slot => (long)slot.Output.Buffer.Length);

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

    /// <summary>Capacity of the input buffer. Exposed for tests.</summary>
    internal int InputBufferCapacity => _inputBuffer.Capacity;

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
    //
    // A block takes a slot (an encoder and an output buffer) and gives it back
    // once the block is written, so at most _threads slots exist and later blocks
    // reuse them: a new encoder rents and fills MiBs of match-finder tables, and
    // the buffer keeps what it grew to. Only the caller's thread takes and returns
    // slots, and it also returns each block's pooled input copy: returned from a
    // worker, the copy would stay in that thread's ArrayPool cache, out of reach of
    // the caller's next Rent, so each new worker thread would cost a fresh array.

    private readonly List<Task<EncodedBlock>> _inFlight = new();

    private readonly Stack<(Lzma2Encoder Encoder, XzBlock.BlockOutput Output)> _idleSlots = new();

    /// <summary>Slots in existence (each block in flight holds one). Exposed for tests.</summary>
    internal int SlotCount => _idleSlots.Count + _inFlight.Count;

    private readonly record struct EncodedBlock(
        Lzma2Encoder Encoder, XzBlock.BlockOutput Output, byte[] Input, int Start, int Length,
        long UnpaddedSize, long UncompressedSize);

    private Task<EncodedBlock> StartBlockEncode()
    {
        int len = Math.Min(PendingInput, _blockSize);
        // Only whole blocks come here (the final partial one goes through FlushBlock),
        // so every slot's encoder has the right dictionary.
        System.Diagnostics.Debug.Assert(len == _blockSize);
        // Before the input is consumed: a new encoder rents its tables and may throw.
        var (encoder, output) = _idleSlots.Count > 0
            ? _idleSlots.Pop()
            : (new Lzma2Encoder(PropsForBlock(len)), NewBlockOutput(len));
        byte[] rented = System.Buffers.ArrayPool<byte>.Shared.Rent(len);
        _inputBuffer.GetBuffer().AsSpan(_inputStart, len).CopyTo(rented);
        ShiftInputBuffer(len);

        int checkType = _checkType;
        ulong filterId = _filterId;
        byte[]? filterProps = _filterProps;

        return Task.Run(() =>
        {
            // If the encode throws, the slot and the input copy are dropped with the task:
            // the encoder may have stopped mid-block, so it is never reused.
            var (start, length, unpaddedSize) = XzBlock.EncodeBlock(
                rented.AsMemory(0, len), encoder, checkType, filterId, filterProps, output);
            return new EncodedBlock(encoder, output, rented, start, length, unpaddedSize, len);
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
        System.Buffers.ArrayPool<byte>.Shared.Return(block.Input);
        _baseStream.Write(block.Output.Buffer, block.Start, block.Length);
        _idleSlots.Push((block.Encoder, block.Output)); // only once written: a failed write drops the slot
        _indexRecords.Add((block.UnpaddedSize, block.UncompressedSize));
        ReportProgress(block.UncompressedSize);
    }

    private async Task CompleteOldestBlockAsync(CancellationToken cancellationToken)
    {
        Task<EncodedBlock> task = _inFlight[0];
        _inFlight.RemoveAt(0);
        EncodedBlock block = await task.ConfigureAwait(false);
        System.Buffers.ArrayPool<byte>.Shared.Return(block.Input);
        await _baseStream.WriteAsync(block.Output.Buffer.AsMemory(block.Start, block.Length),
            cancellationToken).ConfigureAwait(false);
        _idleSlots.Push((block.Encoder, block.Output)); // only once written: a failed write drops the slot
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
                if (_failure == null)
                    await FinalizeAsync(CancellationToken.None).ConfigureAwait(false);
                finalizeThrew = false;
            }
            finally
            {
                await AbandonInFlightAsync().ConfigureAwait(false);
                DisposeEncoders();
                _blockOutput = null;
                _inputBuffer.Dispose();
                if (!_leaveOpen)
                {
                    try
                    {
                        await _baseStream.DisposeAsync().ConfigureAwait(false);
                    }
                    catch when (finalizeThrew)
                    {
                        // Keep the finalize exception, which names the real cause,
                        // over the base stream's own failure to flush on dispose.
                    }
                }
            }
        }
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Waits for encodes still in flight after a failure and drops their slots, so no
    /// worker outlives the stream.
    /// </summary>
    private void AbandonInFlight()
    {
        foreach (var task in _inFlight)
        {
            try
            {
                task.GetAwaiter().GetResult();
            }
            catch
            {
                // The stream already failed; this block's own error adds nothing.
            }
        }
        _inFlight.Clear();
    }

    /// <summary>
    /// Returns one encoder's match-finder tables to ArrayPool.Shared, for a following stream
    /// to reuse (the single-threaded encoder if there is one, else an idle slot's), and leaves
    /// the others to the GC. A second return from this thread pushes the first into the pool's
    /// shared partitions, where it outlives the stream; returning every slot's kept up to
    /// Threads encoders' tables there, GBs at the high presets. An encoder holds only managed
    /// arrays, so dropping one without Dispose leaks nothing: its tables are simply never
    /// returned to the pool.
    /// </summary>
    private void DisposeEncoders()
    {
        if (_encoder != null)
            _encoder.Dispose();
        else if (_idleSlots.Count > 0)
            _idleSlots.Peek().Encoder.Dispose();
        _idleSlots.Clear();
    }

    /// <inheritdoc cref="AbandonInFlight"/>
    /// <remarks>Awaits the encodes instead of blocking a thread on them.</remarks>
    private async ValueTask AbandonInFlightAsync()
    {
        foreach (var task in _inFlight)
        {
            try
            {
                await task.ConfigureAwait(false);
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
                    if (_failure == null)
                        Finalize_();
                    finalizeThrew = false;
                }
                finally
                {
                    // Release the base stream even when finalizing failed, so the
                    // caller can delete the partial output.
                    AbandonInFlight();
                    DisposeEncoders();
                    _blockOutput = null;
                    _inputBuffer.Dispose();
                    if (!_leaveOpen)
                    {
                        try
                        {
                            _baseStream.Dispose();
                        }
                        catch when (finalizeThrew)
                        {
                            // Keep the finalize exception, which names the real cause,
                            // over the base stream's own failure to flush on dispose.
                        }
                    }
                }
            }
        }
        base.Dispose(disposing);
    }
}
