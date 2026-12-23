using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ManagedCompressions.Zstd.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zstd.Tests.Fuzz;

/// <summary>
/// A frame on several threads (ZstdDecompressor.ReadAhead.cs): its blocks read ahead of their execution,
/// by threads that meet some of them only. Whatever the input and the degree, that must be invisible: the
/// same bytes, and the same error, as the frame decoded alone, for valid frames and for frames broken
/// in every way <see cref="FrameMutator"/> knows, with room to spare or too little.
/// <c>MANAGEDCOMPRESSIONS_ZSTD_FUZZ_ITERATIONS</c> sets the inputs per seed (default 1,500).
/// </summary>
public sealed class ReadAheadEquivalenceTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static TheoryData<string> Frames()
    {
        var data = new TheoryData<string>();
        foreach (string kind in new[] { "text", "json", "urls", "repeats", "mixed", "walk64", "incompressible", "zeros" })
        {
            foreach (int level in new[] { 1, 3, 6, 13, 19 })
            {
                data.Add(CorpusCase.Name(kind, 1_500_000, level, "chk"));
            }

            data.Add(CorpusCase.Name(kind, 700_000, 3, "nofcs"));
            data.Add(CorpusCase.Name(kind, 200_000, 3, "block=4096"));
            data.Add(CorpusCase.Name(kind, 200_000, 19, "block=2000", "nofcs", "chk"));
            data.Add(CorpusCase.Name(kind, 500_000, 3, "wlog=15"));
            data.Add(CorpusCase.Name(kind, 40_000, 5));
        }

        foreach (string kind in new[] { "text", "json", "walk64" })
        {
            foreach (string dictionary in new[] { "dict=trained", "dict=raw" })
            {
                data.Add(CorpusCase.Name(kind, 600_000, 3, dictionary));
                data.Add(CorpusCase.Name(kind, 100_000, 3, dictionary, "block=2048"));
                data.Add(CorpusCase.Name(kind, 20_000, 19, dictionary, "block=1500", "chk"));
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Frames))]
    public async Task A_frame_read_ahead_has_the_content_of_one_decoded_alone(string name)
    {
        CorpusCase @case = CorpusCase.Parse(name);
        byte[] data = @case.Data;
        byte[] frame = @case.Compress(data);
        ZstdDecompressor decompressor = @case.GetDictionary() is { } dictionary ? new ZstdDecompressor(dictionary.Bytes) : new ZstdDecompressor();
        foreach (int readers in new[] { 0, 1, 2, 3, 0 })
        {
            decompressor.ForcedReaders = readers;
            byte[] back = new byte[data.Length];
            Assert.Equal(data.Length, await decompressor.DecompressAsync(frame, back, 4, Token));
            Assert.True(back.AsSpan().SequenceEqual(data), $"{readers} readers");
        }

        // Every compressed block of the five calls was read, then executed.
        Assert.Equal(5 * CompressedBlocks(frame), decompressor.BlocksReadAhead);
    }

    /// <summary>A frame's own thresholds, and the decoding thread free to decode what no reader has taken.</summary>
    [Theory]
    [InlineData("text", 1)]
    [InlineData("json", 3)]
    [InlineData("mixed", 9)]
    [InlineData("walk64", 19)]
    [InlineData("repeats", 6)]
    [InlineData("incompressible", 3)]
    public async Task A_large_frame_decodes_alike_at_every_degree(string kind, int level)
    {
        CorpusCase @case = CorpusCase.Parse(CorpusCase.Name(kind, 9_000_000, level, "chk"));
        byte[] data = @case.Data;
        byte[] frame = @case.Compress(data);
        var decompressor = new ZstdDecompressor();
        for (int round = 0; round < 3; round++)
        {
            foreach (int degree in new[] { 1, 2, 3, 4, 5, 16, -1 })
            {
                byte[] back = new byte[data.Length];
                Assert.Equal(data.Length, await decompressor.DecompressAsync(frame, back, degree, Token));
                Assert.True(back.AsSpan().SequenceEqual(data), $"degree {degree}");
            }
        }
    }

    /// <summary>
    /// Stretches worth reading ahead and others the decoding thread keeps for itself, one after the other:
    /// it goes past the blocks of the latter whatever the readers are at.
    /// </summary>
    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 3)]
    [InlineData(3, 9)]
    public async Task A_content_worth_reading_ahead_here_and_there_decodes_alike(int seed, int level)
    {
        var random = new Random(seed);
        byte[] json = CorpusCase.Parse(CorpusCase.Name("json", 1_000_000, 1)).Data;
        byte[] noise = new byte[200_000];
        random.NextBytes(noise);
        var content = new List<byte>(9_000_000);
        while (content.Count < 8_000_000)
        {
            int stretch = random.Next(10_000, 300_000);
            int at = random.Next(json.Length - stretch);
            content.AddRange(json.AsSpan(at, stretch));
            for (int left = random.Next(10_000, 600_000); left > 0;)
            {
                // Pieces already seen, hundreds of bytes each: a few sequences a block.
                int piece = random.Next(200, 900);
                content.AddRange(noise.AsSpan(random.Next(noise.Length - piece), piece));
                left -= piece;
            }
        }

        byte[] data = [.. content];
        byte[] frame = new byte[ZstdCompressor.GetMaxCompressedLength(data.Length)];
        Assert.Equal(OperationStatus.Done, new ZstdCompressor(level).Compress(data, frame, out _, out int size));
        var decompressor = new ZstdDecompressor();
        byte[] back = new byte[data.Length];
        for (int round = 0; round < 40; round++)
        {
            Array.Clear(back);
            Assert.Equal(data.Length, await decompressor.DecompressAsync(frame.AsMemory(0, size), back, 2 + (round % 3), Token));
            Assert.True(back.AsSpan().SequenceEqual(data), $"round {round}");
        }
    }

    public static TheoryData<int, bool> Seeds()
    {
        var data = new TheoryData<int, bool>();
        for (int seed = 1; seed <= 6; seed++)
        {
            data.Add(seed, seed % 3 != 0);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task Frames_read_ahead_decode_and_fail_as_frames_decoded_alone(int seed, bool everyBlock)
    {
        List<(byte[] Frame, int ContentSize, byte[]? Dictionary)> frames = Corpus.Value;
        var random = new Random(seed);
        var mutator = new FrameMutator(random, frames.Select(f => f.Frame).ToList());
        var decoders = new Dictionary<byte[], (ZstdDecompressor Ahead, ZstdDecompressor Alone)>(ReferenceEqualityComparer.Instance);
        byte[] aheadOutput = new byte[2 << 20];
        byte[] aloneOutput = new byte[2 << 20];
        var failures = new List<string>();
        int refused = 0;
        int iterations = int.TryParse(Environment.GetEnvironmentVariable("MANAGEDCOMPRESSIONS_ZSTD_FUZZ_ITERATIONS"), out int n) ? n : 1500;
        for (int iteration = 0; iteration < iterations && failures.Count < 10; iteration++)
        {
            (byte[] frame, int contentSize, byte[]? dictionary) = frames[random.Next(frames.Count)];
            if (!decoders.TryGetValue(dictionary ?? Array.Empty<byte>(), out var pair))
            {
                pair = dictionary is null
                    ? (new ZstdDecompressor(), new ZstdDecompressor())
                    : (new ZstdDecompressor(dictionary), new ZstdDecompressor(dictionary));
                decoders.Add(dictionary ?? Array.Empty<byte>(), pair);
            }

            // Not forced, only the corpus's frames past the thresholds have readers.
            pair.Ahead.ForcedReaders = everyBlock ? random.Next(4) : -1;
            byte[] input = random.Next(6) == 0 ? frame : mutator.Mutate(frame);
            int capacity = random.Next(6) switch
            {
                0 => random.Next(contentSize + 1),
                1 => contentSize + random.Next(64),
                _ => contentSize,
            };

            // The same buffers call after call: what a decoder leaves of one frame does not show in the next.
            (ZstdError error, int written) = Alone(pair.Alone, input, aloneOutput.AsSpan(0, capacity));
            string expected = error == ZstdError.None ? $"{written} bytes" : error.ToString();
            string actual;
            try
            {
                actual = $"{await pair.Ahead.DecompressAsync(input, aheadOutput.AsMemory(0, capacity), random.Next(2, 6), Token)} bytes";
            }
            catch (Exception e) when (e is InvalidDataException or ArgumentException)
            {
                actual = pair.Ahead.LastError.ToString();
                refused++;
            }

            if (actual != expected || (error == ZstdError.None && !aheadOutput.AsSpan(0, written).SequenceEqual(aloneOutput.AsSpan(0, written))))
            {
                failures.Add($"iteration {iteration}: {actual} read ahead, {expected} alone, or other bytes");
            }
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        Assert.True(refused > 0, "no frame was refused");
        if (everyBlock)
        {
            Assert.True(decoders.Values.All(d => d.Ahead.BlocksReadAhead > 0), "a dictionary with no block read ahead");
        }
    }

    /// <summary>
    /// Blocks that repeat each table from a block of its own, some way back: a reader that has not met
    /// that block reads the table there again. Wrong tables would show, every new one giving other
    /// lengths, offsets or literals.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Tables_repeated_from_any_earlier_block_are_that_block_s(int readers)
    {
        var random = new Random(readers);
        var decompressor = new ZstdDecompressor { ForcedReaders = readers };
        for (int i = 0; i < 400; i++)
        {
            (byte[] frame, byte[] content) = FrameOfRepeatedTables(random, blocks: 40);
            byte[] back = new byte[content.Length];
            Assert.Equal((ZstdError.None, content.Length), Alone(new ZstdDecompressor(), frame, back));
            Assert.True(back.AsSpan().SequenceEqual(content), $"frame {i}, alone");
            Array.Clear(back);
            Assert.Equal(content.Length, await decompressor.DecompressAsync(frame, back, 4, Token));
            Assert.True(back.AsSpan().SequenceEqual(content), $"frame {i}, {readers} readers");
        }
    }

    /// <summary>
    /// A block wrong in two ways, its literals more than there is room for and its matches before the
    /// start of the content: the error is the first of the two that decoding alone finds, at every size
    /// of the destination.
    /// </summary>
    [Fact]
    public async Task A_block_wrong_twice_fails_as_decoded_alone()
    {
        byte[] literals = new byte[100];
        byte[] frame = new FrameBuilder()
            .Compressed([.. FrameBuilder.RawLiterals(literals), .. FrameBuilder.RleSequences(new Seq(10, 20, 1003))], last: true)
            .Build();
        var errors = new HashSet<ZstdError>();
        var decompressor = new ZstdDecompressor { ForcedReaders = 0 };
        for (int capacity = 0; capacity <= 200; capacity++)
        {
            byte[] output = new byte[capacity];
            (ZstdError error, _) = Alone(new ZstdDecompressor(), frame, output);
            await Assert.ThrowsAnyAsync<Exception>(async () => await decompressor.DecompressAsync(frame, output, 4, Token));
            Assert.Equal(error, decompressor.LastError);
            errors.Add(error);
        }

        Assert.Contains(ZstdError.DestinationTooSmall, errors);
        Assert.Contains(ZstdError.OffsetTooLarge, errors);
    }

    /// <summary>
    /// Offsets that repeat others of the block or from before it, any way there is: a reader works them
    /// out without knowing the latter, and says how far the matches reach without knowing where the block
    /// goes. Some reach before the frame, or are 0.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task Repeated_offsets_are_those_of_a_frame_decoded_alone(int seed)
    {
        var random = new Random(seed);
        var ahead = new ZstdDecompressor();
        var alone = new ZstdDecompressor();
        var errors = new Dictionary<ZstdError, int>();
        for (int i = 0; i < 4000; i++)
        {
            byte[] frame = FrameOfRepeatedOffsets(random, valid: i % 2 == 0);

            // Room for the copies past the end of the last block's content or not, or too little.
            byte[] expected = new byte[1 << 20];
            (ZstdError error, int written) = Alone(alone, frame, expected);
            byte[] room = new byte[Math.Max(0, written + (random.Next(4) switch { 0 => 0, 1 => random.Next(40), 2 => 4096, _ => -random.Next(4) }))];
            (error, written) = Alone(alone, frame, expected.AsSpan(0, room.Length));
            errors[error] = errors.GetValueOrDefault(error) + 1;
            ahead.ForcedReaders = i % 4;
            try
            {
                Assert.Equal(written, await ahead.DecompressAsync(frame, room, 4, Token));
                Assert.Equal(ZstdError.None, error);
                Assert.True(expected.AsSpan(0, written).SequenceEqual(room.AsSpan(0, written)), $"frame {i}");
            }
            catch (Exception e) when (e is InvalidDataException or ArgumentException)
            {
                Assert.Equal(error, ahead.LastError);
            }
        }

        // Decoded one way or refused the other, each often enough to tell.
        Assert.InRange(errors.GetValueOrDefault(ZstdError.None), 1000, 3500);
        Assert.InRange(errors.GetValueOrDefault(ZstdError.OffsetTooLarge), 200, 3000);
    }

    /// <summary>More calls at once than the machine has cores: readers that start late, or never.</summary>
    [Fact]
    public async Task Many_calls_at_once_decode_alike()
    {
        List<(byte[] Frame, int ContentSize, byte[]? Dictionary)> frames = Corpus.Value;
        var failures = new ConcurrentBag<string>();
        await Task.WhenAll(Enumerable.Range(0, 4 * Environment.ProcessorCount).Select(worker => Task.Run(async () =>
        {
            var random = new Random(worker);
            var alone = new ZstdDecompressor();
            for (int i = 0; i < 20; i++)
            {
                (byte[] frame, int contentSize, byte[]? dictionary) = frames[random.Next(frames.Count)];
                byte[] expected = new byte[contentSize];
                byte[] actual = new byte[contentSize];
                var ahead = dictionary is null ? new ZstdDecompressor() : new ZstdDecompressor(dictionary);
                ahead.ForcedReaders = i % 2 == 0 ? 3 : -1;
                OperationStatus status = alone.Decompress(frame, expected, dictionary, out _, out int written);
                int size = await ahead.DecompressAsync(frame, actual, 4, Token);
                if (status != OperationStatus.Done || size != written || !actual.AsSpan().SequenceEqual(expected))
                {
                    failures.Add($"worker {worker}, call {i}");
                }
            }
        }, Token)));
        Assert.Empty(failures);
    }

    /// <summary>
    /// A frame whose blocks each describe or repeat, at random, a Huffman tree and the table of each code,
    /// an RLE one of a random symbol, and its content.
    /// </summary>
    private static (byte[] Frame, byte[] Content) FrameOfRepeatedTables(Random random, int blocks)
    {
        var builder = new FrameBuilder();
        var model = new SequenceModel();
        HuffmanCode? tree = null;
        int[]? codes = null;
        for (int i = 0; i < blocks; i++)
        {
            // Codes whose values take extra bits or not; an offset of 8 to 63, as Offset_Value less 3.
            int[] next = [random.Next(1, 20), random.Next(0, 40), random.Next(4, 6)];
            int modes = 0;
            var tables = new List<byte>();
            int count = i > 0 && random.Next(6) == 0 ? 0 : random.Next(1, 40);
            if (count > 0)
            {
                foreach ((int code, int shift) in new[] { (0, 6), (2, 4), (1, 2) })
                {
                    if (codes is not null && random.Next(3) != 0)
                    {
                        next[code] = codes[code];
                        modes |= 3 << shift;
                    }
                    else
                    {
                        modes |= 1 << shift;
                        tables.Add((byte)next[code]);
                    }
                }

                codes = next;
            }

            var sequences = new Seq[count];
            int used = 0;
            for (int s = 0; s < count; s++)
            {
                sequences[s] = new Seq(
                    FrameBuilder.LiteralLengthBase[next[0]] + random.Next(1 << FrameBuilder.LiteralLengthBits[next[0]]),
                    FrameBuilder.MatchLengthBase[next[1]] + random.Next(1 << FrameBuilder.MatchLengthBits[next[1]]),
                    (1u << next[2]) + (uint)random.Next(1 << next[2]));
                used += sequences[s].LiteralLength;
            }

            // The first block starts with literals enough for every offset: 64 and more, before any match.
            if (i == 0)
            {
                byte[] start = new byte[80];
                random.NextBytes(start);
                builder.Raw(start);
                model.Output.AddRange(start);
            }

            bool treeless = tree is not null && random.Next(3) != 0;
            tree = treeless ? tree! : HuffmanCode.Random(random, random.Next(2, 60), 11);
            int[] symbols = Enumerable.Range(0, tree.Lengths.Length).Where(c => tree.Lengths[c] > 0).ToArray();
            byte[] literals = new byte[used + random.Next(8, 200)];
            for (int l = 0; l < literals.Length; l++)
            {
                literals[l] = (byte)symbols[random.Next(symbols.Length)];
            }

            byte[] section = [0];
            if (count > 0)
            {
                var bits = new BitWriter();
                for (int s = count - 1; s >= 0; s--)
                {
                    bits.Add((ulong)(sequences[s].LiteralLength - FrameBuilder.LiteralLengthBase[next[0]]), FrameBuilder.LiteralLengthBits[next[0]]);
                    bits.Add((ulong)(sequences[s].MatchLength - FrameBuilder.MatchLengthBase[next[1]]), FrameBuilder.MatchLengthBits[next[1]]);
                    bits.Add(sequences[s].OffsetValue - (1u << next[2]), next[2]);
                }

                section = [.. FrameBuilder.SequenceCount(count), (byte)modes, .. tables, .. bits.Close()];
            }

            int at = 0;
            foreach (Seq sequence in sequences)
            {
                model.Execute(literals.AsSpan(at, sequence.LiteralLength), sequence);
                at += sequence.LiteralLength;
            }

            model.Output.AddRange(literals.AsSpan(at).ToArray());
            builder.Compressed([.. tree.Literals(literals, fourStreams: literals.Length > 500 || random.Next(2) == 0, treeless), .. section], last: i == blocks - 1);
        }

        return (builder.Build(), [.. model.Output]);
    }

    /// <summary>
    /// A frame of a few blocks whose sequences repeat offsets more often than not, the others being
    /// short; one that is not <paramref name="valid"/> has offsets which may reach before it, or be 0.
    /// </summary>
    private static byte[] FrameOfRepeatedOffsets(Random random, bool valid)
    {
        int[] lengths = [0, 0, 0, 1, 1, 2, 3, 5, 9, 17, 33, 70];
        var builder = new FrameBuilder();
        var model = new SequenceModel();
        int blocks = random.Next(1, 5);
        for (int b = 0; b < blocks; b++)
        {
            var sequences = new List<Seq>();
            var literals = new List<byte>();
            int count = random.Next(1, 40);
            while (sequences.Count < count)
            {
                var sequence = new Seq(
                    lengths[random.Next(lengths.Length)], 3 + lengths[random.Next(lengths.Length)],
                    random.Next(5) < 3 ? (uint)random.Next(1, 4) : 3 + (uint)random.Next(1, random.Next(3) == 0 ? 60 : 4));
                if (!valid && random.Next(60) == 0)
                {
                    // Just past what there is, or as far as that goes.
                    sequence = sequence with { OffsetValue = 3 + (uint)(model.Available + sequence.LiteralLength + random.Next(3)) };
                }

                (uint, uint, uint) reps = (model.Reps[0], model.Reps[1], model.Reps[2]);
                long offset = model.Resolve(sequence.OffsetValue, sequence.LiteralLength);
                bool fits = offset > 0 && offset <= model.Available + sequence.LiteralLength;
                if (!fits && (valid || random.Next(2) == 0))
                {
                    (model.Reps[0], model.Reps[1], model.Reps[2]) = reps;

                    // Nothing repeats, or no literal is before the first match: one that always fits.
                    sequence = new Seq(70, 3, 4);
                    model.Resolve(sequence.OffsetValue, sequence.LiteralLength);
                }

                // Only how much there is matters to what fits, not the content.
                byte[] taken = new byte[sequence.LiteralLength];
                random.NextBytes(taken);
                literals.AddRange(taken);
                model.Output.AddRange(new byte[sequence.LiteralLength + sequence.MatchLength]);
                sequences.Add(sequence);
            }

            byte[] last = new byte[random.Next(20)];
            random.NextBytes(last);
            literals.AddRange(last);
            model.Output.AddRange(last);
            builder.Compressed(
                [.. FrameBuilder.RawLiterals(literals.ToArray()), .. FrameBuilder.PredefinedSequences([.. sequences])], last: b == blocks - 1);
        }

        return builder.Build();
    }

    private static readonly Lazy<List<(byte[] Frame, int ContentSize, byte[]? Dictionary)>> Corpus = new(() =>
    {
        var frames = new List<(byte[], int, byte[]?)>();
        foreach (string name in new[]
        {
            CorpusCase.Name("text", 600_000, 1), CorpusCase.Name("urls", 600_000, 3), CorpusCase.Name("json", 700_000, 1),
            CorpusCase.Name("mixed", 900_000, 1), CorpusCase.Name("walk64", 600_000, 3, "chk"), CorpusCase.Name("mixed", 600_000, 19),
            CorpusCase.Name("text", 60_000, 3, "block=4096"), CorpusCase.Name("urls", 60_000, 1, "block=2048"),
            CorpusCase.Name("json", 60_000, 3, "block=3000", "nofcs"), CorpusCase.Name("text", 40_000, 3, "dict=trained", "block=4096"),
            CorpusCase.Name("json", 40_000, 1, "dict=raw", "block=2048"), CorpusCase.Name("walk64", 40_000, 3, "dict=trained", "block=4096"),
            CorpusCase.Name("incompressible", 300_000, 3), CorpusCase.Name("zeros", 700_000, 3, "chk"), CorpusCase.Name("repeats", 700_000, 6),
        })
        {
            CorpusCase @case = CorpusCase.Parse(name);
            byte[] data = @case.Data;
            frames.Add((@case.Compress(data), data.Length, @case.GetDictionary()?.Bytes));
        }

        return frames;
    });

    /// <summary>The frames of <paramref name="input"/> decoded one after the other with the one-shot call.</summary>
    private static (ZstdError Error, int Written) Alone(ZstdDecompressor decompressor, ReadOnlySpan<byte> input, Span<byte> output)
    {
        int op = 0;
        while (!input.IsEmpty)
        {
            if (decompressor.Decompress(input, output.Slice(op), out int consumed, out int written) != OperationStatus.Done)
            {
                return (decompressor.LastError, op);
            }

            input = input.Slice(consumed);
            op += written;
        }

        return (ZstdError.None, op);
    }

    /// <summary>The compressed blocks of a valid frame, from its blocks' headers.</summary>
    private static int CompressedBlocks(byte[] frame)
    {
        Assert.Equal(ZstdError.None, Internal.FrameHeader.Parse(frame, out Internal.FrameHeader header));
        int at = header.HeaderSize;
        int compressed = 0;
        while (true)
        {
            int blockHeader = frame[at] | (frame[at + 1] << 8) | (frame[at + 2] << 16);
            int type = (blockHeader >> 1) & 3;
            compressed += type == 2 ? 1 : 0;
            at += 3 + (type == 1 ? 1 : blockHeader >> 3);
            if ((blockHeader & 1) != 0)
            {
                return compressed;
            }
        }
    }
}
