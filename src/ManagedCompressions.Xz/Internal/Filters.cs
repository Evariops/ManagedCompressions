using System;
using System.Buffers.Binary;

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
/// A branch filter (BCJ), as liblzma 5.8.4 runs it (<c>simple/*.c</c>): the addresses of a processor's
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

    private static bool Test86MSByte(uint b) => b == 0 || b == 0xFF;

    private static ReadOnlySpan<byte> MaskToBitNumber => [0, 1, 2, 2, 3];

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
            uint b = buffer[i];
            if (b != 0xE8 && b != 0xE9)
            {
                i++;
                continue;
            }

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

            b = buffer[i + 4];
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

/// <summary>The delta filter, as liblzma runs it (<c>delta_decoder.c</c>): each byte, plus the one <c>distance</c> bytes before it.</summary>
internal static class DeltaFilter
{
    /// <summary>Decodes <paramref name="buffer"/> in place, from a history of zeros.</summary>
    public static void Decode(Span<byte> buffer, int distance)
    {
        for (int i = distance; i < buffer.Length; i++)
        {
            buffer[i] += buffer[i - distance];
        }
    }
}
