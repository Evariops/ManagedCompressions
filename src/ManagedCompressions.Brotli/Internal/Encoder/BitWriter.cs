using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace ManagedCompressions.Brotli.Internal;

/// <summary>
/// brotli's bit writer (<c>c/enc/write_bits.h</c>): bits appended least significant first, at a bit
/// position into a byte array, by a 64-bit store at the byte of the position.
/// </summary>
/// <remarks>
/// A write ORs into the byte at the position and stores the seven next bytes, which it overwrites with
/// zeros and the bits that spill into them: the storage must have eight bytes of room past the last bit,
/// and the bytes past the position hold nothing that is kept, exactly as in brotli, whose code reads
/// back <c>storage[pos &gt;&gt; 3]</c> and rewinds and rewrites bits in place.
/// </remarks>
internal static unsafe class BitWriter
{
    /// <summary>Writes the <paramref name="count"/> low bits of <paramref name="bits"/>, at most 56.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Write(int count, ulong bits, ref int position, byte* storage)
    {
        byte* p = storage + (position >> 3);
        ulong v = *p;
        v |= bits << (position & 7);
        Unsafe.WriteUnaligned(p, v);
        position += count;
    }

    /// <summary>
    /// The codes of <paramref name="length"/> literals, as <see cref="Write"/> writes them one by one, of
    /// at most 15 bits each, through a 64-bit accumulator: the same bytes, and the same zeros past the
    /// position.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int WriteLiterals(byte* input, nuint length, byte* depth, ushort* bits, int position, byte* storage)
    {
        int pos = position;
        byte* p = storage + (pos >> 3);
        int used = pos & 7;

        // The bits of the position's byte past the position are zeros, as every write leaves them.
        ulong acc = *p;
        byte* end = input + length;
        for (; input < end; input++)
        {
            nuint literal = *input;
            acc |= (ulong)bits[literal] << used;
            used += depth[literal];
            if (used >= 48)
            {
                Unsafe.WriteUnaligned(p, acc);
                int full = used >> 3;
                p += full;
                acc >>= full << 3;
                used &= 7;
            }
        }

        Unsafe.WriteUnaligned(p, acc);
        return (int)((p - storage) << 3) + used;
    }

    /// <summary>Writes a literal's code into a <see cref="BitSink"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void WriteLiteral(ref BitSink sink, nuint literal, byte* depth, ushort* bits) => sink.Write(depth[literal], bits[literal]);

    /// <summary>
    /// Codes combined for the loops that write them: each code's bits, with its depth from bit 16, so that a
    /// symbol is one load. Sixteen at a time.
    /// </summary>
    public static void CombineCodes(byte* depth, ushort* bits, uint* codes, int count)
    {
        int i = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            for (; i + 16 <= count; i += 16)
            {
                (Vector128<ushort> depthLow, Vector128<ushort> depthHigh) = Vector128.Widen(Vector128.Load(depth + i));
                (Vector128<uint> d0, Vector128<uint> d1) = Vector128.Widen(depthLow);
                (Vector128<uint> d2, Vector128<uint> d3) = Vector128.Widen(depthHigh);
                (Vector128<uint> b0, Vector128<uint> b1) = Vector128.Widen(Vector128.Load(bits + i));
                (Vector128<uint> b2, Vector128<uint> b3) = Vector128.Widen(Vector128.Load(bits + i + 8));
                (b0 | (d0 << 16)).Store(codes + i);
                (b1 | (d1 << 16)).Store(codes + i + 4);
                (b2 | (d2 << 16)).Store(codes + i + 8);
                (b3 | (d3 << 16)).Store(codes + i + 12);
            }
        }

        for (; i < count; ++i)
        {
            codes[i] = bits[i] | ((uint)depth[i] << 16);
        }
    }

    /// <summary>
    /// The codes of the 256 literals for <see cref="WriteRun"/>: each code's bits, and its depth in each
    /// byte from bit 32. Eight at a time.
    /// </summary>
    public static void CombineLiteralCodes(byte* depth, ushort* bits, ulong* codes)
    {
        // By halves where that is the width of a vector: .NET shuffles a wider one there a byte at a time.
        if (!Vector256.IsHardwareAccelerated)
        {
            Vector128<byte> firstFour = Vector128.Create((byte)0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3);
            Vector128<byte> lastFour = Vector128.Create((byte)4, 4, 4, 4, 5, 5, 5, 5, 6, 6, 6, 6, 7, 7, 7, 7);
            for (int i = 0; i < 256; i += 8)
            {
                Vector128<ushort> eight = Vector128.Load(bits + i);
                Vector128<byte> depths = Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(depth + i)).AsByte();
                CombineFour(Vector128.WidenLower(eight), Vector128.Shuffle(depths, firstFour).AsUInt32(), codes + i);
                CombineFour(Vector128.WidenUpper(eight), Vector128.Shuffle(depths, lastFour).AsUInt32(), codes + i + 4);
            }

            return;
        }

        Vector256<byte> fourTimes = Vector256.Create((byte)0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 20, 20, 20, 20, 21, 21, 21, 21, 22, 22, 22, 22, 23, 23, 23, 23);
        for (int i = 0; i < 256; i += 8)
        {
            Vector256<uint> b = Vector256.WidenLower(Vector128.Load(bits + i).ToVector256Unsafe());
            Vector256<uint> d = Vector256.Shuffle(Vector256.Create(Unsafe.ReadUnaligned<ulong>(depth + i)).AsByte(), fourTimes).AsUInt32();
            (Vector256.WidenLower(b) | (Vector256.WidenLower(d) << 32)).Store(codes + i);
            (Vector256.WidenUpper(b) | (Vector256.WidenUpper(d) << 32)).Store(codes + i + 4);
        }
    }

    /// <summary>Four of <see cref="CombineLiteralCodes"/>'s, from their bits and their depths.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CombineFour(Vector128<uint> bits, Vector128<uint> depths, ulong* codes)
    {
        (Vector128.WidenLower(bits) | (Vector128.WidenLower(depths) << 32)).Store(codes);
        (Vector128.WidenUpper(bits) | (Vector128.WidenUpper(depths) << 32)).Store(codes + 2);
    }

    /// <summary>
    /// The codes of <paramref name="count"/> literals, of 14 bits at most each: four a write, then those that
    /// remain, none to three, in one write whatever their number, which no processor predicts. Reads up to
    /// three bytes past the literals.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void WriteRun(ref BitSink sink, byte* literals, nuint count, ulong* codes)
    {
        uint sums;
        ulong value;
        for (; count >= 4; count -= 4)
        {
            value = Three(literals, codes, out sums);
            int three = (int)(sums >> 24);
            ulong fourth = codes[literals[3]];
            sink.Write(three + (int)(fourth >> 56), value | ((ulong)(uint)fourth << three));
            literals += 4;
        }

        // The bits that none, one, two or three of them take, a byte of the sums each.
        value = Three(literals, codes, out sums);
        int length = (byte)(sums >> (int)(8 * count));
        sink.Write(length, value & ((1UL << length) - 1));
    }

    /// <summary>Three literals' codes, one above the other, and the bits that the first none, one, two and three take, a byte each.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Three(byte* literals, ulong* codes, out uint sums)
    {
        ulong first = codes[literals[0]];
        ulong second = codes[literals[1]];
        ulong third = codes[literals[2]];
        ulong depths = ((first >> 32) << 8) + ((second >> 32) << 16) + ((third >> 32) << 24);
        sums = (uint)depths;
        return (uint)first | ((ulong)(uint)second << (int)(first >> 56)) | ((ulong)(uint)third << (int)(depths >> 16));
    }

    /// <summary>Clears the byte at a byte-aligned position, brotli's <c>BrotliWriteBitsPrepareStorage</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void PrepareStorage(int position, byte* storage) => storage[position >> 3] = 0;

    /// <summary>Moves to the next byte boundary, and clears the byte there.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void JumpToByteBoundary(ref int position, byte* storage)
    {
        position = (position + 7) & ~7;
        storage[position >> 3] = 0;
    }

    /// <summary>
    /// Moves the position back to <paramref name="newPosition"/>, clearing the bits of its byte that lie
    /// past it, brotli's <c>RewindBitPosition</c>.
    /// </summary>
    public static void Rewind(int newPosition, ref int position, byte* storage)
    {
        int bit = newPosition & 7;
        int mask = (1 << bit) - 1;
        storage[newPosition >> 3] &= (byte)mask;
        position = newPosition;
    }
}

/// <summary>
/// The bits <see cref="BitWriter.Write"/> writes, kept in a 64-bit accumulator that is stored 8 bytes at a
/// time, for the hot loops: the same bytes, and zeros past the position, once <see cref="Finish"/> stores
/// the accumulator. Nothing else may touch the storage between <see cref="BitSink(int, byte*)"/> and
/// <see cref="Finish"/>.
/// </summary>
internal unsafe struct BitSink
{
    private ulong _acc;
    private int _used;
    private byte* _p;

    /// <summary>A sink at the bit <paramref name="position"/> of <paramref name="storage"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public BitSink(int position, byte* storage)
    {
        _p = storage + (position >> 3);
        _used = position & 7;

        // The bits of the position's byte past the position are zeros, as every write leaves them.
        _acc = *_p;
    }

    /// <summary>
    /// Writes the <paramref name="count"/> low bits of <paramref name="bits"/>, at most 56: the
    /// accumulator stored, and the whole bytes left behind, without a branch.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(int count, ulong bits)
    {
        ulong acc = _acc | (bits << _used);
        int used = _used + count;
        Unsafe.WriteUnaligned(_p, acc);
        _p += used >> 3;
        _acc = acc >> (used & ~7);
        _used = used & 7;
    }

    /// <summary>
    /// Stores the accumulator: the bit position past the bits written, in <paramref name="storage"/>, the
    /// sink's. The sink does not keep it, which would take a register in the loops that write.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly int Finish(byte* storage)
    {
        Unsafe.WriteUnaligned(_p, _acc);
        return (int)((_p - storage) << 3) + _used;
    }
}
