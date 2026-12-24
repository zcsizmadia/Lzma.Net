// SPDX-License-Identifier: 0BSD

namespace LzmaNet.LZ;

/// <summary>
/// Hands a stream's block encodes the CPUs they may use for match finder threads, so that
/// blocks and finder threads together never outnumber the processors.
/// </summary>
/// <remarks>
/// A finder thread keeps its CPU until its block ends. So while more blocks may still
/// arrive, CPUs are lent only if every block the stream can run at once may have two
/// (<c>open</c> from the start). Otherwise lending starts with <see cref="Open"/>, once the
/// last block has been started: whatever is idle then stays idle. Encodes ask again at
/// every LZMA2 chunk, so running blocks pick up CPUs as other blocks end.
/// </remarks>
internal sealed class FinderThreadBudget(int processors, bool open)
{
    private int _free = processors; // below zero when more blocks run than there are processors
    private int _lent;
    private volatile bool _open = open;

    /// <summary>Lends from now on: no more blocks will be started in parallel.</summary>
    public void Open() => _open = true;

    /// <summary>Accounts for a block's own thread. Pair with <see cref="Release"/>.</summary>
    public void BlockStarted() => Interlocked.Decrement(ref _free);

    /// <summary>Takes a CPU for a finder thread, if one is free. Pair with <see cref="Release"/>.</summary>
    public bool TryTake()
    {
        if (!_open)
            return false;
        int free = Volatile.Read(ref _free);
        while (free > 0)
        {
            int seen = Interlocked.CompareExchange(ref _free, free - 1, free);
            if (seen == free)
            {
                Interlocked.Increment(ref _lent);
                return true;
            }
            free = seen;
        }
        return false;
    }

    /// <summary>Gives back the CPU of a block or a finder thread that ended.</summary>
    public void Release() => Interlocked.Increment(ref _free);

    /// <summary>CPUs not in use. Exposed for tests.</summary>
    internal int Free => Volatile.Read(ref _free);

    /// <summary>Finder threads allowed so far. Exposed for tests.</summary>
    internal int Lent => Volatile.Read(ref _lent);

    /// <summary>Whether CPUs are being lent. Exposed for tests.</summary>
    internal bool IsOpen => _open;
}
