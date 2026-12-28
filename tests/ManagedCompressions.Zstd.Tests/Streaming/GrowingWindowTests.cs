using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using ManagedCompressions.Zstd.Tests.Differential;
using ManagedCompressions.Zstd.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zstd.Tests.Streaming;

/// <summary>
/// The window of a <see cref="ZstdDecoder"/> grows with the content, whatever the frame declares: what
/// it takes, what it gives back, and that nothing of it shows in what the decoder does, call by call.
/// </summary>
public sealed class GrowingWindowTests
{
    private const int Block = 128 << 10;

    /// <summary>What a decoder allocates before its first block, and for it: a block and its literals, and small change.</summary>
    private const long FirstBlock = 300 << 10;

    /// <summary>The header of a frame of a 128 MiB window, the largest a decoder accepts by default, and no declared size.</summary>
    private static readonly byte[] LargestWindow = [0x28, 0xB5, 0x2F, 0xFD, 0x00, 0x88];

    [Fact]
    public void A_header_alone_takes_no_window()
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        var decoder = new ZstdDecoder();
        OperationStatus status = decoder.Decompress(LargestWindow, [], out int consumed, out _);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(OperationStatus.NeedMoreData, status);
        Assert.Equal(LargestWindow.Length, consumed);
        Assert.True(allocated <= FirstBlock, $"{allocated} bytes allocated for a header of {LargestWindow.Length}");

        // An empty last block, and the frame is whole: no content, so no window either.
        Assert.Equal(OperationStatus.Done, decoder.Decompress([1, 0, 0], [], out _, out _));
        Assert.True(decoder.RetainedBytes <= FirstBlock, $"{decoder.RetainedBytes} bytes held after an empty frame");
    }

    /// <summary>
    /// A message written in one stream, whose size the encoder does not know: at the smallest size, its
    /// frame declares a window of 128 MiB, which a message of 1,000 bytes does not need.
    /// </summary>
    [Fact]
    public void A_short_message_of_a_large_window_takes_what_it_needs()
    {
        byte[] message = DataKinds.Generate("json", 1000, 1);
        using var compressed = new MemoryStream();
        using (var zstd = new ZstdStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            zstd.Write(message);
        }

        byte[] frame = compressed.ToArray();
        Assert.Equal(LargestWindow, frame.AsSpan(0, LargestWindow.Length).ToArray());

        byte[] output = new byte[2000];
        long before = GC.GetAllocatedBytesForCurrentThread();
        OperationStatus status = new ZstdDecoder().Decompress(frame, output, out _, out int written);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(OperationStatus.Done, status);
        Corpus.AssertSameBytes(message, output.AsSpan(0, written), "decoder");
        Assert.True(allocated <= FirstBlock, $"{allocated} bytes allocated by the decoder");
    }

    /// <summary>
    /// However large the window declared, the decoder holds twice what the content took at most, and a block;
    /// and it grows by doubling: all its windows together are twice as large again.
    /// </summary>
    [Fact]
    public void The_window_holds_twice_the_content_at_most()
    {
        byte[] piece = new byte[Block];
        new Random(1).NextBytes(piece);
        byte[] block = new FrameBuilder { WindowLog = 27 }.Raw(piece).Build()[LargestWindow.Length..];
        byte[] output = new byte[piece.Length];
        long before = GC.GetAllocatedBytesForCurrentThread();
        var decoder = new ZstdDecoder();
        Assert.Equal(OperationStatus.NeedMoreData, decoder.Decompress(LargestWindow, output, out _, out _));
        for (int i = 1; i <= 100; i++)
        {
            Assert.Equal(OperationStatus.NeedMoreData, decoder.Decompress(block, output, out _, out int written));
            Assert.Equal(piece.Length, written);
            long content = (long)i * piece.Length;
            Assert.True(decoder.RetainedBytes <= (2 * content) + FirstBlock, $"{decoder.RetainedBytes} bytes held for {content} of content");
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(allocated <= (4 * content) + FirstBlock, $"{allocated} bytes allocated for {content} of content");
        }
    }

    public static TheoryData<int> WindowLogs() => TestBuild.Debug ? [10, 14, 17, 18, 20] : [10, 14, 17, 18, 20, 22];

    /// <summary>
    /// Contents that end about each size the window grows to, and past its restart, made of a piece that
    /// comes back, so that matches reach across every growth. A new decoder, whose window grows, does at
    /// each call what one whose window was whole before the frame does: the same status, bytes taken,
    /// bytes written. Its content is libzstd's; and of the frame broken, its refusal and its error are the
    /// other decoder's, where libzstd refuses as well.
    /// </summary>
    [Theory]
    [MemberData(nameof(WindowLogs))]
    public void A_growing_window_decodes_call_by_call_as_a_whole_one(int windowLog)
    {
        int window = 1 << windowLog;
        int block = Math.Min(window, Block);
        int ring = window + (2 * block) + 64;
        byte[] first = new FrameBuilder { WindowLog = windowLog }.Raw(new byte[block]).Build();
        byte[] fill = [.. first[..6], .. Enumerable.Repeat(first[6..], (ring / block) + 2).SelectMany(b => b), 1, 0, 0];
        (byte[] dictionary, NativeZstdDictionary trained) = Dictionaries.Get("text", "trained");
        int[] sizes = [(ring / 8) + 1, (ring / 4) - 64, (ring / 2) - 1, (ring / 2) + 1, ring - block, ring - 1, ring, ring + 1, ring + block, (2 * ring) + 12_345];
        byte[] piece = DataKinds.Generate("mixed", (ring / 3) + 1, windowLog);
        int variant = 0;
        foreach (int size in sizes)
        {
            byte[] content = new byte[size];
            for (int at = 0; at < size; at += piece.Length)
            {
                piece.AsSpan(0, Math.Min(piece.Length, size - at)).CopyTo(content.AsSpan(at));
                content[at] ^= (byte)(1 + (at / piece.Length));
            }

            foreach (bool sized in (bool[])[true, false])
            {
                bool withDictionary = ++variant % 3 == 0;
                NativeZstdDictionary? native = withDictionary ? trained : null;
                var options = new NativeZstdOptions { Quality = 3, WindowLog = windowLog, EnableLongDistanceMatching = true, AppendChecksum = true, Dictionary = native };
                byte[] frame = sized ? NativeZstd.Compress(content, options) : Unsized(content, options);
                byte[] broken = [.. frame];
                broken[(broken.Length * 3 / 4) - (variant % 7)] ^= (byte)(1 << (variant % 8));
                string name = $"window 2^{windowLog}, {size} bytes{(sized ? ", declared" : "")}{(withDictionary ? ", dictionary" : "")}";
                Assert.True(NativeZstd.DecompressStream(frame, size, native, 27, out byte[] decodedByLibzstd, piece: 10_000), name);
                Corpus.AssertSameBytes(content, decodedByLibzstd, name + ", libzstd");
                Assert.False(NativeZstd.DecompressStream(broken, size, native, 27, out _, piece: 10_000), name + ", broken");

                foreach ((string how, int source, int destination) in new (string, int, int)[]
                {
                    ("whole, into less than the content", int.MaxValue, Math.Max(1, size - 1)),
                    ("64 KiB into 5,000 bytes", 1 << 16, 5000),
                    ("10 bytes into 128 KiB", 10, Block),
                    ("a byte into a byte", 1, 1),
                })
                {
                    if (source <= 10 && size > 100_000 * source)
                    {
                        continue;
                    }

                    ZstdDecoder Create() => withDictionary ? new ZstdDecoder(dictionary) : new ZstdDecoder();
                    ZstdDecoder whole = Create();
                    Assert.Equal(OperationStatus.Done, Calls(whole, fill, int.MaxValue, 1 << 20).Status);
                    Assert.True(whole.RetainedBytes >= ring, "the window is whole");
                    whole.Reset();

                    Run actual = Calls(Create(), frame, source, destination);
                    Assert.True(actual.Status == OperationStatus.Done, $"{name}, {how}: {actual.Status} ({actual.Error})");
                    Corpus.AssertSameBytes(content, actual.Content, $"{name}, {how}");
                    AssertSame(Calls(whole, frame, source, destination), actual, $"{name}, {how}");

                    whole.Reset();
                    actual = Calls(Create(), broken, source, destination);
                    Assert.True(actual.Status != OperationStatus.Done, $"{name}, {how}, broken: {actual.Status}");
                    AssertSame(Calls(whole, broken, source, destination), actual, $"{name}, {how}, broken");
                }
            }

            // CopyTo gives the content out of the window itself, which the next block may replace.
            using var copied = new MemoryStream();
            byte[] unsized = Unsized(content, new NativeZstdOptions { Quality = 3, WindowLog = windowLog });
            using (var zstd = new ZstdStream(new MemoryStream(unsized), new ZstdDecoder()))
            {
                zstd.CopyTo(copied);
            }

            Corpus.AssertSameBytes(content, copied.ToArray(), $"window 2^{windowLog}, {size} bytes, CopyTo");
        }
    }

    /// <summary>
    /// After each number of whole blocks, the last of them one the window grew for or not, a match at
    /// the farthest offset there is, the frame's first byte, and one a byte farther, which is refused.
    /// libzstd judges each alike.
    /// </summary>
    [Fact]
    public void An_offset_reaches_the_first_byte_however_often_the_window_grew()
    {
        byte[] raw = new byte[9 * Block];
        new Random(3).NextBytes(raw);
        for (int blocks = 1; blocks <= 9; blocks++)
        {
            int size = blocks * Block;
            foreach (int past in (int[])[0, 1])
            {
                var builder = new FrameBuilder { WindowLog = 22 };
                for (int at = 0; at < size; at += Block)
                {
                    builder.Raw(raw.AsSpan(at, Block));
                }

                byte[] literals = [1, 2, 3, 4];
                byte[] frame = builder
                    .Compressed([.. FrameBuilder.RawLiterals(literals), .. FrameBuilder.RleSequences(new Seq(4, 32, (uint)(size + 4 + past + 3)))], last: true)
                    .Build();
                byte[] content = [.. raw.AsSpan(0, size), .. literals, .. raw.AsSpan(0, 32)];
                Assert.Equal(past == 0, NativeZstd.DecompressStream(frame, content.Length, null, 27, out byte[] native));
                Run run = Calls(new ZstdDecoder(), frame, 1 << 16, 1 << 16);
                if (past == 0)
                {
                    Corpus.AssertSameBytes(content, native, $"{blocks} blocks, libzstd");
                    Assert.Equal(OperationStatus.Done, run.Status);
                    Corpus.AssertSameBytes(content, run.Content, $"{blocks} blocks");
                }
                else
                {
                    Assert.Equal(OperationStatus.InvalidData, run.Status);
                    Assert.Equal(ZstdError.OffsetTooLarge, run.Error);
                    Corpus.AssertSameBytes(content.AsSpan(0, size), run.Content, $"{blocks} blocks, a byte too far");
                }
            }
        }
    }

    /// <summary>
    /// The window of a large frame, once 128 frames in a row needed a third of it at most: let go of, as
    /// libzstd's is, whether they were decoded through the window or in place, and whatever window they
    /// declare. One frame that needs it, and the count starts over.
    /// </summary>
    [Theory]
    [InlineData("in pieces")]
    [InlineData("in place")]
    [InlineData("in pieces, of the largest window")]
    [InlineData("cut short, then Reset")]
    public void A_window_too_large_for_128_frames_is_let_go_of(string how)
    {
        byte[] message = DataKinds.Generate("json", 5000, 2);
        var options = new NativeZstdOptions { Quality = 3 };
        byte[] small = how == "in place" ? NativeZstd.Compress(message, options) : Unsized(message, options);
        if (how == "in pieces, of the largest window")
        {
            small[5] = LargestWindow[5];
        }

        byte[] large = Unsized(DataKinds.Generate("text", 5 << 20, 1), new NativeZstdOptions { Quality = 1, WindowLog = 22 });
        byte[] output = new byte[10_000];
        var decoder = new ZstdDecoder();
        for (int round = 0; round < 2; round++)
        {
            Assert.Equal(OperationStatus.Done, Calls(decoder, large, 1 << 16, 1 << 16).Status);
            long held = decoder.RetainedBytes;
            Assert.True(held > 4 << 20, "the window of the large frame");
            Small(128);
            Assert.InRange(decoder.RetainedBytes, held, held + Block);
            Assert.Equal(OperationStatus.Done, Calls(decoder, large, 1 << 16, 1 << 16).Status);
            Small(128);
            Assert.InRange(decoder.RetainedBytes, held, held + Block);
            Small(1);
            Assert.True(decoder.RetainedBytes <= FirstBlock + Block, $"{decoder.RetainedBytes} bytes held after 129 small frames");
        }

        void Small(int count)
        {
            for (int i = 0; i < count; i++)
            {
                if (how == "cut short, then Reset")
                {
                    Assert.Equal(OperationStatus.NeedMoreData, decoder.Decompress(small.AsSpan(0, small.Length - 1), output, out _, out _));
                    decoder.Reset();
                    continue;
                }

                Assert.Equal(OperationStatus.Done, decoder.Decompress(small, output, out _, out int written));
                Assert.True(message.AsSpan().SequenceEqual(output.AsSpan(0, written)));
            }
        }
    }

    /// <summary>
    /// A third of the window, no more and no less: frames that need a little less let it go after 128 of them,
    /// and frames that need a little more never do.
    /// </summary>
    [Theory]
    [InlineData(11, true)]
    [InlineData(12, false)]
    public void A_window_is_too_large_from_three_times_the_need(int blocks, bool tooLarge)
    {
        // A window of 4 MiB and two blocks: 34 of them, whose third is 11.3; a frame needs its own.
        byte[] Frame(int count)
        {
            var builder = new FrameBuilder { WindowLog = 22 };
            for (int i = 1; i <= count; i++)
            {
                builder.Rle((byte)i, Block, last: i == count);
            }

            return builder.Build();
        }

        var decoder = new ZstdDecoder();
        Assert.Equal(OperationStatus.Done, Calls(decoder, Frame(40), 1 << 16, 1 << 20).Status);
        long held = decoder.RetainedBytes;
        byte[] smaller = Frame(blocks);
        for (int i = 0; i < 300; i++)
        {
            Assert.Equal(OperationStatus.Done, Calls(decoder, smaller, 1 << 16, 1 << 20).Status);
            Assert.Equal(tooLarge && i >= 128, decoder.RetainedBytes < held);
        }
    }

    /// <summary>
    /// Frames alike, more than it takes to let go of a window: none is, and nothing is allocated. Each
    /// size is about the least of one of the window's sizes, the window then twice as large as it needs. A
    /// decoder of small messages keeps its first window between those that need it, the others decoded in
    /// place.
    /// </summary>
    [Theory]
    [InlineData(100, false)]
    [InlineData(100, true)]
    [InlineData(130_000, false)]
    [InlineData(140_000, false)]
    [InlineData(530_000, false)]
    [InlineData(1_060_000, false)]
    public void Frames_alike_keep_the_window_they_grew(int size, bool mostInPlace)
    {
        Assert.SkipWhen(TestBuild.Debug, "allocations are a property of the optimized build");
        byte[] output = new byte[size + 1];
        var options = new NativeZstdOptions { Quality = 1, WindowLog = 21 };
        byte[] inPlace = NativeZstd.Compress(DataKinds.Generate("json", 100, 2), options);
        byte[] frame = Unsized(DataKinds.Generate("json", size, 2), options);
        frame[5] = LargestWindow[5];
        var decoder = new ZstdDecoder();
        Assert.Equal(OperationStatus.Done, decoder.Decompress(frame, output, out _, out int written));
        Assert.Equal(size, written);
        bool done = true;
        long least = long.MaxValue;
        for (int round = 0; round < 3; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 300; i++)
            {
                done &= decoder.Decompress(mostInPlace && i % 150 != 0 ? inPlace : frame, output, out _, out _) == OperationStatus.Done;
            }

            least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.True(done);
        Assert.True(least == 0, $"{least} bytes allocated for 300 frames");
    }

    /// <summary>What a decoder did with a stream: the last status, the error, the content, and each call's status, bytes taken and bytes written.</summary>
    private sealed record Run(OperationStatus Status, ZstdError Error, byte[] Content, List<(OperationStatus Status, int Consumed, int Written)> Calls);

    private static void AssertSame(Run expected, Run actual, string name)
    {
        Assert.Equal((expected.Status, expected.Error), (actual.Status, actual.Error));
        Corpus.AssertSameBytes(expected.Content, actual.Content, name);
        Assert.True(expected.Calls.SequenceEqual(actual.Calls), $"{name}: other calls than with a whole window");
    }

    /// <summary>
    /// The stream through the decoder, <paramref name="source"/> bytes at most and room for
    /// <paramref name="destination"/> at each call, until a frame ends or is refused, or nothing is left.
    /// </summary>
    private static Run Calls(ZstdDecoder decoder, byte[] stream, int source, int destination)
    {
        var content = new ArrayBufferWriter<byte>();
        var calls = new List<(OperationStatus, int, int)>();
        byte[] room = new byte[destination];
        int at = 0;
        while (true)
        {
            OperationStatus status = decoder.Decompress(stream.AsSpan(at, Math.Min(source, stream.Length - at)), room, out int consumed, out int written);
            content.Write(room.AsSpan(0, written));
            calls.Add((status, consumed, written));
            at += consumed;
            if (status is OperationStatus.Done or OperationStatus.InvalidData || (status == OperationStatus.NeedMoreData && at == stream.Length))
            {
                return new Run(status, decoder.LastError, content.WrittenSpan.ToArray(), calls);
            }
        }
    }

    /// <summary>
    /// A frame of a content the encoder is not told the size of: it declares none, and the window asked
    /// for. In two pieces at least: libzstd takes a content that comes whole in the last call for one of
    /// known size.
    /// </summary>
    private static byte[] Unsized(byte[] content, NativeZstdOptions options)
    {
        byte[] frame = NativeZstd.CompressStream(content, options, chunk: Math.Min(1 << 16, content.Length / 2), flush: false, pledge: false);
        Assert.True((frame[4] & 0xE0) == 0, "no content size, and a window");
        return frame;
    }
}
