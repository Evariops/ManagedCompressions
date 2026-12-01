using System;
using System.Buffers;
using System.Collections.Generic;
using Xunit;
using static ManagedCompressions.Lz4.Tests.NativeLz4;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>
/// The frame compressors against lz4 1.11.1's lz4frame: <see cref="Lz4FrameCompressor"/> writes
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
}
