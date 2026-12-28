using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace ManagedCompressions.Xz.Internal;

/// <summary>
/// The threads of a streaming coder on several of them, <see cref="XzEncoder"/> or
/// <see cref="XzDecoder"/>: up to twice its degree of blocks may be in flight, as liblzma's output
/// queue holds them, but no more than the degree are worked on at once, as by liblzma's threads.
/// </summary>
/// <remarks>
/// A block holds a slot from before a thread begins it until it is done, and the slots go to the blocks in
/// the order they came: the oldest block in flight always has one. The calling thread, which waits for that
/// one, may therefore do it itself without a block too many at work (<see cref="BlockWork.Finish"/>).
/// </remarks>
internal sealed class WorkerSlots(int degree)
{
    /// <summary>
    /// The most blocks worked on at once, whatever a caller asks for: liblzma's <c>LZMA_THREADS_MAX</c>,
    /// past which it refuses. Twice as many, the blocks in flight, are far from what an <see cref="int"/> holds.
    /// </summary>
    public const int MaxDegree = 16384;

    private readonly int _degree = degree;
    private readonly Lock _lock = new();

    /// <summary>The blocks without a slot yet, in the order they came: a block waiting holds no thread.</summary>
    private readonly Queue<BlockWork> _waiting = new();
    private int _free = degree;

    /// <summary>
    /// The degree a <c>MaxDegreeOfParallelism</c> asks for: the processors for 0 and less, and no more
    /// than <see cref="MaxDegree"/>.
    /// </summary>
    public static int DegreeOf(int maxDegreeOfParallelism) =>
        Math.Min(maxDegreeOfParallelism > 0 ? maxDegreeOfParallelism : Environment.ProcessorCount, MaxDegree);

    /// <summary><paramref name="block"/> to the thread pool, once a slot is free.</summary>
    public void Start(BlockWork block)
    {
        lock (_lock)
        {
            if (_free == 0)
            {
                _waiting.Enqueue(block);
                return;
            }

            _free--;
        }

        ThreadPool.UnsafeQueueUserWorkItem(block, preferLocal: false);
    }

    /// <summary><paramref name="block"/> on the calling thread, now, no other block being in flight.</summary>
    public void RunHere(BlockWork block)
    {
        lock (_lock)
        {
            _free--;
        }

        block.Finish();
    }

    /// <summary>A block is done: its slot to the one that has waited the longest.</summary>
    public void Release()
    {
        lock (_lock)
        {
            if (_waiting.TryDequeue(out BlockWork? next))
            {
                ThreadPool.UnsafeQueueUserWorkItem(next, preferLocal: false);
            }
            else
            {
                _free++;
            }
        }
    }

    /// <summary>Every slot free again: once no block is at work, those dropped without a thread leave theirs.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _waiting.Clear();
            _free = _degree;
        }
    }
}

/// <summary>
/// A block left to a worker by a coder on several threads. Done once, by whichever thread begins it: a
/// thread of the pool; or the calling one, when it can go no further without a block that no thread has
/// begun. A pool whose threads are all taken, by calls that wait like that one, would otherwise never do it.
/// </summary>
internal abstract class BlockWork(WorkerSlots slots) : IThreadPoolWorkItem
{
    /// <summary>
    /// Ends with the block, whatever the block came to. A task's wait, unlike an event's, tells the pool
    /// that one of its threads is blocked, for it to add another.
    /// </summary>
    private readonly TaskCompletionSource _done = new();
    private int _begun;

    /// <summary>Whether the block is done.</summary>
    public bool IsDone => _done.Task.IsCompleted;

    /// <summary>What the block's work threw, once it is done; null when it ended.</summary>
    public Exception? Failure { get; private set; }

    /// <summary>The block's work.</summary>
    protected abstract void Run();

    /// <summary>Whether the block is this thread's to do, or to drop: no other one ever does it then.</summary>
    private bool TryBegin() => Interlocked.Exchange(ref _begun, 1) == 0;

    void IThreadPoolWorkItem.Execute()
    {
        if (!TryBegin())
        {
            return;
        }

        try
        {
            Run();
        }
        catch (Exception e)
        {
            Failure = e;
        }

        try
        {
            slots.Release();
        }
        catch (Exception)
        {
            // Short of memory for the next block's turn, most likely, and an exception out of here would
            // end the process: the calling thread does that block when it comes to it.
        }

        _done.SetResult();
    }

    /// <summary>
    /// Until the block is done: waits for the thread that has begun it, or does it here. An interruption of
    /// the calling thread comes out, and nothing else: what the block's work threw is <see cref="Failure"/>.
    /// The block goes on then, and its buffers are still its own (<see cref="WaitThrough"/>).
    /// </summary>
    public void Finish()
    {
        if (!TryBegin())
        {
            _done.Task.Wait();
            return;
        }

        try
        {
            Run();
        }
        catch (Exception e) when (e is not ThreadInterruptedException)
        {
            Failure = e;
        }
        finally
        {
            _done.SetResult();
        }

        slots.Release();
    }

    /// <summary>
    /// The block is wanted no more: if no thread has begun it, none ever will. The slots are to be cleared
    /// then, once the blocks begun are done (<see cref="WorkerSlots.Clear"/>).
    /// </summary>
    public void Drop()
    {
        if (TryBegin())
        {
            _done.SetResult();
        }
    }

    /// <summary>
    /// Waits for a block begun, or dropped, to be done, whatever interrupts the wait: whether something did,
    /// for the caller to give back to its thread once it has let go of its blocks.
    /// </summary>
    public bool WaitThrough()
    {
        bool interrupted = false;
        while (true)
        {
            try
            {
                _done.Task.Wait();
                return interrupted;
            }
            catch (ThreadInterruptedException)
            {
                interrupted = true;
            }
        }
    }

    /// <summary>Throws what the block's work threw, if it did, as it threw it.</summary>
    public void ThrowIfFailed()
    {
        if (Failure is { } failure)
        {
            ExceptionDispatchInfo.Throw(failure);
        }
    }
}
