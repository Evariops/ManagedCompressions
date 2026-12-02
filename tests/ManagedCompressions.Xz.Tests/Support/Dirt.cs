using System;
using System.Buffers;
using System.Collections.Generic;

namespace ManagedCompressions.Xz.Tests;

/// <summary>Memory left dirty, as other code of the process may leave it: what the isolation tests run on.</summary>
internal static class Dirt
{
    /// <summary>Two arrays of each bucket of the shared pool up to 1 MiB filled with <paramref name="fill"/>: the next ones rented there hold it.</summary>
    public static void Poison(byte fill)
    {
        for (int size = 16; size <= 1 << 20; size <<= 1)
        {
            byte[] one = ArrayPool<byte>.Shared.Rent(size);
            byte[] two = ArrayPool<byte>.Shared.Rent(size);
            one.AsSpan().Fill(fill);
            two.AsSpan().Fill(fill);
            ArrayPool<byte>.Shared.Return(one);
            ArrayPool<byte>.Shared.Return(two);
        }
    }

    /// <summary>
    /// Arrays filled with <paramref name="fill"/>, pinned and not, of 4 KiB to 16 MiB, then let go and
    /// collected: the next allocations that skip clearing may land on that memory.
    /// </summary>
    public static void Heap(byte fill)
    {
        var arrays = new List<byte[]>();
        for (int size = 4096; size <= 16 << 20; size <<= 1)
        {
            for (int i = 0; i < 2; i++)
            {
                byte[] pinned = GC.AllocateUninitializedArray<byte>(size, pinned: true);
                byte[] loose = GC.AllocateUninitializedArray<byte>(size);
                pinned.AsSpan().Fill(fill);
                loose.AsSpan().Fill(fill);
                arrays.Add(pinned);
                arrays.Add(loose);
            }
        }

        arrays.Clear();
        GC.Collect();
        GC.WaitForPendingFinalizers();
    }

    /// <summary>A destination filled with the same byte for every codec compared, so that what each writes past its output shows.</summary>
    public static byte[] Filled(int length)
    {
        byte[] destination = new byte[length];
        destination.AsSpan().Fill(0xC3);
        return destination;
    }

    /// <summary>A destination of zeros, ones, or random bytes for a negative <paramref name="fill"/>.</summary>
    public static byte[] Filled(Random random, int length, int fill)
    {
        byte[] array = new byte[length];
        if (fill < 0)
        {
            random.NextBytes(array);
        }
        else
        {
            array.AsSpan().Fill((byte)fill);
        }

        return array;
    }
}
