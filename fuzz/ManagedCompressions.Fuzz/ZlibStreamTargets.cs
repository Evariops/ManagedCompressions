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

        // Its own draws, so that the seed's pieces and rooms are those of the inputs kept before.
        var empty = new Random(input[1]);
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
            Span<byte> src = Verdicts.OrDefault(low ? Source.AtStart(piece) : Source.AtEnd(piece), empty);
            stream.Slice(at, piece).CopyTo(src);
            Span<byte> dst = Verdicts.OrDefault(low ? Destination.AtEnd(room) : Destination.AtStart(room), empty);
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

        if (status == OperationStatus.InvalidData)
        {
            Verdicts.RefusesAgain(decoder.Decompress, stream[at..], Destination.AtEnd(empty.Next(0, 300)), $"ZlibStreamDecoder ({format})");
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

    private static readonly Dictionary<(int, ZlibFormat, int, int, ZlibStrategy), ZlibStreamEncoder> Encoders = [];

    public static IEnumerable<byte[]> CompressSeeds() => ZlibTargets.CompressSeeds();

    /// <summary>
    /// <c>[level and format][window and memory][seed][content]</c>, the first two bytes as
    /// <c>zlib-compress</c> reads them. The seed draws the calls: pieces of nothing to 64 KiB, some
    /// followed by a sync flush, then the final call; destinations of nothing to 128 KiB. The content is
    /// cut at 1 MiB.
    /// </summary>
    /// <remarks>
    /// Each call must keep within its spans and keep the statuses' contract; what is written up to each
    /// flush must decode, through zlib-ng, to the content up to it; the whole stream must decode back
    /// through zlib-ng and the decompressor and pass the audit. The encoders are reused from input to input
    /// after <see cref="ZlibStreamEncoder.Reset"/>, which must give a new encoder's stream: one input in
    /// four goes through a new encoder too, with the same calls.
    /// </remarks>
    public static void Compress(ReadOnlySpan<byte> input)
    {
        if (input.Length < 3)
        {
            return;
        }

        int level = input[0] % 10;
        ZlibFormat format = ZlibTargets.FormatOf(input[0] / 10);
        var strategy = (ZlibStrategy)(input[0] / 30 % 5);
        int windowLog = 8 + (input[1] & 7);
        int memoryLevel = 1 + ((input[1] >> 3) % 9);
        int seed = input[2];
        ReadOnlySpan<byte> content = input[3..];
        if (content.Length > 1 << 20)
        {
            content = content[..(1 << 20)];
        }

        var options = new ZlibCompressionOptions { Level = level, WindowLog = windowLog, MemoryLevel = memoryLevel, Strategy = strategy };
        (int, ZlibFormat, int, int, ZlibStrategy) key = (level, format, windowLog, memoryLevel, strategy);
        if (!Encoders.TryGetValue(key, out ZlibStreamEncoder? encoder))
        {
            if (Encoders.Count >= 64)
            {
                Encoders.Clear();
            }

            Encoders[key] = encoder = new ZlibStreamEncoder(options, format);
        }

        string what = $"{format} l{level} w{windowLog} m{memoryLevel} {strategy}, {content.Length} bytes, seed {seed}";
        encoder.Reset();
        byte[] stream = Encode(encoder, content, seed, format, what);
        if (seed % 4 == 0 && !Encode(new ZlibStreamEncoder(options, format), content, seed, format, what).AsSpan().SequenceEqual(stream))
        {
            throw new FuzzFailure($"{what}: a reset encoder writes otherwise than a new one");
        }

        var expected = Oracle.Expected(stream, content.Length, format);
        if (expected.Status != OperationStatus.Done || expected.Consumed != stream.Length || !content.SequenceEqual(expected.Content))
        {
            throw new FuzzFailure($"{what}: zlib-ng reads {expected.Status} ({expected.Error}), {expected.Consumed} of {stream.Length} bytes taken, {expected.Content.Length} of {content.Length} written, the first difference at {content.CommonPrefixLength(expected.Content)}");
        }

        byte[] decoded = new byte[content.Length];
        if (!new ZlibDecompressor(format).TryDecompress(stream, decoded, out int written) || written != content.Length || !content.SequenceEqual(decoded))
        {
            throw new FuzzFailure($"{what}: the decompressor reads otherwise");
        }

        int header = format switch { ZlibFormat.Zlib => 2, ZlibFormat.Gzip => 10, _ => 0 };
        int trailer = format switch { ZlibFormat.Zlib => 4, ZlibFormat.Gzip => 8, _ => 0 };
        DeflateAudit.Check(stream.AsSpan(header, stream.Length - header - trailer), content, windowLog);
    }

    /// <summary>The content through the encoder in the calls the seed draws, each flush checked through zlib-ng.</summary>
    private static byte[] Encode(ZlibStreamEncoder encoder, ReadOnlySpan<byte> content, int seed, ZlibFormat format, string what)
    {
        var random = new Random(seed);
        var output = new MemoryStream();
        using var inflater = new NativeZlib.Inflater(format);
        byte[] flushed = new byte[content.Length + 1];
        int inflated = 0;
        int fed = 0;
        int at = 0;
        bool final = false;
        for (int call = 0; ; call++)
        {
            if (call > 10_000_000)
            {
                throw new FuzzFailure($"{what}: no end");
            }

            // Once final, the rest of the content: a call that filled its room is called again with what it left.
            int piece = final ? content.Length - at : Math.Min(content.Length - at, Size(random, 1 << 16));
            final |= at + piece == content.Length && random.Next(8) != 0;
            int room = Size(random, MaxRoom);
            bool low = random.Next(2) == 0;
            Span<byte> src = low ? Source.AtStart(piece) : Source.AtEnd(piece);
            content.Slice(at, piece).CopyTo(src);
            Span<byte> dst = low ? Destination.AtEnd(room) : Destination.AtStart(room);
            OperationStatus status = encoder.Compress(src, dst, out int consumed, out int written, final);
            if (consumed < 0 || consumed > piece || written < 0 || written > room)
            {
                throw new FuzzFailure($"{what}, call {call}: {consumed} taken, {written} written");
            }

            output.Write(dst[..written]);
            at += consumed;
            if (status == OperationStatus.DestinationTooSmall ? written != room : consumed != piece)
            {
                throw new FuzzFailure($"{what}, call {call}: {status} with {piece - consumed} bytes left and {room - written} of room");
            }

            if (status == OperationStatus.Done && final)
            {
                return output.ToArray();
            }

            if (status == OperationStatus.Done && random.Next(6) == 0)
            {
                // A flush, then what is written so far decodes to the content so far.
                OperationStatus flush;
                do
                {
                    Span<byte> flushRoom = Destination.AtStart(Size(random, MaxRoom));
                    flush = encoder.Flush(flushRoom, out int flushWritten);
                    output.Write(flushRoom[..flushWritten]);
                    if (flush == OperationStatus.DestinationTooSmall && flushWritten != flushRoom.Length)
                    {
                        throw new FuzzFailure($"{what}, call {call}: a flush with room left");
                    }
                }
                while (flush == OperationStatus.DestinationTooSmall);

                byte[] sofar = output.ToArray();
                int code = inflater.Inflate(sofar.AsSpan(fed), flushed.AsSpan(inflated), out int took, out int produced, out _);
                fed += took;
                inflated += produced;
                if (code is not (NativeZlib.Ok or NativeZlib.BufError) || inflated != at || !content[..at].SequenceEqual(flushed.AsSpan(0, inflated)))
                {
                    throw new FuzzFailure($"{what}, call {call}: a flush at {at} decodes to {inflated} bytes ({code})");
                }
            }
        }
    }
}
