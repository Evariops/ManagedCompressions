using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using Xunit;
using static ManagedCompressions.Lz4.Tests.NativeLz4;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>
/// What a frame codec did before has no bearing on what it does next, as <see cref="IsolationTests"/>
/// checks for blocks. <see cref="Lz4FrameCompressor"/> and <see cref="Lz4FrameEncoder"/> keep their
/// compressor's tables, their input buffer and their digested dictionary from frame to frame, in arrays
/// allocated uninitialized; <see cref="Lz4FrameDecoder"/> keeps its window and its block buffer,
/// uninitialized too; <see cref="Lz4Stream"/> takes its codec from a pool every stream of the process
/// shares, and its buffers from the shared array pool. A frame written after any history is the frame
/// a new encoder writes, the same bytes, so the same size; a frame read after any history reads as a new
/// decoder reads it, and leaves the same bytes in its destination, past the content too.
/// </summary>
public sealed class FrameIsolationTests
{
    public static TheoryData<int> Levels() => [-5, 1, 2, 3, 9, 10, 12];

    /// <summary>Around the paths of the frame compressors: 1 KiB, 64 KiB and its block, 4 MiB blocks.</summary>
    private static readonly int[] Sizes = [0, 1, 100, 1000, 1023, 1024, 5000, 65_536, 65_547, 70_000, 300_000];

    private static readonly int Trials = TestBuild.Debug ? 120 : 400;

    /// <summary>
    /// A probe compressed by a new compressor, then by one that compressed before it: the probe itself,
    /// frames of every size, and a frame that holds the probe twice, which an entry left behind would
    /// find again; with blocks linked and independent, a dictionary or none; into room for any frame,
    /// then into one byte less than the probe's frame.
    /// </summary>
    [Theory]
    [MemberData(nameof(Levels))]
    public void A_frame_is_the_same_whatever_the_compressor_compressed_before(int level)
    {
        var random = new Random(31_000 + level);
        int probes = 0;
        foreach (Lz4FrameCompressionOptions options in OptionSets(random, level))
        {
            var reused = new Lz4FrameCompressor(options);
            foreach (int size in Sizes.Where(s => level < 10 || s <= 70_000))
            {
                byte[] probe = Content(random, size);
                byte[] expected = Compress(new Lz4FrameCompressor(options), probe);
                string name = $"level {level}, {Describe(options)}, {size} bytes";

                Compress(reused, probe);
                AssertSame(expected, Compress(reused, probe), name + ", after itself");

                foreach (int before in Sizes.Where(s => level < 10 || s <= 70_000))
                {
                    Compress(reused, Content(random, before));
                }

                AssertSame(expected, Compress(reused, probe), name + ", after frames of every size");

                byte[] around = [.. Content(random, 3000), .. probe, .. Content(random, 500), .. probe];
                Compress(reused, around);
                AssertSame(expected, Compress(reused, probe), name + ", after a frame that holds it twice");

                // One byte less than the frame: refused by both, and nothing of the refusal stays.
                byte[] small = new byte[expected.Length - 1];
                Assert.False(reused.TryCompress(probe, small, out _), name);
                AssertSame(expected, Compress(reused, probe), name + ", after a destination too small");
                probes++;
            }
        }

        Assert.True(probes > 20);
    }

    /// <summary>
    /// A frame streamed in pieces, with flushes between some, by an encoder that wrote other frames
    /// before, abandoned one half-way, and had one refused for a content of another size than the one
    /// set: after <see cref="Lz4FrameEncoder.Reset"/>, the frame a new encoder writes from the same pieces.
    /// </summary>
    [Theory]
    [MemberData(nameof(Levels))]
    public void A_streamed_frame_is_the_same_whatever_the_encoder_encoded_before(int level)
    {
        var random = new Random(32_000 + level);
        foreach (Lz4FrameCompressionOptions options in OptionSets(random, level))
        {
            var reused = new Lz4FrameEncoder(options);
            foreach (int size in Sizes.Where(s => level < 10 || s <= 70_000))
            {
                byte[] probe = Content(random, size);
                (FrameStep, int)[] steps = Lz4FrameDecoderTests.Steps(random, size);
                bool contentSize = random.Next(2) == 0;
                int room = random.Next(3) == 0 ? random.Next(1, 300) : 1 << 21;
                byte[] expected = Lz4FrameEncoderTests.Encode(new Lz4FrameEncoder(options), probe, steps, contentSize, room);
                string name = $"level {level}, {Describe(options)}, {size} bytes in {steps.Length} steps";

                // Whole frames of other content, the probe among it.
                foreach (int before in (int[])[70_000, 900, 5, 300_000])
                {
                    byte[] other = Content(random, before);
                    Lz4FrameEncoderTests.Encode(reused, other, Lz4FrameDecoderTests.Steps(random, before), random.Next(2) == 0, 1 << 21);
                }

                Lz4FrameEncoderTests.Encode(reused, [.. probe, .. probe], [(FrameStep.Update, probe.Length * 2)], false, 1 << 21);
                AssertSame(expected, Lz4FrameEncoderTests.Encode(reused, probe, steps, contentSize, room), name + ", after whole frames");

                // A frame abandoned half-way.
                byte[] half = Content(random, 200_000);
                byte[] scratch = new byte[300_000];
                reused.Compress(half.AsSpan(0, 100_000), scratch, out _, out _, isFinalBlock: false);
                reused.Reset();
                AssertSame(expected, Lz4FrameEncoderTests.Encode(reused, probe, steps, contentSize, room), name + ", after a frame abandoned");

                // A frame refused: its content is not the size set.
                reused.SetSourceLength(size + 7);
                Assert.Equal(OperationStatus.InvalidData, reused.Compress(probe, scratch, out _, out _, isFinalBlock: true));
                reused.Reset();
                AssertSame(expected, Lz4FrameEncoderTests.Encode(reused, probe, steps, contentSize, room), name + ", after a frame refused");
            }
        }
    }

    /// <summary>
    /// The state kept from frame to frame is numbered on: the fast table, from frame to frame of small
    /// independent blocks, until the numbering passes 16 bits; the high compression's prefix, until it
    /// passes 1 GiB. The numbering set by reflection where it starts over and around it, above every
    /// entry the tables hold, as a long life of frames would leave it: each frame is still a new
    /// compressor's and a new encoder's.
    /// </summary>
    [Theory]
    [MemberData(nameof(Levels))]
    public void A_frame_is_the_same_where_the_numbering_starts_over(int level)
    {
        var random = new Random(33_000 + level);
        bool fast = level < 2;
        uint[] numbers = fast
            ? [0xFFFF - 1100, 0xFFFF - 1001, 0xFFFF - 1, 0xFFFF]
            : [(1u << 30) - 70_000, (1u << 30) - 4_000, (1u << 30) - 1, 1u << 30, (1u << 30) + 1];
        foreach (bool independent in (bool[])[true, false])
        {
            var options = new Lz4FrameCompressionOptions { Level = level, IndependentBlocks = independent, BlockSize = Lz4BlockSize.Max64KB, ContentChecksum = true };
            byte[][] probes = [.. Sizes.Where(s => level < 10 || s <= 70_000).Select(s => Content(random, s))];
            byte[][] expected = [.. probes.Select(p => Compress(new Lz4FrameCompressor(options), p))];
            byte[][] streamed = [.. probes.Select(p => Lz4FrameEncoderTests.Encode(new Lz4FrameEncoder(options), p, [(FrameStep.Update, p.Length)], false, 1 << 21))];
            foreach (uint at in numbers)
            {
                var compressor = new Lz4FrameCompressor(options);
                var encoder = new Lz4FrameEncoder(options);
                foreach (byte[] probe in probes.Where(p => p.Length < 1024))
                {
                    Compress(compressor, probe);
                    Lz4FrameEncoderTests.Encode(encoder, probe, [(FrameStep.Update, probe.Length)], false, 1 << 21);
                }

                SetNumbering(compressor, at);
                SetNumbering(encoder, at);
                for (int i = 0; i < probes.Length; i++)
                {
                    string name = $"level {level}, independent {independent}, numbering at {at}, {probes[i].Length} bytes";
                    AssertSame(expected[i], Compress(compressor, probes[i]), name);
                    AssertSame(streamed[i], Lz4FrameEncoderTests.Encode(encoder, probes[i], [(FrameStep.Update, probes[i].Length)], false, 1 << 21), name + ", streamed");
                }
            }
        }
    }

    /// <summary>
    /// A frame written into a destination that held zeros, ones, or random bytes, as a rented buffer may,
    /// is the same bytes: straight into a destination of the bound, through the compressor's own buffer
    /// into one just large enough, and from the encoder into destinations of a few bytes.
    /// </summary>
    [Theory]
    [MemberData(nameof(Levels))]
    public void A_frame_is_the_same_whatever_its_destination_held(int level)
    {
        var random = new Random(34_000 + level);
        foreach (Lz4FrameCompressionOptions options in OptionSets(random, level))
        {
            foreach (int size in Sizes.Where(s => level < 10 || s <= 70_000))
            {
                byte[] source = Content(random, size);
                byte[]? first = null;
                // A single final call knows the content's size, as a size set before does.
                byte[] firstStreamed = Lz4FrameEncoderTests.Encode(new Lz4FrameEncoder(options), source, [(FrameStep.Update, size)], contentSize: true, 1 << 21);
                foreach (int fill in (int[])[0x00, 0xFF, -1])
                {
                    var compressor = new Lz4FrameCompressor(options);
                    byte[] bound = Dirty(random, (int)compressor.GetMaxCompressedLength(size), fill);
                    Assert.True(compressor.TryCompress(source, bound, out int written));
                    byte[] frame = bound[..written];
                    first ??= frame;
                    string name = $"level {level}, {Describe(options)}, {size} bytes, into a destination of {fill:X}";
                    AssertSame(first, frame, name);

                    byte[] exact = Dirty(random, written, fill);
                    Assert.True(compressor.TryCompress(source, exact, out int again) && again == written, name);
                    AssertSame(first, exact, name + ", just large enough");

                    var encoder = new Lz4FrameEncoder(options);
                    var streamed = new List<byte>();
                    byte[] piece = Dirty(random, random.Next(1, 40), fill);
                    OperationStatus status = encoder.Compress(source, piece, out int consumed, out int wrote, isFinalBlock: true);
                    Assert.Equal(size, consumed);
                    streamed.AddRange(piece.AsSpan(0, wrote));
                    while (status == OperationStatus.DestinationTooSmall)
                    {
                        piece = Dirty(random, random.Next(1, 40), fill);
                        status = encoder.Compress(default, piece, out _, out wrote, isFinalBlock: true);
                        streamed.AddRange(piece.AsSpan(0, wrote));
                    }

                    Assert.Equal(OperationStatus.Done, status);
                    AssertSame(firstStreamed, [.. streamed], name + ", streamed into a few bytes at a time");
                }
            }
        }
    }

    /// <summary>
    /// The codecs allocate their buffers uninitialized (the input buffer the history lives in, the
    /// digested dictionary, the compressor's output buffer, the encoder's waiting output): new ones made
    /// on memory dirtied with one byte, then with another, write the frames ones made on clean memory write.
    /// </summary>
    [Theory]
    [MemberData(nameof(Levels))]
    public void A_frame_is_the_same_whatever_the_memory_its_codec_got(int level)
    {
        var random = new Random(35_000 + level);
        foreach (Lz4FrameCompressionOptions options in OptionSets(random, level))
        {
            byte[] source = Content(random, level >= 10 ? 70_000 : 300_000);
            (FrameStep, int)[] steps = Lz4FrameDecoderTests.Steps(random, source.Length);
            byte[] expected = Compress(new Lz4FrameCompressor(options), source);
            byte[] expectedStreamed = Lz4FrameEncoderTests.Encode(new Lz4FrameEncoder(options), source, steps, false, 1000);
            foreach (byte fill in (byte[])[0x11, 0xEE])
            {
                DirtyHeap(fill);
                var compressor = new Lz4FrameCompressor(options);
                byte[] small = new byte[expected.Length];
                Assert.True(compressor.TryCompress(source, small, out int written));
                AssertSame(expected, small[..written], $"level {level}, {Describe(options)}, memory of {fill:X2}");
                DirtyHeap(fill);
                AssertSame(expectedStreamed, Lz4FrameEncoderTests.Encode(new Lz4FrameEncoder(options), source, steps, false, 1000), $"level {level}, {Describe(options)}, memory of {fill:X2}, streamed");
            }
        }
    }

    /// <summary>
    /// <see cref="Lz4Stream"/>, whose encoder comes from the pool and whose buffers come from the shared
    /// array pool: a stream after other streams compressed other content, the probe among it, with the
    /// array pool filled with one byte then with another, writes the frame of a stream over a new encoder.
    /// </summary>
    [Theory]
    [InlineData(CompressionLevel.Fastest)]
    [InlineData(CompressionLevel.SmallestSize)]
    public void Lz4Stream_compresses_alike_whatever_the_pools_held(CompressionLevel level)
    {
        var random = new Random(36_000 + (int)level);
        var options = new Lz4FrameCompressionOptions { Level = level == CompressionLevel.SmallestSize ? 12 : 0 };
        foreach (int size in (int[])[0, 700, 70_000, 1_500_000])
        {
            byte[] probe = Content(random, size);
            int writes = random.Next();
            byte[] expected = Write(s => new Lz4Stream(s, new Lz4FrameEncoder(options), leaveOpen: true), probe, writes);
            foreach (byte fill in (byte[])[0x11, 0xEE])
            {
                Write(s => new Lz4Stream(s, level, leaveOpen: true), [.. Content(random, 3000), .. probe], random.Next());
                Write(s => new Lz4Stream(s, level, leaveOpen: true), Content(random, 200_000), random.Next());
                Poison(fill);
                byte[] actual = Write(s => new Lz4Stream(s, level, leaveOpen: true), probe, writes);
                AssertSame(expected, actual, $"{level}, {size} bytes, pool filled with {fill:X2}");
            }
        }
    }

    /// <summary>
    /// Frames lz4 writes, valid or broken, read in pieces into destinations of random sizes: by a new
    /// decoder made on memory dirtied with one byte, by one made on memory dirtied with another, and by a
    /// decoder that read another frame, abandoned one half-way and refused one before: the same verdict,
    /// error, input taken and content. Then each whole into one destination: the same bytes in all of it,
    /// past the content too. With a dictionary and without, legacy frames read too.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_frame_decodes_alike_whatever_the_decoder_decoded_before(bool withDictionary)
    {
        var random = new Random(withDictionary ? 37_001 : 37_000);
        byte[]? dictionary = withDictionary ? Lz4FrameEncoderTests.Record(random, 70_000) : null;
        var options = new Lz4FrameDecompressionOptions { Dictionary = dictionary, LegacyFrames = true };
        List<byte[]> frames = Frames(random, dictionary);
        byte[] earlier = CompressStream(Content(random, 400_000), Lz4FrameDecoderTests.Prefs(7, false, true, true, false, 1), [(FrameStep.Update, 400_000)], dictionary);
        var reused = new Lz4FrameDecoder(options);
        int differ = 0;
        string? first = null;
        for (int i = 0; i < Trials; i++)
        {
            byte[] frame = random.Next(3) == 0 ? frames[random.Next(frames.Count)] : Mutate(random, frames[random.Next(frames.Count)]);
            int seed = random.Next();
            int capacity = random.Next(4) == 0 ? random.Next(1, 70_000) : 1_200_000;
            var outcomes = new (string Verdict, byte[] Content)[3];
            var wholes = new byte[3][];
            for (int run = 0; run < 3; run++)
            {
                Lz4FrameDecoder decoder;
                if (run < 2)
                {
                    DirtyHeap(run == 0 ? (byte)0x11 : (byte)0xEE);
                    decoder = new Lz4FrameDecoder(options);
                }
                else
                {
                    decoder = reused;
                    Before(decoder, earlier, frames[random.Next(frames.Count)], random);
                }

                outcomes[run] = Read(decoder, frame, seed);
                decoder.Reset();
                if (run == 2)
                {
                    Before(decoder, earlier, frames[random.Next(frames.Count)], random);
                }

                wholes[run] = Filled(capacity);
                OperationStatus status = decoder.Decompress(frame, wholes[run], out int consumed, out int written);
                wholes[run] = [.. wholes[run], (byte)status, (byte)decoder.LastError, .. BitConverter.GetBytes(consumed), .. BitConverter.GetBytes(written)];
                decoder.Reset();
            }

            for (int run = 1; run < 3; run++)
            {
                if (outcomes[run].Verdict != outcomes[0].Verdict || !outcomes[run].Content.AsSpan().SequenceEqual(outcomes[0].Content) || !wholes[run].AsSpan().SequenceEqual(wholes[0]))
                {
                    differ++;
                    first ??= $"frame {i}, {(run == 1 ? "another dirtied memory" : "a reused decoder")}: {outcomes[run].Verdict}, {outcomes[run].Content.Length} bytes; a new decoder: {outcomes[0].Verdict}, {outcomes[0].Content.Length} bytes; whole destinations {(wholes[run].AsSpan().SequenceEqual(wholes[0]) ? "alike" : "differ")}";
                }
            }
        }

        Assert.True(differ == 0, $"of {Trials} frames, {differ} read otherwise; first: {first}");
    }

    /// <summary>
    /// Frames, valid or broken, read in pieces of random sizes through an <see cref="Lz4Stream"/> over the
    /// pool's decoder, after another stream decoded other content and one was dropped half-way, with the
    /// array pool filled with one byte then another: what a stream over a new decoder reads, and the
    /// same failure.
    /// </summary>
    [Fact]
    public void Lz4Stream_decompresses_alike_whatever_the_pools_held()
    {
        var random = new Random(38_000);
        List<byte[]> frames = Frames(random, null);
        byte[] earlier = CompressFrame(Content(random, 400_000), Lz4FrameDecoderTests.Prefs(6, false, true, false, false, 1));
        int differ = 0;
        string? first = null;
        int trials = Trials / 2;
        for (int i = 0; i < trials; i++)
        {
            byte[] frame = random.Next(3) == 0 ? frames[random.Next(frames.Count)] : Mutate(random, frames[random.Next(frames.Count)]);
            int seed = random.Next();
            (string Verdict, byte[] Content) expected = ReadStream(new Lz4FrameDecoder(), frame, seed);
            foreach (byte fill in (byte[])[0x11, 0xEE])
            {
                ReadStream(null, earlier, seed);
                using (var dropped = new Lz4Stream(new MemoryStream(earlier), CompressionMode.Decompress))
                {
                    dropped.ReadExactly(new byte[random.Next(1, 300_000)]);
                }

                Poison(fill);
                (string Verdict, byte[] Content) actual = ReadStream(null, frame, seed);
                if (actual.Verdict != expected.Verdict || !actual.Content.AsSpan().SequenceEqual(expected.Content))
                {
                    differ++;
                    first ??= $"frame {i}, pool filled with {fill:X2}: {actual.Verdict}, {actual.Content.Length} bytes; a new decoder: {expected.Verdict}, {expected.Content.Length} bytes";
                }
            }
        }

        Assert.True(differ == 0, $"of {trials} frames, {differ} read otherwise; first: {first}");
    }

    /// <summary>
    /// The content checksum on another thread (<see cref="Lz4FrameDecompressionOptions.MaxDegreeOfParallelism"/>,
    /// <see cref="Lz4FrameCompressionOptions.MaxDegreeOfParallelism"/>), after calls that failed: a frame
    /// refused for its checksum, one abandoned half-way, a destination too small for the compressor. The
    /// next frame reads and is written as by new codecs, whatever the pool holds.
    /// </summary>
    [Fact]
    public void The_parallel_checksum_leaves_nothing_behind_a_failed_call()
    {
        var random = new Random(39_000);
        byte[] data = Content(random, 9_000_000);
        var compression = new Lz4FrameCompressionOptions { Level = 1, BlockSize = Lz4BlockSize.Max4MB, ContentChecksum = true, MaxDegreeOfParallelism = 2 };
        var decompression = new Lz4FrameDecompressionOptions { MaxDegreeOfParallelism = 2 };
        byte[] expected = Compress(new Lz4FrameCompressor(compression), data);
        var compressor = new Lz4FrameCompressor(compression);
        var decoder = new Lz4FrameDecoder(decompression);
        byte[] output = new byte[data.Length];
        foreach (byte fill in (byte[])[0x11, 0xEE])
        {
            Assert.False(compressor.TryCompress(Lz4BlockTests.Shaped(random, 8_000_000, 0), new byte[1_000_000], out _));
            Poison(fill);
            AssertSame(expected, Compress(compressor, data), $"compressed after a failed call, pool of {fill:X2}");

            byte[] bad = (byte[])expected.Clone();
            bad[^1] ^= 0x40;
            Assert.Equal(OperationStatus.InvalidData, decoder.Decompress(bad, output, out _, out _));
            decoder.Reset();
            Assert.Equal(OperationStatus.DestinationTooSmall, decoder.Decompress(expected, output.AsSpan(0, 5_000_000), out _, out _));
            decoder.Reset();
            Poison(fill);
            output.AsSpan().Fill(fill);
            Assert.Equal(OperationStatus.Done, decoder.Decompress(expected, output, out int consumed, out int written));
            Assert.Equal(expected.Length, consumed);
            Assert.Equal(data.Length, written);
            Assert.True(data.AsSpan().SequenceEqual(output), $"decoded after failed calls, pool of {fill:X2}");
            decoder.Reset();
        }
    }

    /// <summary>
    /// The content checksum hashed on another thread is that of the frame's content, call after call,
    /// into a destination of the bound (in one pass) and into one of the frame's length (a piece at a
    /// time): the helper starts once the frame's header has reset the hash, never before, which would
    /// lose what it hashed first, the more surely the warmer the pool's threads. The reference hashes
    /// on the calling thread.
    /// </summary>
    [Fact]
    public void The_parallel_checksum_is_the_contents_call_after_call()
    {
        var random = new Random(39_100);
        byte[] data = Content(random, 9_000_000);
        var serial = new Lz4FrameCompressionOptions { Level = 1, BlockSize = Lz4BlockSize.Max4MB, ContentChecksum = true, MaxDegreeOfParallelism = 1 };
        byte[] expected = Compress(new Lz4FrameCompressor(serial), data);
        var compressor = new Lz4FrameCompressor(new Lz4FrameCompressionOptions { Level = 1, BlockSize = Lz4BlockSize.Max4MB, ContentChecksum = true, MaxDegreeOfParallelism = 2 });
        for (int call = 0; call < 8; call++)
        {
            byte[] destination = new byte[call % 2 == 0 ? compressor.GetMaxCompressedLength(data.Length) : expected.Length];
            Assert.True(compressor.TryCompress(data, destination, out int written));
            AssertSame(expected, destination.AsSpan(0, written).ToArray(), $"call {call}, {(call % 2 == 0 ? "in one pass" : "in pieces")}");
        }
    }

    /// <summary>
    /// A destination too small for the frame's header, with the content checksum on another thread: the
    /// helper never starts, the call returns false, and the next frame is written whole.
    /// </summary>
    [Fact]
    public void A_header_that_does_not_fit_starts_no_parallel_checksum()
    {
        var random = new Random(39_200);
        byte[] data = Content(random, 5_000_000);
        var serial = new Lz4FrameCompressionOptions { Level = 1, BlockSize = Lz4BlockSize.Max4MB, ContentChecksum = true, MaxDegreeOfParallelism = 1 };
        var options = new Lz4FrameCompressionOptions { Level = 1, BlockSize = Lz4BlockSize.Max4MB, ContentChecksum = true, MaxDegreeOfParallelism = 2 };
        byte[] expected = Compress(new Lz4FrameCompressor(serial), data);
        foreach (int room in (int[])[0, 3, 6])
        {
            var compressor = new Lz4FrameCompressor(options);
            Assert.False(compressor.TryCompress(data, new byte[room], out int written));
            Assert.Equal(0, written);
            AssertSame(expected, Compress(compressor, data), $"after a room of {room}");
        }
    }

    /// <summary>
    /// A frame that does not fit, with the content checksum on another thread: the call returns false
    /// without the whole content hashed for a checksum it will not write, what the helper hashed while
    /// the blocks that fit compressed only, and the next frame is written whole, the same as on one
    /// thread. Blocks of 64 KiB of noise, which lz4 stores: a room of 200,000 bytes fails at the fourth
    /// block, within microseconds, where compressible content would compress megabytes first, while
    /// the helper hashes on at a speed that depends on the machine. One call stopped in time shows it: a
    /// helper that does not stop hashes the whole content whenever a thread takes it up, while a calling
    /// thread that loses its core before it stops the helper leaves it the time to, now and then.
    /// </summary>
    [Fact]
    public void A_frame_that_does_not_fit_stops_the_parallel_checksum()
    {
        var random = new Random(39_300);
        byte[] data = new byte[64 << 20];
        random.NextBytes(data);
        var serial = new Lz4FrameCompressionOptions { Level = 1, BlockSize = Lz4BlockSize.Max64KB, ContentChecksum = true, MaxDegreeOfParallelism = 1 };
        var options = new Lz4FrameCompressionOptions { Level = 1, BlockSize = Lz4BlockSize.Max64KB, ContentChecksum = true, MaxDegreeOfParallelism = 4 };
        byte[] expected = Compress(new Lz4FrameCompressor(serial), data);
        var compressor = new Lz4FrameCompressor(options);
        foreach (int room in (int[])[100, 200_000])
        {
            // The calls whose content no thread took up in time tell nothing.
            int late = 0;
            bool stopped = false;
            for (int call = 0; call < 5_000 && !stopped && late < 20; call++)
            {
                Assert.False(compressor.TryCompress(data, new byte[room], out _));
                object writer = typeof(Lz4FrameCompressor).GetField("_writer", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(compressor)!;
                object hash = writer.GetType().GetProperty("ContentHash", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(writer)!;
                ulong hashed = (ulong)hash.GetType().GetProperty("Length")!.GetValue(hash)!;
                stopped = hashed is > 0 and <= 32 << 20;
                late += hashed > 32 << 20 ? 1 : 0;
            }

            Assert.True(stopped || late < 20, $"more than half of {data.Length} bytes hashed in each of {late} calls for a frame that did not fit in {room}");
            AssertSame(expected, Compress(compressor, data), $"after a room of {room}");
        }
    }

    /// <summary>A few sets of options of the level: block sizes, linked and independent, checksums, a dictionary.</summary>
    private static IEnumerable<Lz4FrameCompressionOptions> OptionSets(Random random, int level)
    {
        byte[] dictionary = Lz4FrameEncoderTests.Record(random, 80_000);
        yield return new Lz4FrameCompressionOptions { Level = level, BlockSize = Lz4BlockSize.Max64KB, IndependentBlocks = true };
        yield return new Lz4FrameCompressionOptions { Level = level, BlockSize = Lz4BlockSize.Max256KB, ContentChecksum = true, BlockChecksum = true, WriteContentSize = true };
        yield return new Lz4FrameCompressionOptions { Level = level, BlockSize = Lz4BlockSize.Max64KB, IndependentBlocks = random.Next(2) == 0, Dictionary = dictionary, DictionaryId = 9, AutoFlush = true };
        yield return new Lz4FrameCompressionOptions { Level = level, BlockSize = Lz4BlockSize.Max4MB, IndependentBlocks = random.Next(2) == 0, ContentChecksum = true, FavorDecompressionSpeed = level >= 10 };
    }

    private static string Describe(Lz4FrameCompressionOptions o) =>
        $"blocks {o.BlockSize}{(o.IndependentBlocks ? " independent" : " linked")}{(o.Dictionary.IsEmpty ? "" : " with a dictionary")}{(o.AutoFlush ? ", autoFlush" : "")}";

    /// <summary>Content of the shapes the block tests use, or records that start alike.</summary>
    private static byte[] Content(Random random, int size) => random.Next(3) == 0
        ? Lz4FrameEncoderTests.Record(random, size)
        : Lz4BlockTests.Shaped(random, size, random.Next(Lz4BlockTests.Shapes));

    /// <summary>lz4's frames of every kind: one-shot and streamed, linked and independent, checksums or not, legacy ones.</summary>
    private static List<byte[]> Frames(Random random, byte[]? dictionary)
    {
        var frames = new List<byte[]>();
        foreach (int size in (int[])[0, 1, 900, 70_000, 300_000, 1_100_000])
        {
            for (int k = 0; k < 3; k++)
            {
                byte[] data = Content(random, size);
                Preferences prefs = Lz4FrameDecoderTests.Prefs(4 + random.Next(4), random.Next(2) == 0, random.Next(2) == 0, random.Next(2) == 0, random.Next(2) == 0, random.Next(-2, 13), dictId: (uint)random.Next(3));
                frames.Add(k == 0 && dictionary is null ? CompressFrame(data, prefs) : CompressStream(data, prefs, Lz4FrameDecoderTests.Steps(random, size), dictionary));
            }
        }

        frames.Add(Legacy(Content(random, 200_000)));
        return frames;
    }

    /// <summary>
    /// A legacy frame after a frame with block and content checksums, in the same decoder: read without
    /// either, which a legacy frame does not have, rather than its content hashed for a checksum no one
    /// checks.
    /// </summary>
    [Fact]
    public void A_legacy_frame_after_a_checksummed_frame_hashes_nothing()
    {
        var random = new Random(41);
        byte[] first = Content(random, 300_000);
        byte[] second = Content(random, 300_000);
        var compressor = new Lz4FrameCompressor(new Lz4FrameCompressionOptions { ContentChecksum = true, BlockChecksum = true });
        byte[] frame = new byte[Lz4Frame.GetMaxCompressedLength(first.Length, new Lz4FrameCompressionOptions { ContentChecksum = true, BlockChecksum = true })];
        int length = compressor.Compress(first, frame);
        byte[] file = [.. frame.AsSpan(0, length), .. Legacy(second)];

        var decoder = new Lz4FrameDecoder(new Lz4FrameDecompressionOptions { LegacyFrames = true });
        byte[] output = new byte[first.Length + second.Length];
        Assert.Equal(OperationStatus.Done, decoder.Decompress(file.AsSpan(0, length), output, out _, out int written));
        Assert.Equal(first.Length, written);
        Assert.Equal(OperationStatus.NeedMoreData, decoder.Decompress(file.AsSpan(length), output.AsSpan(written), out int consumed, out int legacyWritten));
        Assert.Equal(file.Length - length, consumed);
        Assert.True(second.AsSpan().SequenceEqual(output.AsSpan(written, legacyWritten)), "the legacy frame's content");
        Assert.False(Flag("_contentChecksum"), "the legacy frame's content hashed");
        Assert.False(Flag("_blockChecksum"), "the legacy frame read with block checksums");

        bool Flag(string name) => (bool)typeof(Lz4FrameDecoder).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(decoder)!;
    }

    /// <summary>A legacy frame: its magic number, then blocks of 8 MiB at most, each its compressed size first.</summary>
    private static byte[] Legacy(byte[] content)
    {
        byte[] block = new byte[Lz4Block.MaxCompressedLength(content.Length)];
        int written = Lz4Block.Compress(content, block);
        return [0x02, 0x21, 0x4C, 0x18, .. BitConverter.GetBytes(written), .. block.AsSpan(0, written)];
    }

    /// <summary>The frame as it is, or with bits flipped, mostly in its headers, its end cut, or a range repeated.</summary>
    private static byte[] Mutate(Random random, byte[] frame)
    {
        byte[] mutated = (byte[])frame.Clone();
        switch (random.Next(4))
        {
            case 0:
                Array.Resize(ref mutated, random.Next(mutated.Length + 1));
                break;
            case 1 when mutated.Length > 8:
                int at = random.Next(mutated.Length - 4);
                int length = random.Next(1, Math.Min(64, mutated.Length - at));
                mutated = [.. mutated.AsSpan(0, at + length), .. mutated.AsSpan(at)];
                break;
            default:
                for (int m = random.Next(1, 4); m > 0 && mutated.Length > 0; m--)
                {
                    int bit = random.Next(3) == 0 ? random.Next(Math.Min(mutated.Length, 24)) : random.Next(mutated.Length);
                    mutated[bit] ^= (byte)(1 << random.Next(8));
                }

                break;
        }

        return mutated;
    }

    /// <summary>
    /// What a decoder kept from caller to caller may have done before: a frame read, one abandoned
    /// half-way, one refused, each followed by <see cref="Lz4FrameDecoder.Reset"/>; then a frame read in
    /// pieces into a destination smaller than its content, whose end readies the decoder for the next
    /// frame without a reset.
    /// </summary>
    private static void Before(Lz4FrameDecoder decoder, byte[] earlier, byte[] another, Random random)
    {
        byte[] scratch = new byte[1_300_000];
        decoder.Reset();
        decoder.Decompress(earlier, scratch, out _, out _);
        decoder.Reset();
        decoder.Decompress(earlier.AsSpan(0, random.Next(earlier.Length)), scratch.AsSpan(0, random.Next(1, 100_000)), out _, out _);
        decoder.Reset();
        byte[] broken = Mutate(random, another);
        decoder.Decompress(broken, scratch, out _, out _);
        decoder.Reset();

        int position = 0;
        OperationStatus status;
        do
        {
            status = decoder.Decompress(earlier.AsSpan(position, Math.Min(earlier.Length - position, random.Next(1, 200_000))), scratch.AsSpan(0, random.Next(1, 100_000)), out int consumed, out _);
            position += consumed;
            Assert.NotEqual(OperationStatus.InvalidData, status);
        }
        while (status != OperationStatus.Done);
    }

    /// <summary>
    /// The frame through <paramref name="decoder"/>, in pieces and into destinations of the sizes
    /// <paramref name="seed"/> draws, until it ends, is refused, or runs out: how it ended, and what it read.
    /// </summary>
    private static (string Verdict, byte[] Content) Read(Lz4FrameDecoder decoder, byte[] frame, int seed)
    {
        var random = new Random(seed);
        var content = new List<byte>();
        int position = 0;
        while (content.Count < 4 << 20)
        {
            int take = Math.Min(frame.Length - position, random.Next(4) == 0 ? random.Next(1, 16) : random.Next(16, 300_000));
            byte[] room = Filled(random.Next(4) == 0 ? random.Next(1, 16) : random.Next(16, 300_000));
            OperationStatus status = decoder.Decompress(frame.AsSpan(position, take), room, out int consumed, out int written);
            position += consumed;
            content.AddRange(room.AsSpan(0, written));
            if (status is OperationStatus.Done or OperationStatus.InvalidData || (status == OperationStatus.NeedMoreData && position == frame.Length))
            {
                return ($"{status} {decoder.LastError} at {position}", [.. content]);
            }
        }

        return ("capped", [.. content]);
    }

    /// <summary>The frame through an <see cref="Lz4Stream"/> over <paramref name="decoder"/> or the pool's, read in pieces of the sizes <paramref name="seed"/> draws.</summary>
    private static (string Verdict, byte[] Content) ReadStream(Lz4FrameDecoder? decoder, byte[] frame, int seed)
    {
        var random = new Random(seed);
        var content = new ArrayBufferWriter<byte>();
        using var input = new MemoryStream(frame);
        using Lz4Stream lz4 = decoder is null ? new Lz4Stream(input, CompressionMode.Decompress) : new Lz4Stream(input, decoder);
        try
        {
            while (content.WrittenCount < 4 << 20)
            {
                int room = random.Next(4) == 0 ? random.Next(1, 16) : random.Next(16, 70_000);
                int read = lz4.Read(content.GetSpan(room)[..room]);
                if (read == 0)
                {
                    return ("end", content.WrittenSpan.ToArray());
                }

                content.Advance(read);
            }

            return ("capped", content.WrittenSpan.ToArray());
        }
        catch (InvalidDataException e)
        {
            return (e.Message, content.WrittenSpan.ToArray());
        }
    }

    /// <summary>The content through a stream <paramref name="open"/> makes, in writes of the sizes <paramref name="seed"/> draws.</summary>
    private static byte[] Write(Func<Stream, Lz4Stream> open, byte[] content, int seed)
    {
        var random = new Random(seed);
        using var output = new MemoryStream();
        using (Lz4Stream lz4 = open(output))
        {
            for (int at = 0; at < content.Length;)
            {
                int take = Math.Min(content.Length - at, random.Next(3) == 0 ? random.Next(1, 100) : random.Next(100, 300_000));
                lz4.Write(content, at, take);
                at += take;
            }
        }

        return output.ToArray();
    }

    private static byte[] Compress(Lz4FrameCompressor compressor, byte[] source)
    {
        byte[] destination = new byte[compressor.GetMaxCompressedLength(source.Length)];
        int written = compressor.Compress(source, destination);
        return destination.AsSpan(0, written).ToArray();
    }

    private static void AssertSame(byte[] expected, byte[] actual, string name) =>
        Assert.True(expected.AsSpan().SequenceEqual(actual), $"{name}: {actual.Length} bytes, a new codec's {expected.Length}");

    /// <summary>The fourth argument of <see cref="Dirty"/>: zeros, ones, or random bytes for a negative fill.</summary>
    private static byte[] Dirty(Random random, int length, int fill)
    {
        byte[] array = new byte[length];
        if (fill < 0)
        {
            random.NextBytes(array);
        }
        else
        {
            array.AsSpan().Fill((byte)fill);
        }

        return array;
    }

    /// <summary>A destination filled with the same byte for every decoder compared, so that what each writes past the content shows.</summary>
    private static byte[] Filled(int length)
    {
        byte[] destination = new byte[length];
        destination.AsSpan().Fill(0xC3);
        return destination;
    }

    /// <summary>
    /// Arrays filled with <paramref name="fill"/>, pinned and not, small and large, then let go and
    /// collected: the next allocations that skip clearing may land on that memory.
    /// </summary>
    private static void DirtyHeap(byte fill)
    {
        var arrays = new List<byte[]>();
        for (int size = 4096; size <= 8 << 20; size <<= 1)
        {
            for (int i = 0; i < 2; i++)
            {
                byte[] pinned = GC.AllocateUninitializedArray<byte>(size, pinned: true);
                byte[] loose = GC.AllocateUninitializedArray<byte>(size);
                pinned.AsSpan().Fill(fill);
                loose.AsSpan().Fill(fill);
                arrays.Add(pinned);
                arrays.Add(loose);
            }
        }

        arrays.Clear();
        GC.Collect();
        GC.WaitForPendingFinalizers();
    }

    /// <summary>Two arrays of each bucket of the shared pool up to 1 MiB, past Lz4Stream's buffers, filled with <paramref name="fill"/>.</summary>
    private static void Poison(byte fill)
    {
        for (int size = 16; size <= 1 << 20; size <<= 1)
        {
            byte[] one = ArrayPool<byte>.Shared.Rent(size);
            byte[] two = ArrayPool<byte>.Shared.Rent(size);
            one.AsSpan().Fill(fill);
            two.AsSpan().Fill(fill);
            ArrayPool<byte>.Shared.Return(one);
            ArrayPool<byte>.Shared.Return(two);
        }
    }

    /// <summary>
    /// The numbering of the state a frame codec keeps: the fast stream's next index, once it holds a
    /// tagged table; the high compressor's prefix number (lz4hc's dictLimit), once <c>ResetFast</c> has
    /// moved it past the prefix.
    /// </summary>
    private static void SetNumbering(object codec, uint value)
    {
        const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
        object writer = codec.GetType().GetField("_writer", Private)!.GetValue(codec)
            ?? throw new InvalidOperationException("the writer is gone: update the test");
        object? fast = writer.GetType().GetField("_fast", Private)!.GetValue(writer);
        object? high = writer.GetType().GetField("_high", Private)!.GetValue(writer);
        if (high is not null)
        {
            (high.GetType().GetMethod("ResetFast") ?? throw new InvalidOperationException("ResetFast is gone: update the test")).Invoke(high, null);
            Set(high, "_prefixIndex");
        }

        if (fast is not null)
        {
            Set(fast, "_currentOffset");
        }

        void Set(object encoder, string field)
        {
            FieldInfo numbering = encoder.GetType().GetField(field, Private) ?? throw new InvalidOperationException($"{field} is gone: update the test");
            uint current = (uint)numbering.GetValue(encoder)!;
            Assert.True(value >= current, $"the numbering only moves up: {current} to {value}");
            numbering.SetValue(encoder, value);
        }
    }
}
