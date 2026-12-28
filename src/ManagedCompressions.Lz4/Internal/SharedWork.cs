using System;
using System.Threading;

namespace ManagedCompressions.Lz4.Internal;

/// <summary>
/// Work cut into groups, which the calling thread shares with threads of the pool: each takes the next
/// group until none is left. The calling thread takes groups like the others, and waits only for those a
/// thread has begun: a busy pool, which starts none, leaves it all of the work and delays nothing.
/// </summary>
/// <remarks>
/// <para>
/// The caller's calls, in order: <see cref="Open"/>; <see cref="RunNext"/>, <see cref="IsDone"/> and
/// <see cref="WaitFor"/> as it likes; <see cref="Close"/>, in a <c>finally</c>, after which no thread
/// touches what the work reads and writes. A thread the pool starts late joins the work open then, or
/// leaves at once.
/// </para>
/// <para>
/// A helper counts itself running, then reads whether the work is closed; <see cref="Close"/> closes the
/// work, then reads how many are running. Both writes are full fences, so that one of the two sees the
/// other: no helper is in the work once <see cref="Close"/> has seen none.
/// </para>
/// <para>
/// Nothing interrupts the waits (<see cref="Uninterrupted"/>): a caller interrupted meanwhile finds it out
/// at its next wait, once the memory is its own again.
/// </para>
/// <para>Nothing is allocated once made.</para>
/// </remarks>
internal abstract class SharedWork : IThreadPoolWorkItem
{
    /// <summary>The most groups opened at once; a caller with more opens the work again.</summary>
    public const int MaxGroups = 256;

    private const int Unfinished = 0;
    private const int Done = 1;
    private const int Failed = 2;

    /// <summary>Set by a group finished, or the last helper gone.</summary>
    private readonly ManualResetEventSlim _progress = new(initialState: false);
    private readonly int[] _states = new int[MaxGroups];
    private int _groups;
    private int _helpers;
    private int _next;
    private int _arrived;
    private int _running;
    private int _queued;
    private int _closed = 1;
    private int _doneByHelpers;

    /// <summary>For the tests: no thread is asked for, and the calling thread does all of the work, group by group.</summary>
    internal bool Alone { get; set; }

    /// <summary>
    /// For the tests: the calling thread does the first group alone, and waits for the threads of the pool
    /// to do the others, however late they come.
    /// </summary>
    internal bool FirstGroupOnly { get; set; }

    /// <summary>For the tests: the groups helpers have finished, since the work was made.</summary>
    internal int DoneByHelpers => Volatile.Read(ref _doneByHelpers);

    /// <summary>
    /// Does <paramref name="group"/>, on any thread, beside the other groups: <paramref name="worker"/> is
    /// 0 for the calling thread, up to the number of helpers for the others, one thread each at a time.
    /// </summary>
    protected abstract void Work(int worker, int group);

    /// <summary>Shares out <paramref name="groups"/> groups with up to <paramref name="helpers"/> threads of the pool.</summary>
    protected void Open(int groups, int helpers)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(groups, MaxGroups);
        Array.Clear(_states, 0, groups);
        _groups = groups;
        _helpers = helpers;
        _next = FirstGroupOnly ? 1 : 0;
        _arrived = 0;

        // A full fence: a thread still counted as asked for below, which is then yet to start, finds the
        // work open.
        Interlocked.Exchange(ref _closed, 0);
        if (Alone)
        {
            return;
        }

        // Those asked for by the calls before that the pool has not started yet will do.
        for (int i = Volatile.Read(ref _queued); i < Math.Min(helpers, groups - 1); i++)
        {
            Interlocked.Increment(ref _queued);
            try
            {
                ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
            }
            catch
            {
                // Not asked for: still counted, it would leave every call after with one thread fewer.
                Interlocked.Decrement(ref _queued);
                throw;
            }
        }
    }

    /// <summary>The next group done on this thread; false when none is left.</summary>
    protected bool RunNext()
    {
        int group = FirstGroupOnly ? (IsDone(0) ? _groups : 0) : Interlocked.Increment(ref _next) - 1;
        if (group >= _groups)
        {
            return false;
        }

        Work(0, group);
        Volatile.Write(ref _states[group], Done);
        return true;
    }

    /// <summary>Whether <paramref name="group"/> is done.</summary>
    protected bool IsDone(int group) => Volatile.Read(ref _states[group]) == Done;

    /// <summary>
    /// Waits for <paramref name="group"/>, which a thread has begun: every group has once
    /// <see cref="RunNext"/> returns false. One a helper failed at is done again here, where what it threw is thrown.
    /// </summary>
    protected void WaitFor(int group)
    {
        var spinner = default(SpinWait);
        while (Volatile.Read(ref _states[group]) == Unfinished)
        {
            if (!spinner.NextSpinWillYield)
            {
                spinner.SpinOnce();
                continue;
            }

            // Reset, then look again: a group finished between the two would otherwise be lost.
            _progress.Reset();
            if (Volatile.Read(ref _states[group]) == Unfinished)
            {
                Uninterrupted.Wait(_progress);
            }
        }

        if (Volatile.Read(ref _states[group]) == Failed)
        {
            Work(0, group);
            Volatile.Write(ref _states[group], Done);
        }
    }

    /// <summary>No group begins any more, and those begun have ended: what the work reads and writes is the caller's again.</summary>
    protected void Close()
    {
        Interlocked.Exchange(ref _closed, 1);
        var spinner = default(SpinWait);
        while (Volatile.Read(ref _running) != 0)
        {
            if (!spinner.NextSpinWillYield)
            {
                spinner.SpinOnce();
                continue;
            }

            // As above, for the last helper leaving.
            _progress.Reset();
            if (Volatile.Read(ref _running) != 0)
            {
                Uninterrupted.Wait(_progress);
            }
        }
    }

    void IThreadPoolWorkItem.Execute()
    {
        Interlocked.Decrement(ref _queued);
        Interlocked.Increment(ref _running);
        try
        {
            if (Volatile.Read(ref _closed) != 0)
            {
                return;
            }

            int worker = Interlocked.Increment(ref _arrived);
            if (worker > _helpers)
            {
                return;
            }

            while (Volatile.Read(ref _closed) == 0)
            {
                int group = Interlocked.Increment(ref _next) - 1;
                if (group >= _groups)
                {
                    break;
                }

                int state = Failed;
                try
                {
                    Work(worker, group);
                    state = Done;
                    Interlocked.Increment(ref _doneByHelpers);
                }
                catch (Exception)
                {
                    // The caller does the group again, and throws what it throws.
                }

                Volatile.Write(ref _states[group], state);
                Uninterrupted.Set(_progress);
            }
        }
        finally
        {
            if (Interlocked.Decrement(ref _running) == 0)
            {
                Uninterrupted.Set(_progress);
            }
        }
    }
}
