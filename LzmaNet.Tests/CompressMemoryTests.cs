// SPDX-License-Identifier: 0BSD

using LzmaNet.Lzma;
using LzmaNet.Lzma2;
using LzmaNet.Xz;

namespace LzmaNet.Tests;

/// <summary>
/// Multi-threaded compression reuses its encoders and block output buffers instead of
/// allocating them per block. Measures process-wide allocation, so nothing else may run.
/// </summary>
[NotInParallel]
public class CompressMemoryTests
{
    private const int Block = 256 * 1024;

    private static long AllocatedWhileCompressing(byte[] data, XzCompressOptions options)
    {
        long before = GC.GetTotalAllocatedBytes(precise: true);
        using (var xz = new XzCompressStream(Stream.Null, options))
        {
            for (int pos = 0; pos < data.Length; pos += 65536)
                xz.Write(data, pos, Math.Min(65536, data.Length - pos));
        }
        return GC.GetTotalAllocatedBytes(precise: true) - before;
    }

    [Test]
    [Arguments(1)]
    [Arguments(6)]
    public async Task MultiThreaded_AllocatesLessPerBlockThanTheBlock(int preset)
    {
        byte[] data = CompressOutputPinTests.Data(48 * Block, 7);
        byte[] head = data.AsSpan(0, 8 * Block).ToArray();
        var options = new XzCompressOptions { Preset = preset, Threads = 4, BlockSize = Block };
        AllocatedWhileCompressing(head, options); // JIT, ArrayPool

        // 5.8.4.5: 1.06 MB per block at preset 1 and 3.37 MB at preset 6 (a new encoder
        // and two doubling MemoryStreams per block). Now about 96 KB, however the thread pool
        // schedules the encodes: encoders and input copies are rented and returned on the
        // caller's thread, so each stream finds what the previous one returned.
        long perBlock = (AllocatedWhileCompressing(data, options) - AllocatedWhileCompressing(head, options)) / 40;
        await Assert.That(perBlock).IsLessThan(Block);
    }

    private static async Task<long> AllocatedWhileCompressingAsync(byte[] data, XzCompressOptions options)
    {
        long before = GC.GetTotalAllocatedBytes(precise: true);
        await using (var xz = new XzCompressStream(Stream.Null, options))
        {
            for (int pos = 0; pos < data.Length; pos += 65536)
                await xz.WriteAsync(data.AsMemory(pos, Math.Min(65536, data.Length - pos)));
        }
        return GC.GetTotalAllocatedBytes(precise: true) - before;
    }

    [Test]
    [Arguments(1)]
    [Arguments(6)]
    public async Task MultiThreadedAsync_AllocatesLessPerBlockThanTheBlock(int preset)
    {
        byte[] data = CompressOutputPinTests.Data(48 * Block, 7);
        byte[] head = data.AsSpan(0, 8 * Block).ToArray();
        var options = new XzCompressOptions { Preset = preset, Threads = 4, BlockSize = Block };
        await AllocatedWhileCompressingAsync(head, options);

        long perBlock = (await AllocatedWhileCompressingAsync(data, options)
            - await AllocatedWhileCompressingAsync(head, options)) / 40;
        await Assert.That(perBlock).IsLessThan(Block);
    }

    // The final partial block is encoded on the caller's thread. It used to build one more
    // encoder (over 2 MB of parser arrays alone) while every slot was still held.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MultiThreaded_TheFinalPartialBlock_ReusesASlot(bool async)
    {
        // Counted, not measured: whether a rented table comes from ArrayPool or is allocated
        // depends on the thread, which moves the byte count by about an encoder's tables.
        byte[] data = CompressOutputPinTests.Data(8 * Block + 5000, 7);
        // An explicit dictionary, so the short block needs no smaller encoder.
        var xz = new XzCompressStream(Stream.Null,
            new XzCompressOptions { Preset = 6, Threads = 4, BlockSize = Block, DictionarySize = Block });
        if (async)
        {
            await xz.WriteAsync(data);
            await xz.DisposeAsync();
        }
        else
        {
            xz.Write(data);
            xz.Dispose();
        }
        await Assert.That(xz.EncodersCreated).IsEqualTo(4);
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task ABlockThatCompressedBadly_DoesNotPinItsBuffer(int threads)
    {
        using var xz = new XzCompressStream(Stream.Null,
            new XzCompressOptions { Preset = 0, Threads = threads, BlockSize = 1 << 20 });
        xz.Write(CompressOutputPinTests.Data(threads << 20, 1, noiseOnly: true));
        xz.Write(new byte[2 * threads << 20]);
        await Assert.That(xz.OutputBufferBytes).IsLessThanOrEqualTo(threads * 64L * 1024);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MultiThreaded_KeepsOneSlotPerThread_AndReleasesThemOnDispose(bool async)
    {
        var xz = new XzCompressStream(Stream.Null, new XzCompressOptions { Preset = 0, Threads = 3, BlockSize = 4096 });
        xz.Write(CompressOutputPinTests.Data(40 * 4096 + 100, 3));
        await Assert.That(xz.SlotCount).IsEqualTo(3); // 37 blocks written, 3 encoding

        if (async)
            await xz.DisposeAsync();
        else
            xz.Dispose();
        await Assert.That(xz.SlotCount).IsEqualTo(0);
    }

    [Test]
    public async Task MultiThreaded_AfterAFailedWrite_DisposeReleasesEverySlot()
    {
        var sink = new FailAfterStream(okWrites: 3); // header and two blocks, then the device is gone
        var xz = new XzCompressStream(sink, new XzCompressOptions { Preset = 0, Threads = 3, BlockSize = 4096 });
        await Assert.That(() => xz.Write(CompressOutputPinTests.Data(40 * 4096, 4))).Throws<IOException>();

        xz.Dispose();
        await Assert.That(xz.SlotCount).IsEqualTo(0);
    }

    [Test]
    public async Task SingleThreaded_ACompressibleBlock_DoesNotAllocateItsWorstCase()
    {
        byte[] zeros = new byte[32 << 20];
        var options = new XzCompressOptions { Preset = 0, BlockSize = 64 << 20 };
        static void Compress(byte[] data, XzCompressOptions options)
        {
            using var xz = new XzCompressStream(Stream.Null, options);
            xz.Write(data);
        }
        // JIT, and the pooled arrays the same input rents: match-finder tables, and on the
        // netstandard2.0 asset the copy StreamCompat makes of each span write.
        Compress(zeros, options);

        // The least of three runs: under memory pressure a gen-2 GC may trim the pool between
        // runs, and the next run then allocates those arrays again. A per-stream buffer sized
        // for the worst case is allocated by every run.
        long allocated = long.MaxValue;
        for (int run = 0; run < 3; run++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            Compress(zeros, options);
            allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        // 32 MiB is the stream's own input buffer. A block buffer sized for the worst case
        // added another 32 MiB, for an output of a few KiB.
        await Assert.That(allocated).IsLessThan(zeros.Length + (8 << 20));
    }

    // A container file writes one stream per block. From 5.8.4.4 to 5.8.5.4 each stream allocated
    // the optimal parser's match tables, 2.2 MB, however small its input.
    [Test]
    [Arguments(4)]
    [Arguments(6)]
    public async Task AStreamOfASmallInput_ReusesTheParserTables(int preset)
    {
        byte[] data = CompressOutputPinTests.Data(1000, 7);
        var options = new XzCompressOptions { Preset = preset };
        static void Compress(byte[] data, XzCompressOptions options)
        {
            using var xz = new XzCompressStream(Stream.Null, options);
            xz.Write(data);
        }
        Compress(data, options); // JIT, ArrayPool

        // The least of three runs, as above: a GC may trim the pool between runs.
        long allocated = long.MaxValue;
        for (int run = 0; run < 3; run++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            Compress(data, options);
            allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        await Assert.That(allocated).IsLessThan(1 << 20);
    }

    [Test]
    [Arguments(1, false)]
    [Arguments(1, true)]
    [Arguments(3, false)]
    [Arguments(3, true)]
    public async Task Dispose_ReleasesTheOutputBuffers(int threads, bool async)
    {
        var xz = new XzCompressStream(Stream.Null, new XzCompressOptions { Preset = 0, Threads = threads, BlockSize = 4096 });
        xz.Write(CompressOutputPinTests.Data(20 * 4096 + 100, 5));
        if (threads == 1)
            await Assert.That(xz.OutputBufferBytes).IsGreaterThan(0);

        if (async)
            await xz.DisposeAsync();
        else
            xz.Dispose();
        // A disposed stream the caller still references must not keep a block's buffer alive.
        await Assert.That(xz.OutputBufferBytes).IsEqualTo(0);
    }

    private sealed class FailAfterStream(int okWrites) : MemoryStream
    {
        private int _writes;

        private void Count()
        {
            if (++_writes > okWrites)
                throw new IOException("device gone");
        }

        public override void Write(byte[] buffer, int offset, int count) { Count(); base.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { Count(); base.Write(buffer.ToArray(), 0, buffer.Length); }
    }
}

/// <summary>
/// <see cref="XzBlock.BlockOutput"/>: a block's output buffer grows only as far as its
/// compressed data needs, and fails with a plain <see cref="LzmaException"/> (valid input
/// this implementation cannot buffer) when that passes the longest array.
/// </summary>
public class BlockOutputTests
{
    private static (int Start, int Length) Encode(byte[] data, XzBlock.BlockOutput output)
    {
        using var encoder = new Lzma2Encoder(LzmaEncoderProperties.FromPreset(0));
        var (start, length, _) = XzBlock.EncodeBlock(data, encoder, XzConstants.CheckCrc64, 0, null, output);
        return (start, length);
    }

    // The header room plus a block within 1 KiB of int.MaxValue overflowed int, and the
    // negative bound failed the first block's buffer with OverflowException.
    [Test]
    public async Task MaxEncodedBlockSize_OfTheLargestBlock_IsPastIt()
    {
        long bound = XzBlock.MaxEncodedBlockSize(XzCompressOptions.MaxBlockSize, XzConstants.CheckSha256);
        await Assert.That(bound).IsGreaterThan(XzCompressOptions.MaxBlockSize);
        await Assert.That(new XzBlock.BlockOutput((int)Math.Min(64 * 1024, bound)).Buffer.Length).IsEqualTo(64 * 1024);
    }

    [Test]
    public async Task GrowsOnlyAsFarAsTheBlockNeeds_AndKeepsIt()
    {
        var output = new XzBlock.BlockOutput(64 * 1024);
        Encode(new byte[8 << 20], output);
        await Assert.That(output.Buffer.Length).IsEqualTo(64 * 1024); // 8 MiB of zeros: a few KiB

        byte[] noise = CompressOutputPinTests.Data(1 << 20, 1, noiseOnly: true);
        var (_, length) = Encode(noise, output);
        await Assert.That(length).IsGreaterThan(noise.Length);
        await Assert.That((long)output.Buffer.Length)
            .IsLessThanOrEqualTo(XzBlock.MaxEncodedBlockSize(noise.Length, XzConstants.CheckCrc64));

        int grown = output.Buffer.Length;
        Encode(new byte[1 << 20], output);
        await Assert.That(output.Buffer.Length).IsEqualTo(grown); // kept for the next block
    }

    [Test]
    public async Task AReusedLargerBuffer_StillEnforcesTheBlocksBound()
    {
        var output = new XzBlock.BlockOutput(64 * 1024);
        output.Begin(2000); // a block whose computed bound is 2,000 bytes, in a 64 KiB buffer
        await Assert.That(() => output.Write(new byte[5000])).ThrowsExactly<InvalidOperationException>();
    }

    [Test]
    public async Task ABlockSizeNoArrayCanHold_IsRejected()
    {
        // Used to pass Validate and fail on a later write with "Stream was too long" once
        // 2,047 MiB were pending.
        await Assert.That(() => new XzCompressOptions { BlockSize = int.MaxValue }.Validate())
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new XzCompressStream(Stream.Null,
                new XzCompressOptions { BlockSize = XzCompressOptions.MaxBlockSize + 1 }))
            .Throws<ArgumentOutOfRangeException>();

        // Block sizes that work with small writes stay valid.
        new XzCompressOptions { BlockSize = 1536 << 20 }.Validate();
        using var xz = new XzCompressStream(Stream.Null, new XzCompressOptions { BlockSize = 1536 << 20 });
        new XzCompressOptions { BlockSize = XzCompressOptions.MaxBlockSize }.Validate();
    }

    // A write is taken a block at a time: appended whole, a large write after a partial
    // block could overflow the input buffer, and a one-shot Compress copied all its input.
    [Test]
    [Arguments(1, false)]
    [Arguments(1, true)]
    [Arguments(2, false)]
    [Arguments(2, true)]
    public async Task ALargeWrite_BuffersAtMostABlock(int threads, bool async)
    {
        using var xz = new XzCompressStream(Stream.Null,
            new XzCompressOptions { Preset = 0, BlockSize = 64 * 1024, Threads = threads });
        xz.Write(new byte[100]);
        if (async)
            await xz.WriteAsync(new byte[4 << 20]);
        else
            xz.Write(new byte[4 << 20]);
        await Assert.That(xz.InputBufferCapacity).IsLessThanOrEqualTo(64 * 1024);
    }

    [Test]
    public async Task TheInputBuffer_StopsAtABlockSizeThatIsNoPowerOfTwo()
    {
        const int block = 100_000;
        using var xz = new XzCompressStream(Stream.Null, new XzCompressOptions { Preset = 0, BlockSize = block });
        for (int i = 0; i < 99; i++)
            xz.Write(new byte[1000]);
        await Assert.That(xz.InputBufferCapacity).IsLessThanOrEqualTo(block);
        xz.Write(new byte[3 * block]);
        await Assert.That(xz.InputBufferCapacity).IsLessThanOrEqualTo(block);
    }

    // Explicit: about 2 GiB of input. Appended whole after a partial block, this write took
    // the input buffer past the longest array (an OutOfMemoryException on 5.8.4.5).
    [Test, Explicit]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AWriteOfNearly2GiB_AfterAPartialBlock_Compresses(bool async)
    {
        int size = XzCompressOptions.MaxBlockSize - 50;
        using var output = new MemoryStream();
        using (var xz = new XzCompressStream(output, new XzCompressOptions { Preset = 0 }, leaveOpen: true))
        {
            if (async)
            {
                await xz.WriteAsync(new byte[100]);
                await xz.WriteAsync(new byte[size]);
            }
            else
            {
                xz.Write(new byte[100]);
                xz.Write(new byte[size]);
            }
        }

        output.Position = 0;
        using var decoded = new XzDecompressStream(output);
        byte[] chunk = new byte[1 << 20];
        long total = 0;
        int n;
        while ((n = decoded.Read(chunk, 0, chunk.Length)) > 0)
        {
            await Assert.That(chunk.AsSpan(0, n).IndexOfAnyExcept((byte)0)).IsEqualTo(-1);
            total += n;
        }
        await Assert.That(total).IsEqualTo(100L + size);
    }

    [Test]
    public async Task PastTheLongestArray_ThrowsLzmaException()
    {
        // 64 KiB stands in for the longest array, so the test needs no 2 GiB block.
        byte[] noise = CompressOutputPinTests.Data(256 * 1024, 2, noiseOnly: true);
        await Assert.That(() => Encode(noise, new XzBlock.BlockOutput(4096) { MaxCapacity = 64 * 1024 }))
            .ThrowsExactly<LzmaException>().WithMessageContaining("too large for this implementation");

        // A block that large is fine when its compressed data fits, starting from a buffer
        // smaller than the header room.
        var (_, length) = Encode(new byte[256 * 1024], new XzBlock.BlockOutput(16) { MaxCapacity = 64 * 1024 });
        await Assert.That(length).IsLessThan(64 * 1024);
    }
}
