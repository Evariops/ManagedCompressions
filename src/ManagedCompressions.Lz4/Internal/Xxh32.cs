using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Lz4.Internal;

/// <summary>
/// XXH32 with a seed of zero, the frame format's checksums: the hash <c>System.IO.Hashing.XxHash32</c>
/// computes, as one call or appended to, with its loop over the stripes in one method and the four
/// accumulators in registers.
/// </summary>
/// <remarks>
/// Native AOT compiles System.IO.Hashing's <c>XxHash32</c> with a call for each stripe of sixteen bytes,
/// its accumulators in memory: 2.1 GB/s on a Ryzen 9 7950X, where this loop runs at 10.5 GB/s under
/// either compiler, the bound of its eight multiplications per stripe. Frames of 256 KiB with a content
/// checksum decoded at 1,650 MB/s under Native AOT, four fifths of the time in the checksum.
/// </remarks>
internal sealed class Xxh32
{
    private const uint Prime1 = 0x9E3779B1;
    private const uint Prime2 = 0x85EBCA77;
    private const uint Prime3 = 0xC2B2AE3D;
    private const uint Prime4 = 0x27D4EB2F;
    private const uint Prime5 = 0x165667B1;

    private const int StripeSize = 16;

    private const int CacheLine = 64;

    /// <summary>
    /// How far ahead of the stripes the data is prefetched, on x64 (.NET has no prefetch on Arm64). The
    /// multiplications of a stripe wait on those of the one before, and fill what the processor looks
    /// ahead with: it asks for the next lines too late. 64 MiB hashed on a virtual Xeon at 2.1 GHz: 1,900
    /// MB/s without, 3,200 at 512 bytes ahead, 4,600 at 1,024, 6,100 at 2,048 and at 4,096, near the 6,400
    /// of data in the caches, which loses nothing to it.
    /// </summary>
    private const int PrefetchAhead = 2048;

    // The accumulators' start, seed 0.
    private const uint Start1 = unchecked(Prime1 + Prime2);
    private const uint Start2 = Prime2;
    private const uint Start3 = 0;
    private const uint Start4 = unchecked(0 - Prime1);

    private uint _acc1;
    private uint _acc2;
    private uint _acc3;
    private uint _acc4;

    /// <summary>The bytes appended so far; past the whole stripes, the rest is in <see cref="_held"/>.</summary>
    private ulong _length;

    /// <summary>The bytes appended past the last whole stripe, fewer than sixteen.</summary>
    private readonly byte[] _held = new byte[StripeSize];

    public Xxh32() => Reset();

    /// <summary>Forgets what was appended: the hash of nothing.</summary>
    public void Reset()
    {
        _acc1 = Start1;
        _acc2 = Start2;
        _acc3 = Start3;
        _acc4 = Start4;
        _length = 0;
    }

    /// <summary>Appends <paramref name="data"/> to what the hash covers.</summary>
    public void Append(ReadOnlySpan<byte> data)
    {
        int held = (int)(_length % StripeSize);
        _length += (ulong)data.Length;
        uint acc1 = _acc1;
        uint acc2 = _acc2;
        uint acc3 = _acc3;
        uint acc4 = _acc4;
        if (held != 0)
        {
            int take = Math.Min(StripeSize - held, data.Length);
            data[..take].CopyTo(_held.AsSpan(held));
            if (held + take < StripeSize)
            {
                return;
            }

            Stripes(ref acc1, ref acc2, ref acc3, ref acc4, _held);
            data = data[take..];
        }

        int taken = (int)Stripes(ref acc1, ref acc2, ref acc3, ref acc4, data);
        data[taken..].CopyTo(_held);
        _acc1 = acc1;
        _acc2 = acc2;
        _acc3 = acc3;
        _acc4 = acc4;
    }

    /// <summary>
    /// Whether what was appended ends on a whole stripe: the next bytes may then be taken a stripe at a
    /// time elsewhere, from <see cref="Accumulators"/> (<see cref="Round(Vector128{uint}, Vector128{uint})"/>),
    /// and given back with <see cref="AppendStripes"/>.
    /// </summary>
    public bool AtStripe => _length % StripeSize == 0;

    /// <summary>The bytes appended since <see cref="Reset"/>.</summary>
    public ulong Length => _length;

    /// <summary>The four accumulators, a lane each.</summary>
    public Vector128<uint> Accumulators => Vector128.Create(_acc1, _acc2, _acc3, _acc4);

    /// <summary>
    /// Appends <paramref name="length"/> bytes, whole stripes, taken elsewhere from <see cref="Accumulators"/>
    /// at a stripe's end (<see cref="AtStripe"/>): <paramref name="accumulators"/> after them.
    /// </summary>
    public void AppendStripes(Vector128<uint> accumulators, int length)
    {
        Debug.Assert(AtStripe && length >= 0 && length % StripeSize == 0, "whole stripes, after whole stripes");
        _acc1 = accumulators.GetElement(0);
        _acc2 = accumulators.GetElement(1);
        _acc3 = accumulators.GetElement(2);
        _acc4 = accumulators.GetElement(3);
        _length += (ulong)length;
    }

    /// <summary>
    /// A stripe into the four accumulators at once, a lane each: what <see cref="Stripes"/> computes in
    /// four registers. With AVX-512 a rotation is one instruction, elsewhere two shifts and an or.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> Round(Vector128<uint> accumulators, Vector128<uint> lanes)
    {
        Vector128<uint> sum = accumulators + (lanes * Vector128.Create(Prime2));
        Vector128<uint> rotated = Avx512F.VL.IsSupported ? Avx512F.VL.RotateLeft(sum, 13) : (sum << 13) | (sum >>> 19);
        return rotated * Vector128.Create(Prime1);
    }

    /// <summary>The hash of what was appended since the last <see cref="Reset"/>; more may be appended after.</summary>
    public uint GetCurrentHashAsUInt32()
    {
        uint h = _length >= StripeSize ? Converge(_acc1, _acc2, _acc3, _acc4) : Prime5;
        return Finish(h + (uint)_length, _held.AsSpan(0, (int)(_length % StripeSize)));
    }

    /// <summary>The hash of <paramref name="data"/>.</summary>
    public static uint HashToUInt32(ReadOnlySpan<byte> data)
    {
        uint h = Prime5;
        int taken = 0;
        if (data.Length >= StripeSize)
        {
            uint acc1 = Start1;
            uint acc2 = Start2;
            uint acc3 = Start3;
            uint acc4 = Start4;
            taken = (int)Stripes(ref acc1, ref acc2, ref acc3, ref acc4, data);
            h = Converge(acc1, acc2, acc3, acc4);
        }

        return Finish(h + (uint)data.Length, data[taken..]);
    }

    /// <summary>The whole stripes of <paramref name="data"/> into the accumulators; the bytes they took.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static nint Stripes(ref uint acc1, ref uint acc2, ref uint acc3, ref uint acc4, ReadOnlySpan<byte> data)
    {
        uint v1 = acc1;
        uint v2 = acc2;
        uint v3 = acc3;
        uint v4 = acc4;
        ref byte start = ref MemoryMarshal.GetReference(data);
        nint length = data.Length;
        nint i = 0;

        // SAFETY: a stripe is read where sixteen bytes are left, the loops' condition. Its lanes are read
        // in the processor's byte order, little-endian wherever the library runs (Platform).
        if (Sse.IsSupported)
        {
            for (; length - i >= PrefetchAhead + CacheLine; i += CacheLine)
            {
                Bounds.Range(i, PrefetchAhead + CacheLine, length);
                ref byte line = ref Unsafe.Add(ref start, i);
                unsafe
                {
                    // An address the collector moves meanwhile prefetches a line for nothing, and reads none.
                    Sse.Prefetch0(Unsafe.AsPointer(ref Unsafe.Add(ref line, PrefetchAhead)));
                }

                Stripe(ref v1, ref v2, ref v3, ref v4, ref line);
                Stripe(ref v1, ref v2, ref v3, ref v4, ref Unsafe.Add(ref line, StripeSize));
                Stripe(ref v1, ref v2, ref v3, ref v4, ref Unsafe.Add(ref line, 2 * StripeSize));
                Stripe(ref v1, ref v2, ref v3, ref v4, ref Unsafe.Add(ref line, 3 * StripeSize));
            }
        }

        for (; length - i >= StripeSize; i += StripeSize)
        {
            Bounds.Range(i, StripeSize, length);
            Stripe(ref v1, ref v2, ref v3, ref v4, ref Unsafe.Add(ref start, i));
        }

        acc1 = v1;
        acc2 = v2;
        acc3 = v3;
        acc4 = v4;
        return i;
    }

    /// <summary>The sixteen bytes at <paramref name="stripe"/> into the accumulators, a lane each.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Stripe(ref uint v1, ref uint v2, ref uint v3, ref uint v4, ref byte stripe)
    {
        v1 = Round(v1, Unsafe.ReadUnaligned<uint>(ref stripe));
        v2 = Round(v2, Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref stripe, 4)));
        v3 = Round(v3, Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref stripe, 8)));
        v4 = Round(v4, Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref stripe, 12)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Round(uint acc, uint lane) => BitOperations.RotateLeft(acc + (lane * Prime2), 13) * Prime1;

    private static uint Converge(uint acc1, uint acc2, uint acc3, uint acc4) =>
        BitOperations.RotateLeft(acc1, 1) + BitOperations.RotateLeft(acc2, 7) + BitOperations.RotateLeft(acc3, 12) + BitOperations.RotateLeft(acc4, 18);

    /// <summary>The last bytes, fewer than a stripe, into <paramref name="h"/>, then the avalanche.</summary>
    private static uint Finish(uint h, ReadOnlySpan<byte> rest)
    {
        int i = 0;
        for (; i + 4 <= rest.Length; i += 4)
        {
            h += BinaryPrimitives.ReadUInt32LittleEndian(rest[i..]) * Prime3;
            h = BitOperations.RotateLeft(h, 17) * Prime4;
        }

        for (; i < rest.Length; i++)
        {
            h += rest[i] * Prime5;
            h = BitOperations.RotateLeft(h, 11) * Prime1;
        }

        h ^= h >> 15;
        h *= Prime2;
        h ^= h >> 13;
        h *= Prime3;
        h ^= h >> 16;
        return h;
    }
}
