using System;
using System.Buffers;
using System.Collections.Generic;
using Xunit;
using static ManagedCompressions.Lz4.Tests.NativeLz4;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>
/// The frame decoder against lz4 1.12.0's lz4frame: every frame lz4 writes, cut anywhere and decoded
/// into destinations of any size, reads back; a corrupt frame gets lz4's verdict, and its error.
/// </summary>
public sealed class Lz4FrameDecoderTests
{
    internal static Preferences Prefs(int blockSizeId, bool independent, bool contentChecksum, bool blockChecksum, bool contentSize, int level, uint dictId = 0) => new()
    {
        FrameInfo = new FrameInfo
        {
            BlockSizeId = blockSizeId,
            BlockMode = independent ? 1 : 0,
            ContentChecksumFlag = contentChecksum ? 1 : 0,
            BlockChecksumFlag = blockChecksum ? 1 : 0,
            ContentSize = contentSize ? 1UL : 0,
            DictId = dictId,
        },
        CompressionLevel = level,
    };

    /// <summary>
    /// The decoder on <paramref name="stream"/>: <paramref name="chunk"/> bytes of it at a time, into
    /// destinations of <paramref name="room"/> bytes, until the first frame ends, it refuses, or the
    /// input runs out.
    /// </summary>
    internal static (OperationStatus Status, Lz4Error Error, byte[] Content, int Consumed) Decode(Lz4FrameDecoder decoder, ReadOnlySpan<byte> stream, int chunk = int.MaxValue, int room = 1 << 23)
    {
        var content = new List<byte>();
        byte[] output = new byte[room];
        int position = 0;
        while (true)
        {
            int take = Math.Min(chunk, stream.Length - position);
            OperationStatus status = decoder.Decompress(stream.Slice(position, take), output, out int consumed, out int written);
            Assert.InRange(consumed, 0, take);
            Assert.InRange(written, 0, output.Length);
            position += consumed;
            content.AddRange(output.AsSpan(0, written));
            switch (status)
            {
                case OperationStatus.Done:
                case OperationStatus.InvalidData:
                    return (status, decoder.LastError, [.. content], position);
                case OperationStatus.NeedMoreData:
                    Assert.Equal(take, consumed);
                    if (position == stream.Length)
                    {
                        return (status, decoder.LastError, [.. content], position);
                    }

                    break;
                case OperationStatus.DestinationTooSmall:
                    Assert.Equal(output.Length, written);
                    break;
            }
        }
    }

    public static TheoryData<int> Seeds => new() { 0, 1, 2, 3, 4, 5, 6, 7 };

    [Theory]
    [MemberData(nameof(Seeds))]
    public void EveryFrameLz4WritesReadsBack(int seed)
    {
        // Pairs of parameters covered, not their product: each turn rotates through each list.
        int[] levels = [-3, 0, 1, 2, 3, 9, 10, 12];
        int[] lengths = [0, 1, 15, 4096, 70_000, 300_000, 1_100_000];
        Random random = new(1000 + seed);
        for (int turn = 0; turn < 14; turn++)
        {
            int blockSizeId = 4 + ((turn + seed) % 4);
            bool independent = ((turn + seed) & 1) != 0;
            bool contentChecksum = (turn % 3) != 0;
            bool blockChecksum = ((turn + (seed / 2)) % 3) == 0;
            bool contentSize = (turn & 2) != 0;
            int level = levels[(turn + (3 * seed)) % levels.Length];
            int length = lengths[(turn + seed) % lengths.Length];
            byte[] data = Lz4BlockTests.Shaped(random, length, random.Next(Lz4BlockTests.Shapes));
            Preferences prefs = Prefs(blockSizeId, independent, contentChecksum, blockChecksum, contentSize, level);

            // One-shot frames, and streamed ones: small updates and flushes make small and linked blocks.
            byte[] frame = (turn & 1) == 0
                ? CompressFrame(data, prefs)
                : CompressStream(data, prefs, Steps(random, length));
            string what = $"seed {seed}, turn {turn}: block {blockSizeId}, independent {independent}, level {level}, {length} bytes";

            var decoder = new Lz4FrameDecoder();
            var (status, error, content, consumed) = Decode(decoder, frame);
            Assert.True(status == OperationStatus.Done, $"{what}: {status} {error}");
            Assert.Equal(frame.Length, consumed);
            Assert.True(data.AsSpan().SequenceEqual(content), what);

            // Cut anywhere, into any room: the same content, by the same decoder reset.
            int chunk = random.Next(3) switch { 0 => 1, 1 => random.Next(2, 64), _ => random.Next(64, 100_000) };
            int room = random.Next(3) switch { 0 => 1, 1 => random.Next(2, 70_000), _ => random.Next(70_000, 5_000_000) };
            decoder.Reset();
            (status, error, content, consumed) = Decode(decoder, frame, chunk, room);
            Assert.True(status == OperationStatus.Done, $"{what}, chunk {chunk}, room {room}: {status} {error}");
            Assert.True(data.AsSpan().SequenceEqual(content), $"{what}, chunk {chunk}, room {room}");
        }
    }

    /// <summary>Updates of random sizes, now and then a flush, covering <paramref name="length"/> bytes.</summary>
    internal static (FrameStep, int)[] Steps(Random random, int length)
    {
        var steps = new List<(FrameStep, int)>();
        int done = 0;
        while (done < length)
        {
            int take = Math.Min(length - done, random.Next(4) switch { 0 => random.Next(1, 100), 1 => random.Next(100, 70_000), _ => random.Next(70_000, 600_000) });
            steps.Add((FrameStep.Update, take));
            done += take;
            if (random.Next(4) == 0)
            {
                steps.Add((FrameStep.Flush, 0));
            }
        }

        return [.. steps];
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 9)]
    [InlineData(true, 12)]
    public void AFrameWithADictionaryReadsBackWithIt(bool independent, int level)
    {
        Random random = new(2000 + level);
        byte[] dictionary = Lz4BlockTests.Shaped(random, 100_000, 2);
        var decoder = new Lz4FrameDecoder(new Lz4FrameDecompressionOptions { Dictionary = dictionary });
        for (int round = 0; round < 9; round++)
        {
            // Small frames, the dictionary read where it is, and large ones; one decoder for all.
            int length = round % 3 == 0 ? random.Next(0, 4000) : random.Next(0, 300_000);
            byte[] data = new byte[length];
            for (int i = 0; i < length; i++)
            {
                // Content that repeats the dictionary here and there.
                data[i] = random.Next(8) == 0 ? (byte)random.Next(256) : dictionary[(i * 7) % dictionary.Length];
            }

            Preferences prefs = Prefs(4 + (round % 4), independent, round % 2 == 0, false, false, level, dictId: 0x1234);
            byte[] frame = CompressStream(data, prefs, Steps(random, length), dictionary);
            var (status, error, content, _) = Decode(decoder, frame, random.Next(1, 50_000), random.Next(1, 300_000));
            Assert.True(status == OperationStatus.Done, $"round {round}: {status} {error}");
            Assert.True(data.AsSpan().SequenceEqual(content), $"round {round}");
            Assert.Equal(0x1234u, decoder.CurrentFrame?.DictionaryId);
        }
    }

    /// <summary>
    /// One decoder, frame after frame of linked blocks, each handed over in pieces into a destination
    /// smaller than its content: every frame counts the content it has given out from zero. It went on
    /// from the frame before's count, and the window's history was then copied from before the
    /// destination's start, which the guard page under the destination faults on (Linux, macOS; the
    /// assertions of the Debug build elsewhere).
    /// </summary>
    [Fact]
    public void AReusedDecoderStartsEachFrameAfresh()
    {
        Random random = new(4100);
        var decoder = new Lz4FrameDecoder();
        using var guarded = new GuardedBuffer(150_000);
        for (int frame = 0; frame < 12; frame++)
        {
            int length = random.Next(70_000, 400_000);
            byte[] data = Lz4BlockTests.Shaped(random, length, random.Next(Lz4BlockTests.Shapes));
            Preferences prefs = Prefs(4 + random.Next(2), false, true, false, false, random.Next(1, 10));
            byte[] stream = CompressStream(data, prefs, Steps(random, length));
            Span<byte> output = guarded.AtStart(random.Next(1000, 120_000));
            var content = new List<byte>();
            int position = 0;
            OperationStatus status;
            do
            {
                int take = Math.Min(random.Next(1, 100_000), stream.Length - position);
                status = decoder.Decompress(stream.AsSpan(position, take), output, out int consumed, out int written);
                position += consumed;
                content.AddRange(output[..written]);
                Assert.True(status != OperationStatus.InvalidData, $"frame {frame}: {decoder.LastError}");
            }
            while (status != OperationStatus.Done);

            Assert.True(data.AsSpan().SequenceEqual(content.ToArray()), $"frame {frame}");
        }
    }

    [Fact]
    public void ACorruptFrameGetsLz4sVerdict()
    {
        Random random = new(3000);
        var decoder = new Lz4FrameDecoder();
        for (int round = 0; round < 3000; round++)
        {
            int length = random.Next(4) switch { 0 => random.Next(0, 20), 1 => random.Next(20, 5000), _ => random.Next(5000, 200_000) };
            byte[] data = Lz4BlockTests.Shaped(random, length, random.Next(Lz4BlockTests.Shapes));
            Preferences prefs = Prefs(4 + random.Next(4), random.Next(2) == 0, random.Next(2) == 0, random.Next(2) == 0, random.Next(2) == 0, random.Next(-2, 13));
            byte[] frame = random.Next(2) == 0 ? CompressFrame(data, prefs) : CompressStream(data, prefs, Steps(random, length));

            // Mostly the header and the block headers, where the frame's own checks lie; the data too.
            int mutations = random.Next(1, 4);
            for (int m = 0; m < mutations; m++)
            {
                int at = random.Next(3) == 0 ? random.Next(Math.Min(frame.Length, 24)) : random.Next(frame.Length);
                frame[at] ^= (byte)(1 << random.Next(8));
            }

            if (random.Next(5) == 0)
            {
                Array.Resize(ref frame, random.Next(frame.Length));
            }

            FrameResult expected = DecompressFrame(frame);
            decoder.Reset();
            var (status, error, content, _) = Decode(decoder, frame, random.Next(1, 100_000), random.Next(1, 1 << 23));
            string what = $"round {round}: lz4 {expected.Error} ended {expected.Ended}, decoder {status} {error}";

            // lz4 decodes a match at offset zero from whatever its output holds, then whatever follows
            // from that; this decoder refuses the block.
            if (status == OperationStatus.InvalidData && error == Lz4Error.DecompressionFailed && Lz4Scan.FrameHasZeroOffset(frame))
            {
                continue;
            }

            if (expected.Error != 0)
            {
                // A block lz4 refuses for its end-of-block rules, this decoder may decode (see the
                // remarks), and go on to accept the frame, or refuse it further on, for another reason.
                if (Lz4Scan.FromLz4(expected.Error) == Lz4Error.DecompressionFailed
                    && (status != OperationStatus.InvalidData || error != Lz4Error.DecompressionFailed))
                {
                    Assert.True(content.Length >= expected.Content.Length, what);
                    continue;
                }

                Assert.True(status == OperationStatus.InvalidData, what);
                Assert.Equal(Lz4Scan.FromLz4(expected.Error), error);
            }
            else if (expected.Ended)
            {
                // lz4 decodes a match at offset zero from whatever its output holds; this decoder refuses it.
                if (status == OperationStatus.InvalidData && error == Lz4Error.DecompressionFailed && Lz4Scan.FrameHasZeroOffset(frame))
                {
                    continue;
                }

                Assert.True(status == OperationStatus.Done, what);
                Assert.True(expected.Content.AsSpan().SequenceEqual(content), what);
            }
            else
            {
                Assert.True(status == OperationStatus.NeedMoreData, what);
            }
        }
    }

    /// <summary>
    /// The content checksum taken as the blocks decode straight into the destination: lz4's frames,
    /// independent or linked, with or without their content size, read back into a destination of their
    /// content's size and into larger and smaller ones, whole or in pieces; and a byte of content changed
    /// at the start of the first block, where the decoder takes the stripes as it goes, or at its end,
    /// where the stripes are hashed after the block, refused.
    /// </summary>
    [Fact]
    public void TheContentChecksumTakenWhileDecodingReadsAsAfterwards()
    {
        var random = new Random(7200);
        var decoder = new Lz4FrameDecoder();
        foreach (int shape in (int[])[2, 3, 4])
        {
            byte[] data = Lz4BlockTests.Shaped(random, 300_007, shape);
            foreach (bool independent in (bool[])[true, false])
            {
                foreach (bool contentSize in (bool[])[true, false])
                {
                    foreach (int blockSizeId in (int[])[4, 7])
                    {
                        byte[] frame = CompressFrame(data, Prefs(blockSizeId, independent, true, false, contentSize, 1));
                        string what = $"shape {shape}, blocks {blockSizeId}, independent {independent}, content size {contentSize}";
                        foreach ((int chunk, int room) in ((int, int)[])[(int.MaxValue, data.Length), (int.MaxValue, 1 << 23), (100_000, 70_000), (int.MaxValue, 100_003)])
                        {
                            decoder.Reset();
                            var (status, error, content, consumed) = Decode(decoder, frame, chunk, room);
                            Assert.True(status == OperationStatus.Done, $"{what}, chunk {chunk}, room {room}: {status} {error}");
                            Assert.Equal(frame.Length, consumed);
                            Assert.True(data.AsSpan().SequenceEqual(content), $"{what}, chunk {chunk}, room {room}");
                        }

                        // The first block's first literal, then its last byte, a literal too.
                        Assert.True(Lz4Frame.TryGetFrameInfo(frame, out Lz4FrameInfo info));
                        int block = info.HeaderLength + 4;
                        int size = (int)(System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(info.HeaderLength)) & 0x7FFF_FFFF);
                        int first = block + 1;
                        if (frame[block] >> 4 == 15)
                        {
                            while (frame[first++] == 255)
                            {
                            }
                        }

                        foreach (int at in (int[])[first, block + size - 1])
                        {
                            byte[] bad = (byte[])frame.Clone();
                            bad[at] ^= 0x01;
                            decoder.Reset();
                            var refused = Decode(decoder, bad);
                            Assert.True(refused.Status == OperationStatus.InvalidData, $"{what}, byte {at}: {refused.Status}");
                            Assert.Equal(Lz4Error.ContentChecksumInvalid, refused.Error);
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// Blocks of any size, flushed from the encoder: a block that ends between two stripes leaves the
    /// next one to be hashed after it is decoded rather than as it decodes, and the content checksum
    /// holds either way.
    /// </summary>
    [Fact]
    public void BlocksEndingBetweenStripesKeepTheContentChecksum()
    {
        var random = new Random(7300);
        foreach (bool independent in (bool[])[true, false])
        {
            byte[] data = Lz4BlockTests.Shaped(random, 400_000, 2);
            var encoder = new Lz4FrameEncoder(new Lz4FrameCompressionOptions { BlockSize = Lz4BlockSize.Max64KB, IndependentBlocks = independent, ContentChecksum = true });
            byte[] frame = new byte[encoder.GetMaxCompressedLength(data.Length) + (1 << 16)];
            int position = 0;
            int length = 0;
            while (position < data.Length)
            {
                // Pieces of 1 to 40,000 bytes, each its own block.
                int piece = Math.Min(random.Next(1, 40_001), data.Length - position);
                Assert.Equal(OperationStatus.Done, encoder.Compress(data.AsSpan(position, piece), frame.AsSpan(length), out int consumed, out int written, isFinalBlock: false));
                Assert.Equal(piece, consumed);
                length += written;
                Assert.Equal(OperationStatus.Done, encoder.Flush(frame.AsSpan(length), out written));
                length += written;
                position += piece;
            }

            Assert.Equal(OperationStatus.Done, encoder.Compress([], frame.AsSpan(length), out _, out int last, isFinalBlock: true));
            frame = frame[..(length + last)];
            var decoder = new Lz4FrameDecoder();
            foreach (int room in (int[])[1 << 23, 150_001])
            {
                decoder.Reset();
                var (status, error, content, _) = Decode(decoder, frame, int.MaxValue, room);
                Assert.True(status == OperationStatus.Done, $"independent {independent}, room {room}: {status} {error}");
                Assert.True(data.AsSpan().SequenceEqual(content), $"independent {independent}, room {room}");
            }

            frame[^1] ^= 0x10;
            decoder.Reset();
            Assert.Equal(Lz4Error.ContentChecksumInvalid, Decode(decoder, frame).Error);
        }
    }

    /// <summary>
    /// The content checksum on a thread of the pool: frames of several megabytes read back, whole or in
    /// pieces, into destinations large enough for the helper or not, and a checksum that does not match
    /// is refused, as on one thread.
    /// </summary>
    [Fact]
    public void TheContentChecksumOnAnotherThreadReadsAsOnOne()
    {
        var random = new Random(7100);
        byte[] data = Lz4BlockTests.Shaped(random, 9_000_000, 2);
        var decoder = new Lz4FrameDecoder(new Lz4FrameDecompressionOptions { MaxDegreeOfParallelism = 2 });
        foreach (bool independent in (bool[])[true, false])
        {
            foreach (int blockSizeId in (int[])[5, 7])
            {
                byte[] frame = CompressFrame(data, Prefs(blockSizeId, independent, true, false, false, 1));
                string what = $"blocks {blockSizeId}, independent {independent}";
                foreach ((int chunk, int room) in ((int, int)[])[(int.MaxValue, 1 << 24), (1 << 20, 5 << 20), (700_000, 70_000), (int.MaxValue, 4 << 20)])
                {
                    decoder.Reset();
                    var (status, error, content, consumed) = Decode(decoder, frame, chunk, room);
                    Assert.True(status == OperationStatus.Done, $"{what}, chunk {chunk}, room {room}: {status} {error}");
                    Assert.Equal(frame.Length, consumed);
                    Assert.True(data.AsSpan().SequenceEqual(content), $"{what}, chunk {chunk}, room {room}");
                }

                byte[] bad = (byte[])frame.Clone();
                bad[^1] ^= 0x10;
                decoder.Reset();
                var refused = Decode(decoder, bad);
                Assert.Equal(OperationStatus.InvalidData, refused.Status);
                Assert.Equal(Lz4Error.ContentChecksumInvalid, refused.Error);
            }
        }
    }

    /// <summary>
    /// A frame that declares less content than its blocks hold, its header's checksum made to match: this
    /// decoder, as lz4 since 1.12.0, refuses the first block past the declared size, a compressed one once
    /// decoded, a stored one at its header, and gives out nothing of it: the content before it alone, with
    /// lz4's error.
    /// </summary>
    [Theory]
    [InlineData(2)]
    [InlineData(0)]
    public void AFrameIsRefusedAtTheFirstBlockPastItsDeclaredSize(int shape)
    {
        byte[] data = Lz4BlockTests.Shaped(new Random(4500 + shape), 4 * 65_536, shape);
        var encoder = new Lz4FrameEncoder(new Lz4FrameCompressionOptions { BlockSize = Lz4BlockSize.Max64KB, IndependentBlocks = true, WriteContentSize = true });
        byte[] frame = new byte[encoder.GetMaxCompressedLength(data.Length)];
        Assert.Equal(OperationStatus.Done, encoder.Compress(data, frame, out _, out int length, isFinalBlock: true));
        frame = frame[..length];

        // 100,000 bytes declared: the second block passes it. The header's checksum covers the size.
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(frame.AsSpan(6), 100_000);
        frame[14] = (byte)(System.IO.Hashing.XxHash32.HashToUInt32(frame.AsSpan(4, 10)) >> 8);
        int second = 15 + 4 + (int)(System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(15)) & 0x7FFF_FFFF);
        Assert.True((frame[second + 3] & 0x80) == (shape == 0 ? 0x80 : 0), "the second block is stored for noise, compressed otherwise");

        FrameResult lz4 = DecompressFrame(frame);
        Assert.Equal(Lz4Error.FrameSizeWrong, Lz4Scan.FromLz4(lz4.Error));
        Assert.True(data.AsSpan(0, 65_536).SequenceEqual(lz4.Content), $"lz4: {lz4.Content.Length} bytes out");

        foreach (int chunk in (int[])[int.MaxValue, 1000, 1])
        {
            var (status, error, content, _) = Decode(new Lz4FrameDecoder(), frame, chunk, room: 1 << 20);
            Assert.Equal(OperationStatus.InvalidData, status);
            Assert.Equal(Lz4Error.FrameSizeWrong, error);
            Assert.True(data.AsSpan(0, 65_536).SequenceEqual(content), $"chunk {chunk}: {content.Length} bytes out");
        }
    }

    [Fact]
    public void SkippableFramesAreSkippedAndFramesFollowEachOther()
    {
        Random random = new(4000);
        byte[] first = Lz4BlockTests.Shaped(random, 100_000, 2);
        byte[] second = Lz4BlockTests.Shaped(random, 5_000, 4);
        byte[] skippable = [0x5A, 0x2A, 0x4D, 0x18, 5, 0, 0, 0, 1, 2, 3, 4, 5];
        byte[] stream = [.. CompressFrame(first, Prefs(4, false, true, false, true, 1)), .. skippable, .. CompressFrame(second, Prefs(7, true, false, true, false, 9))];

        var decoder = new Lz4FrameDecoder();
        var output = new List<byte>();
        byte[] buffer = new byte[7000];
        int position = 0;
        int done = 0;
        while (position < stream.Length)
        {
            OperationStatus status = decoder.Decompress(stream.AsSpan(position, Math.Min(3333, stream.Length - position)), buffer, out int consumed, out int written);
            Assert.NotEqual(OperationStatus.InvalidData, status);
            position += consumed;
            output.AddRange(buffer.AsSpan(0, written));
            if (status == OperationStatus.Done)
            {
                done++;
                if (done == 2)
                {
                    Assert.Equal(Lz4FrameKind.Skippable, decoder.CurrentFrame?.Kind);
                    Assert.Equal(5UL, decoder.CurrentFrame?.ContentSize);
                }
            }
        }

        Assert.Equal(3, done);
        Assert.True(output.ToArray().AsSpan().SequenceEqual([.. first, .. second]));
    }

    /// <summary>
    /// One decoder on frames whose headers repeat, change, and come back, skippable frames and headers
    /// refused or cut short among them: each frame is described and judged from its own header, not from
    /// the one the decoder remembers.
    /// </summary>
    [Fact]
    public void ARepeatedHeaderReadsAsTheFirstOne()
    {
        Random random = new(4200);
        byte[] skippable = [0x5A, 0x2A, 0x4D, 0x18, 5, 0, 0, 0, 1, 2, 3, 4, 5];
        var reused = new Lz4FrameDecoder();
        for (int round = 0; round < 4000; round++)
        {
            byte[] data = Lz4BlockTests.Shaped(random, random.Next(0, 3000), random.Next(Lz4BlockTests.Shapes));
            byte[] frame = random.Next(8) == 0
                ? skippable
                : CompressFrame(data, Prefs(4 + random.Next(2), random.Next(4) != 0, random.Next(4) == 0, random.Next(4) == 0, random.Next(4) == 0, 1));
            if (random.Next(4) == 0)
            {
                frame = [.. frame];
                frame[random.Next(7)] ^= (byte)(1 << random.Next(8));
            }

            if (random.Next(8) == 0)
            {
                frame = frame[..random.Next(12)];
            }

            // Whole most often, so that the header is read where it is; in pieces, it is gathered.
            int chunk = random.Next(3) == 0 ? random.Next(1, 20) : int.MaxValue;
            var fresh = new Lz4FrameDecoder();
            var expected = Decode(fresh, frame, chunk, 5000);
            var actual = Decode(reused, frame, chunk, 5000);
            string where = $"round {round}";
            Assert.True((expected.Status, expected.Error, expected.Consumed) == (actual.Status, actual.Error, actual.Consumed), where);
            Assert.True(expected.Content.AsSpan().SequenceEqual(actual.Content), where);
            if (expected.Status == OperationStatus.Done)
            {
                Assert.Equal(fresh.CurrentFrame, reused.CurrentFrame);
            }
            else
            {
                reused.Reset();
            }
        }
    }

    [Fact]
    public void AFrameIsReadFromABufferLargerThanItAndWhatFollowsIsLeftAlone()
    {
        // The frame's side of issue #93: the whole buffer of the bound given as the source. A frame ends
        // itself, where a block does not: the decoder stops at its end mark, as LZ4F_decompress does,
        // whether zeros or noise follow it.
        Random random = new(93);
        var compressor = new Lz4FrameCompressor();
        foreach (int length in (int[])[0, 1, 100, 4096, 65_536, 300_000])
        {
            for (int shape = 0; shape < Lz4BlockTests.Shapes; shape++)
            {
                byte[] data = Lz4BlockTests.Shaped(random, length, shape);
                byte[] buffer = new byte[compressor.GetMaxCompressedLength(length)];
                int size = compressor.Compress(data, buffer);
                Assert.True(size < buffer.Length);
                foreach (bool noise in (bool[])[false, true])
                {
                    if (noise)
                    {
                        random.NextBytes(buffer.AsSpan(size));
                    }

                    string where = $"length {length}, shape {shape}, noise {noise}";
                    NativeLz4.FrameResult lz4 = NativeLz4.DecompressFrame(buffer);
                    Assert.True(lz4.Error == 0 && lz4.Ended, $"lz4 refused it: {where}");
                    Assert.Equal(size, lz4.Consumed);

                    var (status, _, content, consumed) = Decode(new Lz4FrameDecoder(), buffer);
                    Assert.Equal(OperationStatus.Done, status);
                    Assert.Equal(size, consumed);
                    Assert.True(data.AsSpan().SequenceEqual(content), where);
                }
            }
        }
    }

    [Fact]
    public void TheHeaderReadsAsLz4ReadsIt()
    {
        byte[] frame = CompressFrame(new byte[1000], Prefs(6, true, true, true, true, 1, dictId: 77));
        Assert.True(Lz4Frame.TryGetFrameInfo(frame, out Lz4FrameInfo info));
        Assert.Equal(Lz4FrameKind.Frame, info.Kind);
        Assert.Equal(Lz4BlockSize.Max64KB, info.BlockSize);
        Assert.True(info.IndependentBlocks);
        Assert.True(info.ContentChecksum);
        Assert.True(info.BlockChecksum);
        Assert.Equal(1000UL, info.ContentSize);
        Assert.Equal(77u, info.DictionaryId);
        Assert.Equal(19, info.HeaderLength);
        Assert.False(Lz4Frame.TryGetFrameInfo(frame.AsSpan(0, 18), out _));
    }

    /// <summary>
    /// The 32 bits of a block's checksum all count, of a block compressed or stored, whole in the source or
    /// not, as in lz4.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryBitOfABlocksChecksumIsVerified(bool stored)
    {
        byte[] data = new byte[2_000];
        if (stored)
        {
            new Random(5200).NextBytes(data);
        }

        byte[] frame = CompressFrame(data, Prefs(4, true, false, true, false, 1));
        Assert.True(Lz4Frame.TryGetFrameInfo(frame, out Lz4FrameInfo info));
        uint header = BitConverter.ToUInt32(frame, info.HeaderLength);
        Assert.Equal(stored, header >> 31 != 0);
        int checksum = info.HeaderLength + 4 + (int)(header & int.MaxValue);
        Assert.Equal(frame.Length - 4 - 4, checksum);
        for (int bit = 0; bit < 32; bit++)
        {
            byte[] bad = (byte[])frame.Clone();
            bad[checksum + (bit / 8)] ^= (byte)(1 << (bit % 8));
            Assert.Equal(Lz4Error.BlockChecksumInvalid, Lz4Scan.FromLz4(DecompressFrame(bad).Error));
            foreach (int chunk in (int[])[int.MaxValue, 7])
            {
                Lz4Error error = Decode(new Lz4FrameDecoder(), bad, chunk).Error;
                Assert.True(error == Lz4Error.BlockChecksumInvalid, $"bit {bit}, {chunk} bytes a call: {error}");
            }
        }
    }

    /// <summary>
    /// Legacy and skippable frames declare no block size: <see cref="Lz4BlockSize.None"/>, whether the
    /// header is read on its own or by the decoder; and no frame is written with it.
    /// </summary>
    [Fact]
    public void FramesWithoutADescriptorDeclareNoBlockSize()
    {
        byte[] legacy = [0x02, 0x21, 0x4C, 0x18, 0x02, 0x00, 0x00, 0x00, 0x10, 0x41];
        byte[] skippable = [0x53, 0x2A, 0x4D, 0x18, 0x03, 0x00, 0x00, 0x00, 1, 2, 3];
        foreach ((byte[] frame, Lz4FrameKind kind) in new[] { (legacy, Lz4FrameKind.Legacy), (skippable, Lz4FrameKind.Skippable) })
        {
            Assert.True(Lz4Frame.TryGetFrameInfo(frame, out Lz4FrameInfo info));
            Assert.Equal(kind, info.Kind);
            Assert.Equal(Lz4BlockSize.None, info.BlockSize);

            var decoder = new Lz4FrameDecoder(new Lz4FrameDecompressionOptions { LegacyFrames = true });
            byte[] output = new byte[16];
            decoder.Decompress(frame.AsSpan(0, frame.Length - 1), output, out _, out _);
            Assert.Equal(kind, decoder.CurrentFrame?.Kind);
            Assert.Equal(Lz4BlockSize.None, decoder.CurrentFrame?.BlockSize);
        }

        Assert.Equal(0, (int)Lz4BlockSize.None);
        Assert.Throws<ArgumentOutOfRangeException>(() => new Lz4FrameCompressionOptions { BlockSize = Lz4BlockSize.None });
    }

    [Fact]
    public void LegacyFramesAreReadOnRequest()
    {
        Random random = new(5000);
        byte[] data = Lz4BlockTests.Shaped(random, 20_000_000, 2);

        // Blocks of 8 MiB, each an LZ4 block of its own, as lz4 -l writes them.
        var stream = new List<byte>([0x02, 0x21, 0x4C, 0x18]);
        for (int start = 0; start < data.Length; start += 8 << 20)
        {
            byte[] block = NativeLz4.Compress(data.AsSpan(start, Math.Min(8 << 20, data.Length - start)), 1);
            stream.AddRange(BitConverter.GetBytes(block.Length));
            stream.AddRange(block);
        }

        byte[] legacy = [.. stream];
        Assert.Equal(Lz4Error.FrameTypeUnknown, Decode(new Lz4FrameDecoder(), legacy).Error);

        var options = new Lz4FrameDecompressionOptions { LegacyFrames = true };
        var (status, _, content, consumed) = Decode(new Lz4FrameDecoder(options), legacy, 1 << 20, 1 << 20);
        Assert.Equal(OperationStatus.NeedMoreData, status);   // a legacy frame ends with its stream
        Assert.Equal(legacy.Length, consumed);
        Assert.True(data.AsSpan().SequenceEqual(content));

        // Followed by an LZ4 frame: the legacy frame ends before its magic number, which starts it.
        byte[] next = CompressFrame([1, 2, 3], Prefs(4, false, false, false, false, 1));
        var decoder = new Lz4FrameDecoder(options);
        byte[] both = [.. legacy, .. next];
        (status, _, content, consumed) = Decode(decoder, both, 777_777, 1 << 23);
        Assert.Equal(OperationStatus.Done, status);
        Assert.True(data.AsSpan().SequenceEqual(content));
        (status, _, content, _) = Decode(decoder, both.AsSpan(consumed));
        Assert.Equal(OperationStatus.Done, status);
        Assert.Equal([1, 2, 3], content);

        // The Linux kernel's end mark, a block size of zero.
        (status, _, content, _) = Decode(new Lz4FrameDecoder(options), [.. legacy, 0, 0, 0, 0]);
        Assert.Equal(OperationStatus.Done, status);
        Assert.True(data.AsSpan().SequenceEqual(content));
    }

    /// <summary>
    /// A legacy frame ends before the next frame's magic number, which stays in the source: the bytes taken
    /// are the frame's, and any decoder reads the next one from there. The first bytes of a magic number cut
    /// between two calls are taken by the first: the same decoder reads on.
    /// </summary>
    [Fact]
    public void ALegacyFrameEndsBeforeTheNextFramesMagicNumber()
    {
        byte[] data = Lz4BlockTests.Shaped(new Random(5100), 100_000, 2);
        byte[] block = NativeLz4.Compress(data, 1);
        byte[] legacy = [0x02, 0x21, 0x4C, 0x18, .. BitConverter.GetBytes(block.Length), .. block];
        byte[] frame = CompressFrame([1, 2, 3], Prefs(4, false, false, false, false, 1));
        byte[] skippable = [0x50, 0x2A, 0x4D, 0x18, 1, 0, 0, 0, 9];
        var options = new Lz4FrameDecompressionOptions { LegacyFrames = true };
        byte[] output = new byte[data.Length];
        foreach ((byte[] next, byte[] content) in new[] { (frame, (byte[])[1, 2, 3]), (skippable, []), (legacy, data) })
        {
            byte[] both = [.. legacy, .. next];
            foreach (string reader in (string[])["the same decoder", "the same, reset", "another"])
            {
                var decoder = new Lz4FrameDecoder(options);
                Assert.Equal(OperationStatus.Done, decoder.Decompress(both, output, out int consumed, out int written));
                Assert.Equal((legacy.Length, data.Length), (consumed, written));
                Assert.False(decoder.InFrame);
                if (reader == "the same, reset")
                {
                    decoder.Reset();
                }

                var (_, error, rest, length) = Decode(reader == "another" ? new Lz4FrameDecoder(options) : decoder, both.AsSpan(consumed));
                Assert.True(error == Lz4Error.None && length == next.Length && content.AsSpan().SequenceEqual(rest), $"{reader}: {error}, {length} bytes of {next.Length}");
            }

            for (int cut = 1; cut < 4; cut++)
            {
                var decoder = new Lz4FrameDecoder(options);
                Assert.Equal(OperationStatus.NeedMoreData, decoder.Decompress(both.AsSpan(0, legacy.Length + cut), output, out int consumed, out _));
                Assert.Equal(legacy.Length + cut, consumed);
                Assert.Equal(OperationStatus.Done, decoder.Decompress(both.AsSpan(consumed), output, out int more, out int written));
                Assert.Equal((0, 0), (more, written));
                Assert.True(decoder.InFrame, "the next frame has begun");
                var (_, error, rest, length) = Decode(decoder, both.AsSpan(consumed), chunk: 1);
                Assert.True(error == Lz4Error.None && length == next.Length - cut && content.AsSpan().SequenceEqual(rest), $"cut after {cut}: {error}, {length} bytes");
            }
        }
    }
}
