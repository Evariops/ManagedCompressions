using System;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;
using ManagedCompressions.Zlib.Internal;
using ManagedCompressions.Zlib.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>
/// <see cref="ZlibCompressor.CompressAsync"/>'s guarantee: whatever the degree of parallelism, the same
/// stream, one that decodes back to its content through zlib-ng, .NET's streams and
/// <see cref="ZlibDecompressor"/>, holds complete codes only and no match past its window, and fits
/// <see cref="ZlibCompressor.GetMaxCompressedLength"/>; a destination one byte short is refused.
/// </summary>
public sealed class CompressAsyncTests
{
    private const int Section = CompressEngine.SectionSize;

    private static readonly ZlibFormat[] Formats = [ZlibFormat.Deflate, ZlibFormat.Zlib, ZlibFormat.Gzip];

    [Theory]
    [MemberData(nameof(CompressorTests.LevelsAndStrategies), MemberType = typeof(CompressorTests))]
    public async Task Every_degree_writes_one_stream_which_decodes_back(int level, int strategy)
    {
        var random = new Random((level * 37) + strategy);
        foreach (string kind in DataKinds.All)
        {
            ZlibFormat format = Formats[random.Next(Formats.Length)];
            int size = random.Next(4) switch
            {
                0 => Section + 1 + random.Next(8),
                1 => (2 * Section) + random.Next(2),
                _ => Section + random.Next(3 * Section),
            };
            byte[] data = DataKinds.Generate(kind, size, random.Next());
            int windowLog = random.Next(3) == 0 ? 8 + random.Next(8) : 15;
            var options = new ZlibCompressionOptions { Level = level, Strategy = (ZlibStrategy)strategy, WindowLog = windowLog, MemoryLevel = random.Next(4) == 0 ? 1 + random.Next(9) : 0 };
            string what = $"{format} l{level} {options.Strategy} w{windowLog} m{options.MemoryLevel} {kind} {size}";
            byte[] stream = await Compress(new ZlibCompressor(options, format), data, degree: 1);
            CompressorTests.Verify(stream, data, format, windowLog, what);

            var compressor = new ZlibCompressor(options, format);
            foreach (int degree in new[] { 4, 2, 0, 1 })
            {
                byte[] again = await Compress(compressor, data, degree);
                Assert.True(stream.AsSpan().SequenceEqual(again), $"{what}: other bytes at degree {degree}");
            }
        }
    }

    [Fact]
    public async Task A_content_of_one_section_and_level_0_are_those_of_Compress()
    {
        foreach (ZlibFormat format in Formats)
        {
            foreach ((int level, int size) in new[] { (6, 0), (6, 1), (1, Section), (9, Section), (0, 0), (0, (3 * Section) + 5) })
            {
                byte[] data = DataKinds.Generate("mixed", size);
                var compressor = new ZlibCompressor(level, format);
                byte[] expected = CompressorTests.Compress(compressor, data, $"{format} l{level} {size}");
                Assert.Equal(expected, await Compress(compressor, data, degree: 4));
            }
        }
    }

    [Theory]
    [InlineData("incompressible", 1)]
    [InlineData("incompressible", 4)]
    [InlineData("text", 1)]
    [InlineData("text", 4)]
    public async Task A_destination_of_the_streams_size_holds_it_and_one_byte_less_is_refused(string kind, int degree)
    {
        byte[] data = DataKinds.Generate(kind, (5 * Section) + 1234);
        foreach (ZlibFormat format in Formats)
        {
            var compressor = new ZlibCompressor(1, format);
            byte[] stream = await Compress(compressor, data, degree);

            byte[] guarded = new byte[stream.Length + 64];
            guarded.AsSpan().Fill(0xA5);
            Assert.Equal(stream.Length, await compressor.CompressAsync(data, guarded.AsMemory(0, stream.Length), degree, TestContext.Current.CancellationToken));
            Assert.True(guarded.AsSpan(0, stream.Length).SequenceEqual(stream));

            // One byte short, inside the last section, inside the first, inside the header, and nothing at all.
            foreach (int size in new[] { stream.Length - 1, stream.Length - 20, 1000, 1, 0 })
            {
                guarded.AsSpan().Fill(0xA5);
                ArgumentException refusal = await Assert.ThrowsAsync<ArgumentException>(async () => await compressor.CompressAsync(data, guarded.AsMemory(0, size), degree, TestContext.Current.CancellationToken));
                Assert.Equal("destination", refusal.ParamName);
                Assert.Equal(-1, guarded.AsSpan(size).IndexOfAnyExcept((byte)0xA5));
            }

            // The refusals leave nothing behind.
            Assert.Equal(stream, await Compress(compressor, data, degree));
        }
    }

    [Fact]
    public async Task Calls_of_both_kinds_on_one_compressor_write_what_new_ones_write()
    {
        var random = new Random(515);
        foreach (int level in new[] { 1, 3, 6, 9 })
        {
            var compressor = new ZlibCompressor(level);
            for (int i = 0; i < 6; i++)
            {
                // The first is small: level 9 has another search for it, which the next call must not go on with.
                byte[] data = DataKinds.Generate(DataKinds.All[random.Next(DataKinds.All.Length)], i == 0 ? 5000 : random.Next(3 * Section), random.Next());
                if (i % 2 == 0)
                {
                    Assert.Equal(CompressorTests.Compress(new ZlibCompressor(level), data, "new"), CompressorTests.Compress(compressor, data, "kept"));
                }
                else
                {
                    Assert.Equal(await Compress(new ZlibCompressor(level), data, 3), await Compress(compressor, data, 1 + random.Next(4)));
                }
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task A_cancelled_call_starts_nothing_and_leaves_the_compressor_usable(int degree)
    {
        byte[] data = DataKinds.Generate("text", 8 * Section);
        byte[] destination = new byte[ZlibCompressor.GetMaxCompressedLength(data.Length)];
        var compressor = new ZlibCompressor();
        using (var cancelled = new CancellationTokenSource())
        {
            await cancelled.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await compressor.CompressAsync(data, destination, degree, cancelled.Token));
            Assert.Equal(-1, destination.AsSpan().IndexOfAnyExcept((byte)0));
        }

        // Cancelled while it runs: refused, or whole when its last section had started.
        byte[] expected = await Compress(new ZlibCompressor(), data, 1);
        for (int wait = 0; wait < 8; wait++)
        {
            using var during = new CancellationTokenSource(TimeSpan.FromMilliseconds(wait));
            try
            {
                int length = await Task.Run(async () => await compressor.CompressAsync(data, destination, degree, during.Token), CancellationToken.None);
                Assert.True(destination.AsSpan(0, length).SequenceEqual(expected));
            }
            catch (OperationCanceledException)
            {
                // Whichever comes first.
            }
        }

        Assert.Equal(expected, await Compress(compressor, data, degree));
    }

    /// <summary>
    /// A cancelled call ends once the sections it started have: one still compressing writes into the
    /// destination, which is the caller's again as soon as the call ends. Two sections are held as each
    /// takes the destination, the call is cancelled, and one is let go: once the call has placed it and
    /// found itself cancelled, it must still wait for the other.
    /// </summary>
    [Fact]
    public async Task A_cancelled_call_waits_for_the_sections_that_run()
    {
        byte[] data = DataKinds.Generate("text", 6 * Section);
        var compressor = new ZlibCompressor(1);
        for (int trial = 0; ; trial++)
        {
            using var destination = new HeldDestination(ZlibCompressor.GetMaxCompressedLength(data.Length));
            using var cancellation = new CancellationTokenSource();
            Task<int> call = compressor.CompressAsync(data, destination.Memory, 2, cancellation.Token).AsTask();
            await destination.BothRunning.WaitAsync(TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);
            await cancellation.CancelAsync();

            // The call places the sections in their order: it shows something when the one let go is the first
            // of the content. Which of the two came first depends on the pool, the last one queued as like as
            // not: each in turn is let go, try after try.
            destination.LetGo(trial % 2);
            Task placed = await Task.WhenAny(destination.Placed, Task.Delay(100 * (trial + 1), TestContext.Current.CancellationToken));
            bool conclusive = placed == destination.Placed;
            if (conclusive)
            {
                await Task.WhenAny(call, Task.Delay(200, TestContext.Current.CancellationToken));
                Assert.False(call.IsCompleted, "the call ended before a section that writes into its destination");
            }

            destination.LetGo(1 - (trial % 2));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
            if (conclusive)
            {
                return;
            }

            Assert.InRange(trial, 0, 30);
        }
    }

    /// <summary>
    /// A destination that holds the two sections <see cref="ZlibCompressor.CompressAsync"/> runs at once at
    /// degree 2. The call takes its span first, for the header; then each section does; then the call
    /// again, to place the first of them.
    /// </summary>
    private sealed class HeldDestination(int size) : MemoryManager<byte>
    {
        private readonly byte[] _bytes = new byte[size];
        private readonly ManualResetEventSlim _first = new();
        private readonly ManualResetEventSlim _second = new();
        private readonly TaskCompletionSource _bothRunning = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _placed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _taken;

        /// <summary>The bytes, without a call of <see cref="GetSpan"/> for their length.</summary>
        public override Memory<byte> Memory => CreateMemory(size);

        public Task BothRunning => _bothRunning.Task;

        public Task Placed => _placed.Task;

        /// <summary>Lets go the section that came first, 0, or the other one, 1.</summary>
        public void LetGo(int which) => (which == 0 ? _first : _second).Set();

        public override Span<byte> GetSpan()
        {
            switch (Interlocked.Increment(ref _taken))
            {
                case 2:
                    _first.Wait();
                    break;
                case 3:
                    _bothRunning.SetResult();
                    _second.Wait();
                    break;
                case 4:
                    _placed.SetResult();
                    break;
            }

            return _bytes;
        }

        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();

        public override void Unpin()
        {
        }

        /// <summary>Lets go of the sections still held, after a failure.</summary>
        protected override void Dispose(bool disposing)
        {
            _first.Set();
            _second.Set();
        }
    }

    /// <summary>
    /// Sections of any sizes, down to a byte, each by one of two engines, whose tables hold what they
    /// compressed before: a stream all the same, whose matches reach across the cuts.
    /// </summary>
    [Fact]
    public void Sections_cut_anywhere_are_one_stream()
    {
        var random = new Random(7117);
        for (int trial = 0; trial < 300; trial++)
        {
            string kind = DataKinds.All[random.Next(DataKinds.All.Length)];
            byte[] data = DataKinds.Generate(kind, 1 + random.Next(120_000), random.Next());
            int windowLog = 8 + random.Next(8);
            var options = new ZlibCompressionOptions { Level = 1 + random.Next(9), WindowLog = windowLog, Strategy = (ZlibStrategy)(random.Next(3) == 0 ? random.Next(5) : 0) };
            CompressEngine[] engines = [new(options, ZlibFormat.Deflate), new(options, ZlibFormat.Deflate)];
            byte[] stream = new byte[data.Length + 100_000];
            int written = 0;
            int most = random.Next(3) switch { 0 => 40, 1 => 5000, _ => 60_000 };
            for (int start = 0; start < data.Length;)
            {
                int length = Math.Min(1 + random.Next(most), data.Length - start);
                int history = Math.Min(start, engines[0].HistorySize);
                written += engines[random.Next(2)].CompressSection(data.AsSpan(start - history, history + length), history, stream.AsSpan(written), start + length == data.Length);
                start += length;
                if (stream.Length - written < 70_000)
                {
                    Array.Resize(ref stream, 2 * stream.Length);
                }
            }

            CompressorTests.Verify(stream.AsSpan(0, written).ToArray(), data, ZlibFormat.Deflate, windowLog, $"trial {trial}: l{options.Level} {options.Strategy} w{windowLog} {kind} {data.Length}");
        }
    }

    /// <summary>
    /// Random bytes on both sides of each cut, the same: only a match across the cut saves them, which
    /// takes the content before a section in its tables.
    /// </summary>
    [Fact]
    public async Task Matches_reach_into_the_section_before()
    {
        const int Repeated = 15_000;
        byte[] data = DataKinds.Generate("incompressible", 3 * Section);
        for (int cut = Section; cut < data.Length; cut += Section)
        {
            data.AsSpan(cut - Repeated, Repeated).CopyTo(data.AsSpan(cut));
        }

        for (int level = 1; level <= 9; level++)
        {
            byte[] stream = await Compress(new ZlibCompressor(level), data, 2);
            Assert.InRange(stream.Length, 0, data.Length - (2 * Repeated) + 3000);
        }
    }

    [Fact]
    public async Task Sections_cost_a_text_nothing_to_speak_of()
    {
        byte[] data = DataKinds.Generate("json", 8 * Section);
        for (int level = 1; level <= 9; level++)
        {
            int whole = CompressorTests.Compress(new ZlibCompressor(level), data, "whole").Length;
            int sections = (await Compress(new ZlibCompressor(level), data, 4)).Length;
            Assert.True(sections <= whole * 1.005, $"l{level}: {sections} bytes in sections, {whole} in one");
        }
    }

    /// <summary>The stream into the bound, which it fits.</summary>
    private static async Task<byte[]> Compress(ZlibCompressor compressor, byte[] data, int degree)
    {
        byte[] destination = new byte[ZlibCompressor.GetMaxCompressedLength(data.Length, compressor.Format)];
        int written = await compressor.CompressAsync(data, destination, degree, TestContext.Current.CancellationToken);
        return destination.AsSpan(0, written).ToArray();
    }
}
