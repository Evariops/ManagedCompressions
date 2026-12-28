using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using Xunit;
using static ManagedCompressions.Lz4.Tests.NativeLz4;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>
/// The frame compressors against lz4 1.12.0's lz4frame: <see cref="Lz4FrameCompressor"/> writes
/// <c>LZ4F_compressFrame</c>'s bytes, and <see cref="Lz4FrameEncoder"/> those of
/// <c>LZ4F_compressBegin</c>, <c>Update</c>, <c>Flush</c> and <c>End</c> for the same calls.
/// </summary>
public sealed class Lz4FrameEncoderTests
{
    private static readonly int[] Levels = [-5, -1, 0, 1, 2, 3, 6, 9, 10, 11, 12];

    internal static Lz4FrameCompressionOptions Options(Preferences prefs, byte[]? dictionary = null) => new()
    {
        Level = prefs.CompressionLevel,
        BlockSize = prefs.FrameInfo.BlockSizeId == 0 ? Lz4BlockSize.Max64KB : (Lz4BlockSize)prefs.FrameInfo.BlockSizeId,
        IndependentBlocks = prefs.FrameInfo.BlockMode == 1,
        ContentChecksum = prefs.FrameInfo.ContentChecksumFlag == 1,
        BlockChecksum = prefs.FrameInfo.BlockChecksumFlag == 1,
        WriteContentSize = prefs.FrameInfo.ContentSize != 0,
        DictionaryId = prefs.FrameInfo.DictId,
        AutoFlush = prefs.AutoFlush != 0,
        FavorDecompressionSpeed = prefs.FavorDecSpeed != 0,
        Dictionary = dictionary,
    };

    /// <summary>
    /// The content checksum of a frame of several megabytes on a thread of the pool: the bytes of
    /// <c>LZ4F_compressFrame</c>, frame after frame by the same compressor, as on one thread.
    /// </summary>
    [Theory]
    [InlineData(1, 7, true)]
    [InlineData(9, 5, false)]
    [InlineData(-2, 6, true)]
    public void TheContentChecksumOnAnotherThreadWritesLz4FCompressFramesBytes(int level, int blockSizeId, bool independent)
    {
        var random = new Random(9700 + level);
        Preferences prefs = Lz4FrameDecoderTests.Prefs(blockSizeId, independent, true, false, false, level);
        Lz4FrameCompressionOptions options = Options(prefs);
        options.MaxDegreeOfParallelism = 2;
        var compressor = new Lz4FrameCompressor(options);
        foreach (int length in (int[])[(4 << 20) - 1, 4 << 20, 6_500_000])
        {
            byte[] data = Lz4BlockTests.Shaped(random, length, random.Next(Lz4BlockTests.Shapes));
            byte[] expected = CompressFrame(data, prefs);
            byte[] actual = new byte[compressor.GetMaxCompressedLength(length)];
            int written = compressor.Compress(data, actual);
            Assert.True(expected.AsSpan().SequenceEqual(actual.AsSpan(0, written)), $"level {level}, {length} bytes: {written} against lz4's {expected.Length}");
        }
    }

    /// <summary>The encoder given the steps lz4 is given: an update a step, flushes, then the end.</summary>
    internal static byte[] Encode(Lz4FrameEncoder encoder, byte[] data, (FrameStep Step, int Length)[] steps, bool contentSize, int room)
    {
        var frame = new List<byte>();
        // The destination against a guard page: a call that writes past it faults (Linux, macOS).
        using var guarded = new GuardedBuffer(room);
        if (contentSize)
        {
            encoder.SetSourceLength(data.Length);
        }

        void Drain(Func<Span<byte>, (OperationStatus, int)> call, Span<byte> output)
        {
            OperationStatus status;
            do
            {
                (status, int written) = call(output);
                Assert.NotEqual(OperationStatus.InvalidData, status);
                frame.AddRange(output[..written]);
            }
            while (status == OperationStatus.DestinationTooSmall);
        }

        int position = 0;
        foreach ((FrameStep step, int length) in steps)
        {
            if (step == FrameStep.Flush)
            {
                Drain(o => (encoder.Flush(o, out int w), w), guarded.AtEnd(room));
                continue;
            }

            ReadOnlyMemory<byte> source = data.AsMemory(position, length);
            bool taken = false;
            Drain(o =>
            {
                OperationStatus s = encoder.Compress(taken ? default : source.Span, o, out int consumed, out int w, isFinalBlock: false);
                taken |= consumed == source.Length;
                return (s == OperationStatus.Done && !taken ? OperationStatus.DestinationTooSmall : s, w);
            }, guarded.AtEnd(room));
            position += length;
        }

        Drain(o => (encoder.Compress(default, o, out _, out int w, isFinalBlock: true), w), guarded.AtEnd(room));
        return [.. frame];
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void TheCompressorWritesLz4FCompressFramesBytes(int seed)
    {
        Random random = new(7000 + seed);
        var compressors = new Dictionary<string, Lz4FrameCompressor>();
        int[] lengths = [0, 1, 13, 1000, 65_536, 65_537, 200_000, 1_048_577, 5_000_000];
        for (int turn = 0; turn < 22; turn++)
        {
            int level = Levels[(turn + seed) % Levels.Length];
            int length = lengths[(turn + (3 * seed)) % lengths.Length];
            byte[] data = Lz4BlockTests.Shaped(random, length, random.Next(Lz4BlockTests.Shapes));
            Preferences prefs = Lz4FrameDecoderTests.Prefs(4 + ((turn + seed) % 4), (turn & 1) != 0, (turn % 3) == 0, (turn % 5) == 0, (turn & 2) != 0, level, dictId: (uint)(turn % 4 == 0 ? 0 : turn));
            prefs.FavorDecSpeed = (uint)(turn % 3 == 1 ? 1 : 0);
            byte[] expected = CompressFrame(data, prefs);

            // A compressor reused from frame to frame writes each frame as a new one does.
            Lz4FrameCompressionOptions options = Options(prefs);
            string key = $"{options.Level}/{options.BlockSize}/{options.IndependentBlocks}/{options.ContentChecksum}/{options.BlockChecksum}/{options.WriteContentSize}/{options.DictionaryId}/{options.FavorDecompressionSpeed}";
            if (!compressors.TryGetValue(key, out Lz4FrameCompressor? compressor))
            {
                compressors[key] = compressor = new Lz4FrameCompressor(options);
            }

            byte[] actual = new byte[Lz4Frame.GetMaxCompressedLength(length, options)];
            int written = compressor.Compress(data, actual);
            Assert.True(expected.AsSpan().SequenceEqual(actual.AsSpan(0, written)), $"seed {seed}, turn {turn}: level {level}, {length} bytes, {written} against lz4's {expected.Length}");
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void TheEncoderWritesLz4FramesBytesForTheSameCalls(int seed)
    {
        Random random = new(8000 + seed);
        int[] lengths = [0, 5, 3000, 70_000, 300_000, 2_000_000];
        for (int turn = 0; turn < 16; turn++)
        {
            int level = Levels[(turn + (2 * seed)) % Levels.Length];
            int length = lengths[(turn + seed) % lengths.Length];
            byte[] data = Lz4BlockTests.Shaped(random, length, random.Next(Lz4BlockTests.Shapes));
            bool contentSize = (turn & 2) != 0;
            Preferences prefs = Lz4FrameDecoderTests.Prefs(4 + ((turn + seed) % 4), ((turn + seed) & 1) != 0, (turn % 3) == 0, (turn % 4) == 1, contentSize, level);
            prefs.AutoFlush = (uint)((turn + seed) % 3 == 0 ? 1 : 0);
            prefs.FavorDecSpeed = (uint)(turn % 5 == 2 ? 1 : 0);
            (FrameStep, int)[] steps = Lz4FrameDecoderTests.Steps(random, length);
            byte[] expected = CompressStream(data, prefs, steps);

            // A new encoder a frame, as lz4 gets a new context, into destinations of every size.
            int room = random.Next(3) switch { 0 => 1, 1 => random.Next(2, 5000), _ => 1 << 23 };
            byte[] actual = Encode(new Lz4FrameEncoder(Options(prefs)), data, steps, contentSize, room);
            Assert.True(expected.AsSpan().SequenceEqual(actual), $"seed {seed}, turn {turn}: level {level}, block {prefs.FrameInfo.BlockSizeId}, independent {prefs.FrameInfo.BlockMode}, autoFlush {prefs.AutoFlush}, {length} bytes in {steps.Length} steps, room {room}: {actual.Length} against lz4's {expected.Length}");

            Assert.True(data.AsSpan().SequenceEqual(DecompressFrame(actual).Content));
        }
    }

    [Theory]
    [InlineData(1, 4)]
    [InlineData(-2, 7)]
    [InlineData(0, 5)]
    public void ACompressorWritesLz4FCompressFramesBytesFrameAfterFrame(int level, int blockSizeId)
    {
        // A frame of one block under 1 KiB goes through a table numbered on from frame to frame, cleared
        // only when the numbering passes 16 bits, which must write what LZ4F_compressFrame's cleared
        // table writes: runs of 150 such frames through one compressor, the numbering passing 16 bits
        // in each, then frames of every size, which clear the table. Half are records that start as the
        // ones before them, whose matches with their own start are the ones a table of earlier frames
        // could change.
        Random random = new(9500 + level);
        Preferences prefs = Lz4FrameDecoderTests.Prefs(blockSizeId, false, level == 0, false, level != 0, level);
        var compressor = new Lz4FrameCompressor(Options(prefs));
        for (int frame = 0; frame < 400; frame++)
        {
            int length = frame % 200 < 150
                ? random.Next(0, 1_024)
                : random.Next(4) switch { 0 => random.Next(65_000, 200_000), 1 => random.Next(4_000, 65_537), _ => random.Next(0, 1_500) };
            byte[] data = random.Next(2) == 0 ? Lz4BlockTests.Shaped(random, length, random.Next(Lz4BlockTests.Shapes)) : Record(random, length);
            byte[] expected = CompressFrame(data, prefs);
            byte[] actual = new byte[compressor.GetMaxCompressedLength(length)];
            int written = compressor.Compress(data, actual);
            Assert.True(expected.AsSpan().SequenceEqual(actual.AsSpan(0, written)), $"frame {frame}, {length} bytes: {written} against lz4's {expected.Length}");
        }
    }

    /// <summary>JSON-like records, each starting as the ones before it: <paramref name="length"/> bytes of them.</summary>
    internal static byte[] Record(Random random, int length)
    {
        var record = new List<byte>(length + 32);
        while (record.Count < length)
        {
            record.AddRange("{\"id\":"u8.ToArray());
            record.AddRange(System.Text.Encoding.ASCII.GetBytes(random.Next(1000).ToString(System.Globalization.CultureInfo.InvariantCulture)));
            record.AddRange(random.Next(3) == 0 ? ",\"tags\":[\"a\",\"b\"]}"u8.ToArray() : "}"u8.ToArray());
        }

        return record.GetRange(0, length).ToArray();
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(-2, true)]
    [InlineData(0, false)]
    [InlineData(9, true)]
    [InlineData(2, false)]
    public void AReusedEncoderWritesWhatANewContextWrites(int level, bool independent)
    {
        // lz4frame keeps its fast state from frame to frame, a table it does not clear for blocks under
        // 1 KiB, and rejects the entries earlier frames left there: a reused context writes a new one's
        // frames, and so does the encoder, which keeps its state too. Half the frames are records that
        // start as the ones before them, under 1 KiB most, where a stale entry would show.
        Random random = new(9000 + level);
        nint context = CreateCompressionContext();
        try
        {
            Preferences prefs = Lz4FrameDecoderTests.Prefs(4, independent, false, false, false, level);
            var encoder = new Lz4FrameEncoder(Options(prefs));
            int otherwise = 0;
            for (int frame = 0; frame < 60; frame++)
            {
                int length = random.Next(4) switch { 0 => random.Next(1000, 5000), 1 => random.Next(5000, 150_000), _ => random.Next(0, 1000) };
                byte[] data = random.Next(2) == 0 ? Lz4BlockTests.Shaped(random, length, random.Next(Lz4BlockTests.Shapes)) : Record(random, length);
                (FrameStep, int)[] steps = Lz4FrameDecoderTests.Steps(random, length);
                byte[] expected = CompressStream(data, prefs, steps);
                byte[] actual = Encode(encoder, data, steps, false, 1 << 23);
                Assert.True(expected.AsSpan().SequenceEqual(actual), $"frame {frame}, {length} bytes in {steps.Length} steps");
                otherwise += expected.AsSpan().SequenceEqual(CompressStream(context, data, prefs, steps)) ? 0 : 1;
            }

            // And lz4 itself: what the encoder reproduces does not depend on the frames before.
            Assert.True(otherwise == 0, $"{otherwise} frames of a reused context differ from a new one's");
        }
        finally
        {
            FreeCompressionContext(context);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(11)]
    public void LinkedBlocksWithADictionaryWriteLz4sBytes(int level) => DictionaryFramesWriteLz4sBytes(level, independent: false);

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    public void IndependentBlocksWithADictionaryWriteLz4sBytes(int level) => DictionaryFramesWriteLz4sBytes(level, independent: true);

    /// <summary>
    /// The dictionary is digested or loaded once, the loaded state copied for the next frames, and its
    /// bytes left at the input buffer's start while no history moves over them: frames of every size one
    /// after the other, from one encoder against lz4 with a new context each time, and from one
    /// compressor against a new compressor each time.
    /// </summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(-2, false)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    [InlineData(9, false)]
    [InlineData(9, true)]
    [InlineData(11, false)]
    public void ReusedCodecsWithADictionaryWriteWhatNewOnesWrite(int level, bool independent)
    {
        Random random = new(9700 + level + (independent ? 50 : 0));
        byte[] dictionary = Lz4BlockTests.Shaped(random, 90_000, 2);
        Preferences prefs = Lz4FrameDecoderTests.Prefs(4, independent, false, false, false, level, dictId: 7);
        Lz4FrameCompressionOptions options = Options(prefs, dictionary);
        var encoder = new Lz4FrameEncoder(options);
        var compressor = new Lz4FrameCompressor(options);
        for (int frame = 0; frame < 12; frame++)
        {
            int length = (frame % 3) switch { 0 => random.Next(0, 3000), 1 => random.Next(60_000, 200_000), _ => random.Next(3000, 30_000) };
            byte[] data = new byte[length];
            for (int i = 0; i < length; i++)
            {
                data[i] = random.Next(10) == 0 ? (byte)random.Next(256) : dictionary[(i * 7) % dictionary.Length];
            }

            (FrameStep, int)[] steps = Lz4FrameDecoderTests.Steps(random, length);
            byte[] expected = CompressStream(data, prefs, steps, dictionary);
            byte[] actual = Encode(encoder, data, steps, false, 1 << 23);
            Assert.True(expected.AsSpan().SequenceEqual(actual), $"frame {frame}: {length} bytes, {actual.Length} against lz4's {expected.Length}");

            long bound = Lz4Frame.GetMaxCompressedLength(length, options);
            byte[] reused = new byte[bound];
            byte[] fresh = new byte[bound];
            int reusedLength = compressor.Compress(data, reused);
            int freshLength = new Lz4FrameCompressor(options).Compress(data, fresh);
            Assert.True(fresh.AsSpan(0, freshLength).SequenceEqual(reused.AsSpan(0, reusedLength)), $"frame {frame}: the reused compressor's {reusedLength} bytes, a new one's {freshLength}");
        }
    }

    /// <summary>
    /// Linked updates around the sizes the input buffer turns on: 64 KiB, up to which an update is
    /// compressed from the buffer, after the history there, and a block. The buffer grows in the middle
    /// of a frame, its history and its dictionary moved, then serves the next frames at its full length:
    /// the bytes are a new context's all the same.
    /// </summary>
    [Theory]
    [InlineData(1, 4, false)]
    [InlineData(1, 5, true)]
    [InlineData(-2, 7, false)]
    [InlineData(2, 5, false)]
    [InlineData(2, 6, true)]
    [InlineData(5, 4, true)]
    [InlineData(9, 5, false)]
    [InlineData(10, 4, false)]
    [InlineData(12, 5, true)]
    public void UpdatesAroundTheBuffersSizesWriteLz4sBytes(int level, int blockSizeId, bool autoFlush)
    {
        Random random = new(9900 + (level * 10) + blockSizeId);
        int blockSize = 1 << (8 + (2 * blockSizeId));
        int[] sizes = [1, 100, 65_535, 65_536, 65_537, 131_072, blockSize - 1, blockSize, blockSize + 1];
        byte[] dictionary = Lz4BlockTests.Shaped(random, 90_000, 2);
        foreach (byte[]? dict in (byte[]?[])[null, dictionary, dictionary.AsSpan(0, 1_000).ToArray()])
        {
            Preferences prefs = Lz4FrameDecoderTests.Prefs(blockSizeId, false, false, false, false, level);
            prefs.AutoFlush = autoFlush ? 1u : 0u;
            var encoder = new Lz4FrameEncoder(Options(prefs, dict));
            for (int frame = 0; frame < 4; frame++)
            {
                // The first updates small, so that a new encoder's buffer starts small and grows.
                var steps = new List<(FrameStep, int)> { (FrameStep.Update, random.Next(1, 3_000)), (FrameStep.Flush, 0) };
                int length = steps[0].Item2;
                for (int i = 0; i < 9; i++)
                {
                    int size = sizes[random.Next(sizes.Length)];
                    steps.Add((FrameStep.Update, size));
                    length += size;
                    if (random.Next(3) == 0)
                    {
                        steps.Add((FrameStep.Flush, 0));
                    }
                }

                byte[] data = frame % 2 == 0 ? Lz4DifferentialTests.Runs(random, length) : Record(random, length);
                byte[] expected = CompressStream(data, prefs, [.. steps], dict);
                byte[] actual = Encode(encoder, data, [.. steps], false, 1 << 23);
                Assert.True(expected.AsSpan().SequenceEqual(actual), $"dictionary {dict?.Length}, frame {frame}, {string.Join(' ', steps)}: {actual.Length} against lz4's {expected.Length}");
            }
        }
    }

    /// <summary>
    /// The input buffer is made for what the frame gives it, not for its blocks' size: a content under a
    /// block whose size is declared takes its own size, and an input of whole blocks none. The encoder took
    /// a block and 128 KiB as each frame began, 4.1 MiB in blocks of 4 MiB.
    /// </summary>
    [Fact]
    public void AnEncoderOfSmallFramesHoldsASmallBuffer()
    {
        byte[] data = Lz4BlockTests.Shaped(new Random(77), 1_000, 2);
        byte[] output = new byte[8 << 20];
        long Held(bool independent, byte[] content)
        {
            var encoder = new Lz4FrameEncoder(new Lz4FrameCompressionOptions { BlockSize = Lz4BlockSize.Max4MB, IndependentBlocks = independent, WriteContentSize = true });
            encoder.SetSourceLength(content.Length);
            Assert.Equal(OperationStatus.Done, encoder.Compress(content, output, out int consumed, out _, isFinalBlock: false));
            Assert.Equal(content.Length, consumed);
            Assert.Equal(OperationStatus.Done, encoder.Compress(default, output, out _, out _, isFinalBlock: true));
            return encoder.RetainedBytes;
        }

        Assert.InRange(Held(independent: true, data), 1, 64 << 10);
        Assert.InRange(Held(independent: false, data), 1, 64 << 10);
        Assert.InRange(Held(independent: true, new byte[4 << 20]), 1, 64 << 10);
    }

    /// <summary>
    /// The bytes an encoder says it holds, which the pool of the streams' encoders counts and bounds, are
    /// those it allocated, whatever tables its level takes, and those of a dictionary.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(12)]
    public void AnEncoderHoldsWhatItSays(int level)
    {
        // Whole blocks, independent: no input buffer, which would be made small, then again larger.
        byte[] data = Lz4BlockTests.Shaped(new Random(78), 128 << 10, 2);
        byte[] output = new byte[8 << 20];
        foreach (int dictionary in (int[])[0, 1_000])
        {
            var options = new Lz4FrameCompressionOptions { Level = level, BlockSize = Lz4BlockSize.Max64KB, IndependentBlocks = true, Dictionary = data.AsMemory(0, dictionary) };

            // The least of some times: the first allocates what is made once for the process, and a
            // collection in the middle of another counts some kibibytes more.
            long held = 0;
            long allocated = long.MaxValue;
            for (int time = 0; time < 8; time++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                var encoder = new Lz4FrameEncoder(options);
                OperationStatus status = encoder.Compress(data, output, out _, out _, isFinalBlock: true);
                allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
                Assert.Equal(OperationStatus.Done, status);
                held = encoder.RetainedBytes;
            }

            Assert.True(held <= allocated && held > allocated - 4_096, $"dictionary of {dictionary} bytes: {held} bytes said, {allocated} allocated");
        }
    }

    /// <summary>
    /// A call with an empty source that is not final, after a call left output waiting for room: the
    /// output goes out, and Done comes only once none waits, as for any call. It returned Done at once,
    /// with nothing written: a loop that calls until Done thought the output all out.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OutputThatWaitsGoesOutBeforeAnEmptyCallIsDone(bool autoFlush)
    {
        byte[] data = new byte[100 * 1024];
        new Random(1).NextBytes(data);
        var options = new Lz4FrameCompressionOptions { AutoFlush = autoFlush };
        byte[] room = new byte[1 << 20];
        Assert.Equal(OperationStatus.Done, new Lz4FrameEncoder(options).Compress(data, room, out _, out int whole, isFinalBlock: false));

        var encoder = new Lz4FrameEncoder(options);
        var frame = new List<byte>();
        byte[] small = new byte[1024];
        Assert.Equal(OperationStatus.DestinationTooSmall, encoder.Compress(data, small, out int consumed, out int written, isFinalBlock: false));
        Assert.Equal(data.Length, consumed);
        frame.AddRange(small[..written]);

        // Done, once the rest of the first call's output is out.
        Assert.Equal(OperationStatus.Done, encoder.Compress(default, room, out consumed, out written, isFinalBlock: false));
        Assert.Equal(0, consumed);
        Assert.Equal(whole - small.Length, written);
        frame.AddRange(room[..written]);

        // Nothing waits any more: the input held (without autoFlush), the frame's end, then the content back.
        Assert.Equal(OperationStatus.Done, encoder.Flush(room, out written));
        frame.AddRange(room[..written]);
        Assert.Equal(OperationStatus.Done, encoder.Compress(default, room, out _, out written, isFinalBlock: true));
        frame.AddRange(room[..written]);
        byte[] content = new byte[data.Length];
        Assert.Equal(OperationStatus.Done, new Lz4FrameDecoder().Decompress(frame.ToArray(), content, out _, out int produced));
        Assert.True(data.AsSpan().SequenceEqual(content.AsSpan(0, produced)));
    }

    /// <summary>
    /// <see cref="Lz4FrameEncoder.GetMaxCompressedLength"/> for a call's source holds the call's output,
    /// whatever input earlier calls left held: each call into a destination of that size, or of the
    /// size for the largest source asked once before the first call, is done. The bound left out the
    /// held input: a final call after 60 KiB held, into the bound of its 10 KiB, found no room.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void TheBoundOfACallsSourceHoldsTheCallsOutput(int seed)
    {
        var random = new Random(seed);
        for (int round = 0; round < 40; round++)
        {
            var options = new Lz4FrameCompressionOptions
            {
                Level = Levels[random.Next(Levels.Length)],
                BlockSize = (Lz4BlockSize)(4 + random.Next(4)),
                IndependentBlocks = random.Next(2) == 0,
                BlockChecksum = random.Next(2) == 0,
                ContentChecksum = random.Next(2) == 0,
                AutoFlush = random.Next(3) == 0,
            };
            // Noise, stored blocks as large as the bound allows, or half of it.
            byte[] data = new byte[random.Next(0, 600_000)];
            random.NextBytes(data.AsSpan(0, random.Next(2) == 0 ? data.Length : data.Length / 2));
            var pieces = new List<int>();
            for (int at = 0; at < data.Length;)
            {
                int length = Math.Min(data.Length - at, random.Next(3) switch { 0 => random.Next(1, 100), 1 => random.Next(1, 70_000), _ => random.Next(1, 300_000) });
                pieces.Add(length);
                at += length;
            }

            // The last piece final, or a final call of its own; one size for every call, or each its own.
            bool lastFinal = pieces.Count > 0 && random.Next(2) == 0;
            bool once = random.Next(2) == 0;
            var encoder = new Lz4FrameEncoder(options);
            long single = encoder.GetMaxCompressedLength(pieces.Count == 0 ? 0 : pieces.Max());
            var frame = new List<byte>();
            int offset = 0;
            for (int i = 0; i < pieces.Count + (lastFinal ? 0 : 1); i++)
            {
                bool final = i == pieces.Count - (lastFinal ? 1 : 0);
                ReadOnlySpan<byte> piece = i == pieces.Count ? default : data.AsSpan(offset, pieces[i]);
                byte[] destination = new byte[once ? single : encoder.GetMaxCompressedLength(piece.Length)];
                OperationStatus status = encoder.Compress(piece, destination, out int consumed, out int written, final);
                Assert.True(status == OperationStatus.Done, $"seed {seed}, round {round}, call {i} of {pieces.Count}, {piece.Length} bytes into {destination.Length}: {status}");
                Assert.Equal(piece.Length, consumed);
                frame.AddRange(destination[..written]);
                offset += piece.Length;
                if (!final && random.Next(5) == 0)
                {
                    destination = new byte[once ? single : encoder.GetMaxCompressedLength(0)];
                    Assert.Equal(OperationStatus.Done, encoder.Flush(destination, out written));
                    frame.AddRange(destination[..written]);
                }
            }

            byte[] content = new byte[data.Length];
            Assert.Equal(OperationStatus.Done, new Lz4FrameDecoder().Decompress(frame.ToArray(), content, out _, out int produced));
            Assert.Equal(data.Length, produced);
            Assert.True(data.AsSpan().SequenceEqual(content));
        }
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(9, false)]
    [InlineData(12, true)]
    public void AWarmEncoderAllocatesNothing(int level, bool independent)
    {
        Random random = new(42);
        byte[] data = Lz4BlockTests.Shaped(random, 600_000, 2);
        var options = new Lz4FrameCompressionOptions { Level = level, IndependentBlocks = independent, ContentChecksum = true, BlockChecksum = true };
        var encoder = new Lz4FrameEncoder(options);
        var compressor = new Lz4FrameCompressor(options);
        byte[] output = new byte[compressor.GetMaxCompressedLength(data.Length)];
        byte[] small = new byte[5000];
        int failures = 0;

        void Run()
        {
            // Whole, then in pieces, flushed, into a destination smaller than a block. No assertion
            // in the loop: xUnit's allocate.
            if (!compressor.TryCompress(data, output, out _))
            {
                failures++;
            }

            encoder.Reset();
            for (int start = 0; start < data.Length; start += 77_777)
            {
                ReadOnlySpan<byte> piece = data.AsSpan(start, Math.Min(77_777, data.Length - start));
                OperationStatus status = encoder.Compress(piece, small, out int consumed, out _, isFinalBlock: false);
                while (status == OperationStatus.DestinationTooSmall)
                {
                    status = encoder.Compress(consumed == piece.Length ? default : piece, small, out int more, out _, isFinalBlock: false);
                    consumed += more;
                }

                if (start % 3 == 0)
                {
                    while (encoder.Flush(small, out _) == OperationStatus.DestinationTooSmall)
                    {
                    }
                }
            }

            while (encoder.Compress(default, small, out _, out _, isFinalBlock: true) == OperationStatus.DestinationTooSmall)
            {
            }
        }

        Run();
        long allocated = long.MaxValue;
        for (int round = 0; round < 5; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            Run();
            allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.Equal(0, failures);
        Assert.True(TestBuild.Debug || allocated == 0, $"{allocated} bytes allocated");
    }

    private static void DictionaryFramesWriteLz4sBytes(int level, bool independent)
    {
        Random random = new(9500 + level + (independent ? 100 : 0));
        byte[] dictionary = Lz4BlockTests.Shaped(random, 90_000, 2);
        for (int round = 0; round < 8; round++)
        {
            int length = round < 3 ? random.Next(0, 6000) : random.Next(0, 250_000);
            byte[] data = new byte[length];
            for (int i = 0; i < length; i++)
            {
                data[i] = random.Next(10) == 0 ? (byte)random.Next(256) : dictionary[(i * 5) % dictionary.Length];
            }

            Preferences prefs = Lz4FrameDecoderTests.Prefs(4 + (round % 4), independent, round % 2 == 0, round % 3 == 0, false, level, dictId: 99);
            prefs.AutoFlush = (uint)(round % 3 == 1 ? 1 : 0);
            (FrameStep, int)[] steps = Lz4FrameDecoderTests.Steps(random, length);
            byte[] expected = CompressStream(data, prefs, steps, dictionary);
            byte[] actual = Encode(new Lz4FrameEncoder(Options(prefs, dictionary)), data, steps, false, 1 << 23);
            Assert.True(expected.AsSpan().SequenceEqual(actual), $"round {round}: {length} bytes, {actual.Length} against lz4's {expected.Length}");
        }
    }

    /// <summary>
    /// The bounds near the top of the range: at least the length wherever there is one, and refused
    /// where it would exceed <see cref="long.MaxValue"/>, rather than wrap around to a negative length.
    /// </summary>
    [Theory]
    [InlineData(Lz4BlockSize.Max64KB, false, false)]
    [InlineData(Lz4BlockSize.Max4MB, true, true)]
    public void The_bounds_at_the_top_of_the_range_are_lengths_or_refusals(Lz4BlockSize blockSize, bool checksums, bool autoFlush)
    {
        var options = new Lz4FrameCompressionOptions { BlockSize = blockSize, BlockChecksum = checksums, ContentChecksum = checksums, AutoFlush = autoFlush };
        var encoder = new Lz4FrameEncoder(options);
        foreach (long length in (long[])[0, 1L << 40, 1L << 62, long.MaxValue / 2])
        {
            Assert.True(Lz4Frame.GetMaxCompressedLength(length, options) > length, $"frame of {length}");
            Assert.True(encoder.GetMaxCompressedLength(length) > length, $"encoder call of {length}");
        }

        foreach (long length in (long[])[long.MaxValue - 1000, long.MaxValue])
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => Lz4Frame.GetMaxCompressedLength(length, options));
            Assert.Throws<ArgumentOutOfRangeException>(() => encoder.GetMaxCompressedLength(length));
        }
    }

    /// <summary>
    /// A dictionary larger than 64 KiB writes the frames its last 64 KiB write, as liblz4 loads only
    /// those, and an encoder or a compressor keeps only those: one made with a dictionary of 4 MiB
    /// allocates far less.
    /// </summary>
    [Theory]
    [InlineData(1, true)]
    [InlineData(1, false)]
    [InlineData(9, true)]
    [InlineData(9, false)]
    public void Only_the_last_64_KiB_of_a_dictionary_are_kept(int level, bool independent)
    {
        var random = new Random(level * 2 + (independent ? 1 : 0));
        byte[] dictionary = Record(random, 4 << 20);
        byte[] data = Record(random, 300_000);
        Lz4FrameCompressionOptions Options(ReadOnlyMemory<byte> d) => new() { Level = level, IndependentBlocks = independent, Dictionary = d, BlockSize = Lz4BlockSize.Max64KB };

        long before = GC.GetAllocatedBytesForCurrentThread();
        var encoder = new Lz4FrameEncoder(Options(dictionary));
        var compressor = new Lz4FrameCompressor(Options(dictionary));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 1 << 20, $"{allocated} bytes allocated for an encoder and a compressor");

        ReadOnlyMemory<byte> tail = dictionary.AsMemory(dictionary.Length - (64 << 10));
        byte[] expected = Encode(new Lz4FrameEncoder(Options(tail)), data, [(FrameStep.Update, data.Length)], false, 1 << 23);
        Assert.True(expected.AsSpan().SequenceEqual(Encode(encoder, data, [(FrameStep.Update, data.Length)], false, 1 << 23)), "the encoder's frame");
        byte[] frame = new byte[compressor.GetMaxCompressedLength(data.Length)];
        int written = compressor.Compress(data, frame);
        byte[] fromTail = new byte[frame.Length];
        int tailWritten = new Lz4FrameCompressor(Options(tail)).Compress(data, fromTail);
        Assert.True(fromTail.AsSpan(0, tailWritten).SequenceEqual(frame.AsSpan(0, written)), "the compressor's frame");
    }

    /// <summary>
    /// A frame ended into a destination too small, its end handed out by <see cref="Lz4FrameEncoder.Flush"/>,
    /// then a final call without content: an empty frame, as a new encoder writes. The encoder took the
    /// call for the one that collects the end it had already handed out, and wrote nothing.
    /// </summary>
    [Fact]
    public void An_empty_frame_after_an_end_that_flush_handed_out_is_written()
    {
        byte[] data = new byte[100_000];
        new Random(1).NextBytes(data);
        var encoder = new Lz4FrameEncoder();
        Assert.Equal(OperationStatus.DestinationTooSmall, encoder.Compress(data, new byte[1024], out _, out _, isFinalBlock: true));
        byte[] room = new byte[1 << 20];
        while (encoder.Flush(room, out _) != OperationStatus.Done)
        {
        }

        Assert.Equal(OperationStatus.Done, encoder.Compress([], room, out _, out int written, isFinalBlock: true));
        Assert.Equal(OperationStatus.Done, new Lz4FrameEncoder().Compress([], room.AsSpan(written), out _, out int expected, isFinalBlock: true));
        Assert.Equal(expected, written);
        Assert.True(room.AsSpan(0, written).SequenceEqual(room.AsSpan(written, expected)));
    }
}
