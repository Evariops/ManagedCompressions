using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using ManagedCompressions.Brotli;
using ManagedCompressions.Lz4;
using ManagedCompressions.Zstd;
using ManagedCompressions.Zstd.Tests.Support;

namespace ManagedCompressions.Fuzz;

/// <summary>
/// The isolation guarantee: what a codec did before, and what the shared array pool holds, have no
/// bearing on what it does next. Each input names a codec, an earlier input and a probe; the probe runs
/// through a new codec with the shared pool filled with one byte, a new codec with it filled with
/// another, and a codec that ran the earlier input first (which the fuzzer may make close to the probe):
/// the three must agree on everything observable, the verdict, the bytes taken, the bytes written, and
/// the whole destination, past the content too.
/// </summary>
internal static class IsolationTargets
{
    private const int MaxContent = 1 << 18;
    private const int Room = MaxContent + 64;

    private static readonly byte[][] Outputs = [new byte[Room], new byte[Room], new byte[Room]];
    private static readonly byte[] Scratch = new byte[Room];

    // The codecs kept from input to input, as a pool or an application keeps them.
    private static readonly ZstdDecompressor ZstdOneShot = new();
    private static readonly ZstdDecoder ZstdStream = new();
    private static readonly BrotliDecompressor BrotliOneShot = new();
    private static readonly BrotliStreamDecoder BrotliStream = new();
    private static readonly Lz4FrameDecoder Lz4Frames = new(new Lz4FrameDecompressionOptions { LegacyFrames = true });

    /// <summary>
    /// [codec][earlier length, 2 bytes][earlier][probe]: the codec 0 to 4, Zstd one-shot and stream,
    /// Brotli one-shot and stream, LZ4 frames (legacy ones too).
    /// </summary>
    public static void Decompress(ReadOnlySpan<byte> input)
    {
        if (!Split(input, out int codec, out ReadOnlySpan<byte> earlier, out ReadOnlySpan<byte> probe))
        {
            return;
        }

        codec %= 5;
        var outcomes = new (string Verdict, int Consumed, int Written)[3];
        for (int run = 0; run < 3; run++)
        {
            Span<byte> output = Outputs[run];
            output.Fill(0xC3);
            if (run < 2)
            {
                Poison(run == 0 ? (byte)0x11 : (byte)0xEE);
            }

            outcomes[run] = codec switch
            {
                0 => ZstdOneShotRun(run < 2 ? new ZstdDecompressor() : ZstdOneShot, run == 2 ? earlier : default, probe, output),
                1 => ZstdStreamRun(run < 2 ? new ZstdDecoder() : ZstdStream, run == 2 ? earlier : default, probe, output),
                2 => BrotliOneShotRun(run < 2 ? new BrotliDecompressor() : BrotliOneShot, run == 2 ? earlier : default, probe, output),
                3 => BrotliStreamRun(run < 2 ? new BrotliStreamDecoder() : BrotliStream, run == 2 ? earlier : default, probe, output),
                _ => Lz4FrameRun(run < 2 ? new Lz4FrameDecoder(new Lz4FrameDecompressionOptions { LegacyFrames = true }) : Lz4Frames, run == 2 ? earlier : default, probe, output),
            };
        }

        Compare(codec, outcomes);
    }

    /// <summary>
    /// [level][codec][earlier length, 2 bytes][earlier][probe]: the codec 0 to 6, Zstd one-shot and
    /// stream, Brotli one-shot and stream, LZ4 blocks, LZ4 frames one-shot and streamed. The compressed
    /// bytes must not depend on what the codec compressed before, nor on what the destination held.
    /// </summary>
    public static void Compress(ReadOnlySpan<byte> input)
    {
        if (input.Length < 2 || !Split(input[1..], out int codec, out ReadOnlySpan<byte> earlier, out ReadOnlySpan<byte> probe))
        {
            return;
        }

        int selector = input[0];
        codec %= 7;
        var outcomes = new (string Verdict, int Consumed, int Written)[3];
        object reused = Encoder(codec, selector);
        for (int run = 0; run < 3; run++)
        {
            Span<byte> output = Outputs[run];
            output.Fill(run == 1 ? (byte)0xFF : (byte)0x00);
            if (run == 2)
            {
                Encode(reused, codec, earlier, Scratch);
            }

            outcomes[run] = Encode(run < 2 ? Encoder(codec, selector) : reused, codec, probe, output);
        }

        // The destinations held other bytes: only the frames themselves compare.
        for (int run = 1; run < 3; run++)
        {
            if (outcomes[run] != outcomes[0] || !Outputs[run].AsSpan(0, outcomes[0].Written).SequenceEqual(Outputs[0].AsSpan(0, outcomes[0].Written)))
            {
                throw new FuzzFailure($"compressor {codec}, level byte {selector}: {(run == 1 ? "a destination of ones" : "after the earlier input")} gives {outcomes[run]}, a new compressor {outcomes[0]}");
            }
        }
    }

    private static bool Split(ReadOnlySpan<byte> input, out int codec, out ReadOnlySpan<byte> earlier, out ReadOnlySpan<byte> probe)
    {
        codec = 0;
        earlier = default;
        probe = default;
        if (input.Length < 3)
        {
            return false;
        }

        codec = input[0];
        int length = Math.Min(BinaryPrimitives.ReadUInt16LittleEndian(input[1..]), input.Length - 3);
        earlier = input.Slice(3, length);
        probe = input[(3 + length)..];
        return true;
    }

    private static void Compare(int codec, (string Verdict, int Consumed, int Written)[] outcomes)
    {
        for (int run = 1; run < 3; run++)
        {
            if (outcomes[run] != outcomes[0] || !Outputs[run].AsSpan().SequenceEqual(Outputs[0]))
            {
                throw new FuzzFailure($"decoder {codec}: {(run == 1 ? "another pool" : "after the earlier input")} gives {outcomes[run]}, a new decoder {outcomes[0]}, destinations {(Outputs[run].AsSpan().SequenceEqual(Outputs[0]) ? "alike" : "differ")}");
            }
        }
    }

    private static (string, int, int) ZstdOneShotRun(ZstdDecompressor decoder, ReadOnlySpan<byte> earlier, ReadOnlySpan<byte> probe, Span<byte> output)
    {
        if (!earlier.IsEmpty)
        {
            decoder.Decompress(earlier, Scratch, out _, out _);
        }

        OperationStatus status = decoder.Decompress(probe, output[..MaxContent], out int consumed, out int written);
        return ($"{status} {decoder.LastError}", consumed, written);
    }

    private static (string, int, int) ZstdStreamRun(ZstdDecoder decoder, ReadOnlySpan<byte> earlier, ReadOnlySpan<byte> probe, Span<byte> output)
    {
        if (!earlier.IsEmpty)
        {
            decoder.Reset();
            Drain(decoder, earlier, Scratch);
        }

        decoder.Reset();
        return Drain(decoder, probe, output[..MaxContent]);
    }

    /// <summary>The stream whole, into the destination, call after call while each takes or writes something.</summary>
    private static (string, int, int) Drain(ZstdDecoder decoder, ReadOnlySpan<byte> stream, Span<byte> output)
    {
        int at = 0;
        int written = 0;
        OperationStatus status;
        do
        {
            status = decoder.Decompress(stream[at..], output[written..], out int consumed, out int wrote);
            at += consumed;
            written += wrote;
            if (consumed == 0 && wrote == 0)
            {
                break;
            }
        }
        while (status == OperationStatus.Done && at < stream.Length);

        return ($"{status} {decoder.LastError}", at, written);
    }

    private static (string, int, int) BrotliOneShotRun(BrotliDecompressor decoder, ReadOnlySpan<byte> earlier, ReadOnlySpan<byte> probe, Span<byte> output)
    {
        if (!earlier.IsEmpty)
        {
            decoder.Decompress(earlier, Scratch, out _, out _);
        }

        OperationStatus status = decoder.Decompress(probe, output[..MaxContent], out int consumed, out int written);
        return ($"{status} {decoder.LastError}", consumed, written);
    }

    private static (string, int, int) BrotliStreamRun(BrotliStreamDecoder decoder, ReadOnlySpan<byte> earlier, ReadOnlySpan<byte> probe, Span<byte> output)
    {
        if (!earlier.IsEmpty)
        {
            decoder.Reset();
            decoder.Decompress(earlier, Scratch, out _, out _);
        }

        decoder.Reset();
        OperationStatus status = decoder.Decompress(probe, output[..MaxContent], out int consumed, out int written);
        return ($"{status} {decoder.LastError}", consumed, written);
    }

    /// <summary>
    /// The earlier input's first frame in pieces into a destination smaller than its content, then,
    /// without a reset when that frame ended, the probe's first frame whole: a decoder readies itself
    /// for the next frame at the end of one, from which it must start as a new one does.
    /// </summary>
    private static (string, int, int) Lz4FrameRun(Lz4FrameDecoder decoder, ReadOnlySpan<byte> earlier, ReadOnlySpan<byte> probe, Span<byte> output)
    {
        decoder.Reset();
        if (!earlier.IsEmpty)
        {
            int at = 0;
            OperationStatus status;
            do
            {
                status = decoder.Decompress(earlier.Slice(at, Math.Min(earlier.Length - at, 97)), Scratch.AsSpan(0, 1000), out int consumed, out int written);
                at += consumed;
                if (consumed == 0 && written == 0 && status != OperationStatus.Done)
                {
                    break;
                }
            }
            while (status != OperationStatus.Done && status != OperationStatus.InvalidData && at < earlier.Length);

            if (status != OperationStatus.Done)
            {
                decoder.Reset();
            }
        }

        OperationStatus result = decoder.Decompress(probe, output[..MaxContent], out int taken, out int wrote);
        return ($"{result} {decoder.LastError}", taken, wrote);
    }

    /// <summary>A compressor of the codec, at a level the selector picks within the codec's range.</summary>
    private static object Encoder(int codec, int selector) => codec switch
    {
        0 => new ZstdCompressor(ZstdLevel(selector)),
        1 => new ZstdEncoder(ZstdLevel(selector)),
        2 => new BrotliCompressor(selector % 12, 10 + (selector / 12 % 15)),
        3 => new BrotliStreamEncoder(selector % 12, 10 + (selector / 12 % 15)),
        4 => new Lz4Compressor((selector % 20) - 7),
        5 => new Lz4FrameCompressor(Lz4FrameOptions(selector)),
        _ => new Lz4FrameEncoder(Lz4FrameOptions(selector)),
    };

    /// <summary>LZ4 frame options the selector picks: a level from -5 to 12, then blocks of 64 KiB or 4 MiB, linked or not, checksums or not.</summary>
    private static Lz4FrameCompressionOptions Lz4FrameOptions(int selector) => new()
    {
        Level = (selector % 18) - 5,
        BlockSize = (selector / 18 & 1) == 0 ? Lz4BlockSize.Max64KB : Lz4BlockSize.Max4MB,
        IndependentBlocks = (selector / 36 & 1) != 0,
        ContentChecksum = (selector / 72 & 1) != 0,
        BlockChecksum = (selector / 144 & 1) != 0,
    };

    /// <summary>A Zstandard level from -5 to 21, the selector's.</summary>
    private static int ZstdLevel(int selector) => (selector % 27) - 5 is var level && level != 0 ? level : 1;

    private static (string, int, int) Encode(object encoder, int codec, ReadOnlySpan<byte> source, Span<byte> output)
    {
        switch (encoder)
        {
            case ZstdCompressor zstd:
            {
                OperationStatus status = zstd.Compress(source, output, out int consumed, out int written);
                return (status.ToString(), consumed, written);
            }

            case ZstdEncoder stream:
            {
                stream.Reset();
                OperationStatus status = stream.Compress(source, output, out int consumed, out int written, isFinalBlock: true);
                return (status.ToString(), consumed, written);
            }

            case BrotliCompressor brotli:
            {
                OperationStatus status = brotli.Compress(source, output, out int consumed, out int written);
                return (status.ToString(), consumed, written);
            }

            case BrotliStreamEncoder stream:
            {
                stream.Reset();
                OperationStatus status = stream.Compress(source, output, out int consumed, out int written, isFinalBlock: true);
                return (status.ToString(), consumed, written);
            }

            case Lz4Compressor lz4:
            {
                bool done = lz4.TryCompress(source, output, out int written);
                return (done.ToString(), source.Length, written);
            }

            case Lz4FrameCompressor frames:
            {
                bool done = frames.TryCompress(source, output, out int written);
                return (done.ToString(), source.Length, written);
            }

            default:
            {
                var stream = (Lz4FrameEncoder)encoder;
                stream.Reset();
                OperationStatus status = stream.Compress(source, output, out int consumed, out int written, isFinalBlock: true);
                return (status.ToString(), consumed, written);
            }
        }
    }

    /// <summary>Two arrays of each bucket of the shared pool up to 512 KiB, filled with <paramref name="fill"/>.</summary>
    private static void Poison(byte fill)
    {
        for (int size = 16; size <= 512 << 10; size <<= 1)
        {
            byte[] one = ArrayPool<byte>.Shared.Rent(size);
            byte[] two = ArrayPool<byte>.Shared.Rent(size);
            one.AsSpan().Fill(fill);
            two.AsSpan().Fill(fill);
            ArrayPool<byte>.Shared.Return(one);
            ArrayPool<byte>.Shared.Return(two);
        }
    }

    /// <summary>Valid streams of each decoder, each after another of the same codec: [codec][length][earlier][probe].</summary>
    public static IEnumerable<byte[]> DecompressSeeds()
    {
        int seed = 1;
        foreach (int codec in (int[])[0, 1, 2, 3, 4])
        {
            foreach (string kind in (string[])["text", "json", "mixed", "repeats"])
            {
                byte[] earlier = Frame(codec, DataKinds.Generate(kind, 3000, seed++));
                byte[] probe = Frame(codec, DataKinds.Generate(kind, 20_000, seed++));
                yield return [(byte)codec, (byte)earlier.Length, (byte)(earlier.Length >> 8), .. earlier, .. probe];
            }
        }
    }

    /// <summary>Content of each kind for each compressor, the earlier input holding the probe: [level][codec][length][earlier][probe].</summary>
    public static IEnumerable<byte[]> CompressSeeds()
    {
        int seed = 1;
        foreach (int codec in (int[])[0, 1, 2, 3, 4, 5, 6])
        {
            foreach (string kind in (string[])["text", "json", "mixed", "repeats"])
            {
                byte[] probe = DataKinds.Generate(kind, 4000, seed++);
                byte[] earlier = [.. DataKinds.Generate("text", 1000, seed++), .. probe];
                yield return [(byte)(seed * 7), (byte)codec, (byte)earlier.Length, (byte)(earlier.Length >> 8), .. earlier, .. probe];
            }
        }
    }

    private static byte[] Frame(int codec, byte[] content)
    {
        byte[] output = new byte[Math.Max(ZstdCompressor.GetMaxCompressedLength(content.Length), BrotliCompressor.GetMaxCompressedLength(content.Length))];
        int written;
        if (codec < 2)
        {
            new ZstdCompressor(3).Compress(content, output, out _, out written);
        }
        else if (codec < 4)
        {
            new BrotliCompressor(5, 16).Compress(content, output, out _, out written);
        }
        else
        {
            var lz4 = new Lz4FrameCompressor(new Lz4FrameCompressionOptions { Level = 1, BlockSize = Lz4BlockSize.Max64KB, ContentChecksum = true });
            output = new byte[lz4.GetMaxCompressedLength(content.Length)];
            written = lz4.Compress(content, output);
        }

        return output.AsSpan(0, written).ToArray();
    }
}
