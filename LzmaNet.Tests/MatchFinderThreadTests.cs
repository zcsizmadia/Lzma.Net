// SPDX-License-Identifier: 0BSD

using LzmaNet.LZ;
using LzmaNet.Lzma;
using LzmaNet.Lzma2;

namespace LzmaNet.Tests;

/// <summary>
/// <see cref="XzCompressOptions.MatchFinderThread"/>: the output must be the same byte for
/// byte, and no encode, finished or failed, may leave its finder thread behind.
/// </summary>
public class MatchFinderThreadTests
{
    private const int Queue = 1 << 14, Batches = 32; // the defaults of ThreadedMatchFinder

    public enum Kind { Mixed, Noise, Zeros, Log }

    private static byte[] Data(Kind kind, int length) => kind switch
    {
        Kind.Mixed => CompressOutputPinTests.Data(length, 7),
        Kind.Noise => CompressOutputPinTests.Data(length, 7, noiseOnly: true),
        Kind.Zeros => new byte[length],
        _ => Log(length),
    };

    private static byte[] Log(int length)
    {
        var text = new System.Text.StringBuilder(length + 100);
        for (int i = 0; text.Length < length; i++)
            text.Append("2026-12-23T10:").Append(i.ToString("D6")).Append(" INFO request path=/api/v1/items/")
                .Append(i * 7919 % 1000).Append(" status=200\n");
        return System.Text.Encoding.ASCII.GetBytes(text.ToString(0, length));
    }

    private static byte[] Encode(Lzma2Encoder encoder, byte[] data)
    {
        using var output = new MemoryStream();
        encoder.Encode(data, output);
        return output.ToArray();
    }

    [Test]
    [Arguments(4, false, Kind.Mixed)]
    [Arguments(5, false, Kind.Mixed)]
    [Arguments(6, false, Kind.Mixed)]
    [Arguments(6, false, Kind.Noise)]
    [Arguments(6, false, Kind.Zeros)]
    [Arguments(6, false, Kind.Log)]
    [Arguments(9, false, Kind.Mixed)]
    [Arguments(9, false, Kind.Log)]
    [Arguments(0, true, Kind.Mixed)]
    [Arguments(9, true, Kind.Log)]
    public async Task Output_IsTheSame(int preset, bool extreme, Kind kind)
    {
        foreach (int length in new[] { LzmaEncoder.MinFinderThreadInput, 1_000_003 })
        {
            byte[] data = Data(kind, length);
            var props = LzmaEncoderProperties.FromPreset(preset, extreme);
            props.DictionarySize = 1 << 18; // smaller than the block: distances must stay within it
            using var plain = new Lzma2Encoder(props);
            using var threaded = new Lzma2Encoder(props) { FinderThreads = OneThread() };
            byte[] expected = Encode(plain, data);

            // Twice: the second block reuses the encoder and its queue.
            for (int run = 1; run <= 2; run++)
            {
                await Assert.That(Encode(threaded, data).AsSpan().SequenceEqual(expected)).IsTrue();
                await Assert.That(threaded.FinderThreadsStarted).IsEqualTo(run);
                await Assert.That(threaded.FinderThreadRunning).IsFalse();
            }

            // And without the thread again, on the same encoder.
            threaded.FinderThreads = null;
            await Assert.That(Encode(threaded, data).AsSpan().SequenceEqual(expected)).IsTrue();
            await Assert.That(threaded.FinderThreadsStarted).IsEqualTo(2);
        }
    }

    [Test]
    [Arguments(3, LzmaEncoder.MinFinderThreadInput)]     // the fast parser
    [Arguments(6, LzmaEncoder.MinFinderThreadInput - 1)] // too small
    public async Task NoThread_WhereItCannotHelp(int preset, int length)
    {
        using var encoder = new Lzma2Encoder(LzmaEncoderProperties.FromPreset(preset)) { FinderThreads = OneThread() };
        Encode(encoder, Data(Kind.Mixed, length));
        await Assert.That(encoder.FinderThreadsStarted).IsEqualTo(0);
    }

    [Test]
    [Arguments(1)]
    [Arguments(3)]
    public async Task Stream_OutputIsTheSame_SyncAndAsync(int threads)
    {
        byte[] data = Data(Kind.Mixed, 5 * 131072 + 70_000); // five blocks and a partial one
        byte[] expected = XzCompressor.Compress(data, new XzCompressOptions { BlockSize = 131072 });
        var options = new XzCompressOptions { BlockSize = 131072, Threads = threads, MatchFinderThread = true };

        foreach (bool async in new[] { false, true })
        {
            using var output = new MemoryStream();
            var xz = new XzCompressStream(output, options, leaveOpen: true) { ProcessorCount = 64 };
            if (async)
            {
                await xz.WriteAsync(data);
                await xz.DisposeAsync();
            }
            else
            {
                xz.Write(data, 0, data.Length);
                xz.Dispose();
            }
            await Assert.That(output.ToArray().AsSpan().SequenceEqual(expected)).IsTrue();
        }
    }

    /// <summary>Lends one CPU at a time, from the start.</summary>
    private static FinderThreadBudget OneThread() => new(1, open: true);

    [Test]
    [Arguments(1)]       // from the second chunk on
    [Arguments(200_000)]
    [Arguments(400_000)]
    public async Task Output_IsTheSame_WhenTheThreadStartsMidBlock(int openAfter)
    {
        byte[] data = Data(Kind.Mixed, 2_000_000);
        var props = LzmaEncoderProperties.FromPreset(6);
        props.DictionarySize = 1 << 18;
        using var plain = new Lzma2Encoder(props);
        var budget = new FinderThreadBudget(1, open: false);
        using var threaded = new Lzma2Encoder(props) { FinderThreads = budget };

        using var output = new CallbackStream(length => { if (length >= openAfter) budget.Open(); });
        threaded.Encode(data, output);

        await Assert.That(threaded.FinderThreadsStarted).IsEqualTo(1);
        await Assert.That(output.ToArray().AsSpan().SequenceEqual(Encode(plain, data))).IsTrue();
        await Assert.That(budget.Free).IsEqualTo(1);
    }

    [Test]
    [Arguments(1, 1, false)] // one CPU: the threads would take turns
    [Arguments(1, 2, true)]
    [Arguments(4, 8, true)]
    [Arguments(5, 8, false)]
    [Arguments(4, 7, false)]
    public async Task Stream_LendsFromTheStart_OnlyIfEveryBlockCanHaveTwoCpus(int threads, int processors, bool open)
    {
        var options = new XzCompressOptions { MatchFinderThread = true, Threads = threads };
        using var xz = new XzCompressStream(new MemoryStream(), options) { ProcessorCount = processors };
        await Assert.That(xz.FinderThreads!.IsOpen).IsEqualTo(open);
        using var off = new XzCompressStream(new MemoryStream());
        await Assert.That(off.FinderThreads).IsNull(); // the default
    }

    /// <summary>
    /// As many threads as CPUs (Threads = 0), but fewer blocks: once the last block has
    /// started, the idle CPUs run finder threads.
    /// </summary>
    [Test]
    [Arguments(4, 2, false)]
    [Arguments(4, 2, true)]
    [Arguments(3, 1, false)]
    [Arguments(2, 0, false)] // both CPUs have a block; one may get a thread when the other ends
    public async Task Stream_IdleCpus_RunFinderThreads(int threads, int atLeast, bool async)
    {
        byte[] data = Data(Kind.Mixed, 2 << 18);
        byte[] expected = XzCompressor.Compress(data, new XzCompressOptions { BlockSize = 1 << 18 });
        using var output = new MemoryStream();
        XzCompressStream xz = null!;
        // Holds both blocks until the stream lends, so neither can end before that.
        var scheduler = new GateScheduler(() => xz.FinderThreads!.IsOpen);
        xz = new XzCompressStream(output,
            new XzCompressOptions { BlockSize = 1 << 18, Threads = threads, MatchFinderThread = true }, leaveOpen: true)
        {
            ProcessorCount = threads,
            EncodeScheduler = scheduler,
        };
        xz.Write(data, 0, data.Length);
        await Assert.That(xz.FinderThreads!.IsOpen).IsFalse();
        if (async)
            await xz.DisposeAsync();
        else
            xz.Dispose();

        await Assert.That(output.ToArray().AsSpan().SequenceEqual(expected)).IsTrue();
        await Assert.That(xz.FinderThreads.Lent).IsBetween(atLeast, 2);
        await Assert.That(xz.FinderThreads.Free).IsEqualTo(threads); // everything was given back
    }

    [Test]
    public async Task Budget_NeverLendsMoreThanIsFree()
    {
        var budget = new FinderThreadBudget(4, open: false);
        budget.BlockStarted();
        await Assert.That(budget.TryTake()).IsFalse(); // not open yet
        budget.Open();
        for (int i = 0; i < 3; i++)
            await Assert.That(budget.TryTake()).IsTrue();
        await Assert.That(budget.TryTake()).IsFalse();
        budget.Release();
        await Assert.That(budget.TryTake()).IsTrue();

        for (int i = 0; i < 6; i++)
            budget.BlockStarted(); // more blocks than CPUs
        for (int i = 0; i < 6; i++)
        {
            await Assert.That(budget.TryTake()).IsFalse();
            budget.Release();
        }
        await Assert.That(budget.Free).IsEqualTo(0);
    }

    [Test]
    public async Task FailedEncode_StopsTheThread_AndTheEncoderStillWorks()
    {
        byte[] data = Data(Kind.Mixed, 2_000_000); // far more than the queue holds
        var props = LzmaEncoderProperties.FromPreset(6);
        props.DictionarySize = 1 << 18;
        using var encoder = new Lzma2Encoder(props) { FinderThreads = OneThread() };

        await Assert.That(() => encoder.Encode(data, new CallbackStream(length =>
        {
            if (length > 100_000)
                throw new IOException("Disk full.");
        }))).ThrowsExactly<IOException>();
        await Assert.That(encoder.FinderThreadsStarted).IsEqualTo(1);
        await Assert.That(encoder.FinderThreadRunning).IsFalse();
        await Assert.That(encoder.FinderThreads!.Free).IsEqualTo(1);

        using var plain = new Lzma2Encoder(props);
        await Assert.That(Encode(encoder, data).AsSpan().SequenceEqual(Encode(plain, data))).IsTrue();
    }

    [Test]
    [Arguments(Queue, Batches)]
    [Arguments(0, 1)] // batches of a few positions, one at a time: every handover path
    [Arguments(0, 2)]
    public async Task Finder_ReportsWhatTheInnerOneDoes(int batchInts, int batches)
    {
        byte[] data = Data(Kind.Mixed, 200_000);
        using var plain = NewFinder();
        using var inner = NewFinder();
        using var threaded = new ThreadedMatchFinder(inner, batchInts, batches);

        for (int run = 0; run < 2; run++)
        {
            plain.Reset();
            threaded.Stop();
            inner.Reset();
            plain.SetInput(data);
            inner.SetInput(data);
            plain.Skip(run * 1000); // the second run takes over partway
            inner.Skip(run * 1000);
            threaded.Attach();
            string? difference = Compare(plain, threaded, new Random(run), run == 0 ? data.Length / 2 : data.Length - 1000);
            await Assert.That(difference).IsNull(); // the first run stops halfway, with the queue full
        }

        threaded.Stop();
        await Assert.That(threaded.IsRunning).IsFalse();
    }

    private static string? Compare(IMatchFinder a, IMatchFinder b, Random random, int length)
    {
        int[] distA = new int[274], lenA = new int[274], distB = new int[274], lenB = new int[274];
        for (int pos = 0; pos < length;)
        {
            if (a.Available != b.Available)
                return $"available at {pos}";
            if (random.Next(3) == 0)
            {
                int skip = Math.Min(random.Next(1, 300), length - pos);
                a.Skip(skip);
                b.Skip(skip);
                pos += skip;
                continue;
            }
            int n = a.FindMatches(distA, lenA, 274);
            if (b.FindMatches(distB, lenB, 274) != n
                || !distA.AsSpan(0, n).SequenceEqual(distB.AsSpan(0, n))
                || !lenA.AsSpan(0, n).SequenceEqual(lenB.AsSpan(0, n)))
                return $"matches at {pos}";
            a.MovePos();
            b.MovePos();
            pos++;
        }
        return null;
    }

    [Test]
    public async Task Finder_PastTheEnd_ThrowsInsteadOfWaiting()
    {
        using var inner = NewFinder();
        using var threaded = new ThreadedMatchFinder(inner);
        inner.SetInput(new byte[10]);
        threaded.Attach();
        threaded.Skip(10);
        await Assert.That(() => threaded.MovePos()).ThrowsExactly<InvalidOperationException>();
    }

    [Test]
    public async Task Finder_FailureOnItsThread_ReachesTheEncoder()
    {
        var inner = new FailingFinder(50_000);
        inner.SetInput(new byte[100_000]);
        using var threaded = new ThreadedMatchFinder(inner, 0, 2);
        threaded.Attach();
        await Assert.That(() => threaded.Skip(100_000)).ThrowsExactly<OutOfMemoryException>();
        threaded.Stop();
        await Assert.That(threaded.IsRunning).IsFalse();
    }

    private static BinaryTreeMatchFinder NewFinder() => new(1 << 16, 273, 48, 64);

    private sealed class FailingFinder(int failAt) : IMatchFinder
    {
        private int _pos;
        public int Available { get; private set; }
        public void SetInput(ReadOnlySpan<byte> data) => Available += data.Length;
        public void Reset() { }
        public int FindMatches(Span<int> distances, Span<int> lengths, int maxMatches)
            => _pos == failAt ? throw new OutOfMemoryException() : 0;
        public void MovePos() => _pos++;
        public void Skip(int count) => _pos += count;
        public void Dispose() { }
    }

    /// <summary>Runs each task on a thread of its own, once <paramref name="isOpen"/>.</summary>
    private sealed class GateScheduler(Func<bool> isOpen) : TaskScheduler
    {
        protected override void QueueTask(Task task) => new Thread(() =>
        {
            SpinWait.SpinUntil(isOpen);
            TryExecuteTask(task);
        }) { IsBackground = true }.Start();

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;

        protected override IEnumerable<Task> GetScheduledTasks() => [];
    }

    /// <summary>Calls back with the length before every write.</summary>
    private sealed class CallbackStream(Action<long> beforeWrite) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count) { beforeWrite(Length); base.Write(buffer, offset, count); }
#if NET8_0_OR_GREATER
        public override void Write(ReadOnlySpan<byte> buffer) { beforeWrite(Length); base.Write(buffer); }
#endif
        public override void WriteByte(byte value) { beforeWrite(Length); base.WriteByte(value); }
    }
}
