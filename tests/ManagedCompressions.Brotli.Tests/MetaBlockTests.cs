using System;
using ManagedCompressions.Brotli.Tests.Support;
using Xunit;

namespace ManagedCompressions.Brotli.Tests;

/// <summary>
/// The commands, literals and distances of a meta-block, counted then written by loops of their own: brotli's
/// bytes for the contents that take each of their paths.
/// </summary>
public sealed class MetaBlockTests
{
    /// <summary>
    /// Runs of literals longer than those counted together, whose lengths have the most extra bits, followed by
    /// copies whose lengths have as many.
    /// </summary>
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(7)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    public void LongRunsAndLongCopies(int quality)
    {
        foreach (int run in (int[])[4095, 4096, 4097, 8191, 22_593, 22_594, 45_000])
        {
            foreach (int copy in (int[])[2117, 2118, 30_000])
            {
                // Letters at random: no match, and still worth compressing.
                var random = new Random(run + copy);
                byte[] data = new byte[run + copy + run + copy];
                for (int i = 0; i < data.Length; i++)
                {
                    data[i] = (byte)('0' + random.Next(64));
                }

                data.AsSpan(0, Math.Min(copy, run)).CopyTo(data.AsSpan(run));
                data.AsSpan(0, Math.Min(copy, run)).CopyTo(data.AsSpan(run + copy + run));
                Check(data, quality, 22, $"runs of {run}, copies of {copy}");
            }
        }
    }

    /// <summary>
    /// A long run and a long copy among many short ones, so that their code is long too: with its extra bits, more
    /// than one write takes.
    /// </summary>
    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(9)]
    [InlineData(11)]
    public void LongLengthsWithALongCode(int quality)
    {
        byte[] text = DataKinds.Generate("text", 260_000, quality);
        for (int start = 0; start < (quality > 9 ? 2 : 8); start++)
        {
            // Letters at random, but for the copy.
            var random = new Random(start);
            byte[] data = new byte[text.Length - start + 45_000 + 30_000];
            text.AsSpan(start).CopyTo(data);
            Span<byte> letters = data.AsSpan(text.Length - start, 45_000);
            for (int i = 0; i < letters.Length; i++)
            {
                letters[i] = (byte)('0' + random.Next(64));
            }

            letters[..30_000].CopyTo(data.AsSpan(text.Length - start + letters.Length));
            Check(data, quality, 22, $"{start} bytes less");
        }
    }

    /// <summary>
    /// Literals coded by the two bytes before them, in meta-blocks up to as long as the ring buffer: before its
    /// start, the ring buffer has then the last bytes, not those before the content.
    /// </summary>
    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    public void ContextsOfTheFirstLiterals(int quality)
    {
        // Two-byte letters, for which context modeling pays, few enough for one meta-block of 128 KiB: its last
        // byte is the first of a letter.
        const int Period = 6001;
        var random = new Random(quality);
        byte[] period = new byte[Period];
        for (int i = 0; i + 1 < Period; i += 2)
        {
            period[i] = (byte)(0xD0 + random.Next(2));
            period[i + 1] = (byte)(0x80 + random.Next(64));
        }

        period[^1] = (byte)' ';
        foreach (int size in (int[])[(1 << 17) - 1, 1 << 17, (1 << 17) + 1, 300_000])
        {
            foreach (int last in (int[])[0xD0, 0x80, ' '])
            {
                byte[] data = new byte[size];
                for (int i = 0; i < size; i++)
                {
                    data[i] = period[i % Period];
                }

                data[Math.Min(size, 1 << 17) - 1] = (byte)last;
                Check(data, quality, 16, $"{size} bytes, {last:X2} at the end of the ring buffer");
            }
        }
    }

    private static void Check(byte[] data, int quality, int window, string what)
    {
        byte[] expected = NativeBrotli.Compress(data, quality, window);
        byte[] actual = new byte[NativeBrotli.MaxCompressedSize(data.Length)];
        Assert.True(new BrotliCompressor(quality, window).TryCompress(data, actual, out int written), what);
        Assert.True(expected.AsSpan().SequenceEqual(actual.AsSpan(0, written)), what);
        byte[] decoded = new byte[data.Length];
        Assert.True(new BrotliDecompressor().TryDecompress(actual.AsSpan(0, written), decoded, out int read) && read == data.Length, what);
        Assert.True(data.AsSpan().SequenceEqual(decoded), what);
    }
}
