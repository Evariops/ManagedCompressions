using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using ManagedCompressions.Zlib.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>
/// The positions the match tables hold are shifted by an <see cref="int"/> that grows with everything an
/// engine has compressed. Near <see cref="int.MaxValue"/> they are brought down, and nothing may change
/// but the shift: an encoder that has compressed gigabytes writes what a new one writes, and a source of
/// <see cref="Array.MaxLength"/> bytes compresses in one call.
/// </summary>
public sealed class PositionShiftTests
{
    private static bool Large => Environment.GetEnvironmentVariable("MANAGEDCOMPRESSIONS_LARGE_TESTS") == "1";

    public static TheoryData<int, int, int> Shifts()
    {
        TheoryData<int, int, int> cases = [];
        foreach (int level in new[] { 1, 2, 3, 4, 6, 9 })
        {
            foreach (int windowLog in new[] { 15, 10 })
            {
                foreach (int offset in new[] { 0, 1, 4096, 16_384, 32_767 })
                {
                    cases.Add(level, windowLog, offset);
                }
            }
        }

        return cases;
    }

    /// <summary>
    /// A stream whose positions are brought down part way through, from a shift that is not a multiple of
    /// the window: the chains are kept at each position's slot modulo the window, so the shift brought
    /// down by anything else looked for the positions in other slots, and wrote other matches.
    /// </summary>
    [Theory]
    [MemberData(nameof(Shifts))]
    public void A_stream_brought_down_part_way_is_a_new_encoders(int level, int windowLog, int offset)
    {
        var options = new ZlibCompressionOptions { Level = level, WindowLog = windowLog };
        byte[] data = DataKinds.Generate("text", 3 << 20, level + windowLog);
        byte[] expected = Encode(new ZlibStreamEncoder(options, ZlibFormat.Deflate), data);

        var shifted = new ZlibStreamEncoder(options, ZlibFormat.Deflate);
        int start = shifted.Engine.RebaseThreshold - (1 << 20) - offset;
        shifted.Engine.PositionShift = start;
        byte[] actual = Encode(shifted, data);

        Assert.True(shifted.Engine.PositionShift < start, "the positions were not brought down");
        Assert.Equal(expected, actual);
    }

    /// <summary>
    /// Level 0 in one call, of a source whose stored blocks take more than <see cref="int.MaxValue"/>
    /// bytes: their count was computed in an <see cref="int"/>, which overflowed to one block for all, and
    /// the stored blocks were written 65,521 bytes past the destination.
    /// </summary>
    [Fact]
    public void Stored_blocks_that_cannot_fit_are_refused_and_nothing_is_written_past_the_destination()
    {
        Assert.SkipUnless(Large, "MANAGEDCOMPRESSIONS_LARGE_TESTS=1 runs it: some 4 GiB of memory");
        const int Length = 2_147_418_114;
        byte[] source = GC.AllocateUninitializedArray<byte>(Length);
        source.AsSpan().Fill(0x11);

        // The destination is the source and 5 bytes; the rest of the array watches for writes past it.
        byte[] destination = GC.AllocateUninitializedArray<byte>(Array.MaxLength);
        int size = Length + 5;
        destination.AsSpan(size).Fill(0xAA);
        var compressor = new ZlibCompressor(level: 0, format: ZlibFormat.Deflate);
        Assert.Equal(OperationStatus.DestinationTooSmall, compressor.Compress(source, destination.AsSpan(0, size), out int consumed, out int written));
        Assert.Equal(0, consumed);
        Assert.Equal(0, written);
        Assert.Equal(-1, destination.AsSpan(size).IndexOfAnyExcept((byte)0xAA));
    }

    public static TheoryData<int, ZlibStrategy> LargeLevels() => new()
    {
        { 1, ZlibStrategy.Default },
        { 3, ZlibStrategy.Default },
        { 6, ZlibStrategy.Default },
        { 9, ZlibStrategy.Default },
        { 6, ZlibStrategy.Filtered },
        { 6, ZlibStrategy.Fixed },
    };

    /// <summary>
    /// A source of <see cref="Array.MaxLength"/> bytes in one call: its positions passed
    /// <see cref="int.MaxValue"/> during the call, and a match was read 32 KiB before the source; or just
    /// after it, and the next call read 2 GiB away. They are now brought down on the way.
    /// </summary>
    [Theory]
    [MemberData(nameof(LargeLevels))]
    public void A_source_of_the_largest_array_compresses_in_one_call_and_the_compressor_goes_on_as_new(int level, ZlibStrategy strategy)
    {
        Assert.SkipUnless(Large, "MANAGEDCOMPRESSIONS_LARGE_TESTS=1 runs it: some 2 GiB of memory");
        byte[] source = new byte[Array.MaxLength];
        new Random(3).NextBytes(source.AsSpan(0, 1 << 16));
        byte[] tail = DataKinds.Generate("text", 1 << 20, level);
        tail.CopyTo(source.AsSpan(source.Length - tail.Length));
        new Random(4).NextBytes(source.AsSpan(source.Length - 30_000));

        var compressor = new ZlibCompressor(new ZlibCompressionOptions { Level = level, Strategy = strategy }, ZlibFormat.Deflate);
        byte[] compressed = new byte[64 << 20];
        Assert.Equal(OperationStatus.Done, compressor.Compress(source, compressed, out int consumed, out int written));
        Assert.Equal(source.Length, consumed);

        using (var inflate = new DeflateStream(new MemoryStream(compressed, 0, written), CompressionMode.Decompress))
        {
            byte[] chunk = new byte[1 << 20];
            long at = 0;
            int n;
            while ((n = inflate.Read(chunk, 0, chunk.Length)) > 0)
            {
                Assert.True(at + n <= source.Length && chunk.AsSpan(0, n).SequenceEqual(source.AsSpan((int)at, n)), $"the content differs at or after {at}");
                at += n;
            }

            Assert.Equal(source.Length, at);
        }

        source = [];
        byte[] small = DataKinds.Generate("text", 200_000, level);
        byte[] fresh = new byte[300_000];
        Assert.True(new ZlibCompressor(new ZlibCompressionOptions { Level = level, Strategy = strategy }, ZlibFormat.Deflate).TryCompress(small, fresh, out int freshWritten));
        Assert.True(compressor.TryCompress(small, compressed, out written));
        Assert.True(fresh.AsSpan(0, freshWritten).SequenceEqual(compressed.AsSpan(0, written)));
    }

    private static byte[] Encode(ZlibStreamEncoder encoder, byte[] data)
    {
        byte[] output = new byte[data.Length + (1 << 16)];
        int written = 0;
        for (int at = 0; at < data.Length;)
        {
            int piece = Math.Min(100_000, data.Length - at);
            Assert.Equal(OperationStatus.Done, encoder.Compress(data.AsSpan(at, piece), output.AsSpan(written), out int consumed, out int count, isFinalBlock: false));
            at += consumed;
            written += count;
        }

        Assert.Equal(OperationStatus.Done, encoder.Compress([], output.AsSpan(written), out _, out int last, isFinalBlock: true));
        return output[..(written + last)];
    }
}
