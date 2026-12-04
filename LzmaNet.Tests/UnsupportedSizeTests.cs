// SPDX-License-Identifier: 0BSD

using System.Diagnostics;

using LzmaNet.Check;
using LzmaNet.Xz;

namespace LzmaNet.Tests;

/// <summary>
/// A valid file this decoder cannot buffer fails with a plain <see cref="LzmaException"/>:
/// not <see cref="LzmaDataErrorException"/>, which says the file is corrupt, and not an
/// exception outside the LzmaException family (OutOfMemoryException for arrays past
/// Array.MaxLength, IOException "Stream was too long" from a MemoryStream).
/// </summary>
public class UnsupportedSizeTests
{
    private const long ArrayMaxLength = 0x7FFFFFC7;

    private static void Vli(List<byte> output, ulong value)
    {
        for (; value >= 0x80; value >>= 7)
            output.Add((byte)(value | 0x80));
        output.Add((byte)value);
    }

    /// <summary>LZMA2 chunk headers claiming <paramref name="uncompressed"/> bytes in all,
    /// with one byte of LZMA data each: block sizes are checked before anything is decoded.</summary>
    private static byte[] Lzma2Claiming(long uncompressed)
    {
        var lzma2 = new List<byte>();
        for (long left = uncompressed; left > 0;)
        {
            int size = (int)Math.Min(left, 1 << 21);
            bool first = left == uncompressed;
            left -= size;
            lzma2.AddRange([(byte)((first ? 0xE0 : 0x80) | ((size - 1) >> 16)), (byte)((size - 1) >> 8), (byte)(size - 1), 0, 0]);
            if (first)
                lzma2.Add(0x5D); // lc=3 lp=0 pb=2
            lzma2.Add(0);
        }
        lzma2.Add(0);
        return [.. lzma2];
    }

    /// <summary>A stream header (no check) and the header of a block with a Delta filter
    /// (or none), declaring LZMA2 dictionary byte <paramref name="dictByte"/>.</summary>
    private static byte[] FilteredBlockStart(long? compressedField, long? uncompressedField,
        bool delta = true, byte dictByte = 0)
    {
        var header = new List<byte> { 0, (byte)((delta ? 1 : 0) | (compressedField != null ? 0x40 : 0) | (uncompressedField != null ? 0x80 : 0)) };
        if (compressedField is long c)
            Vli(header, (ulong)c);
        if (uncompressedField is long u)
            Vli(header, (ulong)u);
        if (delta)
            header.AddRange([0x03, 0x01, 0x00]); // Delta, distance 1
        header.AddRange([0x21, 0x01, dictByte]); // LZMA2
        while (header.Count % 4 != 0)
            header.Add(0);
        header[0] = (byte)(header.Count / 4); // (size + CRC32) / 4 - 1
        header.AddRange([0, 0, 0, 0]);
        byte[] blockHeader = [.. header];
        Crc32.WriteLE(blockHeader.AsSpan(0, blockHeader.Length - 4), blockHeader.AsSpan(blockHeader.Length - 4));
        byte[] streamHeader = new byte[XzConstants.StreamHeaderSize];
        XzHeader.WriteStreamHeader(streamHeader, XzConstants.CheckNone);
        return [.. streamHeader, .. blockHeader];
    }

    /// <summary><see cref="FilteredBlockStart"/>, <paramref name="lzma2"/>, and an index that matches them.</summary>
    private static byte[] FilteredXz(byte[] lzma2, long? compressedField, long? uncompressedField, long uncompressed,
        bool delta = true, byte dictByte = 0)
    {
        byte[] start = FilteredBlockStart(compressedField, uncompressedField, delta, dictByte);
        var xz = new MemoryStream();
        xz.Write(start);
        xz.Write(lzma2);
        while (xz.Length % 4 != 0)
            xz.WriteByte(0);
        long indexSize = XzIndex.WriteIndex(xz, [(start.Length - XzConstants.StreamHeaderSize + lzma2.Length, uncompressed)]);
        byte[] footer = new byte[XzConstants.StreamFooterSize];
        XzHeader.WriteStreamFooter(footer, XzConstants.CheckNone, indexSize);
        xz.Write(footer);
        return xz.ToArray();
    }

    /// <summary>Options under which XzDecompressStream and XzCompressor buffer each block
    /// whole instead of streaming it, so its size meets the one-array limit. XzSeekableStream
    /// streams any block it cannot cache, so the limit never applies there.</summary>
    private static XzDecompressOptions Buffered(int threads) => new() { Threads = threads, StreamingThreshold = long.MaxValue };

    /// <summary>Runs every buffering decode path; returns those that did not throw exactly LzmaException.</summary>
    private static Task<List<string>> NotLzmaExceptionOnAnyPath(byte[] xz)
        => NotThrowingOnAnyPath<LzmaException>(xz, Buffered, seekable: false);

    /// <summary>Runs every decode path with the options for its thread count; returns those
    /// that returned data or did not throw exactly <typeparamref name="T"/>.</summary>
    private static async Task<List<string>> NotThrowingOnAnyPath<T>(byte[] xz, Func<int, XzDecompressOptions> options,
        bool seekable = true)
        where T : Exception
    {
        var paths = new List<(string Name, Func<Task> Decode)>();
        if (seekable)
        {
            paths.Add(("XzSeekableStream", () =>
            {
                using var s = new XzSeekableStream(new MemoryStream(xz), options(1));
                return Task.FromResult(s.Read(new byte[1], 0, 1));
            }));
        }
        foreach (int threads in new[] { 1, 4 })
        {
            paths.Add(($"Decompress threads={threads}", () => Task.FromResult(XzCompressor.Decompress(xz, options(threads)))));
            paths.Add(($"Read threads={threads}", () =>
            {
                using var s = new XzDecompressStream(new MemoryStream(xz), options(threads));
                return Task.FromResult(s.Read(new byte[1], 0, 1));
            }));
            paths.Add(($"ReadAsync threads={threads}", async () =>
            {
                await using var s = new XzDecompressStream(new MemoryStream(xz), options(threads));
                _ = await s.ReadAsync(new byte[1]);
            }));
        }

        var wrong = new List<string>();
        foreach (var (name, decode) in paths)
        {
            try
            {
                await decode();
                wrong.Add($"{name}: no exception");
            }
            catch (Exception e) when (e.GetType() != typeof(T))
            {
                wrong.Add($"{name}: {e.GetType().Name}: {e.Message}");
            }
            catch (T)
            {
            }
        }
        return wrong;
    }

    [Test]
    [Arguments(false, false, ArrayMaxLength + 1)] // was OutOfMemoryException
    [Arguments(false, false, (1L << 31) + (1 << 21))] // was LzmaDataErrorException
    [Arguments(true, false, ArrayMaxLength + 1)] // was OutOfMemoryException
    [Arguments(false, true, ArrayMaxLength + 1)] // was OutOfMemoryException
    [Arguments(true, true, ArrayMaxLength + 1)] // was OutOfMemoryException
    public async Task FilteredBlockBeyondArrayMaxLength_FailsFastAsUnsupported(
        bool compressedField, bool uncompressedField, long uncompressed)
    {
        byte[] lzma2 = Lzma2Claiming(uncompressed);
        byte[] xz = FilteredXz(lzma2, compressedField ? lzma2.Length : null,
            uncompressedField ? uncompressed : null, uncompressed);
        await Assert.That(await NotLzmaExceptionOnAnyPath(xz)).IsEmpty();
        await Assert.That(AllocatedByFailingSyncDecodes(xz)).IsLessThan(16L << 20);
    }

    /// <summary>Bytes the single-threaded sync decode paths allocate on this thread before failing.</summary>
    private static long AllocatedByFailingSyncDecodes(byte[] xz)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        Action[] decodes =
        [
            () => XzCompressor.Decompress(xz, Buffered(1)),
            () => { using var s = new XzDecompressStream(new MemoryStream(xz), Buffered(1)); s.ReadByte(); },
        ];
        foreach (var decode in decodes)
        {
            try
            {
                decode();
            }
            catch (LzmaException)
            {
            }
        }
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    [Test]
    public async Task CompressedSizeBeyondArrayMaxLength_FailsFastAsUnsupported()
    {
        // Was LzmaDataErrorException: "XZ block compressed size exceeds the supported
        // block size" and "XZ block is too large for this decoder".
        byte[] lzma2 = Lzma2Claiming(4096);
        byte[] xz = FilteredXz(lzma2, (1L << 31) + 4, null, 4096);
        await Assert.That(await NotLzmaExceptionOnAnyPath(xz)).IsEmpty();
        await Assert.That(AllocatedByFailingSyncDecodes(xz)).IsLessThan(16L << 20);
    }

    [Test]
    public async Task DeclaredSizeOverrun_IsStillADataError()
    {
        // Chunks claiming more than the header's uncompressed size, and more than an
        // array holds: the overrun is reported, not the size.
        byte[] lzma2 = Lzma2Claiming(ArrayMaxLength + 1);
        byte[] xz = FilteredXz(lzma2, lzma2.Length, 1 << 20, 1 << 20);
        await Assert.That(() => XzCompressor.Decompress(xz, Buffered(1))).ThrowsExactly<LzmaDataErrorException>();
    }

    /// <summary>A seekable source that is a .lzma header followed by 3 GiB of zeros.</summary>
    private sealed class HugeLzmaStream : Stream
    {
        private static readonly byte[] Header = [0x5D, 0, 0, 0x10, 0, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF];
        private long _position;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => Header.Length + (3L << 30);
        public override long Position { get => _position; set => _position = value; }
        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = (int)Math.Min(count, Length - _position);
            buffer.AsSpan(offset, n).Clear();
            for (int i = 0; i < n && _position + i < Header.Length; i++)
                buffer[offset + i] = Header[_position + i];
            _position += n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
    }

    [Test]
    public async Task LzmaPayloadBeyondArrayMaxLength_FailsFastAsUnsupported()
    {
        // Was IOException "Stream was too long", after buffering 2 GiB.
        using var lzma = new LzmaAloneDecompressStream(new HugeLzmaStream());
        await Assert.That(() => lzma.Read(new byte[1], 0, 1)).ThrowsExactly<LzmaException>();
    }

    /// <summary>A small .lzma whose header declares <paramref name="declaredSize"/> bytes.</summary>
    private static byte[] LzmaDeclaring(ulong declaredSize)
    {
        var ms = new MemoryStream();
        using (var enc = new LzmaAloneCompressStream(ms, preset: 0, leaveOpen: true))
            enc.Write(new byte[1000]);
        byte[] lzma = ms.ToArray();
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(lzma.AsSpan(5, 8), declaredSize);
        return lzma;
    }

    [Test]
    public async Task LzmaDeclaredSizeBeyondArrayMaxLength_IsUnsupported_NotALimit()
    {
        // Was LzmaMemoryLimitException ("configured or supported limit") with no limit set.
        using var unlimited = new LzmaAloneDecompressStream(new MemoryStream(LzmaDeclaring(3UL << 30)));
        await Assert.That(() => unlimited.Read(new byte[1], 0, 1)).ThrowsExactly<LzmaException>();
        using var limited = new LzmaAloneDecompressStream(new MemoryStream(LzmaDeclaring(3UL << 30)),
            new XzDecompressOptions { MaxOutputSize = 1 << 20 });
        await Assert.That(() => limited.Read(new byte[1], 0, 1)).ThrowsExactly<LzmaMemoryLimitException>();
    }

    [Test]
    public async Task LzmaUnknownSizeGrowth_PastOneArray_IsUnsupported_NotALimit()
    {
        // The step at 2047 MiB needs more than Array.MaxLength. The old int sum wrapped
        // negative there, skipped this check and reported the file as corrupt.
        await Assert.That(() => LzmaAloneDecompressStream.CapacityForNextStep(2047 << 20, Array.MaxLength, long.MaxValue))
            .ThrowsExactly<LzmaException>();
        await Assert.That(() => LzmaAloneDecompressStream.CapacityForNextStep(2046 << 20, 2046 << 20, 2046 << 20))
            .ThrowsExactly<LzmaMemoryLimitException>();
        await Assert.That(LzmaAloneDecompressStream.CapacityForNextStep(2046 << 20, 2046 << 20, long.MaxValue))
            .IsEqualTo(Array.MaxLength);
        await Assert.That(LzmaAloneDecompressStream.CapacityForNextStep(0, 1 << 21, long.MaxValue)).IsEqualTo(1 << 21);
    }

    [Test]
    [Arguments((byte)38)]
    [Arguments((byte)39)]
    [Arguments((byte)40)]
    public async Task StreamedBlockTooLargeForItsDictionary_FailsBeforeAnyOutput(byte dictByte)
    {
        // An unfiltered 3 GiB block declaring a dictionary of 2 GiB or more: the window
        // cannot keep that much history. Was handed out up to 2 GiB, then failed with
        // LzmaMemoryLimitException though no limit was set.
        byte[] lzma2 = Lzma2Claiming(4096);
        byte[] xz = FilteredXz(lzma2, lzma2.Length, 3L << 30, 3L << 30, delta: false, dictByte);
        await Assert.That(await NotThrowingOnAnyPath<LzmaException>(xz, threads => new XzDecompressOptions { Threads = threads }))
            .IsEmpty();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ClaimBeyondMaxOutputSize_IsALimit_WithOrWithoutFilter(bool delta)
    {
        // A 3 GiB claim with MaxOutputSize = 1 MiB: the configured limit decides on every path.
        // A filtered block used to fail first on its own buffer limit (LzmaException).
        byte[] lzma2 = Lzma2Claiming(4096);
        byte[] xz = FilteredXz(lzma2, lzma2.Length, 3L << 30, 3L << 30, delta);
        await Assert.That(await NotThrowingOnAnyPath<LzmaMemoryLimitException>(xz,
            threads => new XzDecompressOptions { Threads = threads, MaxOutputSize = 1 << 20 })).IsEmpty();
    }

    private static Exception? SeekableReadError(byte[] xz, XzDecompressOptions? options = null)
    {
        try
        {
            using var s = new XzSeekableStream(new MemoryStream(xz), options);
            s.ReadByte();
            return null;
        }
        catch (Exception e)
        {
            return e;
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task SeekableUnsizedBlock_IndexBeyondMaxOutputSize_IsALimit(bool compressedField)
    {
        // No uncompressed size in the header; the index records 3 GiB and the chunk headers
        // agree. With MaxOutputSize = 1 MiB that is the configured limit, as with a size in
        // the header. The unbounded chunk scan used to stop at Array.MaxLength (LzmaException).
        byte[] lzma2 = Lzma2Claiming(3L << 30);
        byte[] xz = FilteredXz(lzma2, compressedField ? lzma2.Length : null, null, 3L << 30, delta: false);
        await Assert.That(SeekableReadError(xz, new XzDecompressOptions { MaxOutputSize = 1 << 20 }))
            .IsTypeOf<LzmaMemoryLimitException>();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task SeekableUnsizedBlock_ChunksOverrunTheIndex_IsADataError(bool compressedField)
    {
        // No uncompressed size in the header; the index records 1 MiB but the chunk headers
        // claim more than an array holds. That is corrupt, not too large (was LzmaException).
        byte[] lzma2 = Lzma2Claiming(ArrayMaxLength + 1);
        byte[] xz = FilteredXz(lzma2, compressedField ? lzma2.Length : null, null, 1 << 20, delta: false);
        await Assert.That(SeekableReadError(xz)).IsTypeOf<LzmaDataErrorException>();
        await Assert.That(SeekableReadError(xz, new XzDecompressOptions { MaxOutputSize = 2 << 20 }))
            .IsTypeOf<LzmaDataErrorException>();
    }

    [Test]
    public async Task SeekableBlock_HeaderSizeDisagreesWithTheIndex_IsADataError()
    {
        // The header claims 3 GiB, the index 1 MiB: corrupt, not too large to buffer
        // (was LzmaException from the header's size).
        byte[] lzma2 = Lzma2Claiming(1 << 20);
        byte[] xz = FilteredXz(lzma2, lzma2.Length, 3L << 30, 1 << 20, delta: false);
        await Assert.That(SeekableReadError(xz)).IsTypeOf<LzmaDataErrorException>();
        await Assert.That(SeekableReadError(xz, new XzDecompressOptions { MaxOutputSize = 2 << 20 }))
            .IsTypeOf<LzmaDataErrorException>();
    }

    [Test]
    [Arguments((byte)38)] // 2 GiB
    [Arguments((byte)39)] // 3 GiB
    [Arguments((byte)40)] // 4 GiB - 1
    public async Task DictionaryOver2GiB_Decodes(byte dictByte)
    {
        // Valid (xz decodes up to 4 GiB - 1); was LzmaDataErrorException "LZMA2
        // dictionary size is too large for this decoder".
        byte[] data = new byte[100_000];
        new Random(dictByte).NextBytes(data.AsSpan(0, 50_000));
        byte[] xz = XzCompressor.Compress(data, new XzCompressOptions { Preset = 0 });
        int headerSize = (xz[12] + 1) * 4;
        var header = xz.AsSpan(12, headerSize);
        header[header[..^4].LastIndexOfAnyExcept((byte)0)] = dictByte;
        Crc32.WriteLE(header[..^4], header[^4..]);

        foreach (long threshold in new[] { 256L << 20, 1024 })
        foreach (int threads in new[] { 1, 4 })
        {
            var options = new XzDecompressOptions { Threads = threads, StreamingThreshold = threshold };
            await Assert.That(XzCompressor.Decompress(xz, options).AsSpan().SequenceEqual(data)).IsTrue();
        }
        using var seekable = new XzSeekableStream(new MemoryStream(xz));
        var output = new MemoryStream();
        seekable.CopyTo(output);
        await Assert.That(output.ToArray().AsSpan().SequenceEqual(data)).IsTrue();
    }

    [Test]
    [Arguments(-1)]
    [Arguments(2)]
    [Arguments(16)]
    public async Task UndefinedCheckType_FailsValidation(int value)
    {
        // Was silently written as CRC64.
        var options = new XzCompressOptions { CheckType = (XzCheckType)value };
        await Assert.That(() => options.Validate()).ThrowsExactly<ArgumentOutOfRangeException>();
        await Assert.That(() => XzCompressor.Compress(new byte[10], options)).ThrowsExactly<ArgumentOutOfRangeException>();
        await Assert.That(() => new XzCompressStream(new MemoryStream(), options)).ThrowsExactly<ArgumentOutOfRangeException>();
    }

    /// <summary>
    /// A non-seekable .xz whose filtered, unsized block is <paramref name="chunks"/> stored
    /// 64 KiB LZMA2 chunks of zeros, generated as it is read.
    /// </summary>
    private sealed class StoredChunksXzStream(int chunks) : Stream
    {
        private const int ChunkBytes = 3 + 65536;
        private readonly byte[] _start = FilteredBlockStart(null, null);
        private long _position;
        private long End => _start.Length + (long)chunks * ChunkBytes + 1; // + end marker; truncated after
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = 0;
            while (n < count && _position < End)
            {
                long c = _position - _start.Length;
                long inChunk = c % ChunkBytes;
                if (c < 0 || c / ChunkBytes >= chunks || inChunk < 3)
                {
                    buffer[offset + n++] = c < 0 ? _start[_position] : c / ChunkBytes >= chunks ? (byte)0
                        : inChunk == 0 ? (byte)(c == 0 ? 1 : 2) : (byte)0xFF;
                    _position++;
                    continue;
                }
                int run = (int)Math.Min(count - n, ChunkBytes - inChunk);
                buffer.AsSpan(offset + n, run).Clear();
                n += run;
                _position += run;
            }
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
    }

    // Explicit: each decode buffers 2 GiB in a MemoryStream (about 3 GB of memory, a few seconds).
    [Test, Explicit]
    [Arguments(1, false)]
    [Arguments(1, true)]
    [Arguments(4, false)]
    public async Task FilteredUnsizedBlockBeyondArrayMaxLength_FailsAsUnsupported(int threads, bool async)
    {
        // Stored chunks make the buffered copy outgrow its MemoryStream before the
        // uncompressed size passes Array.MaxLength. Was IOException "Stream was too long".
        using var xz = new XzDecompressStream(new StoredChunksXzStream(33_000), Buffered(threads));
        if (async)
            await Assert.That(async () => await xz.ReadAsync(new byte[1])).ThrowsExactly<LzmaException>();
        else
            await Assert.That(() => xz.Read(new byte[1], 0, 1)).ThrowsExactly<LzmaException>();
    }

    // Explicit: decodes 2 GiB of zeros into one MemoryStream (about 3 GB of memory, a few seconds).
    [Test, Explicit]
    [RequiresXz]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OneShotOutputBeyondArrayMaxLength_FailsAsUnsupported(bool async)
    {
        // Was IOException "Stream was too long".
        byte[] xz = await XzOfZeros("-0 -T0", 2100);

        if (async)
            await Assert.That(async () => await XzCompressor.DecompressAsync(xz)).ThrowsExactly<LzmaException>();
        else
            await Assert.That(() => XzCompressor.Decompress(xz)).ThrowsExactly<LzmaException>();
    }

    /// <summary><paramref name="mebibytes"/> MiB of zeros compressed by the xz tool.</summary>
    private static async Task<byte[]> XzOfZeros(string arguments, int mebibytes)
    {
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "xz",
            Arguments = arguments + " -c",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        var feed = Task.Run(() =>
        {
            byte[] zeros = new byte[1 << 20];
            for (int i = 0; i < mebibytes; i++)
                proc.StandardInput.BaseStream.Write(zeros);
            proc.StandardInput.Close();
        });
        var compressed = new MemoryStream();
        proc.StandardOutput.BaseStream.CopyTo(compressed);
        await feed;
        return compressed.ToArray();
    }

    // Explicit: a 2 GiB window, and about 30 s for xz to produce the input.
    [Test, Explicit]
    [RequiresXz]
    [Arguments(1, false)]
    [Arguments(1, true)]
    [Arguments(4, false)]
    public async Task UnsizedBlockTooLargeForItsDictionary_FailsAsUnsupported(int threads, bool async)
    {
        // 3 GiB in one unsized block, its header patched to a 2 GiB dictionary. The window
        // cannot keep that much history, so decoding stops at about 2 GiB. Was
        // LzmaMemoryLimitException though no limit was set.
        byte[] xz = await XzOfZeros("-0 -T1", 3072);
        var header = xz.AsSpan(12, (xz[12] + 1) * 4);
        header[header[..^4].LastIndexOfAnyExcept((byte)0)] = 38;
        Crc32.WriteLE(header[..^4], header[^4..]);

        using var s = new XzDecompressStream(new MemoryStream(xz), threads);
        byte[] buffer = new byte[1 << 20];
        if (async)
            await Assert.That(async () => { while (await s.ReadAsync(buffer) > 0) { } }).ThrowsExactly<LzmaException>();
        else
            await Assert.That(() => { while (s.Read(buffer, 0, buffer.Length) > 0) { } }).ThrowsExactly<LzmaException>();
    }

    // Explicit: about 3 GB of memory, and about 30 s for xz to produce the input.
    [Test, Explicit]
    [RequiresXz]
    public async Task LzmaUnknownSizeOutputBeyondArrayMaxLength_FailsAsUnsupported()
    {
        // 3 GiB of zeros as .lzma (unknown size, end marker). The capacity check's int sum
        // wrapped negative near 2 GiB, so this was reported as corrupt
        // (LzmaDataErrorException "Output buffer is too small for the LZMA data").
        byte[] lzma = await XzOfZeros("--format=lzma -0", 3072);
        using var s = new LzmaAloneDecompressStream(new MemoryStream(lzma));
        await Assert.That(() => s.Read(new byte[1], 0, 1)).ThrowsExactly<LzmaException>();
    }
}
