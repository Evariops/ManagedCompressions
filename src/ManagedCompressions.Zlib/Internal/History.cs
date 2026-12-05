using System;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Zlib.Internal;

/// <summary>
/// The output of the calls before the destination's start, which the matches of a streaming decoder
/// may reach into: its window. The fast loop takes one as a type argument, so that the one-shot
/// decoder's, <see cref="NoHistory"/>, compiles away.
/// </summary>
internal unsafe interface IHistory
{
    /// <summary>Whether there is a history at all.</summary>
    static abstract bool Enabled { get; }

    /// <summary>How many bytes of output before the destination's start it holds.</summary>
    nuint Available { get; }

    /// <summary>
    /// Writes a match of <paramref name="length"/> bytes at <paramref name="to"/> from
    /// <paramref name="distance"/> bytes back, whose first byte lies <paramref name="back"/> bytes before
    /// the destination's start (1 to <see cref="Available"/>): the bytes from the history, then those
    /// written since. It may write up to 31 bytes past the match, as the fast loop's copies do.
    /// </summary>
    void Copy(byte* to, nuint back, nuint distance, uint length);
}

/// <summary>No history: the one-shot decoder's, whose destination holds the whole content.</summary>
internal readonly struct NoHistory : IHistory
{
    public static bool Enabled => false;

    public nuint Available => 0;

    public unsafe void Copy(byte* to, nuint back, nuint distance, uint length)
    {
    }
}

/// <summary>
/// zlib-ng's window: a circular buffer of <c>size</c> bytes holding the last <c>have</c> bytes of the
/// output before this call, the newest just before index <c>next</c>. The buffer has
/// <see cref="Padding"/> bytes more, which its copies may read past a match.
/// </summary>
internal readonly unsafe struct WindowHistory(byte* window, uint size, uint have, uint next) : IHistory
{
    /// <summary>The bytes past the window a copy may read: a vector's.</summary>
    public const int Padding = 32;

    public static bool Enabled => true;

    public nuint Available => have;

    /// <summary>
    /// A match whose bytes all lie in one stretch of the window, as most do, in 32-byte steps; the others,
    /// across the window's end or on into the bytes written since, through <see cref="CopyAcross"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Copy(byte* to, nuint back, nuint distance, uint length)
    {
        nuint start = back > next ? size - (back - next) : next - back;
        if (back >= length && start + length <= size)
        {
            byte* from = window + start;
            byte* end = to + length;
            Bounds.Within(from, (nint)length + 31, window, window + size + Padding);
            do
            {
                if (Vector256.IsHardwareAccelerated)
                {
                    Vector256.Store(Vector256.Load(from), to);
                }
                else
                {
                    Vector128.Store(Vector128.Load(from), to);
                    Vector128.Store(Vector128.Load(from + 16), to + 16);
                }

                from += 32;
                to += 32;
            }
            while (to < end);
            return;
        }

        CopyAcross(to, back, distance, length, start);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CopyAcross(byte* to, nuint back, nuint distance, uint length, nuint start)
    {
        nuint fromWindow = Math.Min(back, length);
        nuint first = Math.Min(fromWindow, size - start);
        Buffer.MemoryCopy(window + start, to, first, first);
        if (fromWindow > first)
        {
            Buffer.MemoryCopy(window, to + first, fromWindow - first, fromWindow - first);
        }

        for (nuint i = fromWindow; i < length; i++)
        {
            to[i] = to[i - distance];
        }
    }
}
