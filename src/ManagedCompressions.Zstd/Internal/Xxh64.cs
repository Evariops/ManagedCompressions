using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Zstd.Internal;

/// <summary>
/// XXH64 with a seed of zero, the frames' checksums: the hash <c>System.IO.Hashing.XxHash64</c>
/// computes, as one call or appended to, with its loop over the stripes in one method and the four
/// accumulators in registers.
/// </summary>
/// <remarks>
/// Native AOT compiles System.IO.Hashing's <c>XxHash64</c> at 12 GB/s on a Ryzen 9 7950X, where the JIT
/// runs it at 20 GB/s and this loop runs at 21 GB/s under either compiler. Frames of 256 KiB with a
/// content checksum decoded at 0.91 times libzstd's speed under Native AOT, against 1.01 times without
/// the checksum.
/// </remarks>
internal sealed class Xxh64
{
    private const ulong Prime1 = 0x9E3779B185EBCA87;
    private const ulong Prime2 = 0xC2B2AE3D27D4EB4F;
    private const ulong Prime3 = 0x165667B19E3779F9;
    private const ulong Prime4 = 0x85EBCA77C2B2AE63;
    private const ulong Prime5 = 0x27D4EB2F165667C5;

    private const int StripeSize = 32;

    private const int CacheLine = 64;

    /// <summary>
    /// How far ahead of the stripes the data is prefetched, on x64 (.NET has no prefetch on Arm64), a lane
    /// at a time: the multiplications of a stripe wait on those of the one before, and fill what the
    /// processor looks ahead with, so that it asks for the next lines too late. 64 MiB hashed on a virtual
    /// Xeon at 2.1 GHz: 5,000 MB/s without, 9,100 with, against 12,800 for data in the caches, which
    /// loses nothing to it. Not in <see cref="VectorStripes"/>, whose processors it was not measured on.
    /// </summary>
    private const int PrefetchAhead = 2048;

    // The accumulators' start, seed 0.
    private const ulong Start1 = unchecked(Prime1 + Prime2);
    private const ulong Start2 = Prime2;
    private const ulong Start3 = 0;
    private const ulong Start4 = unchecked(0 - Prime1);

    private ulong _acc1;
    private ulong _acc2;
    private ulong _acc3;
    private ulong _acc4;

    /// <summary>The bytes appended so far; past the whole stripes, the rest is in <see cref="_held"/>.</summary>
    private ulong _length;

    /// <summary>The bytes appended past the last whole stripe, fewer than thirty-two.</summary>
    private readonly byte[] _held = new byte[StripeSize];

    public Xxh64() => Reset();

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
        ulong acc1 = _acc1;
        ulong acc2 = _acc2;
        ulong acc3 = _acc3;
        ulong acc4 = _acc4;
        if (held != 0)
        {
            int take = Math.Min(StripeSize - held, data.Length);
            data[..take].CopyTo(_held.AsSpan(held));
            if (held + take < StripeSize)
            {
                return;
            }

            ScalarStripes(ref acc1, ref acc2, ref acc3, ref acc4, _held);
            data = data[take..];
        }

        int taken = (int)Stripes(ref acc1, ref acc2, ref acc3, ref acc4, data, VectorLanes);
        data[taken..].CopyTo(_held);
        _acc1 = acc1;
        _acc2 = acc2;
        _acc3 = acc3;
        _acc4 = acc4;
    }

    /// <summary>The hash of what was appended since the last <see cref="Reset"/>; more may be appended after.</summary>
    public ulong GetCurrentHashAsUInt64()
    {
        ulong h = _length >= StripeSize ? Converge(_acc1, _acc2, _acc3, _acc4) : Prime5;
        return Finish(h + _length, _held.AsSpan(0, (int)(_length % StripeSize)));
    }

    /// <summary>The hash of <paramref name="data"/>.</summary>
    public static ulong HashToUInt64(ReadOnlySpan<byte> data) => HashToUInt64(data, VectorLanes);

    /// <summary>
    /// The hash of <paramref name="data"/>, its stripes in one vector or not: the tests take both ways
    /// on any processor with AVX-512.
    /// </summary>
    internal static ulong HashToUInt64(ReadOnlySpan<byte> data, bool vector)
    {
        ulong h = Prime5;
        int taken = 0;
        if (data.Length >= StripeSize)
        {
            ulong acc1 = Start1;
            ulong acc2 = Start2;
            ulong acc3 = Start3;
            ulong acc4 = Start4;
            taken = (int)Stripes(ref acc1, ref acc2, ref acc3, ref acc4, data, vector);
            h = Converge(acc1, acc2, acc3, acc4);
        }

        return Finish(h + (ulong)data.Length, data[taken..]);
    }

    /// <summary>
    /// Whether the stripes go through one vector of the four lanes: on AMD's processors with AVX-512,
    /// which multiply 64-bit lanes fast.
    /// </summary>
    /// <remarks>
    /// Each stripe costs, in each lane, a multiply that only depends on the input, then an add, a
    /// rotation and a multiply that depend on the lane: eight multiplies, of which Zen 4 runs one per
    /// cycle, where the lanes' chains take 5 or 6 cycles. In one vector the multiplies are two
    /// (<c>vpmullq</c>, a few cycles on Zen 4) and the chains set the pace: 28 GB/s against 21 GB/s on a
    /// Ryzen 9 7950X. Intel's <c>vpmullq</c> is three micro-ops with a latency of 15 cycles: the chains
    /// would take about 17 cycles per stripe, twice the scalar loop's 8. Hence the vendor test.
    /// </remarks>
    internal static readonly bool VectorLanes = Avx512DQ.VL.IsSupported && IsAmd();

    /// <summary>The whole stripes of <paramref name="data"/> into the accumulators; the bytes they took.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static nint Stripes(ref ulong acc1, ref ulong acc2, ref ulong acc3, ref ulong acc4, ReadOnlySpan<byte> data, bool vector) =>
        vector && Avx512DQ.VL.IsSupported
            ? VectorStripes(ref acc1, ref acc2, ref acc3, ref acc4, data)
            : ScalarStripes(ref acc1, ref acc2, ref acc3, ref acc4, data);

    /// <summary><see cref="ScalarStripes"/> with the four lanes in one vector (see <see cref="VectorLanes"/>).</summary>
    private static nint VectorStripes(ref ulong acc1, ref ulong acc2, ref ulong acc3, ref ulong acc4, ReadOnlySpan<byte> data)
    {
        Vector256<ulong> lanes = Vector256.Create(acc1, acc2, acc3, acc4);
        Vector256<ulong> prime1 = Vector256.Create(Prime1);
        Vector256<ulong> prime2 = Vector256.Create(Prime2);
        ref byte start = ref MemoryMarshal.GetReference(data);
        nint length = data.Length;
        nint i = 0;

        // SAFETY: as in ScalarStripes; the vector's lanes are the stripe's four, in their order.
        for (; length - i >= StripeSize; i += StripeSize)
        {
            Bounds.Range(i, StripeSize, length);
            Vector256<ulong> stripe = Vector256.LoadUnsafe(ref Unsafe.Add(ref start, i)).AsUInt64();
            lanes = Avx512DQ.VL.MultiplyLow(Avx512F.VL.RotateLeft(lanes + Avx512DQ.VL.MultiplyLow(stripe, prime2), 31), prime1);
        }

        acc1 = lanes.GetElement(0);
        acc2 = lanes.GetElement(1);
        acc3 = lanes.GetElement(2);
        acc4 = lanes.GetElement(3);
        return i;
    }

    /// <summary>Whether the processor is AMD's ("AuthenticAMD").</summary>
    private static bool IsAmd()
    {
        if (!X86Base.IsSupported)
        {
            return false;
        }

        (_, int ebx, int ecx, int edx) = X86Base.CpuId(0, 0);
        return ebx == 0x68747541 && edx == 0x69746E65 && ecx == 0x444D4163;
    }

    /// <summary>The whole stripes of <paramref name="data"/> into the accumulators, a lane at a time.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static nint ScalarStripes(ref ulong acc1, ref ulong acc2, ref ulong acc3, ref ulong acc4, ReadOnlySpan<byte> data)
    {
        ulong v1 = acc1;
        ulong v2 = acc2;
        ulong v3 = acc3;
        ulong v4 = acc4;
        ref byte start = ref MemoryMarshal.GetReference(data);
        nint length = data.Length;
        nint i = 0;

        // SAFETY: a stripe is read where thirty-two bytes are left, the loops' condition. Its lanes are
        // read in the processor's byte order, little-endian wherever the library runs (Platform).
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

    /// <summary>The thirty-two bytes at <paramref name="stripe"/> into the accumulators, a lane each.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Stripe(ref ulong v1, ref ulong v2, ref ulong v3, ref ulong v4, ref byte stripe)
    {
        v1 = Round(v1, Unsafe.ReadUnaligned<ulong>(ref stripe));
        v2 = Round(v2, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref stripe, 8)));
        v3 = Round(v3, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref stripe, 16)));
        v4 = Round(v4, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref stripe, 24)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Round(ulong acc, ulong lane) => BitOperations.RotateLeft(acc + (lane * Prime2), 31) * Prime1;

    private static ulong Converge(ulong acc1, ulong acc2, ulong acc3, ulong acc4)
    {
        ulong h = BitOperations.RotateLeft(acc1, 1) + BitOperations.RotateLeft(acc2, 7) + BitOperations.RotateLeft(acc3, 12) + BitOperations.RotateLeft(acc4, 18);
        h = Merge(h, acc1);
        h = Merge(h, acc2);
        h = Merge(h, acc3);
        return Merge(h, acc4);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Merge(ulong h, ulong acc) => ((h ^ Round(0, acc)) * Prime1) + Prime4;

    /// <summary>The last bytes, fewer than a stripe, into <paramref name="h"/>, then the avalanche.</summary>
    private static ulong Finish(ulong h, ReadOnlySpan<byte> rest)
    {
        int i = 0;
        for (; i + 8 <= rest.Length; i += 8)
        {
            h ^= Round(0, BinaryPrimitives.ReadUInt64LittleEndian(rest[i..]));
            h = (BitOperations.RotateLeft(h, 27) * Prime1) + Prime4;
        }

        if (i + 4 <= rest.Length)
        {
            h ^= BinaryPrimitives.ReadUInt32LittleEndian(rest[i..]) * Prime1;
            h = (BitOperations.RotateLeft(h, 23) * Prime2) + Prime3;
            i += 4;
        }

        for (; i < rest.Length; i++)
        {
            h ^= rest[i] * Prime5;
            h = BitOperations.RotateLeft(h, 11) * Prime1;
        }

        h ^= h >> 33;
        h *= Prime2;
        h ^= h >> 29;
        h *= Prime3;
        h ^= h >> 32;
        return h;
    }
}
