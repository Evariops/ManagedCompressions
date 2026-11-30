using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Xz.Internal;

/// <summary>
/// The CRC-64 of the <c>.xz</c> format: ECMA-182's polynomial, reflected (<c>0xC96C5795D7870F42</c>),
/// with all bits set at the start and flipped at the end, which is not
/// <c>System.IO.Hashing.Crc64</c>'s (ECMA-182 unreflected). Eight bytes a step through eight
/// tables.
/// </summary>
internal static unsafe class Crc64
{
    private const ulong Polynomial = 0xC96C5795D7870F42;

    /// <summary>The eight tables, one after the other: table k maps a byte to its CRC followed by k zero bytes.</summary>
    private static readonly ulong[] Tables = BuildTables();

    /// <summary>
    /// The CRC-64 of what <paramref name="crc"/> is the CRC of, followed by <paramref name="data"/>:
    /// <c>lzma_crc64</c>. Start from 0.
    /// </summary>
    public static ulong Append(ulong crc, ReadOnlySpan<byte> data)
    {
        ulong state = ~crc;
        ref ulong table = ref MemoryMarshal.GetArrayDataReference(Tables);
        ref byte p = ref MemoryMarshal.GetReference(data);
        nint length = data.Length;
        nint i = 0;

        // SAFETY: each index into the tables is a byte plus k * 256, k < 8: within the 2048 entries.
        for (; length - i >= 8; i += 8)
        {
            state ^= Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, i));
            Bounds.Range(i, 8, data.Length);
            state = Unsafe.Add(ref table, (nint)(7 * 256 + (state & 0xFF)))
                ^ Unsafe.Add(ref table, (nint)(6 * 256 + ((state >> 8) & 0xFF)))
                ^ Unsafe.Add(ref table, (nint)(5 * 256 + ((state >> 16) & 0xFF)))
                ^ Unsafe.Add(ref table, (nint)(4 * 256 + ((state >> 24) & 0xFF)))
                ^ Unsafe.Add(ref table, (nint)(3 * 256 + ((state >> 32) & 0xFF)))
                ^ Unsafe.Add(ref table, (nint)(2 * 256 + ((state >> 40) & 0xFF)))
                ^ Unsafe.Add(ref table, (nint)(256 + ((state >> 48) & 0xFF)))
                ^ Unsafe.Add(ref table, (nint)(state >> 56));
        }

        for (; i < length; i++)
        {
            Bounds.Index(i, data.Length);
            state = Unsafe.Add(ref table, (nint)((state ^ Unsafe.Add(ref p, i)) & 0xFF)) ^ (state >> 8);
        }

        return ~state;
    }

    private static ulong[] BuildTables()
    {
        ulong[] tables = new ulong[8 * 256];
        for (int b = 0; b < 256; b++)
        {
            ulong c = (ulong)b;
            for (int bit = 0; bit < 8; bit++)
            {
                c = (c & 1) != 0 ? (c >> 1) ^ Polynomial : c >> 1;
            }

            tables[b] = c;
        }

        for (int k = 1; k < 8; k++)
        {
            for (int b = 0; b < 256; b++)
            {
                ulong previous = tables[((k - 1) * 256) + b];
                tables[(k * 256) + b] = (previous >> 8) ^ tables[(int)(previous & 0xFF)];
            }
        }

        return tables;
    }
}
