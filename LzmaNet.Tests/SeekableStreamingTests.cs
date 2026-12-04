// SPDX-License-Identifier: 0BSD

using System.Buffers.Binary;
using System.Diagnostics;

namespace LzmaNet.Tests;

/// <summary>
/// XzSeekableStream over blocks too large to cache (forced here with a small internal
/// MaxCachedBlockSize): decoded forward through the chunk-at-a-time decoder, served from
/// its window after a short seek back, restarted from the block start after a long one.
/// </summary>
[RequiresXz]
public class SeekableStreamingTests
{
    /// <summary>A seekable stream that counts the bytes read from it. (MemoryStream.Read(Span) of a
    /// derived class goes through Read(byte[], int, int), so that override sees every read.)</summary>
    private sealed class CountingStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public long BytesRead;
        public override int Read(byte[] buffer, int offset, int count) => Counted(base.Read(buffer, offset, count));
        public override int ReadByte() { int b = base.ReadByte(); if (b >= 0) BytesRead++; return b; }
        private int Counted(int n) { BytesRead += n; return n; }
    }

    private static XzDecompressOptions Cache(long maxCachedBlockSize) => new() { MaxCachedBlockSize = maxCachedBlockSize };

    /// <summary>
    /// 300 random seeks (around block boundaries, at and past the end, a little back,
    /// anywhere) each followed by a read of random size, checked against the data.
    /// </summary>
    private static async Task CheckRandomAccess(byte[] xz, byte[] data, long maxCached, int blockSize, int seed)
    {
        using var seekable = new XzSeekableStream(new MemoryStream(xz), Cache(maxCached));
        await Assert.That(seekable.Length).IsEqualTo(data.Length);
        var rng = new Random(seed);
        byte[] buf = new byte[100_000];
        for (int op = 0; op < 300; op++)
        {
            long pos = rng.Next(5) switch
            {
                0 => (long)rng.Next(data.Length / blockSize + 1) * blockSize + rng.Next(-2, 3),
                1 => data.Length + rng.Next(3),
                2 => seekable.Position - rng.Next(1, 70_000),
                3 => seekable.Position,
                _ => rng.NextInt64(data.Length),
            };
            seekable.Position = Math.Max(0, pos);
            pos = seekable.Position;
            int count = rng.Next(1, buf.Length);
            int n = seekable.Read(buf, 0, count);
            int start = (int)Math.Min(pos, data.Length);
            await Assert.That(n).IsEqualTo(Math.Min(data.Length - start, count));
            await Assert.That(buf.AsSpan(0, n).SequenceEqual(data.AsSpan(start, n)))
                .IsTrue().Because($"op {op}: {n} bytes at {pos}, max cached {maxCached}");
            await Assert.That(seekable.Position).IsEqualTo(pos + n);
        }
    }

    [Test]
    [Arguments("-T1", 0, 1_500_000)] // one unsized block, held whole by the window
    [Arguments("-T1 --lzma2=dict=64KiB", 0, 4_000_000)] // the window slides: short seeks back hit it, long ones restart
    [Arguments("-T1 --x86 --lzma2=preset=1", 0, 1_500_000)]
    [Arguments("-T1 --x86 --delta=dist=4 --lzma2=preset=1 --check=sha256", 0, 1_500_000)]
    [Arguments("-T2 --block-size=300KiB", 300 << 10, 1_500_000)] // sized blocks
    [Arguments("-T1 --block-size=300KiB --delta=dist=2 --lzma2=dict=64KiB --check=crc32", 300 << 10, 1_500_000)]
    public async Task RandomSeeksAndReads_MatchTheData(string xzArguments, int blockSize, int size)
    {
        byte[] data = xzArguments.Contains("--x86")
            ? StreamingFilterTests.RealCode(size)
            : StreamingDecoderTests.MixedData(size, 11);
        byte[] xz = StreamingDecoderTests.Xz(xzArguments, data);
        if (blockSize == 0)
            blockSize = data.Length;
        // Every block cached (the default); every block streamed; the 300 KiB blocks streamed
        // and the shorter last one cached, so reads alternate between the two paths.
        foreach (long maxCached in new[] { new XzDecompressOptions().MaxCachedBlockSize, 64 * 1024, 290 * 1024 })
            await CheckRandomAccess(xz, data, maxCached, blockSize, seed: xzArguments.Length);
    }

    [Test]
    public async Task CorruptBlock_FailsBeforeAnyOfItsDataIsReturned()
    {
        // One 8 MiB block of stored chunks with one flipped byte. A block that fits in an
        // array is cached, so its check is verified before any of it is returned, whatever
        // XzDecompressStream's own streaming threshold is.
        byte[] data = new byte[8 << 20];
        new Random(15).NextBytes(data);
        byte[] xz = StreamingDecoderTests.Xz("-T1 -0", data);
        xz[xz.Length / 2] ^= 0x10;
        using var seekable = new XzSeekableStream(new MemoryStream(xz), new XzDecompressOptions { StreamingThreshold = 1 << 20 });
        seekable.Position = data.Length / 2;
        await Assert.That(() => seekable.Read(new byte[65536], 0, 65536)).Throws<LzmaDataErrorException>();
    }

    [Test]
    public async Task LargeBlock_IsDecodedForward_NotReadWhole()
    {
        // One block of noise: about 8 MiB of LZMA2 data, dictionary 256 KiB.
        byte[] data = new byte[8 << 20];
        new Random(12).NextBytes(data);
        byte[] xz = StreamingDecoderTests.Xz("-T1 -0", data);
        var source = new CountingStream(xz);
        using var seekable = new XzSeekableStream(source, Cache(1 << 20));
        long afterIndex = source.BytesRead;
        byte[] buf = new byte[10];

        long before = GC.GetAllocatedBytesForCurrentThread();
        seekable.Position = 100;
        await Assert.That(seekable.Read(buf, 0, buf.Length)).IsEqualTo(buf.Length);
        await Assert.That(buf.AsSpan().SequenceEqual(data.AsSpan(100, buf.Length))).IsTrue();
        await Assert.That(source.BytesRead - afterIndex).IsLessThan(1L << 20);

        foreach (long pos in new long[] { data.Length - 10, 5000, 4 << 20, 4 << 20 })
        {
            seekable.Position = pos;
            await Assert.That(seekable.Read(buf, 0, buf.Length)).IsEqualTo(buf.Length);
            await Assert.That(buf.AsSpan().SequenceEqual(data.AsSpan((int)pos, buf.Length))).IsTrue().Because($"at {pos}");
        }
        // The seek back to 5000 is past the window, so the block was read again from its start:
        // about 8 + 4 MiB in all.
        await Assert.That(source.BytesRead - afterIndex).IsLessThan(13L << 20);
        await Assert.That(GC.GetAllocatedBytesForCurrentThread() - before).IsLessThan(16L << 20);
    }

    [Test]
    public async Task BlockWhoseCompressedSizeIsOverTheLimit_IsStreamed()
    {
        // Noise is stored, so the block's compressed size is a little over its decoded size.
        // With the limit between the two, the cached path would need a compressed copy
        // larger than the limit (at the real limit, Array.MaxLength, it would fail).
        byte[] data = new byte[8 << 20];
        new Random(17).NextBytes(data);
        byte[] xz = StreamingDecoderTests.Xz("-T1 -0", data);
        await Assert.That(xz.Length - 64L).IsGreaterThan(data.Length);
        var source = new CountingStream(xz);
        using var seekable = new XzSeekableStream(source, Cache(data.Length));
        long afterIndex = source.BytesRead;

        byte[] buf = new byte[10];
        seekable.Position = 100;
        await Assert.That(seekable.Read(buf, 0, buf.Length)).IsEqualTo(buf.Length);
        await Assert.That(buf.AsSpan().SequenceEqual(data.AsSpan(100, buf.Length))).IsTrue();
        await Assert.That(source.BytesRead - afterIndex).IsLessThan(1L << 20); // one chunk, not the block

        seekable.Position = 0;
        using var all = new MemoryStream();
        seekable.CopyTo(all);
        await Assert.That(all.ToArray().AsSpan().SequenceEqual(data)).IsTrue();
    }

    [Test]
    public async Task StepBackWithinTheWindow_DoesNotRestartTheBlock()
    {
        // 64 KiB reads, each followed by a seek back of 48 KiB, through a streamed block: every
        // chunk start is crossed backward, but within the window (dictionary 256 KiB), so the
        // block is read only once.
        byte[] data = StreamingDecoderTests.MixedData(6 << 20, 16);
        byte[] xz = StreamingDecoderTests.Xz("-T1 --lzma2=dict=256KiB", data);
        var source = new CountingStream(xz);
        using var seekable = new XzSeekableStream(source, Cache(64 * 1024));
        long afterIndex = source.BytesRead;
        byte[] buf = new byte[65536];
        for (long pos = 0; pos < data.Length; pos += buf.Length - 48 * 1024)
        {
            seekable.Position = pos;
            int n = seekable.Read(buf, 0, buf.Length);
            await Assert.That(buf.AsSpan(0, n).SequenceEqual(data.AsSpan((int)pos, n))).IsTrue().Because($"at {pos}");
        }
        await Assert.That(source.BytesRead - afterIndex).IsLessThanOrEqualTo(xz.Length).Because($"read {source.BytesRead - afterIndex} of {xz.Length}");
    }

    [Test]
    public async Task CorruptStreamedBlock_FailsEachTime_OtherBlocksStillRead()
    {
        byte[] data = StreamingDecoderTests.MixedData(900 << 10, 13);
        byte[] xz = StreamingDecoderTests.Xz("-T2 --block-size=300KiB", data);
        xz[xz.Length / 2] ^= 0x01; // inside block 1 (of 0..2)
        using var seekable = new XzSeekableStream(new MemoryStream(xz), Cache(64 * 1024));
        byte[] block = new byte[300 << 10];

        for (int attempt = 0; attempt < 2; attempt++)
        {
            seekable.Position = 300 << 10;
            await Assert.That(() => seekable.Read(block, 0, block.Length)).Throws<LzmaException>();
            foreach (int b in new[] { 0, 2 })
            {
                seekable.Position = b * (300 << 10);
                await Assert.That(seekable.Read(block, 0, block.Length)).IsEqualTo(block.Length);
                await Assert.That(block.AsSpan().SequenceEqual(data.AsSpan(b * (300 << 10), block.Length))).IsTrue();
            }
        }
    }

    [Test]
    public async Task StreamedBlockAboveMaxOutputSize_IsRejected()
    {
        byte[] data = StreamingDecoderTests.MixedData(400_000, 14);
        byte[] xz = StreamingDecoderTests.Xz("-T1", data);
        var options = new XzDecompressOptions { MaxCachedBlockSize = 64 * 1024, MaxOutputSize = 300_000 };
        using var seekable = new XzSeekableStream(new MemoryStream(xz), options);
        await Assert.That(() => seekable.ReadByte()).Throws<LzmaMemoryLimitException>();
    }

    /// <summary>Byte <paramref name="pos"/> of the explicit test's data: each 4 KiB page starts with its number.</summary>
    private static byte PageData(long pos) => (pos & 4095) < 8 ? (byte)((pos >> 12) >> (int)(8 * (pos & 7))) : (byte)0;

    // Explicit: pipes 2.2 GB through xz into a temporary file, then seeks around it.
    [Test, Explicit]
    public async Task SingleBlockOver2GiB_SeeksAndReads()
    {
        const long size = 2_200_000_000L;
        string path = Path.GetTempFileName();
        try
        {
            using (var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "xz",
                Arguments = "-1 -T1 -c",
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            })!)
            {
                var feed = Task.Run(async () =>
                {
                    byte[] chunk = new byte[1 << 20];
                    for (long at = 0; at < size; at += chunk.Length)
                    {
                        int n = (int)Math.Min(chunk.Length, size - at);
                        for (int page = 0; page < n; page += 4096)
                            BinaryPrimitives.WriteInt64LittleEndian(chunk.AsSpan(page), (at + page) >> 12);
                        await proc.StandardInput.BaseStream.WriteAsync(chunk.AsMemory(0, n));
                    }
                    proc.StandardInput.Close();
                });
                using (var file = File.Create(path))
                    await proc.StandardOutput.BaseStream.CopyToAsync(file);
                await feed;
                proc.WaitForExit();
            }

            // Default options: the block is too large to cache, so it is streamed.
            using var seekable = new XzSeekableStream(File.OpenRead(path));
            await Assert.That(seekable.BlockCount).IsEqualTo(1);
            await Assert.That(seekable.Length).IsEqualTo(size);
            byte[] buf = new byte[9000];
            long[] positions =
            [
                0, (1L << 31) - 3000, (1L << 31) + 4093, (1L << 31) + 1000, // the last one: back, within the window
                size - 9000, 1000, (1L << 31) + 1, size,
            ];
            foreach (long pos in positions)
            {
                seekable.Position = pos;
                int n = seekable.Read(buf, 0, buf.Length);
                await Assert.That(n).IsEqualTo((int)Math.Min(buf.Length, size - pos));
                for (int i = 0; i < n; i++)
                {
                    if (buf[i] != PageData(pos + i))
                        throw new InvalidOperationException($"Wrong byte at {pos + i}.");
                }
            }
        }
        finally
        {
            File.Delete(path);
        }
    }
}
