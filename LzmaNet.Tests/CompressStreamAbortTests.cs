// SPDX-License-Identifier: 0BSD

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace LzmaNet.Tests;

/// <summary>
/// <see cref="XzCompressStream.Abort"/> and <see cref="LzmaAloneCompressStream.Abort"/>: when the
/// caller's own loop fails, disposing must not seal what was written so far into a valid file.
/// </summary>
public class CompressStreamAbortTests
{
    internal const int Block = 64 * 1024;

    private static byte[] Compressible(int length, int seed)
    {
        var rng = new Random(seed);
        byte[] data = new byte[length];
        for (int i = 0; i < length; i++)
            data[i] = (byte)('a' + rng.Next(8));
        return data;
    }

    /// <summary>Records whether it was disposed; <see cref="MemoryStream.ToArray"/> still works after.</summary>
    private sealed class Sink : MemoryStream
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Writes <paramref name="length"/> bytes in 1000-byte pieces (a caller's copy loop),
    /// aborts as that loop's catch block would, then disposes as <c>using</c> or
    /// <c>await using</c> does.
    /// </summary>
    internal static async Task<(byte[] Output, bool BaseDisposed)> WriteAbortDispose(
        int threads, int length, bool async, bool leaveOpen = false)
    {
        byte[] data = Compressible(length, length + threads);
        var sink = new Sink();
        var xz = new XzCompressStream(sink,
            new XzCompressOptions { Preset = 0, Threads = threads, BlockSize = Block }, leaveOpen);
        for (int pos = 0; pos < length; pos += 1000)
        {
            int n = Math.Min(1000, length - pos);
            if (async)
                await xz.WriteAsync(data.AsMemory(pos, n));
            else
                xz.Write(data, pos, n);
        }

        xz.Abort();
        if (async)
            await xz.DisposeAsync();
        else
            xz.Dispose();
        return (sink.ToArray(), sink.Disposed);
    }

    private static byte[] Decode(byte[] xz)
    {
        using var dec = new XzDecompressStream(new MemoryStream(xz));
        using var output = new MemoryStream();
        dec.CopyTo(output);
        return output.ToArray();
    }

    [Test]
    [Arguments(1, 6 * Block, false)]          // on a block boundary: six whole blocks written
    [Arguments(1, 6 * Block + Block / 2, false)] // mid-block: half a block still buffered
    [Arguments(1, 6 * Block, true)]
    [Arguments(1, 6 * Block + Block / 2, true)]
    [Arguments(4, 6 * Block, false)]          // two blocks written, four still encoding
    [Arguments(4, 6 * Block + Block / 2, false)]
    [Arguments(4, 6 * Block, true)]
    [Arguments(4, 6 * Block + Block / 2, true)]
    public async Task Abort_ThenDispose_LeavesOutputThatReadersReject(int threads, int length, bool async)
    {
        var (output, baseDisposed) = await WriteAbortDispose(threads, length, async);

        // Without Abort, Dispose writes the rest, the index and the footer: a valid .xz.
        await Assert.That(output.Length).IsGreaterThanOrEqualTo(12);
        await Assert.That(() => Decode(output)).Throws<LzmaException>();
        await Assert.That(baseDisposed).IsTrue();
    }

    [Test]
    [Arguments(1, false)]
    [Arguments(4, true)]
    public async Task Abort_WithLeaveOpen_LeavesTheBaseStreamOpen(int threads, bool async)
    {
        var (output, baseDisposed) = await WriteAbortDispose(threads, 6 * Block + 1, async, leaveOpen: true);

        await Assert.That(baseDisposed).IsFalse();
        await Assert.That(() => Decode(output)).Throws<LzmaException>();
    }

    [Test]
    [Arguments(1)]
    [Arguments(4)]
    public async Task WritesAndFlushesAfterAbort_AreIgnored(int threads)
    {
        var sink = new Sink();
        var xz = new XzCompressStream(sink,
            new XzCompressOptions { Preset = 0, Threads = threads, BlockSize = Block }, leaveOpen: true);
        xz.Write(Compressible(2 * Block + 100, 7));
        xz.Abort();
        xz.Abort(); // idempotent
        long written = sink.Length;

        // Discarded, not thrown: a wrapper flushing from its own Dispose must not replace the
        // caller's exception.
        xz.Write(new byte[3 * Block]);
        await xz.WriteAsync(new byte[3 * Block]);
        xz.Flush();
        await xz.FlushAsync();
        xz.Dispose();
        await Assert.That(sink.Length).IsEqualTo(written);
        await Assert.That(() => Decode(sink.ToArray())).Throws<LzmaException>();
        await Assert.That(() => xz.Write(new byte[10])).Throws<ObjectDisposedException>();
    }

    /// <summary>
    /// A caller's copy loop through a wrapper that writes or flushes into the compressor from
    /// its own Dispose: it fails (here, cancels), aborts in its catch block, and the
    /// <c>using</c> or <c>await using</c> blocks dispose the wrapper, then the compressor.
    /// </summary>
    internal static async Task CopyThroughWrapperThenCancel(Stream sink, int threads, bool streamWriter, bool async)
    {
        byte[] data = Compressible(6 * Block + Block / 2, 8);
        var options = new XzCompressOptions { Preset = 0, Threads = threads, BlockSize = Block };
        if (async)
        {
            await using var xz = new XzCompressStream(sink, options);
            await using var wrapper = new Wrapper(xz, streamWriter);
            try
            {
                for (int pos = 0; pos < data.Length; pos += 1000)
                    await wrapper.WriteAsync(data, pos, Math.Min(1000, data.Length - pos));
                throw new OperationCanceledException("the caller cancelled");
            }
            catch
            {
                xz.Abort();
                throw;
            }
        }
        else
        {
            using var xz = new XzCompressStream(sink, options);
            using var wrapper = new Wrapper(xz, streamWriter);
            try
            {
                for (int pos = 0; pos < data.Length; pos += 1000)
                    wrapper.Write(data, pos, Math.Min(1000, data.Length - pos));
                throw new OperationCanceledException("the caller cancelled");
            }
            catch
            {
                xz.Abort();
                throw;
            }
        }
    }

    /// <summary>A StreamWriter or a 4 KiB BufferedStream that owns the stream under it.</summary>
    private sealed class Wrapper(Stream inner, bool streamWriter) : IDisposable, IAsyncDisposable
    {
        private readonly StreamWriter? _writer = streamWriter ? new StreamWriter(inner) : null;
        private readonly BufferedStream? _buffered = streamWriter ? null : new BufferedStream(inner, 4096);

        public void Write(byte[] data, int offset, int count)
        {
            if (_writer != null)
                _writer.Write(Encoding.ASCII.GetString(data, offset, count));
            else
                _buffered!.Write(data, offset, count);
        }

        public async Task WriteAsync(byte[] data, int offset, int count)
        {
            if (_writer != null)
                await _writer.WriteAsync(Encoding.ASCII.GetString(data, offset, count));
            else
                await _buffered!.WriteAsync(data.AsMemory(offset, count));
        }

        public void Dispose()
        {
            _writer?.Dispose();
            _buffered?.Dispose();
        }

        public async ValueTask DisposeAsync()
        {
            if (_writer != null)
                await _writer.DisposeAsync();
            if (_buffered != null)
                await _buffered.DisposeAsync();
        }
    }

    [Test]
    [Arguments(1, true, false)]
    [Arguments(1, true, true)]
    [Arguments(4, true, false)]
    [Arguments(4, true, true)]
    [Arguments(1, false, false)]
    [Arguments(1, false, true)]
    [Arguments(4, false, false)]
    [Arguments(4, false, true)]
    public async Task Abort_UnderAWrapper_TheCallerKeepsItsOwnException(int threads, bool streamWriter, bool async)
    {
        var sink = new Sink();

        // The wrapper's Dispose writes its buffer and flushes: if that threw, the exception
        // leaving the using block would replace the caller's cancellation.
        await Assert.That(async () => await CopyThroughWrapperThenCancel(sink, threads, streamWriter, async))
            .ThrowsExactly<OperationCanceledException>().WithMessage("the caller cancelled");
        await Assert.That(() => Decode(sink.ToArray())).Throws<LzmaException>();
        await Assert.That(sink.Disposed).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task LzmaAlone_AbortUnderAStreamWriter_TheCallerKeepsItsOwnException(bool async)
    {
        var sink = new Sink();
        async Task CopyThenCancel()
        {
            var lzma = new LzmaAloneCompressStream(sink, preset: 0);
            if (async)
            {
                await using var writer = new StreamWriter(lzma);
                try
                {
                    await writer.WriteAsync(new string('x', 100_000));
                    throw new OperationCanceledException("the caller cancelled");
                }
                catch
                {
                    lzma.Abort();
                    throw;
                }
            }
            else
            {
                using var writer = new StreamWriter(lzma);
                try
                {
                    writer.Write(new string('x', 100_000));
                    throw new OperationCanceledException("the caller cancelled");
                }
                catch
                {
                    lzma.Abort();
                    throw;
                }
            }
        }

        await Assert.That(CopyThenCancel).ThrowsExactly<OperationCanceledException>().WithMessage("the caller cancelled");
        await Assert.That(sink.ToArray().Length).IsEqualTo(0);
        await Assert.That(sink.Disposed).IsTrue();
    }

    [Test]
    public async Task LzmaAlone_AFailedWrite_LeavesNothingSealed()
    {
        var sink = new Sink();
        var lzma = new LzmaAloneCompressStream(sink, preset: 0, leaveOpen: true);
        lzma.Write(Compressible(1000, 9));

        // A span claiming more than MaxInputSize: the limit check rejects it before any byte is
        // read. (Which LzmaException it is does not matter here, only that it is latched.)
        byte[] small = new byte[1];
        await Assert.That(() => lzma.Write(MemoryMarshal.CreateReadOnlySpan(ref small[0], int.MaxValue)))
            .Throws<LzmaException>();

        // Later writes and flushes rethrow it, and Dispose no longer seals the 1,000 bytes into
        // a valid .lzma.
        await Assert.That(() => lzma.Write(new byte[10])).Throws<LzmaException>();
        await Assert.That(() => lzma.Flush()).Throws<LzmaException>();
        await Assert.That(async () => await lzma.FlushAsync()).Throws<LzmaException>();
        lzma.Dispose();
        await Assert.That(sink.ToArray().Length).IsEqualTo(0);
    }

    /// <summary>
    /// A base stream that fails its writes after <paramref name="okWrites"/>, and always fails
    /// its own Dispose, as a FileStream or BufferedStream does when it cannot flush on close.
    /// </summary>
    private sealed class FragileSink(int okWrites = int.MaxValue) : MemoryStream
    {
        private int _writes;
        public bool Disposed { get; private set; }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (++_writes > okWrites)
                throw new IOException("device gone");
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer) => Write(buffer.ToArray(), 0, buffer.Length);
        public override void WriteByte(byte value) => Write([value], 0, 1);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            return default;
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
            throw new IOException("flush on close failed");
        }
    }

    [Test]
    [Arguments(1, false)]
    [Arguments(1, true)]
    [Arguments(4, false)]
    [Arguments(4, true)]
    public async Task Abort_WhenTheBaseStreamFailsToDispose_TheCallerKeepsItsOwnException(int threads, bool async)
    {
        var sink = new FragileSink();
        byte[] data = Compressible(6 * Block + Block / 2, 12);
        var options = new XzCompressOptions { Preset = 0, Threads = threads, BlockSize = Block };
        async Task CopyThenCancel()
        {
            if (async)
            {
                await using var xz = new XzCompressStream(sink, options);
                try
                {
                    await xz.WriteAsync(data);
                    throw new OperationCanceledException("the caller cancelled");
                }
                catch
                {
                    xz.Abort();
                    throw;
                }
            }
            else
            {
                using var xz = new XzCompressStream(sink, options);
                try
                {
                    xz.Write(data);
                    throw new OperationCanceledException("the caller cancelled");
                }
                catch
                {
                    xz.Abort();
                    throw;
                }
            }
        }

        // The Dispose that follows Abort only releases: the base stream's own failure to
        // flush on close must not replace the caller's exception.
        await Assert.That(CopyThenCancel).ThrowsExactly<OperationCanceledException>().WithMessage("the caller cancelled");
        await Assert.That(sink.Disposed).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AFailedWrite_WhenTheBaseStreamFailsToDispose_TheWriteErrorSurvives(bool async)
    {
        var sink = new FragileSink(okWrites: 1); // the stream header, then the device is gone
        var options = new XzCompressOptions { Preset = 0, BlockSize = Block };
        async Task Copy()
        {
            if (async)
            {
                await using var xz = new XzCompressStream(sink, options);
                await xz.WriteAsync(Compressible(2 * Block, 13));
            }
            else
            {
                using var xz = new XzCompressStream(sink, options);
                xz.Write(Compressible(2 * Block, 13));
            }
        }

        await Assert.That(Copy).Throws<IOException>().WithMessage("device gone");
        await Assert.That(sink.Disposed).IsTrue();
    }

    [Test]
    public async Task LzmaAlone_Abort_WhenTheBaseStreamFailsToDispose_TheCallerKeepsItsOwnException()
    {
        var sink = new FragileSink();
        void CopyThenCancel()
        {
            using var lzma = new LzmaAloneCompressStream(sink, preset: 0);
            try
            {
                lzma.Write(Compressible(1000, 14));
                throw new OperationCanceledException("the caller cancelled");
            }
            catch
            {
                lzma.Abort();
                throw;
            }
        }

        await Assert.That(CopyThenCancel).ThrowsExactly<OperationCanceledException>().WithMessage("the caller cancelled");
        await Assert.That(sink.Disposed).IsTrue();
    }

    [Test]
    public async Task LzmaAlone_Dispose_WhenFinalizationFails_StillDisposesTheBaseStream()
    {
        var sink = new FragileSink(okWrites: 0); // the device is gone before the header
        var lzma = new LzmaAloneCompressStream(sink, preset: 0);
        lzma.Write(Compressible(1000, 15));

        // The finalize error names the cause, not the base stream's failure to flush on close,
        // and the base stream is released so the caller can delete the partial file.
        await Assert.That(() => lzma.Dispose()).Throws<IOException>().WithMessage("device gone");
        await Assert.That(sink.Disposed).IsTrue();
        lzma.Dispose(); // a second Dispose is a no-op
    }

    [Test]
    public async Task LzmaAlone_FlushAfterAbort_DoesNothing()
    {
        var sink = new Sink();
        var lzma = new LzmaAloneCompressStream(sink, preset: 0);
        lzma.Write(Compressible(1000, 10));
        lzma.Abort();

        lzma.Flush();
        await lzma.FlushAsync();
        lzma.Dispose();
        await Assert.That(sink.ToArray().Length).IsEqualTo(0);
    }

    [Test]
    public async Task Abort_AfterAFailedWrite_KeepsThatWritesError()
    {
        var sink = new FailingStream();
        var xz = new XzCompressStream(sink, new XzCompressOptions { Preset = 0 }, leaveOpen: true);
        await Assert.That(() => xz.Write(new byte[10])).Throws<IOException>();
        xz.Abort();

        await Assert.That(() => xz.Write(new byte[10])).Throws<IOException>().WithMessage("disk full");
        xz.Dispose();
    }

    private sealed class FailingStream : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("disk full");
        public override void Write(ReadOnlySpan<byte> buffer) => throw new IOException("disk full");
    }

    [Test]
    public async Task Abort_AfterDispose_HasNoEffect()
    {
        byte[] data = Compressible(3 * Block, 5);
        var sink = new MemoryStream();
        var xz = new XzCompressStream(sink, new XzCompressOptions { Preset = 0, BlockSize = Block }, leaveOpen: true);
        xz.Write(data);
        xz.Dispose();
        xz.Abort();
        xz.Dispose();

        await Assert.That(Decode(sink.ToArray()).AsSpan().SequenceEqual(data)).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task LzmaAlone_Abort_ThenDispose_WritesNothing(bool leaveOpen)
    {
        var sink = new Sink();
        var lzma = new LzmaAloneCompressStream(sink, preset: 0, leaveOpen);
        lzma.Write(Compressible(100_000, 6));
        lzma.Abort();

        lzma.Write(new byte[10]); // discarded
        lzma.Dispose(); // without Abort: a valid .lzma of the 100,000 bytes written so far
        await Assert.That(sink.ToArray().Length).IsEqualTo(0);
        await Assert.That(sink.Disposed).IsEqualTo(!leaveOpen);
    }
}

/// <summary>The reference xz tool agrees that an aborted stream is not a valid .xz.</summary>
[RequiresXz]
public class CompressStreamAbortInteropTests
{
    [Test]
    [Arguments(1, 6 * CompressStreamAbortTests.Block, false)]
    [Arguments(1, 6 * CompressStreamAbortTests.Block + CompressStreamAbortTests.Block / 2, true)]
    [Arguments(4, 6 * CompressStreamAbortTests.Block, true)]
    [Arguments(4, 6 * CompressStreamAbortTests.Block + CompressStreamAbortTests.Block / 2, false)]
    public async Task Abort_ThenDispose_FailsXzTest(int threads, int length, bool async)
    {
        var (output, _) = await CompressStreamAbortTests.WriteAbortDispose(threads, length, async);
        await Assert.That(await XzTestExitCode(output)).IsNotEqualTo(0);
    }

    [Test]
    [Arguments(1, true, false)]
    [Arguments(4, true, true)]
    [Arguments(1, false, true)]
    [Arguments(4, false, false)]
    public async Task Abort_UnderAWrapper_FailsXzTest(int threads, bool streamWriter, bool async)
    {
        var sink = new MemoryStream();
        await Assert.That(async () => await CompressStreamAbortTests.CopyThroughWrapperThenCancel(
            sink, threads, streamWriter, async)).Throws<OperationCanceledException>();
        await Assert.That(await XzTestExitCode(sink.ToArray())).IsNotEqualTo(0);
    }

    private static async Task<int> XzTestExitCode(byte[] file)
    {
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "xz",
            Arguments = "--test",
            RedirectStandardInput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        var stderr = proc.StandardError.ReadToEndAsync();
        try
        {
            await proc.StandardInput.BaseStream.WriteAsync(file);
            proc.StandardInput.Close();
        }
        catch (IOException)
        {
            // xz may reject the input and exit before reading all of it.
        }
        await stderr;
        await proc.WaitForExitAsync();
        return proc.ExitCode;
    }
}
