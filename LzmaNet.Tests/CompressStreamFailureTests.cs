// SPDX-License-Identifier: 0BSD

namespace LzmaNet.Tests;

/// <summary>
/// What <see cref="XzCompressStream"/> leaves behind when a write fails or is
/// cancelled: never a valid .xz that silently lacks data the caller handed over.
/// </summary>
public class CompressStreamFailureTests
{
    private static byte[] Compressible(int length, int seed)
    {
        var rng = new Random(seed);
        byte[] data = new byte[length];
        for (int i = 0; i < length; i++)
            data[i] = (byte)('a' + rng.Next(8));
        return data;
    }

    private static byte[] DecodeAll(byte[] xz)
    {
        using var dec = new XzDecompressStream(new MemoryStream(xz));
        using var output = new MemoryStream();
        dec.CopyTo(output);
        return output.ToArray();
    }

    /// <summary>
    /// The output must either fail to decode or decode to an exact prefix of the
    /// input — never to data with a gap.
    /// </summary>
    private static async Task AssertTruncatedOrExactPrefix(byte[] produced, byte[] input)
    {
        byte[] decoded;
        try
        {
            decoded = DecodeAll(produced);
        }
        catch (LzmaException)
        {
            return;
        }
        await Assert.That(input.AsSpan().StartsWith(decoded)).IsTrue();
    }

    /// <summary>A sink whose Nth write call throws once (a transient I/O error).</summary>
    private sealed class FailOnceStream(int failingWrite) : MemoryStream
    {
        private int _writes;

        private void Count()
        {
            if (++_writes == failingWrite)
                throw new IOException("transient write failure");
        }

        public override void Write(byte[] buffer, int offset, int count) { Count(); base.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { Count(); base.Write(buffer.ToArray(), 0, buffer.Length); }
        public override void WriteByte(byte value) { Count(); base.WriteByte(value); }
    }

    /// <summary>
    /// A sink that fails every write after the first <paramref name="okWrites"/>, and optionally
    /// fails its own Dispose too (as a FileStream does when it cannot flush its buffer).
    /// </summary>
    private sealed class BrokenAfterStream(int okWrites, bool throwOnDispose = false) : MemoryStream
    {
        private int _writes;
        public bool Disposed { get; private set; }

        private void Count()
        {
            if (++_writes > okWrites)
                throw new IOException("device gone");
        }

        public override void Write(byte[] buffer, int offset, int count) { Count(); base.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { Count(); base.Write(buffer.ToArray(), 0, buffer.Length); }
        public override void WriteByte(byte value) { Count(); base.WriteByte(value); }
        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
            if (throwOnDispose)
                throw new InvalidOperationException("flush on close failed");
        }
    }

    /// <summary>Cancels <paramref name="cts"/> during its Nth asynchronous write, then honours it.</summary>
    private sealed class CancelOnWriteStream(CancellationTokenSource cts, int cancellingWrite) : MemoryStream
    {
        private int _writes;

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (++_writes == cancellingWrite)
                cts.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer.Span);
            return default;
        }

        // The netstandard2.0 asset writes through this overload.
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    [Test]
    public async Task MultiThreaded_TransientWriteFailure_DisposeDoesNotSealAStreamWithAGap()
    {
        const int block = 64 * 1024;
        byte[] data = Compressible(4 * block, 1);
        var opts = new XzCompressOptions { Preset = 0, Threads = 2, BlockSize = block };

        // Write #1 is the stream header; write #2 is the first encoded block.
        var sink = new FailOnceStream(failingWrite: 2);
        var xz = new XzCompressStream(sink, opts, leaveOpen: true);
        await Assert.That(() => xz.Write(data)).Throws<IOException>();
        xz.Dispose(); // what a `using` block does after the exception

        // Used to decode cleanly to blocks 2-4: the first 64 KiB silently missing.
        await AssertTruncatedOrExactPrefix(sink.ToArray(), data);
        await Assert.That(() => xz.Write(data)).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task MultiThreaded_CancelledWhileWritingABlock_DisposeDoesNotSealAStreamWithAGap()
    {
        const int block = 64 * 1024;
        byte[] data = Compressible(4 * block, 2);
        var opts = new XzCompressOptions { Preset = 0, Threads = 2, BlockSize = block };
        using var cts = new CancellationTokenSource();
        // The user cancels while the first block is being written out.
        var sink = new CancelOnWriteStream(cts, cancellingWrite: 2);

        var xz = new XzCompressStream(sink, opts, leaveOpen: true);
        await xz.WriteAsync(data.AsMemory(0, 2 * block), cts.Token);  // blocks 1 and 2 in flight
        await Assert.That(async () => await xz.WriteAsync(data.AsMemory(2 * block, block), cts.Token))
            .Throws<OperationCanceledException>();
        await xz.DisposeAsync(); // `await using` after cancellation

        // Used to decode cleanly to blocks 2 and 3: the first 64 KiB silently missing.
        await AssertTruncatedOrExactPrefix(sink.ToArray(), data);
    }

    [Test]
    [Arguments(1)]
    [Arguments(4)]
    public async Task WriteAfterAFailedWrite_RethrowsTheFailure(int threads)
    {
        var sink = new FailOnceStream(failingWrite: 1); // the stream header
        var xz = new XzCompressStream(sink, new XzCompressOptions { Preset = 0, Threads = threads }, leaveOpen: true);
        await Assert.That(() => xz.Write(new byte[10])).Throws<IOException>();
        // The original error again, so a wrapper that writes on Dispose (StreamWriter) surfaces it.
        await Assert.That(() => xz.Write(new byte[10])).Throws<IOException>().WithMessage("transient write failure");
        xz.Dispose();
        await Assert.That(sink.Length).IsEqualTo(0); // nothing sealed
    }

    [Test]
    public async Task Dispose_WhenFinalizationFails_StillDisposesTheBaseStream()
    {
        var sink = new BrokenAfterStream(okWrites: 1); // header written, then the device is gone
        var xz = new XzCompressStream(sink, new XzCompressOptions { Preset = 0 }, leaveOpen: false);
        xz.Write(new byte[1000]); // buffered: below one block

        await Assert.That(() => xz.Dispose()).Throws<IOException>();
        // Otherwise a FileStream's handle stays open and the caller cannot delete the partial file.
        await Assert.That(sink.Disposed).IsTrue();
        xz.Dispose(); // a second Dispose is a no-op
    }

    [Test]
    public async Task DisposeAsync_WhenFinalizationFails_StillDisposesTheBaseStream()
    {
        var sink = new BrokenAfterStream(okWrites: 1);
        var xz = new XzCompressStream(sink, new XzCompressOptions { Preset = 0 }, leaveOpen: false);
        await xz.WriteAsync(new byte[1000]);

        await Assert.That(async () => await xz.DisposeAsync()).Throws<IOException>();
        await Assert.That(sink.Disposed).IsTrue();
    }

    [Test]
    public async Task Dispose_WhenFinalizationAndBaseDisposeBothFail_ReportsTheFinalizationError()
    {
        var sink = new BrokenAfterStream(okWrites: 1, throwOnDispose: true);
        var xz = new XzCompressStream(sink, new XzCompressOptions { Preset = 0 }, leaveOpen: false);
        xz.Write(new byte[1000]);

        // The base stream's own failure must not hide the cause.
        await Assert.That(() => xz.Dispose()).Throws<IOException>().WithMessage("device gone");
        await Assert.That(sink.Disposed).IsTrue();
    }

    [Test]
    public async Task DisposeAsync_WhenFinalizationAndBaseDisposeBothFail_ReportsTheFinalizationError()
    {
        var sink = new BrokenAfterStream(okWrites: 1, throwOnDispose: true);
        var xz = new XzCompressStream(sink, new XzCompressOptions { Preset = 0 }, leaveOpen: false);
        await xz.WriteAsync(new byte[1000]);

        await Assert.That(async () => await xz.DisposeAsync()).Throws<IOException>().WithMessage("device gone");
        await Assert.That(sink.Disposed).IsTrue();
    }

    [Test]
    public async Task Dispose_WhenOnlyBaseDisposeFails_SurfacesThatError()
    {
        var sink = new BrokenAfterStream(okWrites: int.MaxValue, throwOnDispose: true);
        var xz = new XzCompressStream(sink, new XzCompressOptions { Preset = 0 }, leaveOpen: false);
        xz.Write(new byte[1000]);

        // Nothing else failed, so the base stream's error is the one to report.
        await Assert.That(() => xz.Dispose()).Throws<InvalidOperationException>();
    }

    [Test]
    [Arguments(1)]
    [Arguments(4)]
    public async Task CancellationRequestedBeforeAnyWork_DoesNotSpoilTheOutput(int threads)
    {
        // A token already cancelled when the call starts loses nothing, so the
        // stream must still finish into a valid .xz.
        byte[] data = Compressible(100_000, 9);
        var sink = new MemoryStream();
        var xz = new XzCompressStream(sink, new XzCompressOptions { Preset = 1, Threads = threads }, leaveOpen: true);
        await xz.WriteAsync(data);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.That(async () => await xz.WriteAsync(data, cancelled.Token)).Throws<OperationCanceledException>();
        await xz.DisposeAsync();
        await Assert.That(DecodeAll(sink.ToArray()).AsSpan().SequenceEqual(data)).IsTrue();
    }

    [Test]
    [Arguments(1)]
    [Arguments(4)]
    public async Task FlushAfterAFailedWrite_RethrowsTheFailure(int threads)
    {
        var sink = new FailOnceStream(failingWrite: 1); // the stream header
        var xz = new XzCompressStream(sink, new XzCompressOptions { Preset = 0, Threads = threads }, leaveOpen: true);
        await Assert.That(() => xz.Write(new byte[10])).Throws<IOException>();

        // The output will be left unterminated, so a flush must not report success.
        await Assert.That(() => xz.Flush()).Throws<IOException>().WithMessage("transient write failure");
        await Assert.That(async () => await xz.FlushAsync()).Throws<IOException>().WithMessage("transient write failure");
        xz.Dispose();
    }

    [Test]
    public async Task DisposeAsync_AfterAFailedWrite_DoesNotBlockOnEncodesInFlight()
    {
        const int block = 64 * 1024;
        byte[] data = new byte[5 * block];
        new Random(9).NextBytes(data);
        var sink = new FailOnceStream(failingWrite: 2); // writing block 1 fails
        // Block 1 encodes at once; blocks 2-4 are held until DisposeAsync has returned, so
        // they are still in flight then however busy the machine. (Timed by their size, they
        // could finish first on a loaded runner, and DisposeAsync then rightly completed at once.)
        var encodes = new HoldAllButFirstScheduler();
        var xz = new XzCompressStream(sink,
            new XzCompressOptions { Preset = 6, Threads = 4, BlockSize = block }, leaveOpen: true)
        {
            EncodeScheduler = encodes,
        };

        // Enqueuing block 5 writes block 1, which fails while blocks 2-4 are held.
        // A sync Write, and no await before DisposeAsync: the failure must not wait
        // for a thread-pool continuation queued behind those encodes on a busy runner.
        Exception? writeError = null;
        try
        {
            xz.Write(data);
        }
        catch (IOException e)
        {
            writeError = e;
        }

        // A DisposeAsync that blocks on blocks 2-4 would wait for the release below; the
        // timer releases them anyway, so such a regression fails instead of hanging.
        using var timeout = new Timer(_ => encodes.Release(), null, 10_000, Timeout.Infinite);
        ValueTask dispose = xz.DisposeAsync();
        // Used to wait for blocks 2-4 synchronously, blocking the calling thread.
        bool completedSynchronously = dispose.IsCompleted;
        encodes.Release();
        await dispose;
        await Assert.That(writeError).IsNotNull();
        await Assert.That(completedSynchronously).IsFalse();
    }

    /// <summary>Runs the first task at once, and the others only after <see cref="Release"/>.</summary>
    private sealed class HoldAllButFirstScheduler : TaskScheduler
    {
        private readonly List<Task> _held = new();
        private bool _first = true;
        private bool _released;

        protected override void QueueTask(Task task)
        {
            lock (_held)
            {
                if (!_first && !_released)
                {
                    _held.Add(task);
                    return;
                }
                _first = false;
            }
            ThreadPool.QueueUserWorkItem(_ => TryExecuteTask(task));
        }

        public void Release()
        {
            Task[] held;
            lock (_held)
            {
                _released = true;
                held = _held.ToArray();
                _held.Clear();
            }
            foreach (var task in held)
                ThreadPool.QueueUserWorkItem(_ => TryExecuteTask(task));
        }

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;

        protected override IEnumerable<Task> GetScheduledTasks()
        {
            lock (_held)
                return _held.ToArray();
        }
    }
}
