using System;
using System.Buffers;
using System.Collections.Generic;
using ManagedCompressions.Zlib;
using ManagedCompressions.Zlib.Internal;
using ManagedCompressions.Zlib.Tests.Support;
using ManagedCompressions.Zstd.Tests.Support;

namespace ManagedCompressions.Fuzz;

/// <summary>
/// ManagedCompressions.Zlib against zlib-ng, the zlib .NET ships in System.IO.Compression.Native.
/// The sources and destinations lie against inaccessible pages, so one byte read or written past either
/// end faults.
/// </summary>
internal static class ZlibTargets
{
    private const int MaxContent = 1 << 22;

    private static readonly GuardedBuffer Source = new(MaxContent);
    private static readonly GuardedBuffer Destination = new(MaxContent);
    private static readonly ZlibDecompressor[] Decompressors = [new(ZlibFormat.Deflate), new(ZlibFormat.Zlib), new(ZlibFormat.Gzip)];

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

    private static readonly Dictionary<(int, ZlibFormat, int, int, ZlibStrategy), ZlibCompressor> Compressors = [];

    /// <summary>
    /// <c>[level and format][window and memory][flags][content]</c>. The first byte: the level, its value
    /// modulo 10; the format, its tenth modulo 3; the strategy, its thirtieth modulo 5. The second: the
    /// window, 8 plus its low 3 bits; the memory level, 1 plus the rest modulo 9. Flags: bits 0 and 1, the
    /// destination: the bound, the stream's size, one byte less, or <c>(flags &gt;&gt; 2 &amp; 15) * 97</c>
    /// bytes; bits 6 and 7, the source and the destination against the lower guard page rather than the
    /// upper; bits 2 to 5 all set, where they do not size the destination, a longer content through
    /// <see cref="ZlibCompressor.CompressAsync"/> as well. The content is cut at 1 MiB.
    /// </summary>
    /// <remarks>
    /// The compressor must write a stream into the bound, which zlib-ng's <c>inflate</c> and the
    /// decompressor decode back to the content, whose DEFLATE data has complete codes only and no match
    /// past the window (<see cref="DeflateAudit"/>); into any other destination, the same stream when it
    /// fits, and nothing, refused, when it does not. The compressors are reused from input to input, as an
    /// application reuses them. The content cut into sections, as <see cref="ZlibCompressor.CompressAsync"/>
    /// cuts a larger one, must also make a stream that holds to the same.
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

        (int, ZlibFormat, int, int, ZlibStrategy) key = (level, format, windowLog, memoryLevel, strategy);
        if (!Compressors.TryGetValue(key, out ZlibCompressor? compressor))
        {
            if (Compressors.Count >= 256)
            {
                Compressors.Clear();
            }

            var options = new ZlibCompressionOptions { Level = level, WindowLog = windowLog, MemoryLevel = memoryLevel, Strategy = strategy };
            Compressors[key] = compressor = new ZlibCompressor(options, format);
        }

        string what = $"{format} l{level} w{windowLog} m{memoryLevel} {strategy}, {content.Length} bytes";
        int bound = ZlibCompressor.GetMaxCompressedLength(content.Length, format);
        byte[] whole = new byte[bound];
        if (compressor.Compress(content, whole, out int wholeConsumed, out int size) != OperationStatus.Done || wholeConsumed != content.Length)
        {
            throw new FuzzFailure($"{what}: over the bound {bound}");
        }

        byte[] stream = whole.AsSpan(0, size).ToArray();
        var expected = Oracle.Expected(stream, content.Length, format);
        if (expected.Status != OperationStatus.Done || expected.Consumed != size || !content.SequenceEqual(expected.Content))
        {
            throw new FuzzFailure($"{what}: zlib-ng reads {expected.Status} ({expected.Error})");
        }

        Span<byte> decoded = Destination.AtStart(content.Length);
        if (!Decompressors[(int)format].TryDecompress(stream, decoded, out int decodedLength) || decodedLength != content.Length || !content.SequenceEqual(decoded))
        {
            throw new FuzzFailure($"{what}: the decompressor reads otherwise");
        }

        int header = format switch { ZlibFormat.Zlib => 2, ZlibFormat.Gzip => 10, _ => 0 };
        int trailer = format switch { ZlibFormat.Zlib => 4, ZlibFormat.Gzip => 8, _ => 0 };
        DeflateAudit.Check(stream.AsSpan(header, size - header - trailer), content, windowLog);

        if (level != 0)
        {
            Sections(content, compressor, windowLog, 1 + (((flags * 257) + content.Length) % 40_000), what);
            if ((flags & 0x3C) == 0x3C && (flags & 3) != 3)
            {
                Async(content, compressor, format, windowLog, what);
            }
        }

        int capacity = (flags & 3) switch
        {
            0 => bound,
            1 or 2 => size - (flags & 3) + 1,
            _ => ((flags >> 2) & 15) * 97,
        };
        Span<byte> src = (flags & 0x40) != 0 ? Source.AtStart(content.Length) : Source.AtEnd(content.Length);
        content.CopyTo(src);
        Span<byte> dst = (flags & 0x80) != 0 ? Destination.AtStart(capacity) : Destination.AtEnd(capacity);
        OperationStatus status = compressor.Compress(src, dst, out int consumed, out int written);
        if (capacity >= size)
        {
            if (status != OperationStatus.Done || consumed != content.Length || !dst[..written].SequenceEqual(stream))
            {
                throw new FuzzFailure($"{what}: into {capacity}, {status} and other bytes than into the bound");
            }
        }
        else if (status != OperationStatus.DestinationTooSmall || consumed != 0 || written != 0)
        {
            throw new FuzzFailure($"{what}: into {capacity}, below the stream's {size}, {status} with {consumed} taken and {written} written");
        }
    }

    /// <summary>
    /// The content stretched to three sections through <see cref="ZlibCompressor.CompressAsync"/>, on this
    /// thread, whose coverage libFuzzer follows, then on three: the same stream, which reads back.
    /// </summary>
    private static void Async(ReadOnlySpan<byte> content, ZlibCompressor compressor, ZlibFormat format, int windowLog, string what)
    {
        byte[] whole = Stretched.Create(content, (2 * CompressEngine.SectionSize) + 70_000);
        byte[] output = new byte[ZlibCompressor.GetMaxCompressedLength(whole.Length, format)];
        byte[] shared = new byte[output.Length];
        int written = compressor.CompressAsync(whole, output, 1).AsTask().GetAwaiter().GetResult();
        int size = compressor.CompressAsync(whole, shared, 3).AsTask().GetAwaiter().GetResult();
        if (!output.AsSpan(0, written).SequenceEqual(shared.AsSpan(0, size)))
        {
            throw new FuzzFailure($"{what}, CompressAsync: {size} bytes on three threads, {written} on one, or other ones");
        }

        var expected = Oracle.Expected(shared[..size], whole.Length, format);
        if (expected.Status != OperationStatus.Done || expected.Consumed != size || !whole.AsSpan().SequenceEqual(expected.Content))
        {
            throw new FuzzFailure($"{what}, CompressAsync: zlib-ng reads {expected.Status} ({expected.Error})");
        }

        int header = format switch { ZlibFormat.Zlib => 2, ZlibFormat.Gzip => 10, _ => 0 };
        int trailer = format switch { ZlibFormat.Zlib => 4, ZlibFormat.Gzip => 8, _ => 0 };
        DeflateAudit.Check(shared.AsSpan(header, size - header - trailer), whole, windowLog);
    }

    /// <summary>
    /// The content cut into sections of <paramref name="size"/> bytes, compressed by two engines in turn as
    /// <see cref="ZlibCompressor.CompressAsync"/> shares its larger ones out: a raw stream all the same.
    /// </summary>
    private static void Sections(ReadOnlySpan<byte> content, ZlibCompressor compressor, int windowLog, int size, string what)
    {
        var options = new ZlibCompressionOptions { Level = compressor.Level, WindowLog = windowLog, MemoryLevel = compressor.MemoryLevel, Strategy = compressor.Strategy };
        CompressEngine[] engines = [new(options, ZlibFormat.Deflate), new(options, ZlibFormat.Deflate)];
        var stream = new List<byte>();
        byte[] output = new byte[CompressEngine.SectionCapacity(size, last: true) + 5];
        int section = 0;
        for (int start = 0; start == 0 || start < content.Length; start += size)
        {
            int length = Math.Min(size, content.Length - start);
            int history = Math.Min(start, 1 << windowLog);
            int written = engines[section++ & 1].CompressSection(content.Slice(start - history, history + length), history, output, start + length == content.Length);
            stream.AddRange(output.AsSpan(0, written));
        }

        byte[] whole = [.. stream];
        var expected = Oracle.Expected(whole, content.Length, ZlibFormat.Deflate);
        if (expected.Status != OperationStatus.Done || expected.Consumed != whole.Length || !content.SequenceEqual(expected.Content))
        {
            throw new FuzzFailure($"{what}, in sections of {size}: zlib-ng reads {expected.Status} ({expected.Error})");
        }

        DeflateAudit.Check(whole, content, windowLog);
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
                if (size == 5000)
                {
                    // CompressAsync too.
                    yield return [(byte)levelAndFormat, (byte)windowAndMemory, 0x3C, .. content];
                }

                seed++;
            }
        }
    }
}
