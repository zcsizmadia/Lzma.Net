// SPDX-License-Identifier: 0BSD

using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.ExceptionServices;

using LzmaNet.Compatibility;
using LzmaNet.Lzma;
using LzmaNet.RangeCoder;

namespace LzmaNet;

/// <summary>
/// A write-only stream producing the legacy <c>.lzma</c> ("LZMA-alone") format:
/// a 13-byte header (properties, dictionary size, uncompressed size) followed by
/// a single raw LZMA stream. Compatible with <c>xz --format=lzma</c> and 7-Zip.
/// </summary>
/// <remarks>
/// <para>
/// The legacy format has no blocks or integrity check; the whole input is
/// buffered and compressed as one stream when the stream is disposed. Memory
/// use is therefore proportional to the input, and the input cannot exceed
/// <see cref="MaxInputSize"/> — the header stores the uncompressed size up
/// front, so the encoder needs the complete input before it can write anything.
/// </para>
/// <para>
/// Prefer the XZ format (<see cref="XzCompressStream"/>) for new applications:
/// it compresses block by block with bounded memory and no size limit.
/// </para>
/// </remarks>
public sealed class LzmaAloneCompressStream : Stream
{
    private readonly Stream _baseStream;
    private readonly bool _leaveOpen;
    private readonly LzmaEncoderProperties _props;
    private readonly MemoryStream _inputBuffer = new();
    private bool _finished;
    private bool _disposed;

    /// <summary>
    /// Initializes a new <see cref="LzmaAloneCompressStream"/> writing .lzma data
    /// to the specified output stream.
    /// </summary>
    /// <param name="stream">The output stream.</param>
    /// <param name="preset">Compression preset (0-9), same scale as XZ. Default 6.</param>
    /// <param name="leaveOpen">If <c>true</c>, the underlying stream is not closed on dispose.</param>
    public LzmaAloneCompressStream(Stream stream, int preset = 6, bool leaveOpen = false)
    {
        _baseStream = stream ?? throw new ArgumentNullException(nameof(stream));
        if (preset < 0 || preset > 9)
            throw new ArgumentOutOfRangeException(nameof(preset), "Preset must be 0-9.");
        _props = LzmaEncoderProperties.FromPreset(preset);
        _leaveOpen = leaveOpen;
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
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    /// <summary>
    /// Largest input this stream can compress. The whole input is buffered into
    /// a single array before encoding, and the match finder's copy of it needs
    /// 273 bytes of room past its end, so the limit is that much below the longest
    /// array the runtime allows. Use <see cref="XzCompressStream"/> for larger inputs.
    /// </summary>
    public static int MaxInputSize => Portable.ArrayMaxLength - LzmaConstants.kMatchMaxLen;

    /// <summary>
    /// Throws when the input would grow past <see cref="MaxInputSize"/>. Checked
    /// per write so the failure names the real constraint, rather than surfacing
    /// as "Stream was too long" from the underlying buffer.
    /// </summary>
    internal static void EnsureWithinInputLimit(long buffered, long incoming)
    {
        // A fixed limit, not a configured one: LzmaException, not LzmaMemoryLimitException.
        if (buffered + incoming > MaxInputSize)
            throw new LzmaException(
                $"The .lzma format buffers the whole input before encoding, so it is limited to " +
                $"{MaxInputSize:N0} bytes. Use the XZ format for larger inputs.");
    }

    /// <inheritdoc/>
    /// <exception cref="LzmaException">The total input would exceed
    /// <see cref="MaxInputSize"/>.</exception>
#if !NETSTANDARD2_0
    public override void Write(ReadOnlySpan<byte> buffer)
#else
    public void Write(ReadOnlySpan<byte> buffer)
#endif
    {
        Portable.ThrowIfDisposed(_disposed, this);
        if (_finished)
            throw new InvalidOperationException("Stream has been finalized.");
        _failure?.Throw();
        if (_aborted)
            return;
        try
        {
            EnsureWithinInputLimit(_inputBuffer.Length, buffer.Length);
            _inputBuffer.Write(buffer);
        }
        catch (Exception e)
        {
            _failure ??= ExceptionDispatchInfo.Capture(e);
            throw;
        }
    }

    // Set when a write fails (the input limit, out of memory). The buffered input then lacks
    // data the caller handed over, so Dispose writes nothing, and later writes and flushes
    // rethrow it.
    private ExceptionDispatchInfo? _failure;

    private bool _aborted;

    /// <summary>
    /// Abandons the output, so that disposing this stream writes nothing to the underlying
    /// stream. Call it when your own loop fails (the source read throws, the user cancels)
    /// before the stream is disposed. Otherwise disposing compresses the input buffered so
    /// far into a valid .lzma file that no reader can tell from a complete one.
    /// </summary>
    /// <remarks>
    /// <para>Disposing still disposes the underlying stream unless the stream was created with
    /// <c>leaveOpen</c>. Later writes are discarded, so a wrapper that writes from its own
    /// Dispose (a <see cref="StreamWriter"/>) does not replace your exception with one of its
    /// own; if a write had already failed, later writes still rethrow that failure. Once the
    /// stream is disposed, Abort has no effect: the output is final by then.</para>
    /// <para>Abort is not synchronized. Call it from the code that owns the writes, such as the
    /// copy loop's <c>catch</c> block, never concurrently with Write or Dispose.</para>
    /// </remarks>
    public void Abort()
    {
        if (_disposed)
            return;
        _aborted = true;
        // Never compressed now, and up to MaxInputSize: don't hold it until Dispose.
        _inputBuffer.SetLength(0);
        _inputBuffer.Capacity = 0;
    }

    /// <summary>
    /// Writes nothing: the whole input is compressed when the stream is disposed. After a
    /// failed write, rethrows that write's exception, as <see cref="XzCompressStream"/> does:
    /// the output will be left empty, so a flush must not look successful.
    /// <see cref="Stream.FlushAsync(CancellationToken)"/> runs this too.
    /// </summary>
    public override void Flush()
    {
        Portable.ThrowIfDisposed(_disposed, this);
        _failure?.Throw();
    }

    /// <summary>Capacity of the input buffer. Exposed for tests.</summary>
    internal int InputBufferCapacity => _inputBuffer.Capacity;

    private void Finalize_()
    {
        if (_finished) return;
        _finished = true;

        // The whole input is buffered, so cap the dictionary at the input size:
        // larger cannot help but costs proportional match-finder memory. The
        // header value is rounded up to a power of two — xz's alone decoder
        // mis-decodes streams whose header carries a non-canonical dictionary
        // size (observed empirically: silent truncation with exit code 0).
        long capped = Portable.Clamp(_inputBuffer.Length, 4096, _props.DictionarySize);
        _props.DictionarySize = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)capped);

        // 13-byte header: properties byte, dictionary size (LE32),
        // uncompressed size (LE64; known, so no end marker is needed).
        Span<byte> header = stackalloc byte[13];
        header[0] = _props.PropertiesByte;
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(1, 4), (uint)_props.DictionarySize);
        BinaryPrimitives.WriteUInt64LittleEndian(header.Slice(5, 8), (ulong)_inputBuffer.Length);
        _baseStream.Write(header);

        using var encoder = new LzmaEncoder(_props);
        encoder.Encode(_inputBuffer.GetBuffer().AsSpan(0, (int)_inputBuffer.Length), _baseStream);
        _baseStream.Flush();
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
                    if (!_aborted && _failure == null)
                        Finalize_();
                    finalizeThrew = false;
                }
                finally
                {
                    // Release the base stream even when finalizing failed, so the caller
                    // can delete the partial output.
                    _inputBuffer.Dispose();
                    if (!_leaveOpen)
                    {
                        try
                        {
                            _baseStream.Dispose();
                        }
                        catch when (finalizeThrew || _aborted || _failure != null)
                        {
                            // Keep the finalize exception over the base stream's own failure
                            // to flush on dispose, and do not replace the caller's exception
                            // after Abort or a failed write.
                        }
                    }
                }
            }
        }
        base.Dispose(disposing);
    }
}

/// <summary>
/// A read-only stream that decompresses the legacy <c>.lzma</c> ("LZMA-alone")
/// format. Both known and unknown (0xFFFFFFFFFFFFFFFF, end-marker terminated)
/// uncompressed sizes are supported. Compatible with <c>xz --format=lzma</c> and 7-Zip.
/// </summary>
/// <remarks>
/// The legacy format is a single unblocked stream, so the entire payload is
/// decompressed into memory on first read.
/// <see cref="XzDecompressOptions.MaxOutputSize"/> is honored and recommended
/// when the input is untrusted.
/// </remarks>
public sealed class LzmaAloneDecompressStream : Stream
{
    private readonly Stream _baseStream;
    private readonly bool _leaveOpen;
    private readonly long _maxOutputSize;
    private readonly IProgress<long>? _progress;
    private readonly ArrayPool<byte> _pool; // XzDecompressOptions.BufferPool
    private byte[]? _outputBuffer;
    private int _outputLength;
    private int _outputPos;
    private bool _decoded;
    private ExceptionDispatchInfo? _failure;
    private bool _disposed;

    /// <summary>
    /// Initializes a new <see cref="LzmaAloneDecompressStream"/> reading .lzma data
    /// from the specified stream.
    /// </summary>
    /// <param name="stream">The stream containing .lzma data.</param>
    /// <param name="options">Decompression options; <see cref="XzDecompressOptions.Threads"/>
    /// is ignored (the format has no blocks). When <c>null</c>, uses defaults.</param>
    /// <param name="leaveOpen">If <c>true</c>, the underlying stream is not closed on dispose.</param>
    public LzmaAloneDecompressStream(Stream stream, XzDecompressOptions? options = null, bool leaveOpen = false)
    {
        _baseStream = stream ?? throw new ArgumentNullException(nameof(stream));
        var opts = options ?? XzDecompressOptions.Default;
        opts.Validate();
        _maxOutputSize = opts.MaxOutputSize;
        _progress = opts.Progress;
        _pool = opts.BufferPool;
        _leaveOpen = leaveOpen;
    }

    /// <inheritdoc/>
    public override bool CanRead => true;

    /// <inheritdoc/>
    public override bool CanSeek => false;

    /// <inheritdoc/>
    public override bool CanWrite => false;

    /// <inheritdoc/>
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc/>
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <inheritdoc/>
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    /// <inheritdoc/>
#if !NETSTANDARD2_0
    public override int Read(Span<byte> buffer)
#else
    public int Read(Span<byte> buffer)
#endif
    {
        Portable.ThrowIfDisposed(_disposed, this);
        EnsureDecoded();

        int toCopy = Math.Min(buffer.Length, _outputLength - _outputPos);
        if (toCopy > 0)
        {
            _outputBuffer.AsSpan(_outputPos, toCopy).CopyTo(buffer);
            _outputPos += toCopy;
        }
        if (_outputPos == _outputLength)
            ReturnOutputBuffer(); // all handed out
        return toCopy;
    }

    /// <summary>
    /// Decodes the stream on first read. A failed decode is latched and rethrown
    /// on every later read: the payload has already been consumed, so retrying
    /// cannot succeed, and reporting end-of-stream instead would let corrupt
    /// input pass for an empty one.
    /// </summary>
    private void EnsureDecoded()
    {
        _failure?.Throw();
        if (_decoded)
            return;

        try
        {
            DecodeAll();
            _decoded = true;
        }
        catch (Exception ex)
        {
            _failure = ExceptionDispatchInfo.Capture(ex);
            ReturnOutputBuffer();
            throw;
        }
    }

    private void DecodeAll()
    {
        // 13-byte header
        Span<byte> header = stackalloc byte[13];
        ReadExact(_baseStream, header);
        if (!LzmaConstants.DecodeProperties(header[0], out int lc, out int lp, out int pb))
            throw new LzmaFormatException("Invalid .lzma properties byte.");
        // The output buffer serves as the window; the dictionary size only bounds
        // match distances.
        uint dictSize = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(1, 4));
        ulong declaredSize = BinaryPrimitives.ReadUInt64LittleEndian(header.Slice(5, 8));
        bool sizeKnown = declaredSize != ulong.MaxValue;

        if (sizeKnown && declaredSize > (ulong)_maxOutputSize)
            throw new LzmaMemoryLimitException(
                $".lzma header claims {declaredSize:N0} uncompressed bytes, exceeding the configured limit.");
        if (sizeKnown && declaredSize > (ulong)MaxOutputCapacity)
            throw new LzmaException(
                $".lzma header claims {declaredSize:N0} uncompressed bytes, more than one array can hold.");

        // The range decoder needs the whole compressed payload in memory.
        // Presize when the length is known: without it a multi-MB payload is
        // repeatedly doubled and re-copied through the large object heap.
        const string tooLarge = ".lzma payload is too large for this decoder.";
        if (_baseStream.CanSeek && _baseStream.Length - _baseStream.Position > Portable.ArrayMaxLength)
            throw new LzmaException(tooLarge);
        using var compressed = new MemoryStream(RemainingLengthHint(_baseStream));
        _baseStream.CopyToMemory(compressed, tooLarge);
        var input = compressed.GetBuffer().AsSpan(0, (int)compressed.Length);

        var decoder = new LzmaDecoder(lc, lp, pb) { DictionarySizeLimit = LzmaDecoder.DistanceLimit(dictSize) };
        var rc = new RangeDecoder();
        rc.Init(input, 0);

        if (sizeKnown)
        {
            int size = (int)declaredSize;
            _outputBuffer = _pool.Rent(Math.Max(size, 1));
            int outPos = 0;
            decoder.DecodeChunk(ref rc, _outputBuffer.AsSpan(0, size), ref outPos, 0, size);
            _outputLength = outPos;
        }
        else
        {
            // Unknown size: decode in steps until the end marker, growing the
            // buffer (the whole output is the dictionary window, so it must
            // stay contiguous).
            byte[] buf = _pool.Rent(Step + LzmaConstants.kMatchMaxLen);
            int outPos = 0;
            while (true)
            {
                int capacity;
                try
                {
                    capacity = CapacityForNextStep(outPos, buf.Length, _maxOutputSize);
                }
                catch
                {
                    _pool.Return(buf);
                    throw;
                }
                if (capacity > buf.Length)
                {
                    byte[] bigger;
                    try
                    {
                        bigger = _pool.Rent(capacity);
                    }
                    catch
                    {
                        _pool.Return(buf);
                        throw;
                    }
                    buf.AsSpan(0, outPos).CopyTo(bigger);
                    _pool.Return(buf);
                    buf = bigger;
                }

                // Decode up to a step, or just past the remaining allowance
                // (so the limit check below fires). Careful: naive
                // "_maxOutputSize - outPos + 1" overflows when the limit is
                // long.MaxValue.
                long allowance = _maxOutputSize - outPos;
                int step = StepAt(outPos);
                int softTarget = allowance >= step ? step : (int)allowance + 1;

                bool sawMarker;
                try
                {
                    sawMarker = decoder.DecodeWithEndMarker(ref rc, buf, ref outPos, 0, softTarget);
                }
                catch
                {
                    _pool.Return(buf);
                    throw;
                }

                if (sawMarker)
                    break;
                if (outPos > _maxOutputSize)
                {
                    _pool.Return(buf);
                    throw new LzmaMemoryLimitException();
                }
            }
            _outputBuffer = buf;
            _outputLength = outPos;
        }

        if (_outputLength > _maxOutputSize)
        {
            ReturnOutputBuffer();
            throw new LzmaMemoryLimitException();
        }
        _progress?.Report(_outputLength);
    }

    /// <summary>
    /// Bytes left in <paramref name="stream"/> when it can report that cheaply,
    /// otherwise 0 (meaning "no hint"). Used only to presize a buffer.
    /// </summary>
    internal static int RemainingLengthHint(Stream stream)
    {
        if (!stream.CanSeek)
            return 0;

        long remaining = stream.Length - stream.Position;
        return remaining > 0 && remaining <= Portable.ArrayMaxLength ? (int)remaining : 0;
    }

    /// <summary>
    /// Largest output buffer an unknown-size decode can grow to. ArrayPool serves
    /// requests this large by allocating directly, and the runtime refuses any
    /// array longer than <see cref="Portable.ArrayMaxLength"/>.
    /// </summary>
    internal static int MaxOutputCapacity => Portable.ArrayMaxLength;

    /// <summary>
    /// Next capacity for the growing unknown-size output buffer: double, but
    /// never past <see cref="MaxOutputCapacity"/>. Clamping to int.MaxValue
    /// instead asked for more than the runtime can allocate, so the 1 GB
    /// doubling step failed with <see cref="OutOfMemoryException"/> however much
    /// memory was free.
    /// </summary>
    internal static int NextOutputCapacity(int currentLength, long needed)
        => (int)Math.Min(Math.Max((long)currentLength * 2, needed), MaxOutputCapacity);

    /// <summary>Output decoded per step when the size is unknown.</summary>
    private const int Step = 1 << 20;

    /// <summary>
    /// Size of the step at <paramref name="outPos"/>: shorter near the end of the largest array,
    /// so output that ends there still decodes. Not positive when no room is left.
    /// </summary>
    private static int StepAt(int outPos)
        => Math.Min(Step, MaxOutputCapacity - LzmaConstants.kMatchMaxLen - outPos);

    /// <summary>
    /// Capacity the unknown-size output buffer needs before decoding the step at
    /// <paramref name="outPos"/>: <paramref name="capacity"/> when it already has room.
    /// </summary>
    /// <exception cref="LzmaMemoryLimitException">The output reached <paramref name="maxOutputSize"/>.</exception>
    /// <exception cref="LzmaException">The output does not fit in one array.</exception>
    internal static int CapacityForNextStep(int outPos, int capacity, long maxOutputSize)
    {
        int step = StepAt(outPos);
        long needed = (long)outPos + step + LzmaConstants.kMatchMaxLen;
        if (step > 0 && needed <= capacity)
            return capacity;
        if (outPos >= maxOutputSize)
            throw new LzmaMemoryLimitException();
        if (step <= 0)
            throw new LzmaException(".lzma output is too large for this decoder: it must fit in one array.");
        return NextOutputCapacity(capacity, needed);
    }

    private void ReturnOutputBuffer()
    {
        if (_outputBuffer != null)
        {
            _pool.Return(_outputBuffer);
            _outputBuffer = null;
        }
    }

    private static void ReadExact(Stream stream, Span<byte> buffer)
        => stream.ReadExact(buffer, "Unexpected end of .lzma stream.");

    /// <inheritdoc/>
    public override void Flush() { }

    /// <inheritdoc/>
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc/>
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc/>
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            if (disposing)
            {
                ReturnOutputBuffer();
                if (!_leaveOpen)
                    _baseStream.Dispose();
            }
            _disposed = true;
        }
        base.Dispose(disposing);
    }
}
