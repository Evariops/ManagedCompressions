using System;
using System.Buffers;
using System.Collections.Generic;
using ManagedCompressions.Xz;
using ManagedCompressions.Xz.Tests;
using ManagedCompressions.Zstd.Tests.Support;

namespace ManagedCompressions.Fuzz;

/// <summary>
/// ManagedCompressions.Xz against liblzma 5.8.4 (liblzma_ref). The source and the destination lie
/// against inaccessible pages, so one byte read or written past either end faults.
/// </summary>
internal static class XzTargets
{
    private const int MaxContent = 1 << 23;

    private static readonly GuardedBuffer Source = new(1 << 22);
    private static readonly GuardedBuffer Destination = new(MaxContent + 64);
    private static readonly XzDecompressor Decompressor = new();
    private static readonly XzDecompressor Unchecked = new(new XzDecompressionOptions { IgnoreChecks = true });

    /// <summary>
    /// <c>[flags][file]</c>. Flags: bits 0 and 1, the destination: room to spare for the content
    /// liblzma decodes, exactly its size, a byte less, or (bits 3 to 7) a multiple of 997 bytes; bit
    /// 2, the checks not verified (by both).
    /// </summary>
    /// <remarks>
    /// The decompressor must return a status, consume and write nothing unless it decodes the file,
    /// and give the verdict of <c>lzma_stream_decoder</c> with <c>LZMA_CONCATENATED</c>, given the
    /// whole file, with its content; into less room, the verdict of <c>lzma_stream_buffer_decode</c>
    /// given as much. Out of room in a block with a branch filter, liblzma decodes on into the filter's
    /// buffer, up to 32 bytes, and may find the data invalid there, where the decompressor, which stops
    /// at the destination's end, finds no room.
    /// </remarks>
    public static void Decompress(ReadOnlySpan<byte> input)
    {
        if (input.IsEmpty)
        {
            return;
        }

        int flags = input[0];
        ReadOnlySpan<byte> file = input[1..];
        if (file.Length > Source.Capacity)
        {
            return;
        }

        bool ignoreChecks = (flags & 4) != 0;
        uint oracleFlags = NativeLzma.Concatenated | (ignoreChecks ? NativeLzma.IgnoreCheck : 0);
        NativeLzma.Ret oracle = NativeLzma.StreamDecode(file, oracleFlags, out byte[] content, maxContent: MaxContent);
        if (oracle == NativeLzma.Ret.MemError)
        {
            return;
        }

        int room = (flags & 3) switch
        {
            0 => content.Length + 64,
            1 => content.Length,
            2 => Math.Max(0, content.Length - 1),
            _ => (flags >> 3) * 997,
        };

        Span<byte> src = Source.AtEnd(file.Length);
        file.CopyTo(src);
        Span<byte> dst = Destination.AtEnd(room);
        XzDecompressor decompressor = ignoreChecks ? Unchecked : Decompressor;
        OperationStatus status = decompressor.Decompress(src, dst, out int consumed, out int written);
        XzError error = decompressor.LastError;
        if (status == OperationStatus.Done ? consumed != file.Length || written > room : consumed != 0 || written != 0)
        {
            throw new FuzzFailure($"{status} ({error}): consumed {consumed} of {file.Length}, wrote {written} into {room}");
        }

        if (room >= content.Length + 64)
        {
            if (XzVerdict.Kind(error) != oracle)
            {
                throw new FuzzFailure($"liblzma says {oracle}; the decompressor {status} ({error})");
            }

            if (status == OperationStatus.Done && !dst[..written].SequenceEqual(content))
            {
                throw new FuzzFailure($"the content differs: {written} bytes, liblzma's {content.Length}");
            }

            return;
        }

        NativeLzma.Ret buffer = NativeLzma.StreamBufferDecode(file, new byte[room], oracleFlags, out _, out _);
        if (!XzVerdict.SameAsBuffer(buffer, error)
            && !(error == XzError.DestinationTooSmall && buffer == NativeLzma.Ret.DataError && decompressor.LastBlockHasBranchFilter))
        {
            throw new FuzzFailure($"into {room} bytes of room, liblzma says {buffer}; the decompressor {status} ({error})");
        }
    }

    public static IEnumerable<byte[]> DecompressSeeds()
    {
        var random = new Random(42);
        for (int f = 0; f < XzSamples.Filters.Length; f++)
        {
            ulong filter = XzSamples.Filters[f];
            for (int layout = 0; layout < 3; layout++)
            {
                byte[] data = Shapes.Make(random, random.Next(30_000), filter == 0 ? random.Next(Shapes.Count) : 8);
                byte[] file = XzSamples.Encode(data, random.Next(4), XzSamples.Checks[random.Next(4)], filter, XzSamples.Option(filter, random), (XzSamples.Layout)layout, random);
                yield return [(byte)random.Next(256), .. file];
            }
        }

        byte[] small = XzSamples.Encode(Shapes.Make(random, 2_000, 2), 6, NativeLzma.Check.Crc64, 0, 0, XzSamples.Layout.OneShot, random);
        yield return [0, .. XzSamples.Concatenate(random, small, small)];
        yield return [0, .. XzSamples.Encode([], 0, NativeLzma.Check.None, 0, 0, XzSamples.Layout.OneShot, random)];
    }
}
