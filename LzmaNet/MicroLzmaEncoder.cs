// SPDX-License-Identifier: 0BSD

using LzmaNet.Lzma;

namespace LzmaNet;

/// <summary>
/// Encodes MicroLZMA frames into a fixed-size output, reusing its allocations between
/// calls. Like liblzma's <c>lzma_microlzma_encoder</c>, each call encodes as much of
/// the input as fits in the output and reports how much that was.
/// </summary>
/// <remarks>
/// <para>
/// Use one instance for many frames, for example an EROFS builder filling pclusters.
/// Calls whose <see cref="Options"/> select the same encoder settings reuse the
/// match finder and probability tables; changing the dictionary size, lc/lp/pb, or
/// a preset that picks a different match finder or parser reallocates them. Every
/// call is independent: no state carries over, so the same input, options and
/// output length always give the same frame.
/// </para>
/// <para>An instance is not thread-safe; use one per thread.</para>
/// </remarks>
public sealed class MicroLzmaEncoder : IDisposable
{
    private LzmaEncoder? _encoder;
    private LzmaEncoderProperties? _encoderProps; // what _encoder was built with
    private byte[]? _buffer;
    private bool _disposed;

    /// <summary>
    /// Creates an encoder with the given options, or the defaults
    /// (<see cref="MicroLzmaOptions"/>) when <paramref name="options"/> is null.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">An option is out of range.</exception>
    public MicroLzmaEncoder(MicroLzmaOptions? options = null)
    {
        Options = options ?? new MicroLzmaOptions();
        Options.Validate();
    }

    /// <summary>
    /// The settings used by <see cref="Encode"/>. They are read, and validated, at
    /// every call, so they can be changed between calls.
    /// </summary>
    public MicroLzmaOptions Options { get; set; }

    /// <summary>
    /// Encodes as much of <paramref name="input"/> as fits in <paramref name="output"/>
    /// as one MicroLZMA frame.
    /// </summary>
    /// <param name="input">The data to encode. The frame covers a prefix of it,
    /// <paramref name="bytesConsumed"/> bytes long. The encoder reads all of it into
    /// its window even when only part fits, so pass no more than you want considered.</param>
    /// <param name="output">Receives the frame; its length is the size limit (for
    /// example the EROFS pcluster size). At least 6 bytes, as in liblzma.</param>
    /// <param name="bytesConsumed">How many bytes of <paramref name="input"/> the frame
    /// encodes: decoding the frame gives exactly <c>input[..bytesConsumed]</c>. It is the
    /// span the encoder chose, not necessarily the longest that could fit: a shorter
    /// <paramref name="input"/> can end in a smaller symbol, so encoding
    /// <c>input[..(bytesConsumed + 1)]</c> may still fit, as with liblzma.</param>
    /// <returns>The frame length: the number of bytes written to <paramref name="output"/>.</returns>
    /// <remarks>
    /// <para>
    /// Both "output filled, input partly consumed" and "all input consumed, output not
    /// filled" are normal results. When the output fills, a few bytes of it may stay
    /// unused because the next symbol would not fit. If not even one byte of input
    /// fits, the result is a valid 5-byte frame that decodes to nothing, with
    /// <paramref name="bytesConsumed"/> 0.
    /// </para>
    /// <para>
    /// To decode the frame, store <paramref name="bytesConsumed"/> (the uncompressed
    /// size), the frame length and <see cref="MicroLzmaOptions.DictionarySize"/>, and
    /// pass them to <see cref="MicroLzma.Decode"/>.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="output"/> is shorter than 6 bytes.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An option is out of range.</exception>
    /// <exception cref="ObjectDisposedException">The encoder has been disposed.</exception>
    public int Encode(ReadOnlySpan<byte> input, Span<byte> output, out int bytesConsumed)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(MicroLzmaEncoder));
        if (output.Length < 6)
            throw new ArgumentException("The output must be at least 6 bytes.", nameof(output));

        MicroLzmaOptions options = Options ?? throw new InvalidOperationException("Options is null.");
        options.Validate();
        LzmaEncoderProperties props = options.ToEncoderProperties();

        if (_encoder is null || !SameEncoderSettings(props, _encoderProps!))
        {
            _encoder?.Dispose();
            _encoder = null;
            _encoder = new LzmaEncoder(props);
            _encoderProps = props;
        }

        int needed = output.Length + LzmaEncoder.OutLimitSlack;
        if (_buffer is null || _buffer.Length < needed)
            _buffer = new byte[needed];

        int written = _encoder.EncodeLimited(input, _buffer, output.Length, out bytesConsumed);

        // A plain LZMA stream starts with the range coder's 0x00 byte; MicroLZMA
        // stores the negated properties byte there instead.
        _buffer.AsSpan(0, written).CopyTo(output);
        output[0] = (byte)~props.PropertiesByte;
        return written;
    }

    /// <summary>Whether an encoder built for <paramref name="b"/> can encode with <paramref name="a"/>.</summary>
    private static bool SameEncoderSettings(LzmaEncoderProperties a, LzmaEncoderProperties b)
        => a.Lc == b.Lc && a.Lp == b.Lp && a.Pb == b.Pb
           && a.DictionarySize == b.DictionarySize
           && a.MatchMaxLen == b.MatchMaxLen
           && a.CutValue == b.CutValue
           && a.NiceLength == b.NiceLength
           && a.UseBinaryTree == b.UseBinaryTree
           && a.OptimalParse == b.OptimalParse;

    /// <summary>Releases the match finder's pooled buffers.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _encoder?.Dispose();
        _encoder = null;
        _buffer = null;
    }
}
