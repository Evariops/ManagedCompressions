using System.Threading;

namespace ManagedCompressions.Lz4.Internal;

/// <summary>
/// The waits and the signals between the threads that share a call's work, which
/// <see cref="Thread.Interrupt"/> does not cut short: a call that left there would give the caller its
/// memory back while other threads still read and write it. The interruption is given back to the thread
/// once the wait is over, for its next one: as on one thread, where a call waits for nothing.
/// </summary>
internal static class Uninterrupted
{
    /// <summary><see cref="ManualResetEventSlim.Wait()"/>, until the signal is set.</summary>
    public static void Wait(ManualResetEventSlim signal)
    {
        bool interrupted = false;
        while (true)
        {
            try
            {
                signal.Wait();
                break;
            }
            catch (ThreadInterruptedException)
            {
                interrupted = true;
            }
        }

        if (interrupted)
        {
            Thread.CurrentThread.Interrupt();
        }
    }

    /// <summary>
    /// <see cref="ManualResetEventSlim.Set"/>, which takes a lock to wake a thread that waits, and could be
    /// interrupted there with the signal set and that thread left asleep.
    /// </summary>
    public static void Set(ManualResetEventSlim signal)
    {
        bool interrupted = false;
        while (true)
        {
            try
            {
                signal.Set();
                break;
            }
            catch (ThreadInterruptedException)
            {
                interrupted = true;
            }
        }

        if (interrupted)
        {
            Thread.CurrentThread.Interrupt();
        }
    }
}
