using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using ManagedCompressions.Zlib.Internal;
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

    public static TheoryData<int, ZlibStrategy, int> OneCallSearches()
    {
        TheoryData<int, ZlibStrategy, int> cases = [];
        foreach (int windowLog in new[] { 15, 8 })
        {
            for (int level = 0; level <= 9; level++)
            {
                cases.Add(level, ZlibStrategy.Default, windowLog);
            }

            foreach (ZlibStrategy strategy in new[] { ZlibStrategy.Filtered, ZlibStrategy.HuffmanOnly, ZlibStrategy.RunLengthEncoding, ZlibStrategy.Fixed })
            {
                cases.Add(6, strategy, windowLog);
            }
        }

        return cases;
    }

    /// <summary>
    /// A source that takes the positions past their limit in the middle of its one call, as one near 2 GiB
    /// does: the limit is lowered here, and passed every 70,000 bytes. A search that ended in literals stopped
    /// right at the limit and started again from there, without end; and once the positions were brought
    /// down, levels 2 and 3 read 4 GiB past the source.
    /// </summary>
    [Theory(Timeout = 300_000)]
    [MemberData(nameof(OneCallSearches))]
    public async Task A_source_that_passes_the_limit_of_the_positions_compresses_in_one_call(int level, ZlibStrategy strategy, int windowLog)
    {
        // On another thread: a search without end is then a test that fails, not a run that hangs.
        await Task.Run(
            () =>
            {
                var options = new ZlibCompressionOptions { Level = level, Strategy = strategy, WindowLog = windowLog };
                foreach (string kind in new[] { "incompressible", "text", "json", "mixed", "zeros" })
                {
                    byte[] data = DataKinds.Generate(kind, 300_000, level + windowLog);
                    var fresh = new CompressEngine(options, ZlibFormat.Deflate);
                    byte[] output = new byte[data.Length + (1 << 16)];
                    int expected = fresh.CompressAll(data, output);

                    using var source = new GuardedBuffer(data.Length);
                    Span<byte> guarded = source.AtEnd(data.Length);
                    data.CopyTo(guarded);
                    var engine = new CompressEngine(options, ZlibFormat.Deflate) { PositionLimit = (1 << windowLog) + 70_000 };
                    int written = engine.CompressAll(guarded, output);

                    // The window goes on across each place where the search stopped: about the same size.
                    string what = $"{kind}, level {level}, {strategy}, window {windowLog}";
                    Assert.InRange(written, 1, expected + (expected / 100) + 200);
                    CompressorTests.Verify(output[..written], data, ZlibFormat.Deflate, windowLog, what);

                    engine.PositionLimit = fresh.PositionLimit;
                    AssertGoesOnAsNew(engine, options, data.AsSpan(0, 100_000), what);
                }
            },
            TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Sources near 2 GiB whose streams do not fit, then a small one: each moved the positions by its whole
    /// length, though its search had stopped at the first block, and they overflowed. Levels 2 and 3 then read
    /// 4 GiB past the next source; and a second one brought the positions back to just after the first one's,
    /// whose entries levels 6 to 9 took for the small source's, before its start.
    /// </summary>
    [Fact]
    public unsafe void After_sources_near_2_GiB_that_do_not_fit_the_compressor_goes_on_as_new()
    {
        // Out of the GC's heap, and never touched past the first block: they take no memory.
        const int Length = int.MaxValue - 20_000;
        const int Text = 1 << 20;
        void* memory = NativeMemory.AllocZeroed(Length + (nuint)Text);
        try
        {
            byte[] text = DataKinds.Generate("text", Text, 5);
            text.CopyTo(new Span<byte>(memory, Text));
            for (int level = 0; level <= 9; level++)
            {
                var options = new ZlibCompressionOptions { Level = level };
                var engine = new CompressEngine(options, ZlibFormat.Deflate);

                // The text, then zeros alone, which leave its entries in the tables.
                Assert.Equal(-1, engine.CompressAll(new ReadOnlySpan<byte>(memory, Length), new byte[16]));
                Assert.Equal(-1, engine.CompressAll(new ReadOnlySpan<byte>((byte*)memory + Text, Length), new byte[16]));
                AssertGoesOnAsNew(engine, options, text.AsSpan(0, 50_000), $"level {level}");
            }
        }
        finally
        {
            NativeMemory.Free(memory);
        }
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
        { 2, ZlibStrategy.Default },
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
    [Theory(Timeout = 300_000)]
    [MemberData(nameof(LargeLevels))]
    public async Task A_source_of_the_largest_array_compresses_in_one_call_and_the_compressor_goes_on_as_new(int level, ZlibStrategy strategy)
    {
        Assert.SkipUnless(Large, "MANAGEDCOMPRESSIONS_LARGE_TESTS=1 runs it: some 2 GiB of memory");

        // On another thread: a call without end is then a test that fails, not a run that hangs.
        await Task.Run(() => CompressTheLargestArray(level, strategy), TestContext.Current.CancellationToken);
    }

    private static void CompressTheLargestArray(int level, ZlibStrategy strategy)
    {
        byte[] source = new byte[Array.MaxLength];
        new Random(3).NextBytes(source.AsSpan(0, 1 << 16));
        byte[] tail = DataKinds.Generate("text", 1 << 20, level);
        tail.CopyTo(source.AsSpan(source.Length - tail.Length));
        new Random(4).NextBytes(source.AsSpan(source.Length - 30_000));

        // Noise where the positions reach their limit: the search stops there in literals, at the limit itself.
        const int Limit = int.MaxValue - (3 << 15) - 1;
        new Random(5).NextBytes(source.AsSpan(Limit - 500, 1000));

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

    /// <summary>The stream of <paramref name="data"/>, at the lower end of its memory, is a new engine's.</summary>
    private static void AssertGoesOnAsNew(CompressEngine engine, ZlibCompressionOptions options, ReadOnlySpan<byte> data, string what)
    {
        using var source = new GuardedBuffer(data.Length);
        Span<byte> guarded = source.AtStart(data.Length);
        data.CopyTo(guarded);
        byte[] expected = new byte[data.Length + (1 << 16)];
        byte[] actual = new byte[expected.Length];
        int expectedWritten = new CompressEngine(options, ZlibFormat.Deflate).CompressAll(guarded, expected);
        int written = engine.CompressAll(guarded, actual);
        Assert.True(expected.AsSpan(0, expectedWritten).SequenceEqual(actual.AsSpan(0, written)), $"{what}: the stream after differs from a new compressor's");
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
