using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using ManagedCompressions.Zlib;
using ManagedCompressions.Zlib.Tests.Support;
using ManagedCompressions.Zstd.Tests.Support;

namespace ManagedCompressions.Fuzz;

/// <summary>
/// <see cref="ZlibStreamDecoder"/> fed in pieces against zlib-ng's <c>inflate</c> given the whole stream:
/// the pieces and the rooms change nothing in the verdict and the content. Each call's source and
/// destination lie against inaccessible pages.
/// </summary>
internal static class ZlibStreamTargets
{
    private const int MaxContent = 1 << 22;
    private const int MaxRoom = 1 << 17;
    private const int MaxStream = 1 << 20;

    private static readonly GuardedBuffer Source = new(MaxStream);
    private static readonly GuardedBuffer Destination = new(MaxRoom);
    private static readonly ZlibStreamDecoder[] Decoders = [new(ZlibFormat.Deflate), new(ZlibFormat.Zlib), new(ZlibFormat.Gzip)];

    /// <summary>
    /// <c>[flags][seed][stream]</c>. Flags: bits 0 and 1, the format: raw DEFLATE, zlib, gzip, gzip; bits 2
    /// and 3, the pieces: from the seed, a byte at a time, or whole. The seed draws each piece (nothing to
    /// 64 KiB) and each room (nothing to 128 KiB).
    /// </summary>
    /// <remarks>
    /// Each call must keep within its spans, take the whole piece when it needs more, fill the room when it
    /// needs room, and take or write something when it needs either, unless its piece or its room is empty. The verdict at the
    /// end, the reason, the content and, for a stream that ends, the bytes taken are those of zlib-ng's
    /// <c>inflate</c> called once over the whole stream into 4 MiB: once the decoder has taken the whole
    /// source, it is cut short where zlib-ng says it is. The decoder is reused from input to input, reset.
    /// </remarks>
    public static void Decompress(ReadOnlySpan<byte> input)
    {
        if (input.Length < 2 || input.Length - 2 > MaxStream)
        {
            return;
        }

        int flags = input[0];
        var random = new Random(input[1]);
        ReadOnlySpan<byte> stream = input[2..];
        ZlibFormat format = ZlibTargets.FormatOf(flags & 3);
        var expected = Oracle.Expected(stream, MaxContent, format);
        if (expected.Status == OperationStatus.DestinationTooSmall)
        {
            return;
        }

        ZlibStreamDecoder decoder = Decoders[(int)format];
        decoder.Reset();
        var content = new MemoryStream();
        int at = 0;
        OperationStatus status;
        for (int call = 0; ; call++)
        {
            int piece = ((flags >> 2) & 3) switch
            {
                1 => Math.Min(1, stream.Length - at),
                2 => stream.Length - at,
                _ => Math.Min(stream.Length - at, Size(random, 1 << 16)),
            };
            int room = Size(random, MaxRoom);
            bool low = random.Next(2) == 0;
            Span<byte> src = low ? Source.AtStart(piece) : Source.AtEnd(piece);
            stream.Slice(at, piece).CopyTo(src);
            Span<byte> dst = low ? Destination.AtEnd(room) : Destination.AtStart(room);
            status = decoder.Decompress(src, dst, out int consumed, out int written);
            string where = $"{format}, call {call}: {piece} bytes at {at} into {room}";
            if (consumed < 0 || consumed > piece || written < 0 || written > room)
            {
                throw new FuzzFailure($"{where}: {consumed} taken, {written} written");
            }

            content.Write(dst[..written]);
            at += consumed;
            if (status == OperationStatus.NeedMoreData && consumed != piece)
            {
                throw new FuzzFailure($"{where}: NeedMoreData with {piece - consumed} bytes left");
            }

            if (status == OperationStatus.DestinationTooSmall && written != room)
            {
                throw new FuzzFailure($"{where}: DestinationTooSmall with {room - written} bytes of room left");
            }

            if (consumed == 0 && written == 0 && ((status == OperationStatus.NeedMoreData && piece != 0) || (status == OperationStatus.DestinationTooSmall && room != 0)))
            {
                throw new FuzzFailure($"{where}: {status} without progress");
            }

            if (status is OperationStatus.Done or OperationStatus.InvalidData || (status == OperationStatus.NeedMoreData && at == stream.Length))
            {
                break;
            }

            if (call > 10_000_000)
            {
                throw new FuzzFailure($"{where}: no end");
            }
        }

        string verdict = $"{format}: managed {status} ({decoder.LastError}), zlib-ng {expected.Status} ({expected.Error})";
        if (status != expected.Status || decoder.LastError != expected.Error)
        {
            throw new FuzzFailure(verdict);
        }

        if (status == OperationStatus.Done && at != expected.Consumed)
        {
            throw new FuzzFailure($"{verdict}: {at} bytes taken, zlib-ng {expected.Consumed}");
        }

        if (!content.ToArray().AsSpan().SequenceEqual(expected.Content))
        {
            throw new FuzzFailure($"{verdict}: {content.Length} bytes of content, zlib-ng {expected.Content.Length}, other bytes");
        }
    }

    /// <summary>A size up to <paramref name="max"/>: nothing, a few bytes, or more.</summary>
    private static int Size(Random random, int max) => random.Next(6) switch
    {
        0 => 0,
        1 => 1 + random.Next(8),
        2 => 1 + random.Next(300),
        3 => 1 + random.Next(5000),
        _ => 1 + random.Next(max),
    };

    public static IEnumerable<byte[]> DecompressSeeds()
    {
        int seed = 0;
        foreach (string kind in DataKinds.All)
        {
            for (int level = 0; level <= 9; level += 1 + (seed % 3))
            {
                byte[] content = DataKinds.Generate(kind, 100 + (seed * 2999 % 90_000), seed + 1);
                ZlibFormat format = ZlibTargets.FormatOf(seed);
                int strategy = seed % 7 == 0 ? 1 + (seed % 4) : 0;
                byte[] stream = NativeZlib.Compress(content, level, format, 9 + (seed % 7), 1 + (seed % 9), strategy);
                yield return [(byte)((seed & 0x0C) | (int)format), (byte)seed, .. stream];
                seed++;
            }
        }
    }
}
