// SPDX-License-Identifier: 0BSD

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace LzmaNet.LZ;

/// <summary>
/// Runs a match finder over the rest of a block on a thread of its own, ahead of the parser,
/// which reads the results from a queue. The results are the same as the inner finder's:
/// what it finds at a position depends only on the data, not on whether the parser asks
/// (a skipped position is inserted either way).
/// </summary>
/// <remarks>
/// <para>
/// The queue is a ring of batches of fixed size, so its memory is bounded whatever the
/// data. A position takes 1 + 2n ints: the match count, the distances, the lengths. The
/// producer owns the inner finder from the first search until it stops; the consumer
/// touches it only before and after.
/// </para>
/// <para>
/// The owner must call <see cref="Stop"/> when it is done with a block, finished or not:
/// a producer with a full queue otherwise waits forever.
/// </para>
/// </remarks>
internal sealed class ThreadedMatchFinder(IMatchFinder inner, int batchInts = 1 << 14, int batches = 32)
    : IMatchFinder
{
    /// <summary>Most matches at one position; lengths strictly increase up to 273.</summary>
    private const int MaxMatches = Lzma.LzmaConstants.kMatchMaxLen + 1;

    private const int MaxPositionInts = 1 + 2 * MaxMatches;

    private readonly int _batchInts = Math.Max(batchInts, MaxPositionInts);
    private readonly int[] _positions = new int[batches]; // positions in each batch

    private int[]? _queue;
    private Thread? _producer;
    private SemaphoreSlim _free = null!, _filled = null!;
    private volatile bool _stop;
    private ExceptionDispatchInfo? _failure; // written before the release of _filled that reports it

    private int _available; // bytes from the parser's position to the end of the input
    private int _batch;     // batch being read
    private int _left;      // positions left in it
    private int _read;      // index in _queue of the current position's entry

    /// <summary>Whether a producer thread is running or has not been joined yet.</summary>
    internal bool IsRunning => _producer != null;

    /// <summary>Producer threads started so far.</summary>
    internal int ThreadsStarted { get; private set; }

    public int Available => _available;

    /// <summary>
    /// Takes over the inner finder, which must hold all the remaining input, at its current
    /// position. The position must not have been searched yet.
    /// </summary>
    public void Attach()
    {
        Stop();
        _available = inner.Available;
    }

    /// <summary>Not supported: the input goes to the inner finder, before <see cref="Attach"/>.</summary>
    public void SetInput(ReadOnlySpan<byte> data) => throw new NotSupportedException();

    /// <summary>Not supported: <see cref="Stop"/> this one and reset the inner finder.</summary>
    public void Reset() => throw new NotSupportedException();

    public int FindMatches(Span<int> distances, Span<int> lengths, int maxMatches)
    {
        if (_left == 0)
            NextBatch();
        int[] queue = _queue!;
        int read = _read;
        int count = queue[read++];
        for (int i = 0; i < count; i++)
        {
            distances[i] = queue[read + i];
            lengths[i] = queue[read + count + i];
        }
        return count;
    }

    public void MovePos()
    {
        if (_left == 0)
            NextBatch();
        _read += 1 + 2 * _queue![_read];
        _left--;
        _available--;
    }

    public void Skip(int count)
    {
        for (int i = 0; i < count; i++)
            MovePos();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void NextBatch()
    {
        // The producer adds no batch past the end: waiting for one would hang.
        if (_available <= 0)
            throw new InvalidOperationException("Read past the end of the match finder's input.");

        if (_producer == null)
        {
            Start();
        }
        else
        {
            _failure?.Throw();
            _free.Release();
            _batch = (_batch + 1) % batches;
        }

        _filled.Wait();
        _failure?.Throw();
        _left = _positions[_batch];
        _read = _batch * _batchInts;
    }

    private void Start()
    {
        _queue ??= ArrayPool<int>.Shared.Rent(batches * _batchInts);
        _free = new SemaphoreSlim(batches);
        _filled = new SemaphoreSlim(0);
        _stop = false;
        _failure = null;
        _batch = 0;
        int total = _available;
        // Not the thread pool: the producer lives as long as the block's encode, which may
        // itself hold a pool thread and would then wait for a second one.
        var thread = new Thread(() => Produce(total)) { IsBackground = true, Name = "LZMA match finder" };
        thread.Start();
        _producer = thread; // only once started: Stop joins it
        ThreadsStarted++;
    }

    private void Produce(int total)
    {
        try
        {
            for (int batch = 0; total > 0; batch = (batch + 1) % batches)
            {
                _free.Wait();
                if (_stop)
                    return;
                int positions = FillBatch(_queue.AsSpan(batch * _batchInts, _batchInts), total);
                _positions[batch] = positions;
                total -= positions;
                _filled.Release();
            }
        }
        catch (Exception e)
        {
            // Rethrown on the encoding thread; unhandled here it would end the process.
            _failure = ExceptionDispatchInfo.Capture(e);
            _filled.Release();
        }
    }

    private int FillBatch(Span<int> batch, int total)
    {
        int positions = 0;
        int write = 0;
        while (positions < total && write <= batch.Length - MaxPositionInts)
        {
            Span<int> distances = batch.Slice(write + 1, MaxMatches);
            Span<int> lengths = batch.Slice(write + 1 + MaxMatches, MaxMatches);
            int count = inner.FindMatches(distances, lengths, MaxMatches);
            inner.MovePos();
            batch[write] = count;
            for (int i = 0; i < count; i++)
                batch[write + 1 + count + i] = lengths[i]; // moves down, or stays
            write += 1 + 2 * count;
            positions++;
        }
        return positions;
    }

    /// <summary>
    /// Stops the producer, waits for it to exit and returns the queue to the pool. The
    /// inner finder is then ahead of the parser: reset it before it is used again.
    /// </summary>
    public void Stop()
    {
        if (_producer != null)
        {
            _stop = true;
            _free.Release();
            _producer.Join();
            _producer = null;
            _free.Dispose();
            _filled.Dispose();
        }
        if (_queue != null)
        {
            ArrayPool<int>.Shared.Return(_queue);
            _queue = null;
        }
        _left = 0;
    }

    /// <summary>Stops the producer. The inner finder belongs to the caller.</summary>
    public void Dispose() => Stop();
}
