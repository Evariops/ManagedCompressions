using System;
using System.Buffers;
using System.Collections.Generic;
using ManagedCompressions.Zlib.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>
/// <see cref="ZlibDecompressor"/> on zlib-ng's streams, whole and damaged: the same content, and the
/// same verdict with the same error as zlib-ng's <c>inflate</c>.
/// </summary>
public sealed class DecompressorTests
{
    public static TheoryData<ZlibFormat, int, int> Streams()
    {
        TheoryData<ZlibFormat, int, int> cases = [];
        foreach (ZlibFormat format in new[] { ZlibFormat.Deflate, ZlibFormat.Zlib, ZlibFormat.Gzip })
        {
            for (int level = 0; level <= 9; level++)
            {
                foreach (int strategy in new[] { 0, 1, 2, 3, 4 })
                {
                    if (strategy != 0 && level != 6)
                    {
                        continue;
                    }

                    cases.Add(format, level, strategy);
                }
            }
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(Streams))]
    public void DecodesZlibNgsStreams(ZlibFormat format, int level, int strategy)
    {
        var decompressor = new ZlibDecompressor(format);
        foreach (string kind in DataKinds.All)
        {
            foreach (int size in new[] { 0, 1, 2, 3, 100, 1000, 33_000, 70_000, 300_000 })
            {
                byte[] data = DataKinds.Generate(kind, size);
                foreach (int windowLog in new[] { 15, 9 })
                {
                    byte[] stream = NativeZlib.Compress(data, level, format, windowLog, 8, strategy);
                    byte[] content = new byte[size + 7];
                    OperationStatus status = decompressor.Decompress(stream, content, out int consumed, out int written);
                    Assert.True(status == OperationStatus.Done, $"{kind} {size} w{windowLog}: {status} {decompressor.LastError}");
                    Assert.Equal(stream.Length, consumed);
                    Assert.Equal(size, written);
                    Assert.True(data.AsSpan().SequenceEqual(content.AsSpan(0, written)), $"{kind} {size} w{windowLog}: content differs");

                    // Exactly the room it needs, and followed by other data.
                    byte[] exact = new byte[size];
                    byte[] followed = [.. stream, 1, 2, 3];
                    Assert.Equal(OperationStatus.Done, decompressor.Decompress(followed, exact, out consumed, out written));
                    Assert.Equal(stream.Length, consumed);
                    Assert.True(data.AsSpan().SequenceEqual(exact));
                }
            }
        }
    }

    /// <summary>
    /// <see cref="ZlibDecompressor.TryDecompress"/> answers as .NET 11's does, but for an empty content into an
    /// empty destination: it fits, and .NET's looks at no source when it has no room.
    /// </summary>
    [Theory]
    [InlineData(ZlibFormat.Deflate)]
    [InlineData(ZlibFormat.Zlib)]
    [InlineData(ZlibFormat.Gzip)]
    public void TryDecompress_answers_as_dotnets_and_an_empty_content_needs_no_room(ZlibFormat format)
    {
        var decompressor = new ZlibDecompressor(format);
        byte[] empty = NativeZlib.Compress([], 6, format);
        Assert.True(decompressor.TryDecompress(empty, [], out int written));
        Assert.Equal(0, written);

#if NET11_0_OR_GREATER
        foreach (int size in new[] { 0, 1, 3 })
        {
            byte[] stream = NativeZlib.Compress(new byte[size], 6, format);
            foreach (byte[] source in new[] { stream, stream[..^1], [.. stream, 9], [] })
            {
                for (int room = 0; room <= size + 1; room++)
                {
                    if (room == 0 && source == stream && size == 0)
                    {
                        continue;
                    }

                    byte[] theirs = new byte[room];
                    bool expected = format switch
                    {
                        ZlibFormat.Deflate => System.IO.Compression.DeflateDecoder.TryDecompress(source, theirs, out written),
                        ZlibFormat.Zlib => System.IO.Compression.ZLibDecoder.TryDecompress(source, theirs, out written),
                        _ => System.IO.Compression.GZipDecoder.TryDecompress(source, theirs, out written),
                    };
                    string what = $"{format}, {size} bytes, a source of {source.Length}, room for {room}";
                    Assert.True(expected == decompressor.TryDecompress(source, new byte[room], out int ours), what);
                    Assert.True(written == ours, what);
                }
            }
        }
#endif
    }

    [Theory]
    [InlineData(ZlibFormat.Deflate)]
    [InlineData(ZlibFormat.Zlib)]
    [InlineData(ZlibFormat.Gzip)]
    public void TruncatedStreamsAndSmallDestinationsGetZlibNgsVerdict(ZlibFormat format)
    {
        var decompressor = new ZlibDecompressor(format);
        foreach (string kind in new[] { "text", "incompressible", "repeats", "json" })
        {
            foreach (int level in new[] { 0, 1, 6, 9 })
            {
                byte[] data = DataKinds.Generate(kind, 5000);
                byte[] stream = NativeZlib.Compress(data, level, format);
                for (int cut = 0; cut <= stream.Length; cut += cut < 40 || stream.Length - cut < 40 ? 1 : 97)
                {
                    foreach (int capacity in new[] { data.Length, data.Length + 10, data.Length - 1, data.Length / 2, 0 })
                    {
                        Check(decompressor, stream.AsSpan(0, cut), Math.Max(capacity, 0), format, $"{kind} l{level} cut {cut} cap {capacity}");
                    }
                }
            }
        }
    }

    [Theory]
    [InlineData(ZlibFormat.Deflate)]
    [InlineData(ZlibFormat.Zlib)]
    [InlineData(ZlibFormat.Gzip)]
    public void DamagedStreamsGetZlibNgsVerdict(ZlibFormat format)
    {
        var decompressor = new ZlibDecompressor(format);
        var random = new Random(12345 + (int)format);
        foreach (string kind in DataKinds.All)
        {
            foreach (int level in new[] { 0, 1, 2, 4, 6, 9 })
            {
                byte[] data = DataKinds.Generate(kind, 1 + random.Next(3000));
                byte[] stream = NativeZlib.Compress(data, level, format, strategy: level == 2 ? 4 : 0);
                for (int trial = 0; trial < 300; trial++)
                {
                    byte[] damaged = (byte[])stream.Clone();
                    int flips = 1 + random.Next(3);
                    for (int f = 0; f < flips; f++)
                    {
                        int at = random.Next(damaged.Length);
                        damaged[at] ^= (byte)(1 << random.Next(8));
                    }

                    if (random.Next(4) == 0)
                    {
                        damaged[random.Next(damaged.Length)] = (byte)random.Next(256);
                    }

                    int capacity = random.Next(3) switch
                    {
                        0 => data.Length,
                        1 => data.Length + random.Next(100),
                        _ => random.Next(data.Length + 1),
                    };
                    Check(decompressor, damaged, capacity, format, $"{kind} l{level} trial {trial}");
                }
            }
        }
    }

    [Fact]
    public void RandomBytesGetZlibNgsVerdict()
    {
        var random = new Random(777);
        foreach (ZlibFormat format in new[] { ZlibFormat.Deflate, ZlibFormat.Zlib, ZlibFormat.Gzip })
        {
            var decompressor = new ZlibDecompressor(format);
            for (int trial = 0; trial < 20_000; trial++)
            {
                byte[] input = new byte[1 + random.Next(64)];
                random.NextBytes(input);
                if (format == ZlibFormat.Zlib && input.Length >= 2 && random.Next(2) == 0)
                {
                    input[0] = 0x78;
                    input[1] = 0x9C;
                }
                else if (format == ZlibFormat.Gzip && input.Length >= 10 && random.Next(2) == 0)
                {
                    input[0] = 0x1F;
                    input[1] = 0x8B;
                    input[2] = 8;
                    input[3] &= 0x1F;
                }

                Check(decompressor, input, random.Next(300), format, $"trial {trial}");
            }
        }
    }

    /// <summary>
    /// Length code 284 with its five extra bits at 31 makes 258, a length RFC 1951 gives to code 285
    /// alone: zlib and zlib-ng decode it, and so does the decoder, as SECURITY.md says. Once, where the
    /// careful loop decodes, and hundreds of times, where the fast loop does.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(400)]
    public void LengthCode284WithExtraBits31IsDecodedAsZlibNgDecodesIt(int matches)
    {
        var bits = new List<int>();
        void Put(int value, int count)
        {
            for (int i = 0; i < count; i++)
            {
                bits.Add((value >> i) & 1);
            }
        }

        void PutCode(int code, int length)
        {
            for (int i = length - 1; i >= 0; i--)
            {
                bits.Add((code >> i) & 1);
            }
        }

        Put(1, 1);                  // the last block,
        Put(1, 2);                  // of fixed codes:
        PutCode(0x30 + 'a', 8);     // a literal,
        for (int i = 0; i < matches; i++)
        {
            PutCode(0xC0 + 4, 8);   // code 284,
            Put(31, 5);             // extra bits 31: 258,
            PutCode(0, 5);          // at distance 1;
        }

        PutCode(0, 7);              // the end of the block.
        byte[] stream = new byte[(bits.Count + 7) / 8];
        for (int i = 0; i < bits.Count; i++)
        {
            stream[i >> 3] |= (byte)(bits[i] << (i & 7));
        }

        var decompressor = new ZlibDecompressor(ZlibFormat.Deflate);
        int content = 1 + (258 * matches);
        Assert.Equal(content, Oracle.Expected(stream, content, ZlibFormat.Deflate).Content.Length);
        foreach (int capacity in new[] { content, content - 1, content + 1000 })
        {
            Check(decompressor, stream, capacity, ZlibFormat.Deflate, $"{matches} matches into {capacity}");
        }
    }

    /// <summary>
    /// The incomplete codes zlib-ng accepts in a dynamic block, which zlib-ng's own compressor never
    /// writes: a literal/length or distance code of a single code of one bit, whose other one-bit code
    /// is invalid. Decoded, and read where the invalid code is, once where the careful loop decodes and
    /// hundreds of times where the fast loop does.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(400)]
    public void SingleCodesOfOneBitGetZlibNgsVerdict(int matches)
    {
        var decompressor = new ZlibDecompressor(ZlibFormat.Deflate);
        int[] onlyEnd = new int[257];
        onlyEnd[256] = 1;
        int[] matchLiterals = new int[258];
        matchLiterals['a'] = 2;
        matchLiterals[256] = 2;
        matchLiterals[257] = 1;

        // The end of the block alone: its code, 0, and the invalid one, 1.
        Check(decompressor, DynamicBlock(onlyEnd, [1], put => put(0, 1)), 10, ZlibFormat.Deflate, "end alone");
        Check(decompressor, DynamicBlock(onlyEnd, [1], put => put(1, 1)), 10, ZlibFormat.Deflate, "end alone, invalid code");

        // Matches of 3 (257, code 0) from the single distance code, symbol 0 (distance 1) or 1
        // (distance 2), code 0; the end (code 11) or the invalid distance code, 1.
        foreach ((int[] distances, int literals) in new[] { (new[] { 1 }, 1), (new[] { 0, 1 }, 2) })
        {
            foreach (bool invalid in new[] { false, true })
            {
                byte[] stream = DynamicBlock(matchLiterals, distances, put =>
                {
                    for (int i = 0; i < literals; i++)
                    {
                        put(0b10, 2);
                    }

                    for (int i = 0; i < matches; i++)
                    {
                        put(0, 1);
                        put(invalid && i == matches - 1 ? 1 : 0, 1);
                    }

                    put(0b11, 2);
                });
                int content = literals + (3 * matches);
                Assert.Equal(invalid ? OperationStatus.InvalidData : OperationStatus.Done, Oracle.Expected(stream, content, ZlibFormat.Deflate).Status);
                foreach (int capacity in new[] { content, content - 1, content + 1000 })
                {
                    Check(decompressor, stream, capacity, ZlibFormat.Deflate, $"distances {distances.Length}, {matches} matches, invalid {invalid}, into {capacity}");
                }
            }
        }
    }

    /// <summary>
    /// A last dynamic block of the code lengths given, its codes written by <paramref name="body"/> as
    /// codes (MSB first). The code length code gives 0, 1 and 2 and 18 (a run of zeros) two bits each.
    /// </summary>
    private static byte[] DynamicBlock(int[] literalLengths, int[] distanceLengths, Action<Action<int, int>> body)
    {
        var bits = new List<int>();
        void Put(int value, int count)
        {
            for (int i = 0; i < count; i++)
            {
                bits.Add((value >> i) & 1);
            }
        }

        void PutCode(int code, int length)
        {
            for (int i = length - 1; i >= 0; i--)
            {
                bits.Add((code >> i) & 1);
            }
        }

        Put(1, 1);
        Put(2, 2);
        Put(literalLengths.Length - 257, 5);
        Put(distanceLengths.Length - 1, 5);
        Put(18 - 4, 4);

        // In the order of RFC 1951 (16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1): 18,
        // 0, 2 and 1 take two bits.
        int[] order = [16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1];
        foreach (int symbol in order)
        {
            Put(symbol is 0 or 1 or 2 or 18 ? 2 : 0, 3);
        }

        int[] lengths = [.. literalLengths, .. distanceLengths];
        for (int i = 0; i < lengths.Length;)
        {
            int run = 0;
            while (i + run < lengths.Length && lengths[i + run] == 0 && run < 138)
            {
                run++;
            }

            if (run >= 11)
            {
                PutCode(0b11, 2);
                Put(run - 11, 7);
                i += run;
            }
            else
            {
                PutCode(lengths[i], 2);
                i++;
            }
        }

        body(PutCode);
        byte[] stream = new byte[(bits.Count + 7) / 8];
        for (int i = 0; i < bits.Count; i++)
        {
            stream[i >> 3] |= (byte)(bits[i] << (i & 7));
        }

        return stream;
    }

    private static void Check(ZlibDecompressor decompressor, ReadOnlySpan<byte> input, int capacity, ZlibFormat format, string what)
    {
        var expected = Oracle.Expected(input, capacity, format);
        byte[] output = new byte[capacity];
        OperationStatus status = decompressor.Decompress(input, output, out int consumed, out int written);
        Assert.True(
            expected.Status == status && expected.Error == decompressor.LastError,
            $"{format} {what}: zlib-ng {expected.Status}/{expected.Error}, managed {status}/{decompressor.LastError}");
        if (status == OperationStatus.Done)
        {
            Assert.Equal(expected.Consumed, consumed);
            Assert.Equal(expected.Content.Length, written);
            Assert.True(expected.Content.AsSpan().SequenceEqual(output.AsSpan(0, written)), $"{format} {what}: content differs");
        }
    }
}
