using System;
using System.Buffers;
using System.Collections.Generic;
using ManagedCompressions.Brotli.Internal;
using ManagedCompressions.Brotli.Tests.Support;
using Xunit;
using DotNetBrotliEncoder = System.IO.Compression.BrotliEncoder;

namespace ManagedCompressions.Brotli.Tests;

/// <summary>
/// Qualities 10 and 11 where they do otherwise than brotli to find what it finds: the trees searched many
/// positions ahead of the parser, and the dictionary's words tried by two of their bytes. The streams are
/// brotli's.
/// </summary>
public sealed class SearchAheadTests
{
    /// <summary>Copies of a few bytes, or of hundreds, that cover positions searched already, in a window or in several.</summary>
    [Theory]
    [InlineData(10, 22, 1 << 20, 0)]
    [InlineData(10, 18, 1 << 20, 400)]
    [InlineData(10, 17, 1 << 19, 170)]
    [InlineData(10, 16, 1 << 18, 400)]
    [InlineData(11, 22, 1 << 19, 0)]
    [InlineData(11, 18, 3 << 18, 700)]
    [InlineData(11, 17, 1 << 19, 340)]
    public void CopiesOfAnyLengthWriteBrotlisStream(int quality, int window, int size, int longCopies)
    {
        var random = new Random((quality * 100) + window);
        foreach (int symbols in (int[])[3, 256])
        {
            AssertBrotlisStream(Copies(random, size, symbols, longCopies), quality, window, $"{symbols} symbols");
        }
    }

    /// <summary>Content repeated from about a window back: the walks visit the nodes whose places their batch's positions take.</summary>
    [Theory]
    [InlineData(10, 17)]
    [InlineData(10, 18)]
    [InlineData(11, 17)]
    public void WalksReachTheNodesTheirBatchReplaces(int quality, int window)
    {
        var random = new Random(quality + window);
        byte[] data = Copies(random, 3 << window, 60, 0);
        for (int position = (1 << window) + 300; position < data.Length - 40;)
        {
            int count = random.Next(4, 40);
            data.AsSpan(position - (1 << window) + random.Next(0, 250), count).CopyTo(data.AsSpan(position));
            position += count + random.Next(20);
        }

        AssertBrotlisStream(data, quality, window, "a window back");
    }

    /// <summary>
    /// A copy of thousands of bytes that only the last distance gives, the tree having stopped at a nearer one:
    /// the parser passes over positions whose searches told nothing of it, and those are undone.
    /// </summary>
    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public void ACopyOnlyTheLastDistanceGivesUndoesSearches(int quality)
    {
        var random = new Random(quality);
        for (int i = 0; i < 6; i++)
        {
            byte[] data = Copies(random, 600_000, 256, 0);
            // The copy lies in one of the encoder's blocks of 256 KiB.
            const int first = 240_000;
            const int distance = 60_000;
            const int second = first + distance;
            const int length = 24_000;
            data.AsSpan(first, 140).CopyTo(data.AsSpan(second - 4000));
            data.AsSpan(first - 101, length + 101).CopyTo(data.AsSpan(second - 101));
            data[second - 1] ^= 0x55;

            // What the copy covers comes back later, in part.
            for (int position = second + length + 1000; position < data.Length - 100; position += random.Next(20, 300))
            {
                data.AsSpan(first + random.Next(length - 100), random.Next(4, 60)).CopyTo(data.AsSpan(position));
            }

            AssertBrotlisStream(data, quality, 22, $"copy {i}");
        }
    }

    /// <summary>Runs, and patterns of a few bytes, up to the end of the data: a hash comes back within a batch, which ends before it.</summary>
    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public void ABatchEndsWhereAHashComesBack(int quality)
    {
        var random = new Random(quality);
        byte[] data = Copies(random, 500_000, 200, 0);
        for (int position = 1000; position < data.Length;)
        {
            int period = random.Next(4) == 0 ? 1 : random.Next(1, 130);
            int count = Math.Min(data.Length - position, random.Next(5) == 0 ? random.Next(3000) : random.Next(400));
            for (int i = 0; i < count; i++)
            {
                data[position + i] = data[position + i - period];
            }

            position += count + random.Next(1500);
        }

        foreach (int tail in (int[])[0, 100, 149, 151, 200, 324, 326, 2000])
        {
            data.AsSpan(data.Length - tail).Fill(7);
            AssertBrotlisStream(data, quality, 20, $"a run of {tail} at the end");
        }
    }

    /// <summary>Blocks of any size, flushed or not: the last positions of one are stored with the next one's bytes.</summary>
    [Theory]
    [InlineData(10, 22)]
    [InlineData(10, 17)]
    [InlineData(11, 18)]
    public void BlocksWriteBrotlisStream(int quality, int window)
    {
        var random = new Random(quality * window);
        byte[] data = Copies(random, 800_000, 100, 500);
        using var native = new DotNetBrotliEncoder(quality, window);
        var managed = new BrotliStreamEncoder(quality, window);
        byte[] expected = new byte[1 << 21];
        byte[] actual = new byte[1 << 21];
        for (int position = 0; position < data.Length;)
        {
            int length = Math.Min(position < 200_000 ? 200_000 : random.Next(1, random.Next(3) == 0 ? 90_000 : 900), data.Length - position);
            bool final = position + length == data.Length;
            ReadOnlySpan<byte> source = data.AsSpan(position, length);
            Assert.Equal(OperationStatus.Done, native.Compress(source, expected, out _, out int nativeWritten, final));
            Assert.Equal(OperationStatus.Done, managed.Compress(source, actual, out _, out int managedWritten, final));
            if (!final && random.Next(2) == 0)
            {
                Assert.Equal(OperationStatus.Done, native.Flush(expected.AsSpan(nativeWritten), out int nativeFlushed));
                Assert.Equal(OperationStatus.Done, managed.Flush(actual.AsSpan(managedWritten), out int managedFlushed));
                nativeWritten += nativeFlushed;
                managedWritten += managedFlushed;
            }

            Assert.True(expected.AsSpan(0, nativeWritten).SequenceEqual(actual.AsSpan(0, managedWritten)), $"not brotli's bytes for the {length} at {position}");
            position += length;
        }
    }

    /// <summary>The dictionary's words, as they are, cut or with upper case letters, among prefixes and suffixes of its transforms.</summary>
    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public void TheDictionarysWordsWriteBrotlisStream(int quality) =>
        AssertBrotlisStream(Words(new Random(quality), 400_000), quality, 22, "words");

    /// <summary>
    /// The words that match by at least some length are those found when any length will do: two bytes of a
    /// word tell enough of it.
    /// </summary>
    [Fact]
    public unsafe void AskingForLongerWordsLosesNone()
    {
        const int longest = StaticDictionaryLut.MaxStaticDictionaryMatchLen;
        byte[] data = Words(new Random(3), 60_000);
        uint* all = stackalloc uint[longest + 1];
        uint* some = stackalloc uint[longest + 1];
        int found = 0;
        fixed (byte* start = data)
        {
            for (int position = 0; position < data.Length - 100; position++)
            {
                nuint length = (nuint)(position % 5 == 0 ? 4 + (position % 40) : 60);
                new Span<uint>(all, longest + 1).Fill(StaticDictionaryLut.InvalidMatch);
                StaticDictionaryLut.FindAllStaticDictionaryMatches(start + position, 4, length, all);
                for (int least = 5; least <= longest; least += 1 + (position % 3))
                {
                    new Span<uint>(some, longest + 1).Fill(StaticDictionaryLut.InvalidMatch);
                    bool any = StaticDictionaryLut.FindAllStaticDictionaryMatches(start + position, (nuint)least, length, some);
                    for (int i = least; i <= longest; i++)
                    {
                        Assert.True(all[i] == some[i], $"length {i} at {position}, {least} asked");
                        if (some[i] != StaticDictionaryLut.InvalidMatch)
                        {
                            Assert.True(any);
                            found++;
                        }
                    }
                }
            }
        }

        Assert.True(found > 10_000, $"{found} words");
    }

    private static void AssertBrotlisStream(byte[] data, int quality, int window, string what)
    {
        byte[] output = new byte[BrotliCompressor.GetMaxCompressedLength(data.Length)];
        Assert.Equal(OperationStatus.Done, new BrotliCompressor(quality, window).Compress(data, output, out _, out int written));
        Assert.True(NativeBrotli.Compress(data, quality, window).AsSpan().SequenceEqual(output.AsSpan(0, written)), $"not brotli's stream: {what}");
    }

    /// <summary>New bytes among copies of 2 to 40 bytes from anywhere before, one in thirty of up to <paramref name="longCopies"/> more.</summary>
    private static byte[] Copies(Random random, int size, int symbols, int longCopies)
    {
        byte[] data = new byte[size];
        for (int position = 0; position < size;)
        {
            int length = Math.Min(random.Next(2, 40) + (random.Next(30) == 0 ? random.Next(longCopies + 1) : 0), size - position);
            if (position < 3000 || random.Next(3) == 0)
            {
                foreach (ref byte b in data.AsSpan(position, length))
                {
                    b = (byte)random.Next(symbols);
                }
            }
            else
            {
                int distance = random.Next(3) == 0 ? random.Next(1, 200) : random.Next(1, position);
                for (int i = 0; i < length; i++)
                {
                    data[position + i] = data[position + i - distance];
                }
            }

            position += length;
        }

        return data;
    }

    private static unsafe byte[] Words(Random random, int size)
    {
        string[] around = [" ", ".", ", ", "e ", "s ", " the ", ".com/", "\"", "\">", "ing ", " of the ", " and ", "ed ", "\n", "='", "=\"", "\u00a0", ". The ", "ly ", "("];
        var data = new List<byte>(size + 100);
        while (data.Count < size)
        {
            data.AddRange(System.Text.Encoding.UTF8.GetBytes(around[random.Next(around.Length)]));
            int length = random.Next(4, 25);
            int bits = StaticDictionary.SizeBitsByLength[length];
            if (bits == 0)
            {
                continue;
            }

            byte[] word = StaticDictionary.Data.Slice((int)StaticDictionary.OffsetsByLength[length] + (length * random.Next(1 << bits)), length).ToArray();
            int upper = random.Next(4) switch { 0 => 1, 1 => length, _ => 0 };
            for (int i = 0; i < upper; i++)
            {
                if (word[i] is >= (byte)'a' and <= (byte)'z')
                {
                    word[i] ^= 32;
                }
            }

            data.AddRange(word.AsSpan(0, random.Next(3) == 0 ? random.Next(3, length + 1) : length));
        }

        return data.ToArray();
    }
}
