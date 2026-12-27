using System;
using System.Threading;
using System.Threading.Tasks;

namespace ManagedCompressions.Xz.Internal;

/// <summary>
/// The threads of a streaming coder on several of them, <see cref="XzEncoder"/> or
/// <see cref="XzDecoder"/>: up to twice its degree of blocks may be in flight, as liblzma's output
/// queue holds them, but no more than the degree are worked on at once, as by liblzma's threads.
/// </summary>
internal sealed class WorkerSlots(int degree)
{
    /// <summary>
    /// Never disposed of: its wait handle, the one thing disposing lets go of, is made only when
    /// asked for, which it never is.
    /// </summary>
    private readonly SemaphoreSlim _slots = new(degree, degree);

    /// <summary>
    /// <paramref name="work"/> of <paramref name="state"/> on the thread pool once a slot is free, the
    /// blocks waiting served in the order they came: a block waiting holds no thread.
    /// </summary>
    public async Task<T> RunAsync<T>(Func<object?, T> work, object state)
    {
        await _slots.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Factory.StartNew(work, state, CancellationToken.None, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default).ConfigureAwait(false);
        }
        finally
        {
            _slots.Release();
        }
    }

    /// <summary>
    /// Waits for <paramref name="block"/> to end, whatever it came to. What the wait itself throws, an
    /// interruption of the calling thread, comes out: the block goes on, and its buffers are still its own.
    /// </summary>
    public static void WaitFor(Task block) => block.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();

    /// <summary>
    /// Waits for <paramref name="block"/> to end, whatever interrupts the wait: whether something did, for
    /// the caller to give back to its thread once it has let go of its blocks.
    /// </summary>
    public static bool WaitThrough(Task block)
    {
        bool interrupted = false;
        while (true)
        {
            try
            {
                WaitFor(block);
                return interrupted;
            }
            catch (ThreadInterruptedException)
            {
                interrupted = true;
            }
        }
    }
}
