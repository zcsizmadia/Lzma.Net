// SPDX-License-Identifier: 0BSD

using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace LzmaNet.Tests;

/// <summary>
/// <see cref="XzDecompressOptions.BufferPool"/>: a stream returns every array it rents to
/// that pool exactly once, at the end of the data, when a read fails, or on Dispose, at any
/// thread count. A counting pool records each array it has out and catches returns of
/// arrays it does not have out (double or foreign returns).
/// </summary>
public class BufferPoolOptionTests
{
    // Four blocks of 1.5 MiB.
    private static readonly Lazy<(byte[] Data, byte[] Xz)> Sample = new(() =>
    {
        var rng = new Random(42);
        byte[] data = new byte[6 << 20];
        for (int i = 0; i < data.Length; i++)
            data[i] = (byte)('a' + rng.Next(8));
        var options = new XzCompressOptions { Preset = 0, Threads = 4, BlockSize = 3 << 19 };
        return (data, XzCompressor.Compress(data, options));
    });

    private sealed class CountingPool : ArrayPool<byte>
    {
        private readonly ArrayPool<byte> _inner = Create(64 << 20, 16);
        private readonly HashSet<byte[]> _out = new();
        private int _rented, _badReturns, _calls;

        public int Rented { get { lock (_out) return _rented; } }
        public int Outstanding { get { lock (_out) return _out.Count; } }
        public int BadReturns { get { lock (_out) return _badReturns; } }

        /// <summary>When positive, the Rent call with this number (from 1) throws.</summary>
        public int FailRent { get; init; }

        public override byte[] Rent(int minimumLength)
        {
            lock (_out)
            {
                if (++_calls == FailRent)
                    throw new InvalidOperationException("pool exhausted");
            }
            byte[] array = _inner.Rent(minimumLength);
            lock (_out)
            {
                _rented++;
                if (!_out.Add(array))
                    _badReturns++; // handed out twice: an earlier double return
            }
            return array;
        }

        public override void Return(byte[] array, bool clearArray = false)
        {
            lock (_out)
            {
                if (!_out.Remove(array))
                {
                    _badReturns++;
                    return;
                }
            }
            _inner.Return(array, clearArray);
        }
    }

    private sealed class ThrowOnSecondReport : IProgress<long>
    {
        private int _calls;
        public void Report(long value)
        {
            if (++_calls == 2)
                throw new InvalidOperationException("progress sink failed");
        }
    }

    private static XzDecompressStream Open(Stream source, CountingPool pool, int threads,
        long maxOutput = long.MaxValue, IProgress<long>? progress = null)
        => new(source, new XzDecompressOptions
        {
            Threads = threads, BufferPool = pool, MaxOutputSize = maxOutput, Progress = progress,
        });

    private static async Task AssertAllReturned(CountingPool pool, string because)
    {
        await Assert.That(pool.Outstanding).IsEqualTo(0).Because(because);
        await Assert.That(pool.BadReturns).IsEqualTo(0).Because(because);
    }

    [Test]
    public async Task Default_IsTheSharedPool()
    {
        await Assert.That(new XzDecompressOptions().BufferPool).IsSameReferenceAs(ArrayPool<byte>.Shared);
    }

    [Test]
    public async Task NullPool_IsRejected()
    {
        var options = new XzDecompressOptions { BufferPool = null! };
        await Assert.That(() => new XzDecompressStream(new MemoryStream(Sample.Value.Xz), options))
            .Throws<ArgumentNullException>();
    }

    [Test]
    [Arguments(1, false)]
    [Arguments(1, true)]
    [Arguments(4, false)]
    [Arguments(4, true)]
    public async Task FullRead_ReturnsEveryArrayAtTheEnd(int threads, bool async)
    {
        var (data, xz) = Sample.Value;
        // A source other than a MemoryStream makes the single-threaded reader copy each
        // block's compressed data into a rented buffer first.
        foreach (bool memorySource in new[] { true, false })
        {
            var pool = new CountingPool();
            Stream source = memorySource ? new MemoryStream(xz) : new BufferedStream(new MemoryStream(xz));
            var dec = Open(source, pool, threads);
            byte[] got = await ReadAll(dec, async);
            await Assert.That(got.AsSpan().SequenceEqual(data)).IsTrue();
            await Assert.That(pool.Rented).IsGreaterThan(0);
            await AssertAllReturned(pool, $"at EOF, memorySource={memorySource}");
            dec.Dispose();
            await AssertAllReturned(pool, "after Dispose");
        }
    }

    [Test]
    [Arguments(1, false)]
    [Arguments(1, true)]
    [Arguments(4, false)]
    [Arguments(4, true)]
    public async Task DisposeMidStream_ReturnsTheBlockBeingReadAndThoseInFlight(int threads, bool async)
    {
        var pool = new CountingPool();
        var dec = Open(new MemoryStream(Sample.Value.Xz), pool, threads);
        byte[] one = new byte[1];
        int n = async ? await dec.ReadAsync(one) : dec.Read(one);
        await Assert.That(n).IsEqualTo(1);
        await Assert.That(pool.Outstanding).IsGreaterThan(0);
        dec.Dispose();
        await AssertAllReturned(pool, "after Dispose");
    }

    [Test]
    [Arguments(1, false)]
    [Arguments(1, true)]
    [Arguments(4, false)]
    [Arguments(4, true)]
    public async Task CorruptBlock_ReturnsEveryArrayOnceTheFailureIsLatched(int threads, bool async)
    {
        byte[] xz = (byte[])Sample.Value.Xz.Clone();
        xz[xz.Length / 2] ^= 0x40;
        var pool = new CountingPool();
        var dec = Open(new MemoryStream(xz), pool, threads);
        await Assert.That(async () => { await ReadAll(dec, async); }).Throws<LzmaException>();
        await AssertAllReturned(pool, "after the failed read");
        await Assert.That(() => dec.Read(new byte[1], 0, 1)).Throws<LzmaException>(); // still latched
        dec.Dispose();
        await AssertAllReturned(pool, "after Dispose");
    }

    [Test]
    [Arguments(1, false)]
    [Arguments(1, true)]
    [Arguments(4, false)]
    [Arguments(4, true)]
    public async Task OutputLimit_ReturnsEveryArray(int threads, bool async)
    {
        var pool = new CountingPool();
        var dec = Open(new MemoryStream(Sample.Value.Xz), pool, threads, maxOutput: 2 << 20);
        await Assert.That(async () => { await ReadAll(dec, async); }).Throws<LzmaMemoryLimitException>();
        await AssertAllReturned(pool, "after the failed read");
        dec.Dispose();
        await AssertAllReturned(pool, "after Dispose");
    }

    [Test]
    [Arguments(1, false)]
    [Arguments(1, true)]
    [Arguments(4, false)]
    [Arguments(4, true)]
    public async Task ThrowingProgress_ReturnsTheBlockItWasAboutToHandOut(int threads, bool async)
    {
        var pool = new CountingPool();
        var dec = Open(new MemoryStream(Sample.Value.Xz), pool, threads, progress: new ThrowOnSecondReport());
        await Assert.That(async () => { await ReadAll(dec, async); }).Throws<InvalidOperationException>();
        await AssertAllReturned(pool, "after the failed read");
        dec.Dispose();
        await AssertAllReturned(pool, "after Dispose");
    }

    [Test]
    [Arguments(1)]
    [Arguments(4)]
    public async Task CancelledRead_ReturnsEveryArray(int threads)
    {
        byte[] xz = Sample.Value.Xz;
        using var cts = new CancellationTokenSource();
        var pool = new CountingPool();
        var dec = Open(new CancelAfter(xz, xz.Length / 2, cts), pool, threads);
        byte[] buffer = new byte[64 * 1024];
        await Assert.That(async () =>
        {
            while (await dec.ReadAsync(buffer, cts.Token) > 0) { }
        }).Throws<OperationCanceledException>();
        await Assert.That(pool.BadReturns).IsEqualTo(0);
        // A read cancelled at its start leaves the stream usable, buffers included. The
        // cancelled read-ahead (threads > 1) surfaces in order on a later read and latches.
        await Assert.That(async () => { await ReadAll(dec, async: true); }).Throws<OperationCanceledException>();
        await AssertAllReturned(pool, "once the failure is latched");
        dec.Dispose();
        await AssertAllReturned(pool, "after Dispose");
    }

    [Test]
    [RequiresXz]
    [Arguments(1)]
    [Arguments(4)]
    public async Task UnsizedBlocks_ReturnEveryArray(int threads)
    {
        // Single-threaded xz writes blocks without size fields.
        byte[] data = Sample.Value.Data;
        byte[] xz = RunXz("-0 -T1 --block-size=1536KiB", data);
        var pool = new CountingPool();
        var dec = Open(new MemoryStream(xz), pool, threads);
        byte[] got = await ReadAll(dec, async: false);
        await Assert.That(got.AsSpan().SequenceEqual(data)).IsTrue();
        await AssertAllReturned(pool, "at EOF");
        dec.Dispose();
    }

    [Test]
    public async Task Seekable_KeepsOnlyTheCachedBlock_AndReturnsItOnDispose()
    {
        var (data, xz) = Sample.Value;
        var pool = new CountingPool();
        var seekable = new XzSeekableStream(new MemoryStream(xz), new XzDecompressOptions { BufferPool = pool });
        byte[] buffer = new byte[1000];
        foreach (int position in new[] { 5 << 20, 0, 3 << 20, (3 << 19) - 500 })
        {
            seekable.Position = position;
            seekable.ReadExactly(buffer);
            await Assert.That(buffer.AsSpan().SequenceEqual(data.AsSpan(position, buffer.Length))).IsTrue();
        }
        await Assert.That(pool.Outstanding).IsEqualTo(1);
        seekable.Dispose();
        await AssertAllReturned(pool, "after Dispose");
    }

    [Test]
    [Arguments(1)]
    [Arguments(4)]
    public async Task StreamedFilteredBlocks_LeaveOnlyTheBufferedOnesToThePool(int threads)
    {
        // Blocks of 2, 2 and 1 MiB with a BCJ filter: above 1.5 MiB they stream through a
        // window that is not pooled, the last one is buffered and must still go back.
        byte[] data = Sample.Value.Data.AsSpan(0, 5 << 20).ToArray();
        byte[] xz = XzCompressor.Compress(data,
            new XzCompressOptions { Preset = 0, Threads = 4, BlockSize = 2 << 20, Filter = XzFilterType.X86 });

        var pool = new CountingPool();
        var dec = new XzDecompressStream(new MemoryStream(xz), new XzDecompressOptions
        {
            Threads = threads, BufferPool = pool, StreamingThreshold = 3 << 19,
        });
        byte[] got = await ReadAll(dec, async: threads > 1);
        await Assert.That(got.AsSpan().SequenceEqual(data)).IsTrue();
        await Assert.That(pool.Rented).IsGreaterThan(0);
        await AssertAllReturned(pool, "at EOF");
        dec.Dispose();

        pool = new CountingPool();
        var seekable = new XzSeekableStream(new MemoryStream(xz), new XzDecompressOptions
        {
            BufferPool = pool, MaxCachedBlockSize = 3 << 19,
        });
        using (var output = new MemoryStream())
        {
            seekable.CopyTo(output);
            seekable.Position = 1000; // back into a streamed block
            seekable.ReadExactly(new byte[1000]);
            await Assert.That(output.ToArray().AsSpan().SequenceEqual(data)).IsTrue();
        }
        await Assert.That(pool.Outstanding).IsLessThanOrEqualTo(1); // at most the cached block
        seekable.Dispose();
        await AssertAllReturned(pool, "after Dispose");
    }

    [Test]
    public async Task Seekable_CorruptBlock_ReturnsEveryArray()
    {
        byte[] xz = (byte[])Sample.Value.Xz.Clone();
        xz[xz.Length / 2] ^= 0x40;
        var pool = new CountingPool();
        var seekable = new XzSeekableStream(new MemoryStream(xz), new XzDecompressOptions { BufferPool = pool });
        seekable.ReadExactly(new byte[1000]); // block 0 is intact and is cached
        await Assert.That(() => seekable.CopyTo(Stream.Null)).Throws<LzmaException>();
        seekable.Dispose();
        await AssertAllReturned(pool, "after Dispose");
    }

    [Test]
    public async Task LzmaAlone_ReturnsTheOutputAtTheEndAndOnFailure()
    {
        byte[] data = Sample.Value.Data.AsSpan(0, 3 << 20).ToArray();
        using var storage = new MemoryStream();
        using (var lzma = new LzmaAloneCompressStream(storage, preset: 0, leaveOpen: true))
            lzma.Write(data, 0, data.Length);
        byte[] compressed = storage.ToArray();

        var pool = new CountingPool();
        var dec = new LzmaAloneDecompressStream(new MemoryStream(compressed), new XzDecompressOptions { BufferPool = pool });
        using var output = new MemoryStream();
        dec.CopyTo(output);
        await Assert.That(output.ToArray().AsSpan().SequenceEqual(data)).IsTrue();
        await Assert.That(pool.Rented).IsGreaterThan(0);
        await AssertAllReturned(pool, "at EOF");
        dec.Dispose();

        var truncated = new LzmaAloneDecompressStream(new MemoryStream(compressed, 0, compressed.Length / 2),
            new XzDecompressOptions { BufferPool = pool });
        await Assert.That(() => truncated.CopyTo(Stream.Null)).Throws<LzmaException>();
        await AssertAllReturned(pool, "after the failed read");
        truncated.Dispose();
    }

    [Test]
    [RequiresXz]
    public async Task LzmaAlone_PoolFailingToGrowTheOutput_GetsTheOldBufferBack()
    {
        // xz writes .lzma with an unknown size, so the output grows from 1 MiB in steps.
        byte[] lzma = RunXz("--format=lzma -0", Sample.Value.Data.AsSpan(0, 3 << 20).ToArray());
        var pool = new CountingPool { FailRent = 2 };
        var dec = new LzmaAloneDecompressStream(new MemoryStream(lzma), new XzDecompressOptions { BufferPool = pool });
        await Assert.That(() => dec.CopyTo(Stream.Null)).Throws<InvalidOperationException>();
        await Assert.That(pool.Rented).IsEqualTo(1);
        await AssertAllReturned(pool, "after the failed Rent");
        dec.Dispose();
    }

    [Test]
    [Arguments(1, false)]
    [Arguments(1, true)]
    [Arguments(4, false)]
    [Arguments(4, true)]
    public async Task PoolFailingToRent_ReturnsEveryArray(int threads, bool async)
    {
        // A BufferedStream source makes the single-threaded reader grow a rented copy of
        // each block's compressed data, so a later Rent fails while one is out.
        foreach (int failAt in new[] { 1, 2, 4 }) // every mode rents at least 4 times
        {
            var pool = new CountingPool { FailRent = failAt };
            var dec = Open(new BufferedStream(new MemoryStream(Sample.Value.Xz)), pool, threads);
            await Assert.That(async () => { await ReadAll(dec, async); }).Throws<InvalidOperationException>();
            await AssertAllReturned(pool, $"after the failed Rent {failAt}");
            dec.Dispose();
        }
    }

    [Test]
    public async Task FailingReadAsync_WithDecodesInFlight_ReturnsEveryArray()
    {
        // A bad first block: the other three are still in flight when its error surfaces,
        // and the async read hands them back by awaiting them.
        byte[] xz = (byte[])Sample.Value.Xz.Clone();
        xz[xz.Length / 8] ^= 0x40;
        var pool = new CountingPool();
        var dec = Open(new MemoryStream(xz), pool, threads: 4);
        byte[] buffer = new byte[1000];
        await Assert.That(async () => { while (await dec.ReadAsync(buffer) > 0) { } }).Throws<LzmaException>();
        await Assert.That(pool.Rented).IsGreaterThan(1);
        await AssertAllReturned(pool, "after the failed ReadAsync");
        await Assert.That(async () => await dec.ReadAsync(buffer)).Throws<LzmaException>(); // latched
        dec.Dispose();
    }

    [Test]
    public async Task OwnPool_KeepsNothingOnceDropped()
    {
        List<WeakReference> rented = DecodeWithOwnPool(Sample.Value.Xz);
        await Assert.That(rented.Count).IsGreaterThan(0);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        await Assert.That(rented.Count(r => r.IsAlive)).IsEqualTo(0);
    }

    /// <summary>Decodes with a pool of its own, as API.md suggests, and drops it.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<WeakReference> DecodeWithOwnPool(byte[] xz)
    {
        var pool = new TrackingPool(ArrayPool<byte>.Create(maxArrayLength: 64 << 20, maxArraysPerBucket: 5));
        using (var dec = new XzDecompressStream(new MemoryStream(xz),
                   new XzDecompressOptions { Threads = 4, BufferPool = pool }))
            dec.CopyTo(Stream.Null);
        return pool.Rented;
    }

    /// <summary>Remembers, weakly, every array it hands out.</summary>
    private sealed class TrackingPool(ArrayPool<byte> inner) : ArrayPool<byte>
    {
        public readonly List<WeakReference> Rented = new();

        public override byte[] Rent(int minimumLength)
        {
            byte[] array = inner.Rent(minimumLength);
            lock (Rented)
                Rented.Add(new WeakReference(array));
            return array;
        }

        public override void Return(byte[] array, bool clearArray = false) => inner.Return(array, clearArray);
    }

    private static async Task<byte[]> ReadAll(Stream dec, bool async)
    {
        using var output = new MemoryStream();
        byte[] buffer = new byte[100_000];
        int n;
        while ((n = async ? await dec.ReadAsync(buffer) : dec.Read(buffer)) > 0)
            output.Write(buffer, 0, n);
        return output.ToArray();
    }

    private static byte[] RunXz(string arguments, byte[] input)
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
        var feed = Task.Run(() => { proc.StandardInput.BaseStream.Write(input); proc.StandardInput.Close(); });
        using var output = new MemoryStream();
        proc.StandardOutput.BaseStream.CopyTo(output);
        feed.Wait();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"xz {arguments} failed");
        return output.ToArray();
    }

    /// <summary>Cancels <paramref name="cts"/> once <paramref name="after"/> bytes were read.</summary>
    private sealed class CancelAfter(byte[] data, int after, CancellationTokenSource cts) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position >= after)
                cts.Cancel();
            return base.ReadAsync(buffer, cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (Position >= after)
                cts.Cancel();
            return base.ReadAsync(buffer, offset, count, cancellationToken);
        }
    }
}
