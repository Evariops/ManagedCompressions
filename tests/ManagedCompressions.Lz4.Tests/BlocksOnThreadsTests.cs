using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using ManagedCompressions.Lz4.Internal;
using Xunit;
using static ManagedCompressions.Lz4.Tests.NativeLz4;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>
/// The independent blocks of a frame on several threads (<see cref="Lz4FrameCompressionOptions.MaxDegreeOfParallelism"/>,
/// <see cref="Lz4FrameDecompressionOptions.MaxDegreeOfParallelism"/>): the frames of one thread, which are
/// lz4's, and the content, the counts and the verdicts of one thread, whatever the threads do.
/// </summary>
/// <remarks>
/// Alone in the process: beside the other tests, which keep the pool's threads busy, the calling thread
/// does all of the work, as it should, and nothing here would be tested.
/// </remarks>
[Collection(nameof(AloneCollection))]
public sealed class BlocksOnThreadsTests
{
    private const int Kb64 = 64 << 10;

    /// <summary>Around a block, a group of blocks, and several of them.</summary>
    private static readonly int[] Sizes = [0, 1, Kb64, Kb64 + 1, (256 << 10) - 1, 256 << 10, (256 << 10) + 1, 512 << 10, (512 << 10) + 1000, (1 << 20) + 77, (5 << 20) + 3];

    private static readonly int Trials = TestBuild.Debug ? 60 : 300;

    public static TheoryData<int, Lz4BlockSize> LevelsAndBlocks()
    {
        var data = new TheoryData<int, Lz4BlockSize>();
        foreach (int level in (int[])[-5, 0, 1, 2, 3, 9, 12])
        {
            data.Add(level, Lz4BlockSize.Max64KB);
            data.Add(level, level % 2 == 0 ? Lz4BlockSize.Max256KB : Lz4BlockSize.Max1MB);
        }

        data.Add(1, Lz4BlockSize.Max4MB);
        return data;
    }

    [Theory]
    [MemberData(nameof(LevelsAndBlocks))]
    public void A_frame_is_lz4s_at_every_degree(int level, Lz4BlockSize blocks)
    {
        var random = new Random(71_000 + level + (int)blocks);
        foreach (bool checksums in (bool[])[false, true])
        {
            // The same compressors from size to size: what a thread keeps of a frame changes no other.
            var compressors = ((int[])[2, 3, 4, 7, -1]).Select(degree => (degree, new Lz4FrameCompressor(Compression(level, blocks, checksums, degree)))).ToArray();
            foreach (int size in Sizes.Where(s => level < 9 || s <= 600_000))
            {
                byte[] data = Content(random, size);
                byte[] expected = CompressFrame(data, Lz4FrameDecoderTests.Prefs((int)blocks, true, checksums, checksums, checksums, level));
                foreach ((int degree, Lz4FrameCompressor compressor) in compressors)
                {
                    AssertSame(expected, Compress(compressor, data), $"level {level}, {blocks}, {size} bytes, {degree} threads");
                }
            }
        }
    }

    /// <summary>A dictionary, each thread digesting its own; levels that favor the decoder's speed; frames that follow others.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(10)]
    public void A_frame_with_a_dictionary_is_that_of_one_thread(int level)
    {
        var random = new Random(72_000 + level);
        byte[] dictionary = Lz4FrameEncoderTests.Record(random, 90_000);
        Lz4FrameCompressionOptions With(int degree) => new()
        {
            Level = level,
            BlockSize = Lz4BlockSize.Max64KB,
            IndependentBlocks = true,
            Dictionary = dictionary,
            DictionaryId = 5,
            FavorDecompressionSpeed = level >= 10,
            MaxDegreeOfParallelism = degree,
        };
        var one = new Lz4FrameCompressor(With(1));
        var several = new Lz4FrameCompressor(With(4));
        for (int frame = 0; frame < 6; frame++)
        {
            byte[] data = [.. dictionary.AsSpan(20_000, 50_000), .. Lz4FrameEncoderTests.Record(random, random.Next(300_000, 900_000))];
            byte[] expected = Compress(one, data);
            AssertSame(expected, Compress(several, data), $"level {level}, frame {frame}");

            byte[] back = new byte[data.Length];
            var decoder = new Lz4FrameDecoder(new Lz4FrameDecompressionOptions { Dictionary = dictionary, MaxDegreeOfParallelism = 4 });
            Assert.Equal(OperationStatus.Done, decoder.Decompress(expected, back, out int consumed, out int written));
            Assert.Equal((expected.Length, data.Length), (consumed, written));
            Assert.True(data.AsSpan().SequenceEqual(back), $"level {level}, frame {frame}, decoded");
        }
    }

    /// <summary>
    /// Frame after frame, a last block of 2 KiB or less in a group of its own: small enough for lz4 to
    /// compress it from the table the block before left, which is not the same on every thread. One frame
    /// in eight leaves it to a thread of the pool, which a busy machine may start too late to take it otherwise.
    /// </summary>
    [Fact]
    public void A_small_last_block_is_that_of_one_thread()
    {
        var random = new Random(72_500);
        byte[] content = Lz4FrameEncoderTests.Record(random, 300_000);
        var one = new Lz4FrameCompressor(Compression(1, Lz4BlockSize.Max64KB, false, 1));
        var several = new Lz4FrameCompressor(Compression(1, Lz4BlockSize.Max64KB, false, 2));
        for (int frame = 0; frame < 400; frame++)
        {
            several.Shared.FirstGroupOnly = frame % 8 == 0;
            byte[] data = [.. content[..(256 << 10)], .. Content(random, random.Next(20, 2000))];
            AssertSame(Compress(one, data), Compress(several, data), $"frame {frame}, {data.Length} bytes");
        }

        Assert.True(several.Shared.DoneByHelpers >= 50);
    }

    /// <summary>More groups than the work takes at once: opened again, from where the blocks before end.</summary>
    [Fact]
    public void A_frame_of_more_groups_than_the_work_takes_is_that_of_one_thread()
    {
        int size = (SharedWork.MaxGroups * 2 * Kb64) + (3 * Kb64) + 100;
        byte[] data = Lz4FrameEncoderTests.Record(new Random(73_000), size);
        byte[] expected = Compress(new Lz4FrameCompressor(Compression(2, Lz4BlockSize.Max64KB, true, 1)), data);
        AssertSame(expected, Compress(new Lz4FrameCompressor(Compression(2, Lz4BlockSize.Max64KB, true, 4)), data), "level 2");

        byte[] back = new byte[size];
        var decoder = new Lz4FrameDecoder(new Lz4FrameDecompressionOptions { MaxDegreeOfParallelism = 4 });
        Assert.Equal(OperationStatus.Done, decoder.Decompress(expected, back, out int consumed, out int written));
        Assert.Equal((expected.Length, size), (consumed, written));
        Assert.True(data.AsSpan().SequenceEqual(back));
    }

    /// <summary>Incompressible blocks, stored whole: each group ends at its bound, against an inaccessible page.</summary>
    [Fact]
    public void Blocks_stored_whole_fill_a_destination_of_the_bound()
    {
        byte[] data = new byte[(1 << 20) + Kb64];
        new Random(74_000).NextBytes(data);
        foreach (int level in (int[])[1, 9])
        {
            var one = new Lz4FrameCompressor(Compression(level, Lz4BlockSize.Max64KB, true, 1));
            var several = new Lz4FrameCompressor(Compression(level, Lz4BlockSize.Max64KB, true, 4));
            byte[] expected = Compress(one, data);
            int bound = (int)several.GetMaxCompressedLength(data.Length);
            using var guarded = new GuardedBuffer(bound);
            for (int call = 0; call < 5; call++)
            {
                Span<byte> destination = guarded.AtEnd(bound);
                Assert.True(several.TryCompress(data, destination, out int written));
                AssertSame(expected, destination[..written].ToArray(), $"level {level}, call {call}");
            }
        }
    }

    /// <summary>A destination below the bound takes the blocks one at a time, on the calling thread: the same bytes or the same refusal.</summary>
    [Fact]
    public void A_destination_below_the_bound_takes_the_same_frame()
    {
        byte[] data = Lz4FrameEncoderTests.Record(new Random(75_000), 1_500_000);
        var compressor = new Lz4FrameCompressor(Compression(1, Lz4BlockSize.Max64KB, true, 4));
        byte[] expected = Compress(compressor, data);
        for (int call = 0; call < 3; call++)
        {
            byte[] exact = new byte[expected.Length];
            Assert.True(compressor.TryCompress(data, exact, out int written));
            Assert.Equal(expected.Length, written);
            AssertSame(expected, exact, "the exact length");
            Assert.False(compressor.TryCompress(data, new byte[expected.Length - 1], out _));
            AssertSame(expected, Compress(compressor, data), "after a refusal");
        }
    }

    /// <summary>
    /// The threads of the pool do take groups, and the calling thread does all of the work when none
    /// comes: the same bytes either way.
    /// </summary>
    [Fact]
    public void The_pools_threads_share_the_work_and_are_not_waited_for()
    {
        byte[] data = Lz4FrameEncoderTests.Record(new Random(76_000), 3_000_000);
        var compressor = new Lz4FrameCompressor(Compression(4, Lz4BlockSize.Max64KB, false, 4));
        var decoder = new Lz4FrameDecoder(new Lz4FrameDecompressionOptions { MaxDegreeOfParallelism = 4 });
        byte[] back = new byte[data.Length];
        compressor.Shared.Alone = true;
        decoder.Shared.Alone = true;
        byte[] expected = Compress(compressor, data);
        Assert.Equal(OperationStatus.Done, decoder.Decompress(expected, back, out _, out _));
        Assert.True(data.AsSpan().SequenceEqual(back));
        Assert.Equal(0, compressor.Shared.DoneByHelpers + decoder.Shared.DoneByHelpers);
        AssertSame(expected, Compress(new Lz4FrameCompressor(Compression(4, Lz4BlockSize.Max64KB, false, 1)), data), "alone");

        compressor.Shared.Alone = false;
        decoder.Shared.Alone = false;
        Assert.True(SpinWait.SpinUntil(
            () =>
            {
                AssertSame(expected, Compress(compressor, data), "shared");
                Array.Clear(back);
                Assert.Equal(OperationStatus.Done, decoder.Decompress(expected, back, out _, out _));
                Assert.True(data.AsSpan().SequenceEqual(back));
                return compressor.Shared.DoneByHelpers > 0 && decoder.Shared.DoneByHelpers > 0;
            },
            TimeSpan.FromSeconds(60)));
    }

    /// <summary>
    /// Frames of every kind, whole, cut, flushed half-way or damaged, given whole or in pieces into
    /// destinations of every size: call after call, several threads return what one returns, and write
    /// the same content. One trial in two leaves every group but the first to the threads of the pool,
    /// which a busy machine may start too late to take any otherwise.
    /// </summary>
    [Fact]
    public void Frames_decode_as_on_one_thread_whatever_they_hold()
    {
        var random = new Random(77_000);
        byte[] dictionary = Lz4FrameEncoderTests.Record(random, 70_000);
        var decoders = new List<(Lz4FrameDecoder One, Lz4FrameDecoder Several, bool Dictionary)>();
        foreach (bool verify in (bool[])[true, false])
        {
            foreach (bool with in (bool[])[false, true])
            {
                Lz4FrameDecompressionOptions Options(int degree) => new()
                {
                    VerifyBlockChecksums = verify,
                    VerifyContentChecksum = verify,
                    Dictionary = with ? dictionary : default,
                    MaxDegreeOfParallelism = degree,
                };
                decoders.Add((new Lz4FrameDecoder(Options(1)), new Lz4FrameDecoder(Options(random.Next(2, 6))), with));
            }
        }

        int refused = 0;
        int read = 0;
        for (int trial = 0; trial < Trials; trial++)
        {
            (Lz4FrameDecoder one, Lz4FrameDecoder several, bool with) = decoders[random.Next(decoders.Count)];
            several.Shared.FirstGroupOnly = trial % 2 == 0;
            byte[] data = Content(random, random.Next(4) == 0 ? random.Next(3_000_000, 6_000_000) : random.Next(200_000, 2_000_000));
            Preferences prefs = Lz4FrameDecoderTests.Prefs(4 + random.Next(4), random.Next(8) != 0, random.Next(2) == 0, random.Next(2) == 0, random.Next(2) == 0, random.Next(-3, 4));

            // One frame in three flushed by its writer: short blocks among the others.
            byte[] frame = random.Next(3) == 0
                ? CompressStream(data, prefs, Lz4FrameDecoderTests.Steps(random, data.Length), with ? dictionary : null)
                : CompressStream(data, prefs, [(FrameStep.Update, data.Length)], with ? dictionary : null);
            int damage = random.Next(4);
            for (int i = 0; i < damage - 1; i++)
            {
                frame[random.Next(3) == 0 ? random.Next(Math.Min(20, frame.Length)) : random.Next(frame.Length)] ^= (byte)(1 << random.Next(8));
            }

            if (random.Next(6) == 0)
            {
                frame = frame[..random.Next(frame.Length)];
            }

            int piece = random.Next(3) switch { 0 => frame.Length, 1 => random.Next(300_000, 1_500_000), _ => random.Next(1, 200_000) };
            int room = random.Next(4) switch { 0 => data.Length, 1 => random.Next(300_000, 1_500_000), 2 => random.Next(1000, 200_000), _ => data.Length + random.Next(1, 5_000_000) };
            (Lz4Error Error, bool Done) outcome = DecodeBoth(one, several, frame, piece, room, $"trial {trial}: {data.Length} bytes, pieces of {piece}, room of {room}");
            refused += outcome.Error != Lz4Error.None ? 1 : 0;
            read += outcome.Done ? 1 : 0;
        }

        Assert.True(refused > Trials / 20 && read > Trials / 4, $"{refused} refused, {read} read");
        int helped = decoders.Sum(d => d.Several.Shared.DoneByHelpers);
        Assert.True(helped > Trials / 20, $"{helped} groups by the pool's threads");
    }

    /// <summary>
    /// Whatever is wrong with one block (its content, its checksum, its size), wherever it is: the same
    /// refusal at the same place, after the same content; and the decoder reads the next frame.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_damaged_block_is_refused_where_one_thread_refuses_it(bool checksums)
    {
        var random = new Random(78_000);
        byte[] data = Lz4FrameEncoderTests.Record(random, 20 * Kb64);
        byte[] frame = Compress(new Lz4FrameCompressor(Compression(1, Lz4BlockSize.Max64KB, checksums, 1)), data);
        var one = new Lz4FrameDecoder(new Lz4FrameDecompressionOptions { MaxDegreeOfParallelism = 1 });
        var several = new Lz4FrameDecoder(new Lz4FrameDecompressionOptions { MaxDegreeOfParallelism = 4 });

        Assert.True(Lz4Frame.TryGetFrameInfo(frame, out Lz4FrameInfo info));
        int at = info.HeaderLength;
        for (int block = 0; block < 20; block++)
        {
            int size = BitConverter.ToInt32(frame, at) & int.MaxValue;
            int end = at + 4 + size;

            // Its size, its content, then each byte of its checksum, or of the next block's size without one.
            foreach ((int where, byte bits) in ((int, byte)[])[(at + 3, 0x40), (at + 3, 0x80), (at, 1), (at + 4 + random.Next(size), 0x10), (end, 4), (end + 1, 4), (end + 2, 4), (end + 3, 4)])
            {
                byte[] bad = (byte[])frame.Clone();
                bad[where] ^= bits;
                Lz4Error error = DecodeBoth(one, several, bad, bad.Length, data.Length, $"block {block}, byte {where - at} of {size}").Error;
                Assert.True(!checksums || where < end || error == Lz4Error.BlockChecksumInvalid, $"block {block}, byte {where - end} of its checksum: {error}");
            }

            Assert.Equal((Lz4Error.None, true), DecodeBoth(one, several, frame, frame.Length, data.Length, $"the frame after damage to block {block}"));
            at += 4 + size + (checksums ? 4 : 0);
        }
    }

    /// <summary>Content that ends where the destination does, against an inaccessible page, the frame declaring its size or not.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_last_block_ends_with_the_destination(bool contentSize)
    {
        var random = new Random(79_000);
        var several = new Lz4FrameDecoder(new Lz4FrameDecompressionOptions { MaxDegreeOfParallelism = 4 });
        foreach (int size in (int[])[(5 * Kb64) - 1, 5 * Kb64, (5 * Kb64) + 1, (8 * Kb64) + 70, (17 * Kb64) + 40_000, 5_000_000])
        {
            byte[] data = Content(random, size);
            Preferences prefs = Lz4FrameDecoderTests.Prefs(4, true, true, false, contentSize, 1);
            byte[] frame = CompressStream(data, prefs, [(FrameStep.Update, size)]);
            using var guarded = new GuardedBuffer(size);
            for (int call = 0; call < 4; call++)
            {
                Span<byte> destination = guarded.AtEnd(size);
                destination.Clear();
                Assert.Equal(OperationStatus.Done, several.Decompress(frame, destination, out int consumed, out int written));
                Assert.Equal((frame.Length, size), (consumed, written));
                Assert.True(data.AsSpan().SequenceEqual(destination), $"{size} bytes, call {call}");
            }
        }
    }

    /// <summary>
    /// A block's header another thread changes during the call, from a size the source holds to one it does
    /// not: whatever the call makes of it, nothing past the source is read. The source is followed by bytes
    /// that would show in the destination.
    /// </summary>
    [Fact]
    public void A_source_that_changes_during_the_call_is_not_read_past_its_end()
    {
        byte[] data = new byte[(8 * Kb64) + 100];
        new Random(79_500).NextBytes(data);
        byte[] frame = Compress(new Lz4FrameCompressor(Compression(1, Lz4BlockSize.Max64KB, false, 1)), data);
        byte[] memory = new byte[frame.Length + (2 * Kb64)];
        memory.AsSpan().Fill(0xEE);
        frame.CopyTo(memory, 0);

        // The last block, of 100 bytes stored as they are, then the end mark.
        int header = frame.Length - 4 - 100 - 4;
        Assert.Equal(0x8000_0000 | 100, BitConverter.ToUInt32(memory, header));
        var decoder = new Lz4FrameDecoder(new Lz4FrameDecompressionOptions { MaxDegreeOfParallelism = 4 });
        byte[] back = new byte[data.Length + (2 * Kb64)];
        bool stop = false;
        var writer = new Thread(() =>
        {
            // One byte of the size: 100 bytes, or 32,868.
            while (!Volatile.Read(ref stop))
            {
                Volatile.Write(ref memory[header + 1], 0x80);
                Thread.SpinWait(20);
                Volatile.Write(ref memory[header + 1], 0);
                Thread.SpinWait(20);
            }
        });
        writer.Start();
        try
        {
            for (int call = 0; call < 2_000; call++)
            {
                decoder.Reset();
                decoder.Decompress(memory.AsSpan(0, frame.Length), back, out int consumed, out int written);
                Assert.True(consumed <= frame.Length, $"call {call}: {consumed} bytes taken of {frame.Length}");
                Assert.True(back.AsSpan(data.Length).IndexOfAnyExcept((byte)0) < 0, $"call {call}: bytes past the source in the content ({written} bytes)");
            }
        }
        finally
        {
            Volatile.Write(ref stop, true);
            writer.Join();
        }
    }

    /// <summary>Several threads or one, a warm codec allocates nothing on the calling thread.</summary>
    [Fact]
    public void Warm_codecs_allocate_nothing()
    {
        Assert.SkipWhen(TestBuild.Debug, "Debug builds allocate for their assertions");
        byte[] data = Lz4FrameEncoderTests.Record(new Random(80_000), 2_000_000);
        var compressor = new Lz4FrameCompressor(Compression(1, Lz4BlockSize.Max64KB, true, 4));
        var decoder = new Lz4FrameDecoder(new Lz4FrameDecompressionOptions { MaxDegreeOfParallelism = 4 });
        byte[] frame = new byte[compressor.GetMaxCompressedLength(data.Length)];
        byte[] back = new byte[data.Length];
        long allocated = long.MaxValue;
        for (int call = 0; call < 200 && allocated != 0; call++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            int written = compressor.Compress(data, frame);
            decoder.Decompress(frame.AsSpan(0, written), back, out _, out _);
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        }

        Assert.Equal(0, allocated);
    }

    /// <summary>What a thread of the pool throws is thrown by the calling thread, which does that group again; the work then opens as before.</summary>
    [Fact]
    public void A_group_that_throws_is_done_again_by_the_caller()
    {
        var work = new Counting();
        for (int round = 0; round < 2_000; round++)
        {
            int groups = 1 + (round % 9);
            work.Run(groups, helpers: round % 4, failOnHelpers: round % 3 == 0);
            Assert.All(work.Done[..groups], done => Assert.Equal(1, done));
        }

        work.FailAlways = true;
        for (int round = 0; round < 200; round++)
        {
            Assert.Throws<InvalidOperationException>(() => work.Run(6, helpers: 3, failOnHelpers: false));
        }

        work.FailAlways = false;
        work.Run(SharedWork.MaxGroups, helpers: 3, failOnHelpers: false);
        Assert.All(work.Done, done => Assert.Equal(1, done));
    }

    /// <summary>
    /// A caller that leaves before the end, whenever the threads come, then once one has: when the work is
    /// closed, no thread is in it, nor enters it.
    /// </summary>
    [Fact]
    public void No_thread_is_in_the_work_once_closed()
    {
        var work = new Counting();
        for (int round = 0; round < 3_000; round++)
        {
            work.RunSome(groups: 8, helpers: 3);
            Assert.Equal(0, work.Inside);
        }

        for (int round = 0; round < 50; round++)
        {
            int before = work.DoneByHelpers;
            work.LeaveOnceShared(groups: 8, helpers: 3);
            Assert.Equal(0, work.Inside);
            Assert.True(work.DoneByHelpers > before);
        }
    }

    private sealed class Counting : SharedWork
    {
        private int _inside;

        public readonly int[] Done = new int[MaxGroups];
        private bool _failOnHelpers;

        public bool FailAlways { get; set; }

        /// <summary>The threads in <see cref="Work"/>.</summary>
        public int Inside => Volatile.Read(ref _inside);

        public void RunSome(int groups, int helpers)
        {
            try
            {
                Open(groups, helpers);
                RunNext();
                RunNext();
            }
            finally
            {
                Close();
            }
        }

        /// <summary>Leaves every group to the threads of the pool, and closes the work as soon as one is in it.</summary>
        public void LeaveOnceShared(int groups, int helpers)
        {
            int before = DoneByHelpers;
            try
            {
                Open(groups, helpers);
                var spinner = default(SpinWait);
                while (Inside == 0 && DoneByHelpers == before)
                {
                    spinner.SpinOnce();
                }
            }
            finally
            {
                Close();
            }
        }

        public void Run(int groups, int helpers, bool failOnHelpers)
        {
            Array.Clear(Done);
            _failOnHelpers = failOnHelpers;
            try
            {
                Open(groups, helpers);
                while (RunNext())
                {
                }

                for (int group = 0; group < groups; group++)
                {
                    WaitFor(group);
                }
            }
            finally
            {
                Close();
            }
        }

        protected override void Work(int worker, int group)
        {
            if (FailAlways || (_failOnHelpers && worker != 0))
            {
                throw new InvalidOperationException();
            }

            Interlocked.Increment(ref _inside);
            Thread.SpinWait(200);
            Interlocked.Increment(ref Done[group]);
            Interlocked.Decrement(ref _inside);
        }
    }

    /// <summary>
    /// A stream handed to both decoders, <paramref name="piece"/> bytes at a time into
    /// <paramref name="room"/> bytes: each call must return the same. What the frame came to.
    /// </summary>
    private static (Lz4Error Error, bool Done) DecodeBoth(Lz4FrameDecoder one, Lz4FrameDecoder several, byte[] frame, int piece, int room, string name)
    {
        one.Reset();
        several.Reset();
        byte[] expected = new byte[room];
        byte[] actual = new byte[room];
        int position = 0;
        while (true)
        {
            ReadOnlySpan<byte> source = frame.AsSpan(position, Math.Min(piece, frame.Length - position));
            OperationStatus status = one.Decompress(source, expected, out int consumed, out int written);
            OperationStatus threaded = several.Decompress(source, actual, out int threadedConsumed, out int threadedWritten);
            Assert.True((status, consumed, written, one.LastError) == (threaded, threadedConsumed, threadedWritten, several.LastError), $"{name}, at {position}: {threaded} {threadedConsumed} {threadedWritten} {several.LastError}, on one thread {status} {consumed} {written} {one.LastError}");
            Assert.True(expected.AsSpan(0, written).SequenceEqual(actual.AsSpan(0, written)), $"{name}, at {position}: other content");
            position += consumed;
            if (status is OperationStatus.InvalidData or OperationStatus.Done || (status == OperationStatus.NeedMoreData && position == frame.Length))
            {
                return (one.LastError, status == OperationStatus.Done);
            }

            Assert.True(consumed + written > 0, name);
        }
    }

    private static Lz4FrameCompressionOptions Compression(int level, Lz4BlockSize blocks, bool checksums, int degree) => new()
    {
        Level = level,
        BlockSize = blocks,
        IndependentBlocks = true,
        ContentChecksum = checksums,
        BlockChecksum = checksums,
        WriteContentSize = checksums,
        MaxDegreeOfParallelism = degree,
    };

    private static byte[] Content(Random random, int size) => random.Next(2) == 0
        ? Lz4FrameEncoderTests.Record(random, size)
        : Lz4BlockTests.Shaped(random, size, random.Next(Lz4BlockTests.Shapes));

    private static byte[] Compress(Lz4FrameCompressor compressor, byte[] source)
    {
        byte[] destination = new byte[compressor.GetMaxCompressedLength(source.Length)];
        return destination.AsSpan(0, compressor.Compress(source, destination)).ToArray();
    }

    private static void AssertSame(byte[] expected, byte[] actual, string name) =>
        Assert.True(expected.AsSpan().SequenceEqual(actual), $"{name}: {actual.Length} bytes, expected {expected.Length}");
}
