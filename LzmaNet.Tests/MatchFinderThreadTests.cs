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
        foreach (int length in new[] { LzmaEncoder.MinFinderThreadBlock, 1_000_003 })
        {
            byte[] data = Data(kind, length);
            var props = LzmaEncoderProperties.FromPreset(preset, extreme);
            props.DictionarySize = 1 << 18; // smaller than the block: distances must stay within it
            using var plain = new Lzma2Encoder(props);
            using var threaded = new Lzma2Encoder(props) { UseFinderThread = true };
            byte[] expected = Encode(plain, data);

            // Twice: the second block reuses the encoder and its queue.
            for (int run = 1; run <= 2; run++)
            {
                await Assert.That(Encode(threaded, data).AsSpan().SequenceEqual(expected)).IsTrue();
                await Assert.That(threaded.FinderThreadsStarted).IsEqualTo(run);
                await Assert.That(threaded.FinderThreadRunning).IsFalse();
            }

            // And without the thread again, on the same encoder.
            threaded.UseFinderThread = false;
            await Assert.That(Encode(threaded, data).AsSpan().SequenceEqual(expected)).IsTrue();
            await Assert.That(threaded.FinderThreadsStarted).IsEqualTo(2);
        }
    }

    [Test]
    [Arguments(3, LzmaEncoder.MinFinderThreadBlock)]     // the fast parser
    [Arguments(6, LzmaEncoder.MinFinderThreadBlock - 1)] // too small
    public async Task NoThread_WhereItCannotHelp(int preset, int length)
    {
        using var encoder = new Lzma2Encoder(LzmaEncoderProperties.FromPreset(preset)) { UseFinderThread = true };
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

    [Test]
    [Arguments(true, 1, 1, false)]  // one CPU: the threads would take turns
    [Arguments(true, 1, 2, true)]
    [Arguments(true, 4, 8, true)]
    [Arguments(true, 5, 8, false)]
    [Arguments(true, 4, 7, false)]
    [Arguments(false, 1, 64, false)] // off by default
    public async Task Threads_NeverExceedTheProcessors(bool option, int parallelBlocks, int processors, bool expected)
    {
        using var xz = new XzCompressStream(new MemoryStream(), new XzCompressOptions { MatchFinderThread = option })
        {
            ProcessorCount = processors,
        };
        await Assert.That(xz.UseFinderThread(parallelBlocks)).IsEqualTo(expected);
        await Assert.That(new XzCompressOptions().MatchFinderThread).IsFalse();
    }

    [Test]
    public async Task FailedEncode_StopsTheThread_AndTheEncoderStillWorks()
    {
        byte[] data = Data(Kind.Mixed, 2_000_000); // far more than the queue holds
        var props = LzmaEncoderProperties.FromPreset(6);
        props.DictionarySize = 1 << 18;
        using var encoder = new Lzma2Encoder(props) { UseFinderThread = true };

        await Assert.That(() => encoder.Encode(data, new FailingStream(100_000))).ThrowsExactly<IOException>();
        await Assert.That(encoder.FinderThreadsStarted).IsEqualTo(1);
        await Assert.That(encoder.FinderThreadRunning).IsFalse();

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
            threaded.Reset();
            plain.SetInput(data);
            threaded.SetInput(data);
            string? difference = Compare(plain, threaded, new Random(run), run == 0 ? data.Length / 2 : data.Length);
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
        threaded.SetInput(new byte[10]);
        threaded.Skip(10);
        await Assert.That(() => threaded.MovePos()).ThrowsExactly<InvalidOperationException>();
        await Assert.That(() => threaded.SetInput(new byte[1])).ThrowsExactly<InvalidOperationException>();
    }

    [Test]
    public async Task Finder_FailureOnItsThread_ReachesTheEncoder()
    {
        using var threaded = new ThreadedMatchFinder(new FailingFinder(50_000), 0, 2);
        threaded.SetInput(new byte[100_000]);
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

    private sealed class FailingStream(int limit) : MemoryStream
    {
        private void Check()
        {
            if (Length > limit)
                throw new IOException("Disk full.");
        }

        public override void Write(byte[] buffer, int offset, int count) { Check(); base.Write(buffer, offset, count); }
#if NET8_0_OR_GREATER
        public override void Write(ReadOnlySpan<byte> buffer) { Check(); base.Write(buffer); }
#endif
        public override void WriteByte(byte value) { Check(); base.WriteByte(value); }
    }
}
