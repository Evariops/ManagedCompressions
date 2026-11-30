using System;
using System.Buffers;
using System.Collections.Generic;
using ManagedCompressions.Lz4;
using ManagedCompressions.Lz4.Tests;
using ManagedCompressions.Zstd.Tests.Support;

namespace ManagedCompressions.Fuzz;

/// <summary>
/// ManagedCompressions.Lz4's frames against lz4 1.11.1's lz4frame (liblz4_ref). The source and the
/// destination lie against inaccessible pages, so one byte read or written past either end faults.
/// </summary>
internal static class Lz4FrameTargets
{
    private const int MaxContent = 1 << 23;

    private static readonly GuardedBuffer Source = new(1 << 22);
    private static readonly GuardedBuffer Destination = new(MaxContent);
    private static readonly Lz4FrameDecoder Decoder = new();
    private static readonly Lz4FrameDecoder Unchecked = new(new Lz4FrameDecompressionOptions { VerifyBlockChecksums = false, VerifyContentChecksum = false });
    private static readonly Lz4FrameDecoder Legacy = new(new Lz4FrameDecompressionOptions { LegacyFrames = true });
    private static readonly List<byte> Content = [];

    /// <summary>
    /// <c>[flags][stream]</c>. Flags: bits 0 and 1, the stream fed whole, a byte, 7 bytes or 4099 bytes
    /// at a time; bits 2 and 3, the destination: 8 MiB, a byte, 1000 bytes or 70 000 bytes, given again
    /// once full; bit 4, the checksums not verified (by both); bit 5, legacy frames read (checksums
    /// verified).
    /// </summary>
    /// <remarks>
    /// The decoder must return a status, never consume or write past what it is given, and read the
    /// first frame as lz4's <c>LZ4F_decompress</c> does, given the whole stream: the same content, or
    /// the same refusal with the same error; or, where they differ by design, refuse a match at offset
    /// zero, or decode a block lz4 refuses for its end-of-block rules (see <see cref="Lz4FrameDecoder"/>).
    /// </remarks>
    public static void Decompress(ReadOnlySpan<byte> input)
    {
        if (input.IsEmpty)
        {
            return;
        }

        int flags = input[0];
        ReadOnlySpan<byte> stream = input[1..];
        if (stream.Length > Source.Capacity)
        {
            return;
        }

        int chunk = (flags & 3) switch { 0 => int.MaxValue, 1 => 1, 2 => 7, _ => 4099 };
        int room = ((flags >> 2) & 3) switch { 0 => MaxContent, 1 => 1, 2 => 1000, _ => 70_000 };
        bool legacy = (flags & 0x20) != 0;
        bool skipChecksums = (flags & 0x10) != 0 && !legacy;
        Lz4FrameDecoder decoder = legacy ? Legacy : skipChecksums ? Unchecked : Decoder;

        Span<byte> src = Source.AtEnd(stream.Length);
        stream.CopyTo(src);
        Span<byte> dst = Destination.AtEnd(room);

        decoder.Reset();
        Content.Clear();
        int position = 0;
        OperationStatus status;
        while (true)
        {
            int take = Math.Min(chunk, src.Length - position);
            status = decoder.Decompress(src.Slice(position, take), dst, out int consumed, out int written);
            if (consumed < 0 || consumed > take || written < 0 || written > dst.Length)
            {
                throw new FuzzFailure($"consumed {consumed} of {take}, wrote {written} into {dst.Length}");
            }

            position += consumed;
            Content.AddRange(dst[..written]);
            if (Content.Count > MaxContent)
            {
                return;
            }

            if (status == OperationStatus.NeedMoreData)
            {
                if (consumed != take)
                {
                    throw new FuzzFailure($"needs more data, yet took {consumed} of {take}");
                }

                if (position == src.Length)
                {
                    break;
                }
            }
            else if (status == OperationStatus.DestinationTooSmall)
            {
                if (written != dst.Length)
                {
                    throw new FuzzFailure($"destination too small, yet {written} of {dst.Length} written");
                }
            }
            else
            {
                break;
            }
        }

        if (legacy && stream.Length >= 4 && BitConverter.ToUInt32(stream) == 0x184C2102)
        {
            // lz4frame does not read legacy frames: nothing to compare with.
            return;
        }

        NativeLz4.FrameResult expected = NativeLz4.DecompressFrame(stream, skipChecksums: skipChecksums);
        Lz4Error error = decoder.LastError;
        if (status == OperationStatus.InvalidData && error == Lz4Error.DecompressionFailed && Lz4Scan.FrameHasZeroOffset(stream))
        {
            return;
        }

        if (expected.Error != 0)
        {
            Lz4Error lz4 = Lz4Scan.FromLz4(expected.Error);
            if (lz4 == Lz4Error.DecompressionFailed && (status != OperationStatus.InvalidData || error != Lz4Error.DecompressionFailed))
            {
                if (Content.Count < expected.Content.Length)
                {
                    throw new FuzzFailure($"lz4 refuses a block after {expected.Content.Length} bytes; the decoder, which may decode it, stopped at {Content.Count}");
                }

                return;
            }

            if (status != OperationStatus.InvalidData || error != lz4)
            {
                throw new FuzzFailure($"lz4 refuses the frame ({lz4}); the decoder: {status} {error}");
            }

            return;
        }

        if (expected.Ended)
        {
            if (status != OperationStatus.Done)
            {
                throw new FuzzFailure($"lz4 decodes the frame; the decoder: {status} {error}");
            }

            if (!expected.Content.AsSpan().SequenceEqual(Content.ToArray()))
            {
                throw new FuzzFailure($"decoded {Content.Count} bytes, where lz4 gives {expected.Content.Length}, or other ones");
            }

            return;
        }

        if (status != OperationStatus.NeedMoreData)
        {
            throw new FuzzFailure($"lz4 needs more of the frame; the decoder: {status} {error}");
        }
    }

    /// <summary>Frames of each kind lz4 writes, a skippable frame, and a legacy one, under several flags.</summary>
    public static IEnumerable<byte[]> DecompressSeeds()
    {
        Random random = new(42);
        foreach (string kind in DataKinds.All)
        {
            byte[] data = DataKinds.Generate(kind, 50_000, 7);
            for (int variant = 0; variant < 4; variant++)
            {
                NativeLz4.Preferences prefs = new()
                {
                    FrameInfo = new NativeLz4.FrameInfo
                    {
                        BlockSizeId = 4 + variant,
                        BlockMode = variant & 1,
                        ContentChecksumFlag = (variant >> 1) & 1,
                        BlockChecksumFlag = variant == 3 ? 1 : 0,
                        ContentSize = variant == 2 ? 1UL : 0,
                    },
                    CompressionLevel = variant * 3,
                };
                byte[] frame = NativeLz4.CompressFrame(data.AsSpan(0, random.Next(data.Length)), prefs);
                yield return [(byte)random.Next(64), .. frame];
            }
        }

        yield return [0, 0x50, 0x2A, 0x4D, 0x18, 3, 0, 0, 0, 1, 2, 3];
        byte[] block = NativeLz4.Compress(DataKinds.Generate(DataKinds.All[0], 10_000, 3), 1);
        yield return [0x20, 0x02, 0x21, 0x4C, 0x18, .. BitConverter.GetBytes(block.Length), .. block];
    }
}
