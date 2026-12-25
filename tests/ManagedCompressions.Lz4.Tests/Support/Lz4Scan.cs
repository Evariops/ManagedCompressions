using System;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>
/// What the tests and the fuzzing read of LZ4 data without decoding it: where the decoder and lz4
/// differ by design, and lz4's error codes.
/// </summary>
internal static class Lz4Scan
{
    /// <summary><c>LZ4F_errorCodes</c>, as <c>LZ4F_getErrorCode</c> numbers them, as the decoder names them.</summary>
    public static Lz4Error FromLz4(int code) => code switch
    {
        0 => Lz4Error.None,
        2 => Lz4Error.MaxBlockSizeInvalid,
        6 => Lz4Error.HeaderVersionWrong,
        7 => Lz4Error.BlockChecksumInvalid,
        8 => Lz4Error.ReservedFlagSet,
        13 => Lz4Error.FrameTypeUnknown,
        14 => Lz4Error.FrameSizeWrong,
        16 => Lz4Error.DecompressionFailed,
        17 => Lz4Error.HeaderChecksumInvalid,
        18 => Lz4Error.ContentChecksumInvalid,
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, "an error decoding does not return"),
    };

    /// <summary>Whether a compressed block of the frame, read as the format lays them out, holds a match at offset zero.</summary>
    public static bool FrameHasZeroOffset(ReadOnlySpan<byte> frame)
    {
        if (!Lz4Frame.TryGetFrameInfo(frame, out Lz4FrameInfo info) || info.Kind != Lz4FrameKind.Frame)
        {
            return false;
        }

        int position = info.HeaderLength;
        while (frame.Length - position >= 4)
        {
            uint header = BitConverter.ToUInt32(frame[position..]);
            position += 4;
            if (header == 0)
            {
                return false;
            }

            int size = (int)Math.Min(header & 0x7FFFFFFF, (uint)(frame.Length - position));
            if ((header & 0x80000000) == 0 && BlockHasZeroOffset(frame.Slice(position, size)))
            {
                return true;
            }

            position += size + (info.BlockChecksum ? 4 : 0);
        }

        return false;
    }

    /// <summary>Whether the block's sequences, read as the format lays them out, hold a match at offset zero.</summary>
    public static bool BlockHasZeroOffset(ReadOnlySpan<byte> block)
    {
        int ip = 0;
        while (ip < block.Length)
        {
            int token = block[ip++];
            long literals = token >> 4;
            if (literals == 15)
            {
                byte more;
                do
                {
                    if (ip >= block.Length)
                    {
                        return false;
                    }

                    more = block[ip++];
                    literals += more;
                }
                while (more == 255);
            }

            // The last literals, or literals past the end: no match follows.
            if (literals >= block.Length - ip)
            {
                return false;
            }

            ip += (int)literals;
            if (block.Length - ip < 2)
            {
                return false;
            }

            if ((block[ip] | (block[ip + 1] << 8)) == 0)
            {
                return true;
            }

            ip += 2;
            if ((token & 15) == 15)
            {
                byte more;
                do
                {
                    if (ip >= block.Length)
                    {
                        return false;
                    }

                    more = block[ip++];
                }
                while (more == 255);
            }
        }

        return false;
    }
}
