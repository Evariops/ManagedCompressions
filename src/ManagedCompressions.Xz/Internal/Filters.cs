using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Xz.Internal;

/// <summary>The filter IDs of the <c>.xz</c> format.</summary>
internal static class FilterId
{
    public const ulong Delta = 0x03;
    public const ulong X86 = 0x04;
    public const ulong PowerPC = 0x05;
    public const ulong IA64 = 0x06;
    public const ulong Arm = 0x07;
    public const ulong ArmThumb = 0x08;
    public const ulong Sparc = 0x09;
    public const ulong Arm64 = 0x0A;
    public const ulong RiscV = 0x0B;
    public const ulong Lzma2 = 0x21;

    /// <summary>From here up, IDs are reserved: <c>LZMA_FILTER_RESERVED_START</c>.</summary>
    public const ulong ReservedStart = 1UL << 62;

    /// <summary>Whether the ID is a branch filter's (BCJ): x86 to RISC-V.</summary>
    public static bool IsBranch(ulong id) => id >= X86 && id <= RiscV;

    /// <summary>The alignment of a branch filter's start offset: its instructions'.</summary>
    public static uint Alignment(ulong id) => id switch
    {
        PowerPC or Arm or Sparc or Arm64 => 4,
        IA64 => 16,
        ArmThumb or RiscV => 2,
        _ => 1,
    };
}

/// <summary>
/// A branch filter (BCJ), as liblzma 5.8.5 runs it (<c>simple/*.c</c>): the addresses of a processor's
/// calls and jumps, made absolute by the encoder so that they repeat, made relative again here. Run
/// over a buffer, it converts every instruction that fits whole and leaves the last bytes as they are.
/// </summary>
internal struct BranchFilter
{
    private readonly ulong _id;
    private uint _position;
    private uint _prevMask;
    private uint _prevPos;

    public BranchFilter(ulong id, uint startOffset)
    {
        _id = id;
        _position = startOffset;
        _prevMask = 0;
        _prevPos = unchecked((uint)-5);
    }

    /// <summary>Converts the instructions of <paramref name="buffer"/> back; the bytes converted, those after them left as they are.</summary>
    public int Decode(Span<byte> buffer)
    {
        int done = _id switch
        {
            FilterId.X86 => X86(buffer, _position, ref _prevMask, ref _prevPos, false),
            FilterId.PowerPC => PowerPC(buffer, _position, false),
            FilterId.IA64 => IA64(buffer, _position, false),
            FilterId.Arm => Arm(buffer, _position, false),
            FilterId.ArmThumb => ArmThumb(buffer, _position, false),
            FilterId.Sparc => Sparc(buffer, _position, false),
            FilterId.Arm64 => Arm64(buffer, _position, false),
            _ => RiscVDecode(buffer, _position),
        };
        _position += (uint)done;
        return done;
    }

    /// <summary>Converts the instructions of <paramref name="buffer"/> for compression; the bytes converted.</summary>
    public int Encode(Span<byte> buffer)
    {
        int done = _id switch
        {
            FilterId.X86 => X86(buffer, _position, ref _prevMask, ref _prevPos, true),
            FilterId.PowerPC => PowerPC(buffer, _position, true),
            FilterId.IA64 => IA64(buffer, _position, true),
            FilterId.Arm => Arm(buffer, _position, true),
            FilterId.ArmThumb => ArmThumb(buffer, _position, true),
            FilterId.Sparc => Sparc(buffer, _position, true),
            FilterId.Arm64 => Arm64(buffer, _position, true),
            _ => RiscVEncode(buffer, _position),
        };
        _position += (uint)done;
        return done;
    }

    private static int RiscVEncode(Span<byte> buffer, uint position)
    {
        if (buffer.Length < 8)
        {
            return 0;
        }

        int size = buffer.Length - 8;
        int i;
        for (i = 0; i <= size; i += 2)
        {
            uint inst = buffer[i];
            if (inst == 0xEF)
            {
                uint b1 = buffer[i + 1];
                if ((b1 & 0x0D) != 0)
                {
                    continue;
                }

                uint b2 = buffer[i + 2];
                uint b3 = buffer[i + 3];
                uint pc = position + (uint)i;
                uint addr = ((b1 & 0xF0) << 8) | ((b2 & 0x0F) << 16) | ((b2 & 0x10) << 7) | ((b2 & 0xE0) >> 4)
                    | ((b3 & 0x7F) << 4) | ((b3 & 0x80) << 13);
                addr += pc;
                buffer[i + 1] = (byte)((b1 & 0x0F) | ((addr >> 13) & 0xF0));
                buffer[i + 2] = (byte)(addr >> 9);
                buffer[i + 3] = (byte)(addr >> 1);
                i += 4 - 2;
            }
            else if ((inst & 0x7F) == 0x17)
            {
                inst |= (uint)buffer[i + 1] << 8;
                inst |= (uint)buffer[i + 2] << 16;
                inst |= (uint)buffer[i + 3] << 24;
                if ((inst & 0xE80) != 0)
                {
                    uint inst2 = BinaryPrimitives.ReadUInt32LittleEndian(buffer[(i + 4)..]);
                    if ((((inst << 8) ^ (inst2 - 3)) & 0xF8003) != 0)
                    {
                        i += 6 - 2;
                        continue;
                    }

                    uint addr = inst & 0xFFFFF000;
                    addr += (inst2 >> 20) - ((inst2 >> 19) & 0x1000);
                    addr += position + (uint)i;
                    inst = 0x17 | (2 << 7) | (inst2 << 12);
                    BinaryPrimitives.WriteUInt32LittleEndian(buffer[i..], inst);
                    BinaryPrimitives.WriteUInt32BigEndian(buffer[(i + 4)..], addr);
                }
                else
                {
                    uint fakeRs1 = inst >> 27;
                    if ((uint)((inst - 0x3117) << 18) >= (fakeRs1 & 0x1D))
                    {
                        i += 4 - 2;
                        continue;
                    }

                    uint fakeAddr = BinaryPrimitives.ReadUInt32LittleEndian(buffer[(i + 4)..]);
                    uint fakeInst2 = (inst >> 12) | (fakeAddr << 20);
                    inst = 0x17 | (fakeRs1 << 7) | (fakeAddr & 0xFFFFF000);
                    BinaryPrimitives.WriteUInt32LittleEndian(buffer[i..], inst);
                    BinaryPrimitives.WriteUInt32LittleEndian(buffer[(i + 4)..], fakeInst2);
                }

                i += 8 - 2;
            }
        }

        return i;
    }

    private static bool Test86MSByte(uint b) => b == 0 || b == 0xFF;

    private static ReadOnlySpan<byte> MaskToBitNumber => [0, 1, 2, 2, 3];

    // liblzma's x86_code up to 5.8.4: 5.8.5 wrote it anew, for the same bytes.
    private static int X86(Span<byte> buffer, uint position, ref uint prevMaskRef, ref uint prevPosRef, bool encode)
    {
        if (buffer.Length < 5)
        {
            return 0;
        }

        uint prevMask = prevMaskRef;
        uint prevPos = prevPosRef;
        if (position - prevPos > 5)
        {
            prevPos = position - 5;
        }

        int limit = buffer.Length - 5;
        int i = 0;
        while (i <= limit)
        {
            // The next call or jump opcode, searched for many bytes at a time: the bytes before it change
            // nothing, of the buffer or of the state.
            int found = buffer[i..(limit + 1)].IndexOfAny((byte)0xE8, (byte)0xE9);
            if (found < 0)
            {
                i = limit + 1;
                break;
            }

            i += found;
            uint offset = position + (uint)i - prevPos;
            prevPos = position + (uint)i;
            if (offset > 5)
            {
                prevMask = 0;
            }
            else
            {
                for (uint k = 0; k < offset; k++)
                {
                    prevMask &= 0x77;
                    prevMask <<= 1;
                }
            }

            uint b = buffer[i + 4];
            if (Test86MSByte(b) && (prevMask >> 1) <= 4 && (prevMask >> 1) != 3)
            {
                uint src = (b << 24) | ((uint)buffer[i + 3] << 16) | ((uint)buffer[i + 2] << 8) | buffer[i + 1];
                uint dest;
                while (true)
                {
                    dest = encode ? src + (position + (uint)i + 5) : src - (position + (uint)i + 5);
                    if (prevMask == 0)
                    {
                        break;
                    }

                    int bit = MaskToBitNumber[(int)(prevMask >> 1)];
                    b = (byte)(dest >> (24 - (bit * 8)));
                    if (!Test86MSByte(b))
                    {
                        break;
                    }

                    src = dest ^ ((1u << (32 - (bit * 8))) - 1);
                }

                buffer[i + 4] = (byte)~(((dest >> 24) & 1) - 1);
                buffer[i + 3] = (byte)(dest >> 16);
                buffer[i + 2] = (byte)(dest >> 8);
                buffer[i + 1] = (byte)dest;
                i += 5;
                prevMask = 0;
            }
            else
            {
                i++;
                prevMask |= 1;
                if (Test86MSByte(b))
                {
                    prevMask |= 0x10;
                }
            }
        }

        prevMaskRef = prevMask;
        prevPosRef = prevPos;
        return i;
    }

    private static int PowerPC(Span<byte> buffer, uint position, bool encode)
    {
        int size = buffer.Length & ~3;
        int i;
        for (i = 0; i < size; i += 4)
        {
            if ((buffer[i] >> 2) == 0x12 && (buffer[i + 3] & 3) == 1)
            {
                uint src = (((uint)buffer[i] & 3) << 24) | ((uint)buffer[i + 1] << 16) | ((uint)buffer[i + 2] << 8) | ((uint)buffer[i + 3] & ~3u);
                uint dest = encode ? position + (uint)i + src : src - (position + (uint)i);
                buffer[i] = (byte)(0x48 | ((dest >> 24) & 0x03));
                buffer[i + 1] = (byte)(dest >> 16);
                buffer[i + 2] = (byte)(dest >> 8);
                buffer[i + 3] = (byte)((buffer[i + 3] & 0x03u) | dest);
            }
        }

        return i;
    }

    private static ReadOnlySpan<byte> IA64BranchTable =>
    [
        0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0,
        4, 4, 6, 6, 0, 0, 7, 7,
        4, 4, 0, 0, 4, 4, 0, 0,
    ];

    private static int IA64(Span<byte> buffer, uint position, bool encode)
    {
        int size = buffer.Length & ~15;
        int i;
        for (i = 0; i < size; i += 16)
        {
            uint mask = IA64BranchTable[buffer[i] & 0x1F];
            int bitPos = 5;
            for (int slot = 0; slot < 3; slot++, bitPos += 41)
            {
                if (((mask >> slot) & 1) == 0)
                {
                    continue;
                }

                int bytePos = bitPos >> 3;
                int bitRes = bitPos & 7;
                ulong instruction = 0;
                for (int j = 0; j < 6; j++)
                {
                    instruction += (ulong)buffer[i + j + bytePos] << (8 * j);
                }

                ulong instNorm = instruction >> bitRes;
                if (((instNorm >> 37) & 0xF) == 0x5 && ((instNorm >> 9) & 0x7) == 0)
                {
                    uint src = (uint)((instNorm >> 13) & 0xFFFFF);
                    src |= (uint)((instNorm >> 36) & 1) << 20;
                    src <<= 4;
                    uint dest = encode ? position + (uint)i + src : src - (position + (uint)i);
                    dest >>= 4;
                    instNorm &= ~((ulong)0x8FFFFF << 13);
                    instNorm |= (ulong)(dest & 0xFFFFF) << 13;
                    instNorm |= (ulong)(dest & 0x100000) << (36 - 20);
                    instruction &= (1u << bitRes) - 1;
                    instruction |= instNorm << bitRes;
                    for (int j = 0; j < 6; j++)
                    {
                        buffer[i + j + bytePos] = (byte)(instruction >> (8 * j));
                    }
                }
            }
        }

        return i;
    }

    private static int Arm(Span<byte> buffer, uint position, bool encode)
    {
        int size = buffer.Length & ~3;
        int i;
        for (i = 0; i < size; i += 4)
        {
            if (buffer[i + 3] == 0xEB)
            {
                uint src = ((uint)buffer[i + 2] << 16) | ((uint)buffer[i + 1] << 8) | buffer[i];
                src <<= 2;
                uint dest = encode ? position + (uint)i + 8 + src : src - (position + (uint)i + 8);
                dest >>= 2;
                buffer[i + 2] = (byte)(dest >> 16);
                buffer[i + 1] = (byte)(dest >> 8);
                buffer[i] = (byte)dest;
            }
        }

        return i;
    }

    private static int ArmThumb(Span<byte> buffer, uint position, bool encode)
    {
        if (buffer.Length < 4)
        {
            return 0;
        }

        int size = buffer.Length - 4;
        int i;
        for (i = 0; i <= size; i += 2)
        {
            if ((buffer[i + 1] & 0xF8) == 0xF0 && (buffer[i + 3] & 0xF8) == 0xF8)
            {
                uint src = (((uint)buffer[i + 1] & 7) << 19) | ((uint)buffer[i] << 11) | (((uint)buffer[i + 3] & 7) << 8) | buffer[i + 2];
                src <<= 1;
                uint dest = encode ? position + (uint)i + 4 + src : src - (position + (uint)i + 4);
                dest >>= 1;
                buffer[i + 1] = (byte)(0xF0 | ((dest >> 19) & 0x7));
                buffer[i] = (byte)(dest >> 11);
                buffer[i + 3] = (byte)(0xF8 | ((dest >> 8) & 0x7));
                buffer[i + 2] = (byte)dest;
                i += 2;
            }
        }

        return i;
    }

    private static int Sparc(Span<byte> buffer, uint position, bool encode)
    {
        int size = buffer.Length & ~3;
        int i;
        for (i = 0; i < size; i += 4)
        {
            if ((buffer[i] == 0x40 && (buffer[i + 1] & 0xC0) == 0x00) || (buffer[i] == 0x7F && (buffer[i + 1] & 0xC0) == 0xC0))
            {
                uint src = BinaryPrimitives.ReadUInt32BigEndian(buffer[i..]);
                src <<= 2;
                uint dest = encode ? position + (uint)i + src : src - (position + (uint)i);
                dest >>= 2;
                dest = (((0 - ((dest >> 22) & 1)) << 22) & 0x3FFFFFFF) | (dest & 0x3FFFFF) | 0x40000000;
                BinaryPrimitives.WriteUInt32BigEndian(buffer[i..], dest);
            }
        }

        return i;
    }

    private static int Arm64(Span<byte> buffer, uint position, bool encode)
    {
        int size = buffer.Length & ~3;
        int i;
        for (i = 0; i < size; i += 4)
        {
            uint pc = position + (uint)i;
            uint instr = BinaryPrimitives.ReadUInt32LittleEndian(buffer[i..]);
            if ((instr >> 26) == 0x25)
            {
                // BL: a 26-bit offset in instructions.
                uint src = instr;
                pc >>= 2;
                if (!encode)
                {
                    pc = 0u - pc;
                }

                BinaryPrimitives.WriteUInt32LittleEndian(buffer[i..], 0x94000000 | ((src + pc) & 0x03FFFFFF));
            }
            else if ((instr & 0x9F000000) == 0x90000000)
            {
                // ADRP: converted only when its page offset is within +/-512 MiB.
                uint src = ((instr >> 29) & 3) | ((instr >> 3) & 0x001FFFFC);
                if (((src + 0x00020000) & 0x001C0000) != 0)
                {
                    continue;
                }

                instr &= 0x9000001F;
                pc >>= 12;
                if (!encode)
                {
                    pc = 0u - pc;
                }

                uint dest = src + pc;
                instr |= (dest & 3) << 29;
                instr |= (dest & 0x0003FFFC) << 3;
                instr |= (0u - (dest & 0x00020000)) & 0x00E00000;
                BinaryPrimitives.WriteUInt32LittleEndian(buffer[i..], instr);
            }
        }

        return i;
    }

    private static int RiscVDecode(Span<byte> buffer, uint position)
    {
        if (buffer.Length < 8)
        {
            return 0;
        }

        int size = buffer.Length - 8;
        int i;
        for (i = 0; i <= size; i += 2)
        {
            uint inst = buffer[i];
            if (inst == 0xEF)
            {
                // JAL with rd x1 or x5.
                uint b1 = buffer[i + 1];
                if ((b1 & 0x0D) != 0)
                {
                    continue;
                }

                uint b2 = buffer[i + 2];
                uint b3 = buffer[i + 3];
                uint pc = position + (uint)i;
                uint addr = ((b1 & 0xF0) << 13) | (b2 << 9) | (b3 << 1);
                addr -= pc;
                buffer[i + 1] = (byte)((b1 & 0x0F) | ((addr >> 8) & 0xF0));
                buffer[i + 2] = (byte)(((addr >> 16) & 0x0F) | ((addr >> 7) & 0x10) | ((addr << 4) & 0xE0));
                buffer[i + 3] = (byte)(((addr >> 4) & 0x7F) | ((addr >> 13) & 0x80));
                i += 4 - 2;
            }
            else if ((inst & 0x7F) == 0x17)
            {
                // AUIPC, and the instruction after it.
                uint inst2;
                inst |= (uint)buffer[i + 1] << 8;
                inst |= (uint)buffer[i + 2] << 16;
                inst |= (uint)buffer[i + 3] << 24;
                if ((inst & 0xE80) != 0)
                {
                    inst2 = BinaryPrimitives.ReadUInt32LittleEndian(buffer[(i + 4)..]);
                    if ((((inst << 8) ^ (inst2 - 3)) & 0xF8003) != 0)
                    {
                        i += 6 - 2;
                        continue;
                    }

                    uint addr = inst & 0xFFFFF000;
                    addr += inst2 >> 20;
                    inst = 0x17 | (2 << 7) | (inst2 << 12);
                    inst2 = addr;
                }
                else
                {
                    uint inst2Rs1 = inst >> 27;
                    if ((uint)((inst - 0x3117) << 18) >= (inst2Rs1 & 0x1D))
                    {
                        i += 4 - 2;
                        continue;
                    }

                    uint addr = BinaryPrimitives.ReadUInt32BigEndian(buffer[(i + 4)..]);
                    addr -= position + (uint)i;
                    inst2 = (inst >> 12) | (addr << 20);
                    inst = 0x17 | (inst2Rs1 << 7) | ((addr + 0x800) & 0xFFFFF000);
                }

                BinaryPrimitives.WriteUInt32LittleEndian(buffer[i..], inst);
                BinaryPrimitives.WriteUInt32LittleEndian(buffer[(i + 4)..], inst2);
                i += 8 - 2;
            }
        }

        return i;
    }
}

/// <summary>
/// The delta filter, as liblzma runs it (<c>delta_decoder.c</c>): each byte, plus the one <c>distance</c>
/// bytes before it. A chain through memory a byte at a time; here sixteen bytes at a time.
/// </summary>
/// <remarks>
/// From a distance of 16, the sixteen bytes <c>distance</c> back are all decoded already: one vector
/// add. Below it, a vector holds several links of each chain: a prefix sum with a stride of
/// <c>distance</c> lanes (shifts by 1, 2, 4 and 8 strides, those under 16 lanes), then the last decoded
/// byte of each chain, from the vector before, added to every lane of that chain.
/// </remarks>
internal static class DeltaFilter
{
    /// <summary>Decodes <paramref name="buffer"/> in place, from a history of zeros.</summary>
    public static void Decode(Span<byte> buffer, int distance) => Decode(buffer, distance, default);

    /// <summary>
    /// Decodes <paramref name="buffer"/> in place after <paramref name="history"/>, the
    /// <paramref name="distance"/> bytes decoded before it, oldest first; empty for zeros.
    /// </summary>
    public static void Decode(Span<byte> buffer, int distance, ReadOnlySpan<byte> history)
    {
        Debug.Assert(distance is >= 1 and <= 256 && (history.IsEmpty || history.Length == distance), "a distance of 1 to 256 and its history");
        int i = 0;
        if (buffer.Length >= Vector128<byte>.Count)
        {
            if (distance >= Vector128<byte>.Count)
            {
                i = DecodeWide(buffer, distance, history);
            }
            else if (Ssse3.IsSupported || AdvSimd.Arm64.IsSupported)
            {
                i = DecodeNarrow(buffer, distance, history);
            }
        }

        // The rest, a byte at a time.
        for (; i < buffer.Length; i++)
        {
            buffer[i] += i >= distance ? buffer[i - distance] : history.IsEmpty ? (byte)0 : history[i];
        }
    }

    /// <summary>A distance of 16 or more: the bytes it reaches are decoded, sixteen added at once. Where it stopped.</summary>
    private static int DecodeWide(Span<byte> buffer, int distance, ReadOnlySpan<byte> history)
    {
        int head = Math.Min(distance, buffer.Length);
        if (!history.IsEmpty)
        {
            for (int k = 0; k < head; k++)
            {
                buffer[k] += history[k];
            }
        }

        ref byte b = ref MemoryMarshal.GetReference(buffer);
        int i = head;
        for (; i <= buffer.Length - Vector128<byte>.Count; i += Vector128<byte>.Count)
        {
            // SAFETY: both 16-byte ranges lie in the buffer, the one read wholly before the one written.
            Bounds.Range(i, Vector128<byte>.Count, buffer.Length);
            Bounds.Range(i - distance, Vector128<byte>.Count, i);
            Vector128<byte> sum = Vector128.LoadUnsafe(ref b, (nuint)i) + Vector128.LoadUnsafe(ref b, (nuint)(i - distance));
            sum.StoreUnsafe(ref b, (nuint)i);
        }

        return i;
    }

    /// <summary>A distance under 16: prefix sums with its stride, carried from vector to vector. Where it stopped.</summary>
    private static int DecodeNarrow(Span<byte> buffer, int distance, ReadOnlySpan<byte> history)
    {
        // The decoded vector before the first: the history in its last lanes, the ones the carry reads.
        Span<byte> last = stackalloc byte[Vector128<byte>.Count];
        last.Clear();
        history.CopyTo(last[(Vector128<byte>.Count - distance)..]);
        Vector128<byte> previous = Vector128.Create((ReadOnlySpan<byte>)last);

        ReadOnlySpan<byte> shifts = ShiftIndexes;
        Vector128<byte> shift1 = Vector128.Create(shifts.Slice(Math.Min(distance, 16) * 16, 16));
        Vector128<byte> shift2 = Vector128.Create(shifts.Slice(Math.Min(2 * distance, 16) * 16, 16));
        Vector128<byte> shift4 = Vector128.Create(shifts.Slice(Math.Min(4 * distance, 16) * 16, 16));
        Vector128<byte> shift8 = Vector128.Create(shifts.Slice(Math.Min(8 * distance, 16) * 16, 16));
        Vector128<byte> carry = Vector128.Create(CarryIndexes.Slice(distance * 16, 16));

        ref byte b = ref MemoryMarshal.GetReference(buffer);
        int i = 0;
        for (; i <= buffer.Length - Vector128<byte>.Count; i += Vector128<byte>.Count)
        {
            // SAFETY: the sixteen bytes lie in the buffer.
            Bounds.Range(i, Vector128<byte>.Count, buffer.Length);
            Vector128<byte> v = Vector128.LoadUnsafe(ref b, (nuint)i);
            v += Lookup(v, shift1);
            v += Lookup(v, shift2);
            v += Lookup(v, shift4);
            v += Lookup(v, shift8);
            v += Lookup(previous, carry);
            v.StoreUnsafe(ref b, (nuint)i);
            previous = v;
        }

        return i;
    }

    /// <summary>The lanes <paramref name="indexes"/> names, zero for an index with its high bit set.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Lookup(Vector128<byte> v, Vector128<byte> indexes) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.VectorTableLookup(v, indexes) : Ssse3.Shuffle(v, indexes);

    /// <summary>For each shift of 0 to 16 lanes, the indexes that move a vector up by it, zeros in: 0x80 for none.</summary>
    private static ReadOnlySpan<byte> ShiftIndexes =>
    [
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
        0x80, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14,
        0x80, 0x80, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13,
        0x80, 0x80, 0x80, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12,
        0x80, 0x80, 0x80, 0x80, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11,
        0x80, 0x80, 0x80, 0x80, 0x80, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10,
        0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9,
        0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0, 1, 2, 3, 4, 5, 6, 7, 8,
        0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0, 1, 2, 3, 4, 5, 6, 7,
        0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0, 1, 2, 3, 4, 5, 6,
        0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0, 1, 2, 3, 4, 5,
        0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0, 1, 2, 3, 4,
        0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0, 1, 2, 3,
        0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0, 1, 2,
        0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0, 1,
        0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0,
        0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80,
    ];

    /// <summary>
    /// For each distance under 16, the lane of the vector before that ends each lane's chain:
    /// <c>16 - distance + lane % distance</c> (row 0 unused).
    /// </summary>
    private static ReadOnlySpan<byte> CarryIndexes =>
    [
        0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80,
        15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15,
        14, 15, 14, 15, 14, 15, 14, 15, 14, 15, 14, 15, 14, 15, 14, 15,
        13, 14, 15, 13, 14, 15, 13, 14, 15, 13, 14, 15, 13, 14, 15, 13,
        12, 13, 14, 15, 12, 13, 14, 15, 12, 13, 14, 15, 12, 13, 14, 15,
        11, 12, 13, 14, 15, 11, 12, 13, 14, 15, 11, 12, 13, 14, 15, 11,
        10, 11, 12, 13, 14, 15, 10, 11, 12, 13, 14, 15, 10, 11, 12, 13,
        9, 10, 11, 12, 13, 14, 15, 9, 10, 11, 12, 13, 14, 15, 9, 10,
        8, 9, 10, 11, 12, 13, 14, 15, 8, 9, 10, 11, 12, 13, 14, 15,
        7, 8, 9, 10, 11, 12, 13, 14, 15, 7, 8, 9, 10, 11, 12, 13,
        6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 6, 7, 8, 9, 10, 11,
        5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 5, 6, 7, 8, 9,
        4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 4, 5, 6, 7,
        3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 3, 4, 5,
        2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 2, 3,
        1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 1,
    ];
}

/// <summary>
/// The filters before LZMA2, undone as LZMA2's output arrives, as liblzma chains them: each branch
/// filter holds back the last bytes it cannot convert yet, until more arrive or the block ends, and
/// the delta filter keeps its 256 bytes of history.
/// </summary>
internal sealed class FilterPipeline
{
    /// <summary>The most LZMA2 output pushed at once.</summary>
    public const int PieceSize = 1 << 16;

    /// <summary>Room past a piece for the bytes a branch filter holds back: IA-64's bundles are 16 bytes.</summary>
    private const int Room = PieceSize + 64;

    /// <summary>Each stage's buffer, allocated the first time a block has that many filters.</summary>
    private readonly byte[]?[] _buffers = new byte[3][];
    private readonly int[] _carry = new int[3];
    private readonly int[] _done = new int[3];
    private readonly int[] _total = new int[3];
    private readonly BranchFilter[] _branch = new BranchFilter[3];
    private readonly ulong[] _ids = new ulong[3];
    private readonly DeltaState?[] _delta = new DeltaState[3];
    private int _count;

    /// <summary>The output not taken yet, in the last stage's buffer.</summary>
    private int _outStart;
    private int _outEnd;
    private byte[] _out = [];

    /// <summary>The filters of <paramref name="block"/>, in the order they are undone: the one before LZMA2 first.</summary>
    public void Start(in BlockHeader block)
    {
        _count = block.FilterCount - 1;
        for (int s = 0; s < _count; s++)
        {
            int i = block.FilterCount - 2 - s;
            _ids[s] = block.Ids[i];
            _carry[s] = 0;
            _buffers[s] ??= new byte[Room];
            if (block.Ids[i] == FilterId.Delta)
            {
                (_delta[s] ??= new DeltaState()).Start((int)block.Values[i]);
            }
            else
            {
                _branch[s] = new BranchFilter(block.Ids[i], block.Values[i]);
            }
        }

        _encode = false;
        _outStart = _outEnd = 0;
        _heldLast = 0;
    }

    /// <summary>The filters before LZMA2 at compression, in the order they apply: the block header's.</summary>
    public void StartEncode(ReadOnlySpan<XzFilter> filters)
    {
        _count = filters.Length;
        for (int s = 0; s < _count; s++)
        {
            _ids[s] = filters[s].Id;
            _carry[s] = 0;
            _buffers[s] ??= new byte[Room];
            if (filters[s].Id == FilterId.Delta)
            {
                (_delta[s] ??= new DeltaState()).Start((int)filters[s].Value);
            }
            else
            {
                _branch[s] = new BranchFilter(filters[s].Id, filters[s].Value);
            }
        }

        _outStart = _outEnd = 0;
        _heldLast = 0;
        _encode = true;
    }

    /// <summary>Whether the filters run for compression.</summary>
    private bool _encode;

    /// <summary>The output not taken yet.</summary>
    public ReadOnlySpan<byte> Output => _out.AsSpan(_outStart, _outEnd - _outStart);

    /// <summary>Takes <paramref name="count"/> bytes of the output.</summary>
    public void Take(int count) => _outStart += count;

    /// <summary>
    /// Undoes the filters over <paramref name="piece"/>, at most <see cref="PieceSize"/> bytes, once the
    /// output before is taken; at the block's end, <paramref name="final"/>, with what each filter held back.
    /// </summary>
    public void Push(ReadOnlySpan<byte> piece, bool final)
    {
        Settle();
        ReadOnlySpan<byte> input = piece;
        for (int s = 0; s < _count; s++)
        {
            byte[] buffer = _buffers[s]!;
            int carry = _carry[s];
            input.CopyTo(buffer.AsSpan(carry));
            int total = carry + input.Length;
            int done;
            if (_ids[s] == FilterId.Delta)
            {
                if (_encode)
                {
                    _delta[s]!.Encode(buffer.AsSpan(carry, input.Length));
                }
                else
                {
                    _delta[s]!.Decode(buffer.AsSpan(carry, input.Length));
                }

                done = total;
            }
            else
            {
                done = _encode ? _branch[s].Encode(buffer.AsSpan(0, total)) : _branch[s].Decode(buffer.AsSpan(0, total));
                if (final)
                {
                    done = total;
                }
            }

            _done[s] = done;
            _total[s] = total;
            input = buffer.AsSpan(0, done);
        }

        // The last stage's output stays in its buffer until taken; the others' held-back bytes move
        // to the start of theirs.
        for (int s = 0; s < _count - 1; s++)
        {
            int held = _total[s] - _done[s];
            _buffers[s]!.AsSpan(_done[s], held).CopyTo(_buffers[s]!);
            _carry[s] = held;
        }

        int last = _count - 1;
        _out = _buffers[last]!;
        _outStart = 0;
        _outEnd = _done[last];
        _carry[last] = 0;
        _heldLast = _total[last] - _done[last];
    }

    /// <summary>The bytes the last stage held back, still after its output in its buffer.</summary>
    private int _heldLast;

    /// <summary>Once the output is taken, moves the last stage's held-back bytes to the start of its buffer.</summary>
    public void Settle()
    {
        if (_count == 0 || _outStart < _outEnd)
        {
            return;
        }

        int last = _count - 1;
        if (_heldLast > 0)
        {
            _buffers[last]!.AsSpan(_outEnd, _heldLast).CopyTo(_buffers[last]!);
        }

        _carry[last] = _heldLast;
        _heldLast = 0;
        _outStart = _outEnd = 0;
    }
}

/// <summary>
/// The delta filter's state across pieces, liblzma's <c>lzma_delta_coder</c>: the last
/// <c>distance</c> bytes before the next piece, oldest first (liblzma keeps them in a ring).
/// </summary>
internal sealed class DeltaState
{
    private readonly byte[] _history = new byte[256];
    private int _distance;

    public void Start(int distance)
    {
        _distance = distance;
        Array.Clear(_history);
    }

    /// <summary>Encodes <paramref name="buffer"/> in place: <c>encode_in_place</c>.</summary>
    public void Encode(Span<byte> buffer)
    {
        int distance = _distance;
        Span<byte> history = _history.AsSpan(0, distance);

        // The next piece's history, from the bytes as they are before encoding.
        Span<byte> next = stackalloc byte[256];
        Keep(history, buffer, next[..distance]);

        // From the end, so that each byte is taken off one not encoded yet.
        for (int i = buffer.Length - 1; i >= distance; i--)
        {
            buffer[i] -= buffer[i - distance];
        }

        for (int i = Math.Min(distance, buffer.Length) - 1; i >= 0; i--)
        {
            buffer[i] -= history[i];
        }

        next[..distance].CopyTo(history);
    }

    /// <summary>Decodes <paramref name="buffer"/> in place: <c>decode_buffer</c>.</summary>
    public void Decode(Span<byte> buffer)
    {
        Span<byte> history = _history.AsSpan(0, _distance);
        DeltaFilter.Decode(buffer, _distance, history);
        Keep(history, buffer, history);
    }

    /// <summary>The last <c>distance</c> bytes of <paramref name="history"/> then <paramref name="piece"/>, into <paramref name="into"/>.</summary>
    private static void Keep(ReadOnlySpan<byte> history, ReadOnlySpan<byte> piece, Span<byte> into)
    {
        int distance = history.Length;
        if (piece.Length >= distance)
        {
            piece[^distance..].CopyTo(into);
            return;
        }

        // Fewer bytes than the distance: the history's newest ones first, moved down (a move, which
        // allows into and history to be the same), then the piece.
        history[piece.Length..].CopyTo(into);
        piece.CopyTo(into[(distance - piece.Length)..]);
    }
}

/// <summary>The delta filter at compression: each byte, less the one <c>distance</c> bytes before it.</summary>
internal static class DeltaEncoder
{
    /// <summary>Encodes <paramref name="buffer"/> in place, from a history of zeros: <c>encode_in_place</c>.</summary>
    public static void Encode(Span<byte> buffer, int distance)
    {
        for (int i = buffer.Length - 1; i >= distance; i--)
        {
            buffer[i] -= buffer[i - distance];
        }
    }
}
