using System;
using System.Buffers;
using System.Collections.Generic;
using ManagedCompressions.Zlib;
using ManagedCompressions.Zlib.Tests.Support;
using ManagedCompressions.Zstd.Tests.Support;

namespace ManagedCompressions.Fuzz;

/// <summary>
/// ManagedCompressions.Zlib against zlib-ng 2.2.5, the zlib .NET ships in System.IO.Compression.Native.
/// The sources and destinations lie against inaccessible pages, so one byte read or written past either
/// end faults.
/// </summary>
internal static class ZlibTargets
{
    private const int MaxContent = 1 << 22;

    private static readonly GuardedBuffer Source = new(MaxContent);
    private static readonly GuardedBuffer Destination = new(MaxContent);
    private static readonly ZlibDecompressor[] Decompressors = [new(ZlibFormat.Deflate), new(ZlibFormat.Zlib), new(ZlibFormat.Gzip)];
    private static readonly Dictionary<(int, ZlibFormat, int, int, ZlibStrategy), ZlibCompressor> Compressors = [];

    internal static ZlibFormat FormatOf(int bits) => (bits % 3) switch
    {
        0 => ZlibFormat.Deflate,
        1 => ZlibFormat.Zlib,
        _ => ZlibFormat.Gzip,
    };

    /// <summary>
    /// <c>[flags][stream]</c>. Flags: bits 0 and 1, the format: raw DEFLATE, zlib, gzip, gzip; bits 2 and
    /// 3, the destination: 4 MiB, the content's size, one byte less, or <c>(flags &gt;&gt; 4 &amp; 3) * 97</c>
    /// bytes; bits 6 and 7, the source and the destination against the lower guard page rather than the
    /// upper.
    /// </summary>
    /// <remarks>
    /// zlib-ng's <c>inflate</c>, called once over the whole stream into a destination of the same size,
    /// as .NET 11's decoders call it, gives the verdict: the decoder must return its status and error,
    /// and when it decodes, take the bytes zlib-ng takes and write the bytes it writes; otherwise take and
    /// write nothing. <see cref="ZlibDecompressor.TryDecompress"/> must agree.
    /// </remarks>
    public static void Decompress(ReadOnlySpan<byte> input)
    {
        if (input.IsEmpty)
        {
            return;
        }

        int flags = input[0];
        ReadOnlySpan<byte> stream = input[1..];
        ZlibFormat format = FormatOf(flags & 3);
        int capacity = ((flags >> 2) & 3) switch
        {
            0 => MaxContent,
            1 or 2 => ContentSize(stream, format) - ((flags >> 2) & 3) + 1,
            _ => ((flags >> 4) & 3) * 97,
        };
        capacity = Math.Max(capacity, 0);
        var expected = Oracle.Expected(stream, capacity, format);

        Span<byte> src = (flags & 0x40) != 0 ? Source.AtStart(stream.Length) : Source.AtEnd(stream.Length);
        stream.CopyTo(src);
        Span<byte> dst = (flags & 0x80) != 0 ? Destination.AtStart(capacity) : Destination.AtEnd(capacity);
        ZlibDecompressor decompressor = Decompressors[(int)format];
        OperationStatus status = decompressor.Decompress(src, dst, out int consumed, out int written);
        ZlibError error = decompressor.LastError;
        string verdict = $"{format} into {capacity}: managed {status} ({error}), zlib-ng {expected.Status} ({expected.Error}, {expected.Content.Length} bytes)";
        if (status != expected.Status || error != expected.Error)
        {
            throw new FuzzFailure(verdict);
        }

        if (status == OperationStatus.Done)
        {
            if (consumed != expected.Consumed || written != expected.Content.Length || !dst[..written].SequenceEqual(expected.Content))
            {
                throw new FuzzFailure($"{verdict}: decoded otherwise");
            }
        }
        else if (consumed != 0 || written != 0)
        {
            throw new FuzzFailure($"{verdict}, yet {consumed} bytes consumed and {written} written");
        }

        bool done = decompressor.TryDecompress(src, dst, out int tryWritten);
        if (done != (status == OperationStatus.Done && consumed == stream.Length) || (done && tryWritten != written))
        {
            throw new FuzzFailure($"{verdict}: TryDecompress returned {done} with {tryWritten} bytes");
        }
    }

    /// <summary>What zlib-ng decodes of the stream into 4 MiB.</summary>
    private static int ContentSize(ReadOnlySpan<byte> stream, ZlibFormat format) => Oracle.Expected(stream, MaxContent, format).Content.Length;

    /// <summary>
    /// <c>[level and format][window and memory][flags][content]</c>. The first byte: the level, its value
    /// modulo 10; the format, its tenth modulo 3; the strategy, its thirtieth modulo 5. The second: the
    /// window, 8 plus its low 3 bits; the memory level, 1 plus the rest modulo 9. Flags: bits 0 and 1, the
    /// destination: the bound, zlib-ng's stream's size, one byte less, or <c>(flags &gt;&gt; 2 &amp; 15) * 97</c>
    /// bytes; bits 6 and 7, the source and the destination against the lower guard page rather than the
    /// upper. The content is cut at 1 MiB.
    /// </summary>
    /// <remarks>
    /// zlib-ng's <c>deflate(Z_FINISH)</c>, called once on a new stream with the same parameters, as
    /// .NET 11's <c>TryCompress</c> calls it, gives the verdict: the compressor must write its bytes, or
    /// refuse when it does not fit, and the stream must decode back. The compressors are reused from one
    /// input to the next, as an application reuses them.
    /// </remarks>
    public static void Compress(ReadOnlySpan<byte> input)
    {
        if (input.Length < 3)
        {
            return;
        }

        int level = input[0] % 10;
        ZlibFormat format = FormatOf(input[0] / 10);
        var strategy = (ZlibStrategy)(input[0] / 30 % 5);
        int windowLog = 8 + (input[1] & 7);
        int memoryLevel = 1 + ((input[1] >> 3) % 9);
        int flags = input[2];
        ReadOnlySpan<byte> content = input[3..];
        if (content.Length > 1 << 20)
        {
            content = content[..(1 << 20)];
        }

        int bound = ZlibCompressor.GetMaxCompressedLength(content.Length, format);
        int capacity = (flags & 3) switch
        {
            0 => bound,
            1 or 2 => NativeZlib.TryCompress(content.ToArray(), level, format, windowLog, memoryLevel, (int)strategy, bound)!.Length - (flags & 3) + 1,
            _ => ((flags >> 2) & 15) * 97,
        };

        byte[]? expected = NativeZlib.TryCompress(content.ToArray(), level, format, windowLog, memoryLevel, (int)strategy, capacity);
        Span<byte> src = (flags & 0x40) != 0 ? Source.AtStart(content.Length) : Source.AtEnd(content.Length);
        content.CopyTo(src);
        Span<byte> dst = (flags & 0x80) != 0 ? Destination.AtStart(capacity) : Destination.AtEnd(capacity);
        (int, ZlibFormat, int, int, ZlibStrategy) key = (level, format, windowLog, memoryLevel, strategy);
        if (!Compressors.TryGetValue(key, out ZlibCompressor? compressor))
        {
            // Each holds 420 KiB at most: a few hundred of them, no more.
            if (Compressors.Count >= 256)
            {
                Compressors.Clear();
            }

            var options = new ZlibCompressionOptions { Level = level, WindowLog = windowLog, MemoryLevel = memoryLevel, Strategy = strategy };
            Compressors[key] = compressor = new ZlibCompressor(options, format);
        }

        OperationStatus status = compressor.Compress(src, dst, out int consumed, out int written);
        string verdict = $"{format} l{level} w{windowLog} m{memoryLevel} {strategy}, {content.Length} bytes into {capacity}: managed {status}, zlib-ng {(expected is null ? "refuses" : $"{expected.Length} bytes")}";
        if (expected is null)
        {
            if (status != OperationStatus.DestinationTooSmall || consumed != 0 || written != 0)
            {
                throw new FuzzFailure($"{verdict}: zlib-ng refuses it");
            }

            return;
        }

        if (status != OperationStatus.Done || consumed != content.Length || !dst[..written].SequenceEqual(expected))
        {
            throw new FuzzFailure($"{verdict}: other bytes, the first difference at {dst[..written].CommonPrefixLength(expected)}");
        }

        Span<byte> decoded = Destination.AtStart(content.Length);
        if (!Decompressors[(int)format].TryDecompress(expected, decoded, out int decodedLength) || decodedLength != content.Length || !content.SequenceEqual(decoded))
        {
            throw new FuzzFailure($"{verdict}: the stream does not decode back");
        }
    }

    public static IEnumerable<byte[]> CompressSeeds()
    {
        int seed = 0;
        foreach (string kind in DataKinds.All)
        {
            foreach (int size in (int[])[0, 1, 100, 5000, 70_000])
            {
                int levelAndFormat = (seed * 7) % 150;
                int windowAndMemory = seed % 5 == 0 ? (seed * 13) & 0xFF : 7 | (7 << 3);
                byte[] content = DataKinds.Generate(kind, size, seed + 1);
                yield return [(byte)levelAndFormat, (byte)windowAndMemory, (byte)(seed * 37), .. content];
                seed++;
            }
        }
    }

    public static IEnumerable<byte[]> DecompressSeeds()
    {
        int seed = 0;
        foreach (string kind in DataKinds.All)
        {
            for (int level = 0; level <= 9; level += 1 + (seed % 3))
            {
                byte[] content = DataKinds.Generate(kind, 100 + (seed * 1499 % 20_000), seed + 1);
                ZlibFormat format = FormatOf(seed);
                int strategy = seed % 7 == 0 ? 1 + (seed % 4) : 0;
                byte[] stream = NativeZlib.Compress(content, level, format, 9 + (seed % 7), 1 + (seed % 9), strategy);
                yield return [(byte)((seed & 0xCC) | (int)format), .. stream];
                seed++;
            }
        }
    }
}
