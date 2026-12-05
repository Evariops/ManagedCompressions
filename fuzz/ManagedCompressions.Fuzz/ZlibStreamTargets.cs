using System;
using System.Buffers;
using System.Collections.Generic;
using ManagedCompressions.Zlib;
using ManagedCompressions.Zlib.Tests.Support;
using ManagedCompressions.Zstd.Tests.Support;

namespace ManagedCompressions.Fuzz;

/// <summary>
/// <see cref="ZlibStreamDecoder"/> and <see cref="ZlibStreamEncoder"/> against zlib-ng 2.2.5's
/// <c>inflate</c> and <c>deflate</c>, driven as .NET 11's decoders and encoders drive them, call by call.
/// Each call's source and destination lie against an inaccessible page, so one byte read or written past
/// either end faults.
/// </summary>
internal static class ZlibStreamTargets
{
    private const int MaxRoom = 1 << 17;

    /// <summary>The content a stream may expand to before the target stops following it.</summary>
    private const int MaxContent = 1 << 22;

    private static readonly GuardedBuffer Source = new(MaxRoom);
    private static readonly GuardedBuffer Destination = new(MaxRoom);
    private static readonly byte[] Expected = new byte[MaxRoom];
    private static readonly ZlibStreamDecoder[] Decoders = [new(ZlibFormat.Deflate), new(ZlibFormat.Zlib), new(ZlibFormat.Gzip)];
    private static readonly NativeZlibStreamDecoder[] NativeDecoders = [new(ZlibFormat.Deflate), new(ZlibFormat.Zlib), new(ZlibFormat.Gzip)];
    private static readonly ZlibDecompressor[] Decompressors = [new(ZlibFormat.Deflate), new(ZlibFormat.Zlib), new(ZlibFormat.Gzip)];
    private static readonly Dictionary<(int, ZlibFormat, int, int, ZlibStrategy), ZlibStreamEncoder> Encoders = [];

    /// <summary>
    /// <c>[flags][seed][stream]</c>. Flags: bits 0 and 1, the format: raw DEFLATE, zlib, gzip, gzip. The
    /// seed draws the pieces the stream comes in, of nothing to 64 KiB, and the destinations, of nothing to
    /// 128 KiB, against either guard page.
    /// </summary>
    /// <remarks>
    /// The decoder and zlib-ng's <c>inflate(Z_NO_FLUSH)</c>, driven as .NET 11's <c>DeflateDecoder</c>
    /// drives it, given the same calls: each must return the same status, take and write the same bytes,
    /// and refuse for the same reason (<see cref="ZlibStreamDecoder.LastError"/>). Both are reused from one
    /// input to the next, after <c>Reset</c>.
    /// </remarks>
    public static void Decompress(ReadOnlySpan<byte> input)
    {
        if (input.Length < 2)
        {
            return;
        }

        ZlibFormat format = ZlibTargets.FormatOf(input[0] & 3);
        var random = new Random(input[1]);
        ReadOnlySpan<byte> stream = input[2..];
        ZlibStreamDecoder managed = Decoders[(int)format];
        NativeZlibStreamDecoder native = NativeDecoders[(int)format];
        managed.Reset();
        native.Reset();
        long content = 0;
        for (int position = 0, call = 0; content < MaxContent && call < 1_000_000; call++)
        {
            int piece = Math.Min(stream.Length - position, random.Next(3) switch
            {
                0 => random.Next(8),
                1 => random.Next(400),
                _ => random.Next(1 << 16),
            });
            int room = random.Next(4) switch
            {
                0 => random.Next(8),
                1 => random.Next(400),
                _ => random.Next(MaxRoom + 1),
            };
            bool atEnd = random.Next(2) == 0;
            Span<byte> src = atEnd ? Source.AtEnd(piece) : Source.AtStart(piece);
            stream.Slice(position, piece).CopyTo(src);
            Span<byte> dst = atEnd ? Destination.AtEnd(room) : Destination.AtStart(room);
            OperationStatus want = native.Decompress(stream.Slice(position, piece), Expected.AsSpan(0, room), out int wantConsumed, out int wantWritten);
            OperationStatus got = managed.Decompress(src, dst, out int consumed, out int written);
            if ((want, wantConsumed, wantWritten) != (got, consumed, written) || native.LastError != managed.LastError)
            {
                throw new FuzzFailure($"{format}, call {call}: {piece} bytes at {position} into {room}: managed {(got, consumed, written)} ({managed.LastError}), zlib-ng {(want, wantConsumed, wantWritten)} ({native.LastError})");
            }

            if (!dst[..written].SequenceEqual(Expected.AsSpan(0, written)))
            {
                throw new FuzzFailure($"{format}, call {call}: {piece} bytes at {position} into {room}: other bytes, the first difference at {dst[..written].CommonPrefixLength(Expected.AsSpan(0, written))}");
            }

            position += consumed;
            content += written;
            if (got is OperationStatus.Done or OperationStatus.InvalidData || (got == OperationStatus.NeedMoreData && position == stream.Length))
            {
                return;
            }
        }
    }

    public static IEnumerable<byte[]> DecompressSeeds()
    {
        int seed = 0;
        foreach (byte[] one in ZlibTargets.DecompressSeeds())
        {
            yield return [(byte)(one[0] & 3), (byte)(seed++ * 37), .. one.AsSpan(1)];
        }
    }

    /// <summary>
    /// <c>[level and format][window and memory][seed][content]</c>: the first two bytes as for
    /// <c>zlib-compress</c>. The seed draws the calls: pieces of the content of nothing to 64 KiB, flushes,
    /// the final calls, and destinations of nothing to 128 KiB, against either guard page. The content is
    /// cut at 1 MiB.
    /// </summary>
    /// <remarks>
    /// The encoder and zlib-ng's <c>deflate</c>, driven as .NET 11's <c>DeflateEncoder</c> drives it, given
    /// the same calls: each must return the same status and take and write the same bytes, and the stream
    /// must decode back. The encoder is reused from one input to the next, after <c>Reset</c>, against a new
    /// zlib-ng stream each time: after <c>Reset</c>, it writes a new encoder's bytes, where zlib-ng 2.2.5's
    /// <c>deflateReset</c> may not.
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
        var random = new Random(input[2]);
        ReadOnlySpan<byte> content = input[3..];
        if (content.Length > 1 << 20)
        {
            content = content[..(1 << 20)];
        }

        (int, ZlibFormat, int, int, ZlibStrategy) key = (level, format, windowLog, memoryLevel, strategy);
        if (Encoders.Remove(key, out ZlibStreamEncoder? managed))
        {
            managed.Reset();
        }
        else
        {
            if (Encoders.Count >= 64)
            {
                Encoders.Clear();
            }

            managed = new ZlibStreamEncoder(new ZlibCompressionOptions { Level = level, WindowLog = windowLog, MemoryLevel = memoryLevel, Strategy = strategy }, format);
        }

        using var native = new NativeZlibStreamEncoder(new NativeZlib.Deflater(level, format, windowLog, memoryLevel, (int)strategy));

        string what = $"{format} l{level} w{windowLog} m{memoryLevel} {strategy}, {content.Length} bytes";
        var stream = new List<byte>();
        bool ending = false;
        for (int position = 0, call = 0; ; call++)
        {
            if (call >= 1_000_000)
            {
                throw new FuzzFailure($"{what}: the stream does not end");
            }

            int room = random.Next(4) switch
            {
                0 => random.Next(8),
                1 => random.Next(400),
                _ => random.Next(MaxRoom + 1),
            };
            bool atEnd = random.Next(2) == 0;
            Span<byte> dst = atEnd ? Destination.AtEnd(room) : Destination.AtStart(room);
            Span<byte> expected = Expected.AsSpan(0, room);
            OperationStatus want;
            OperationStatus got;
            int wantConsumed = 0;
            int consumed = 0;
            int wantWritten;
            int written;
            string where;
            if (!ending && random.Next(12) == 0)
            {
                where = $"{what}, call {call}: flush into {room}";
                want = native.Flush(expected, out wantWritten);
                got = managed.Flush(dst, out written);
            }
            else
            {
                int piece = ending ? content.Length - position : Math.Min(content.Length - position, random.Next(3) switch
                {
                    0 => random.Next(8),
                    1 => random.Next(400),
                    _ => random.Next(1 << 16),
                });
                bool isFinalBlock = ending || (position + piece == content.Length && random.Next(3) != 0);
                Span<byte> src = atEnd ? Source.AtEnd(piece) : Source.AtStart(piece);
                content.Slice(position, piece).CopyTo(src);
                where = $"{what}, call {call}: {piece} bytes at {position} into {room}, final {isFinalBlock}";
                want = native.Compress(content.Slice(position, piece), expected, out wantConsumed, out wantWritten, isFinalBlock);
                got = managed.Compress(src, dst, out consumed, out written, isFinalBlock);
                ending |= isFinalBlock;
            }

            if ((want, wantConsumed, wantWritten) != (got, consumed, written))
            {
                throw new FuzzFailure($"{where}: managed {(got, consumed, written)}, zlib-ng {(want, wantConsumed, wantWritten)}");
            }

            if (!dst[..written].SequenceEqual(expected[..written]))
            {
                throw new FuzzFailure($"{where}: other bytes, the first difference at {dst[..written].CommonPrefixLength(expected[..written])}");
            }

            stream.AddRange(dst[..written]);
            position += consumed;
            if (ending && got == OperationStatus.Done)
            {
                break;
            }
        }

        if (!managed.IsFinished)
        {
            throw new FuzzFailure($"{what}: not finished");
        }

        Encoders[key] = managed;
        byte[] decoded = new byte[content.Length];
        if (!Decompressors[(int)format].TryDecompress(stream.ToArray(), decoded, out int decodedLength) || decodedLength != content.Length || !content.SequenceEqual(decoded))
        {
            throw new FuzzFailure($"{what}: the stream does not decode back");
        }
    }

    public static IEnumerable<byte[]> CompressSeeds()
    {
        int seed = 0;
        foreach (byte[] one in ZlibTargets.CompressSeeds())
        {
            yield return [one[0], one[1], (byte)(seed++ * 53), .. one.AsSpan(3)];
        }
    }
}
