using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using ManagedCompressions.Tests;
using Xunit;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>
/// A codec one of whose allocations failed, used again once there is memory. An encoder or a decoder that
/// threw has lost count of its frame: it refuses to go on rather than end a frame that lacks a part, or has
/// one twice, and serves again after a reset.
/// </summary>
public sealed class AfterOutOfMemoryTests
{
    /// <summary>What is left of the heap, in KiB: around the buffers and the tables of a frame, from 16 KiB to a block of 1 MiB and its history.</summary>
    private static IEnumerable<int> Left()
    {
        for (int kibibytes = 0; kibibytes < 1500; kibibytes += kibibytes < 640 ? 32 : 128)
        {
            yield return kibibytes;
        }
    }

    [Theory]
    [InlineData(1, false, Lz4BlockSize.Max64KB, false)]
    [InlineData(1, true, Lz4BlockSize.Max1MB, false)]
    [InlineData(1, false, Lz4BlockSize.Max256KB, true)]
    [InlineData(9, false, Lz4BlockSize.Max256KB, false)]
    [InlineData(9, true, Lz4BlockSize.Max64KB, true)]
    [InlineData(12, false, Lz4BlockSize.Max64KB, true)]
    public Task An_encoder_that_threw_goes_no_further_until_a_reset(int level, bool independent, Lz4BlockSize blockSize, bool dictionary) =>
        InALimitedHeap(() =>
        {
            byte[] data = Lz4FrameEncoderTests.Record(new Random(90_000), 700_000);
            int[] pieces = [1000, 300_000, 70_000, 329_000];
            var options = new Lz4FrameCompressionOptions
            {
                Level = level,
                IndependentBlocks = independent,
                BlockSize = blockSize,
                Dictionary = dictionary ? data.AsMemory(0, 50_000) : default,
                ContentChecksum = true,
            };
            byte[] output = new byte[data.Length + 100_000];
            byte[] again = new byte[output.Length];
            int expected = Whole(new Lz4FrameEncoder(options), data, pieces, output);
            int failures = 0;
            foreach (int kibibytes in Left())
            {
                // Into a destination that holds each call's output, then into one that does not: the output then waits in the encoder.
                foreach (int room in (int[])[output.Length, 1000])
                {
                    var encoder = new Lz4FrameEncoder(options);
                    bool threw = RunsOut(kibibytes, () =>
                    {
                        int position = 0;
                        foreach (int piece in pieces)
                        {
                            OperationStatus status = encoder.Compress(data.AsSpan(position, piece), again.AsSpan(0, room), out int consumed, out _, isFinalBlock: false);
                            Assert.Equal(piece, consumed);
                            position += piece;
                            while (status == OperationStatus.DestinationTooSmall)
                            {
                                status = encoder.Compress([], again.AsSpan(0, room), out _, out _, isFinalBlock: false);
                            }
                        }
                    });
                    string where = $"{kibibytes} KiB left, room of {room}";
                    if (threw)
                    {
                        failures++;
                        for (int i = 0; i < 2; i++)
                        {
                            Assert.IsType<InvalidOperationException>(Record.Exception(() => encoder.Compress(data.AsSpan(0, 100), again, out _, out _, isFinalBlock: false)));
                            Assert.IsType<InvalidOperationException>(Record.Exception(() => encoder.Flush(again, out _)));
                            Assert.IsType<InvalidOperationException>(Record.Exception(() => encoder.Compress([], again, out _, out _, isFinalBlock: true)));
                        }
                    }

                    encoder.Reset();
                    int written = Whole(encoder, data, pieces, again);
                    Assert.True(output.AsSpan(0, expected).SequenceEqual(again.AsSpan(0, written)), $"{where}: another frame after the reset");
                }
            }

            Assert.True(failures > 5, $"{failures} failures");
        });

    [Theory]
    [InlineData(false, Lz4BlockSize.Max64KB)]
    [InlineData(true, Lz4BlockSize.Max64KB)]
    [InlineData(false, Lz4BlockSize.Max1MB)]
    [InlineData(true, Lz4BlockSize.Max1MB)]
    public Task A_decoder_that_threw_goes_no_further_until_a_reset(bool independent, Lz4BlockSize blockSize) =>
        InALimitedHeap(() =>
        {
            byte[] data = Lz4FrameEncoderTests.Record(new Random(91_000), 700_000);
            var compressor = new Lz4FrameCompressor(new Lz4FrameCompressionOptions { IndependentBlocks = independent, BlockSize = blockSize });
            byte[] frame = new byte[compressor.GetMaxCompressedLength(data.Length)];
            frame = frame[..compressor.Compress(data, frame)];
            byte[] back = new byte[data.Length];
            int failures = 0;
            foreach (int kibibytes in Left())
            {
                // The source whole, then cut in blocks, which are then gathered; into less than the content, so that a window is needed.
                foreach (int piece in (int[])[frame.Length, 40_000])
                {
                    var decoder = new Lz4FrameDecoder(new Lz4FrameDecompressionOptions { MaxDegreeOfParallelism = 3 });
                    if (RunsOut(kibibytes, () => Whole(decoder, frame, piece, back, 150_000)))
                    {
                        failures++;
                        for (int i = 0; i < 2; i++)
                        {
                            Assert.IsType<InvalidOperationException>(Record.Exception(() => decoder.Decompress(frame, back, out _, out _)));
                            Assert.IsType<InvalidOperationException>(Record.Exception(() => decoder.Decompress([], back, out _, out _)));
                        }
                    }

                    decoder.Reset();
                    Array.Clear(back);
                    Assert.Equal(data.Length, Whole(decoder, frame, piece, back, 150_000));
                    Assert.True(data.AsSpan().SequenceEqual(back), $"{kibibytes} KiB left, pieces of {piece}: another content after the reset");
                }
            }

            Assert.True(failures > 5, $"{failures} failures");
        });

    /// <summary>
    /// A block given out by a call that then threw, for want of a window to keep it in as history: the same
    /// call again would count it twice as history, and take its first half from before the destination,
    /// where the next block's matches could then reach.
    /// </summary>
    [Fact]
    public Task A_decoder_that_threw_takes_no_history_from_before_its_destination() =>
        InALimitedHeap(() =>
        {
            // Linked blocks: 1,000 bytes stored, then a match of 219 bytes from 1,500 bytes back, before the content, and five literals.
            byte[] header = [0x04, 0x22, 0x4D, 0x18, 0x40, 0x40, 0xC0];
            byte[] first = [.. BitConverter.GetBytes(0x8000_0000 | 1000), .. new byte[1000]];
            byte[] second = [10, 0, 0, 0, 0x0F, 0xDC, 0x05, 200, 0x50, 1, 2, 3, 4, 5, 0, 0, 0, 0];
            byte[] memory = new byte[20_000];
            memory.AsSpan(0, 10_000).Fill(0xEE);
            byte[] content = new byte[70_000];
            int failures = 0;
            for (int round = 0; round < 10; round++)
            {
                var decoder = new Lz4FrameDecoder();
                Assert.Equal(OperationStatus.NeedMoreData, decoder.Decompress(header, memory.AsSpan(10_000), out _, out _));
                if (RunsOut(0, () => decoder.Decompress(first, memory.AsSpan(10_000), out _, out _)))
                {
                    failures++;
                    Exception? refusal = Record.Exception(() => decoder.Decompress(first, memory.AsSpan(10_000), out _, out _));
                    int outside = 0;
                    Exception? next = Record.Exception(() =>
                    {
                        decoder.Decompress(second, content, out _, out int written);
                        outside = content.AsSpan(0, written).Count((byte)0xEE);
                    });
                    Assert.True(outside == 0, $"{outside} bytes of the content are from before the destination");
                    Assert.IsType<InvalidOperationException>(refusal);
                    Assert.IsType<InvalidOperationException>(next);
                }
            }

            Assert.True(failures > 0, "no allocation failed");
        });

    /// <summary>A one-shot compressor begins each frame anew: whatever failed in the one before, on its thread or on the others', the next is lz4's.</summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(9, true)]
    public Task A_compressor_that_threw_writes_the_next_frame(int level, bool independent) =>
        InALimitedHeap(() =>
        {
            byte[] data = Lz4FrameEncoderTests.Record(new Random(92_000), 700_000);
            Lz4FrameCompressionOptions Options(int degree) => new()
            {
                Level = level,
                IndependentBlocks = independent,
                Dictionary = data.AsMemory(0, 50_000),
                MaxDegreeOfParallelism = degree,
            };
            var one = new Lz4FrameCompressor(Options(1));
            byte[] output = new byte[one.GetMaxCompressedLength(data.Length)];
            byte[] again = new byte[output.Length];
            int expected = one.Compress(data, output);
            int failures = 0;
            foreach (int kibibytes in Left())
            {
                foreach (int room in (int[])[output.Length, expected])
                {
                    var compressor = new Lz4FrameCompressor(Options(4));
                    failures += RunsOut(kibibytes, () => compressor.TryCompress(data, again.AsSpan(0, room), out _)) ? 1 : 0;
                    for (int i = 0; i < 2; i++)
                    {
                        Assert.True(compressor.TryCompress(data, again.AsSpan(0, room), out int written));
                        Assert.True(output.AsSpan(0, expected).SequenceEqual(again.AsSpan(0, written)), $"{kibibytes} KiB left, room of {room}: another frame");
                    }
                }
            }

            Assert.True(failures > 5, $"{failures} failures");
        });

    /// <summary>
    /// The test in a limited heap, with a limit for each of the runtime's three: small objects, large ones,
    /// and pinned ones, which the tables are. Under a single limit, what fills the last two leaves nothing
    /// to the first: the runtime ends the process when a collection, or a thread of the pool, finds no
    /// memory there. These limits take the place of the single one.
    /// </summary>
    private static Task InALimitedHeap(Action body)
    {
        (string Heap, int Mebibytes)[] limits = [("SOH", 32), ("LOH", 32), ("POH", 64)];
        foreach ((string heap, int mebibytes) in limits)
        {
            Environment.SetEnvironmentVariable("DOTNET_GCHeapHardLimit" + heap, (mebibytes << 20).ToString("X", CultureInfo.InvariantCulture));
        }

        // The process has started, with them, once this returns: they are not for those of other tests.
        Task run = LimitedHeap.Run(128, body);
        foreach ((string heap, _) in limits)
        {
            Environment.SetEnvironmentVariable("DOTNET_GCHeapHardLimit" + heap, null);
        }

        return run;
    }

    /// <summary>
    /// Whether <paramref name="body"/> runs out of memory when some <paramref name="kibibytes"/> are left to
    /// the pinned arrays, and as many to the other large ones; it has all of the memory again once this returns.
    /// </summary>
    private static bool RunsOut(int kibibytes, Action body)
    {
        var room = new List<byte[]> { new byte[kibibytes << 10] };
        List<byte[]> ballast = LimitedHeap.LeaveOnly(kibibytes);

        // Emptied, here and below, not let go of: in Debug, a local lives to the end of its method.
        room.Clear();
        try
        {
            body();
            return false;
        }
        catch (OutOfMemoryException)
        {
            return true;
        }
        finally
        {
            // Given back to the system: a plain collection may keep the memory for arrays of the same kind,
            // counted in the heap's limit, and the calls after this one would find none.
            ballast.Clear();
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }
    }

    /// <summary>The frame of <paramref name="pieces"/>, each a call, into <paramref name="output"/>, which holds it: its length.</summary>
    private static int Whole(Lz4FrameEncoder encoder, byte[] data, int[] pieces, byte[] output)
    {
        int position = 0;
        int length = 0;
        for (int i = 0; i < pieces.Length; i++)
        {
            OperationStatus status = encoder.Compress(data.AsSpan(position, pieces[i]), output.AsSpan(length), out int consumed, out int written, isFinalBlock: i == pieces.Length - 1);
            Assert.Equal((OperationStatus.Done, pieces[i]), (status, consumed));
            position += consumed;
            length += written;
        }

        return length;
    }

    /// <summary>The frame's content, <paramref name="piece"/> bytes of the frame and <paramref name="room"/> bytes of content a call at most: its length.</summary>
    private static int Whole(Lz4FrameDecoder decoder, byte[] frame, int piece, byte[] output, int room)
    {
        int position = 0;
        int length = 0;
        while (true)
        {
            OperationStatus status = decoder.Decompress(
                frame.AsSpan(position, Math.Min(piece, frame.Length - position)), output.AsSpan(length, Math.Min(room, output.Length - length)), out int consumed, out int written);
            position += consumed;
            length += written;
            if (status == OperationStatus.Done)
            {
                return length;
            }

            Assert.True(status != OperationStatus.InvalidData && consumed + written > 0, $"{status} {decoder.LastError} at {position}");
        }
    }
}
