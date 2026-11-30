using System;
using System.Buffers;
using Xunit;
using static ManagedCompressions.Lz4.Tests.NativeLz4;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>
/// The frame decoder's source and destination against inaccessible pages, so that one byte read or
/// written past either end faults; and, warm, the decoder allocates nothing.
/// </summary>
public sealed class Lz4FrameGuardedTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void AMutatedFrameIsReadOrRefusedWithoutTouchingPastEitherEnd(int seed)
    {
        Random random = new(seed * 104729);
        using var source = new GuardedBuffer(1 << 21);
        using var destination = new GuardedBuffer(1 << 21);
        var decoder = new Lz4FrameDecoder();
        for (int trial = 0; trial < 400; trial++)
        {
            int length = random.Next(4) == 0 ? random.Next(0, 200) : random.Next(0, 600_000);
            byte[] data = Lz4BlockTests.Shaped(random, length, random.Next(Lz4BlockTests.Shapes));
            Preferences prefs = Lz4FrameDecoderTests.Prefs(4 + random.Next(4), random.Next(2) == 0, random.Next(2) == 0, random.Next(3) == 0, random.Next(2) == 0, random.Next(-2, 13));
            byte[] frame = random.Next(2) == 0 ? CompressFrame(data, prefs) : CompressStream(data, prefs, Lz4FrameDecoderTests.Steps(random, length));
            for (int e = random.Next(0, 3); e > 0; e--)
            {
                frame[random.Next(frame.Length)] ^= (byte)(1 << random.Next(8));
            }

            // The source cut anywhere; destinations of the content's size, around it, and small.
            int sourceLength = random.Next(4) == 0 ? random.Next(frame.Length + 1) : frame.Length;
            int capacity = random.Next(5) switch
            {
                0 => length,
                1 => Math.Max(0, length - 1),
                2 => random.Next(1, 100),
                3 => random.Next(0, 70_000),
                _ => Math.Min(destination.Capacity, length + random.Next(100)),
            };
            bool atEnd = random.Next(2) == 0;
            Span<byte> src = atEnd ? source.AtEnd(sourceLength) : source.AtStart(sourceLength);
            frame.AsSpan(0, sourceLength).CopyTo(src);
            Span<byte> dst = atEnd ? destination.AtEnd(capacity) : destination.AtStart(capacity);

            // A full destination starts over, and the decoder goes on, until the frame ends or is refused.
            decoder.Reset();
            int position = 0;
            long produced = 0;
            for (int call = 0; call < 100_000; call++)
            {
                OperationStatus status = decoder.Decompress(src[position..], dst, out int consumed, out int written);
                Assert.InRange(written, 0, capacity);
                position += consumed;
                produced += written;
                if (status != OperationStatus.DestinationTooSmall || capacity == 0)
                {
                    break;
                }
            }

            Assert.InRange(produced, 0, 4L << 30);
        }
    }

    [Fact]
    public void AWarmDecoderAllocatesNothing()
    {
        Random random = new(77);
        byte[] data = Lz4BlockTests.Shaped(random, 1_000_000, 2);
        byte[][] frames =
        [
            CompressFrame(data, Lz4FrameDecoderTests.Prefs(4, false, true, true, true, 1)),
            CompressStream(data, Lz4FrameDecoderTests.Prefs(7, false, true, false, false, 9), Lz4FrameDecoderTests.Steps(random, data.Length)),
            CompressFrame(data, Lz4FrameDecoderTests.Prefs(5, true, false, true, false, 3)),
        ];
        var decoder = new Lz4FrameDecoder();
        byte[] large = new byte[data.Length];
        byte[] small = new byte[10_000];

        int failures = 0;
        void DecodeAll()
        {
            foreach (byte[] frame in frames)
            {
                // Whole, into room for it all; then in pieces into a destination smaller than a block.
                // No assertion in the loop: xUnit's allocate.
                decoder.Reset();
                if (decoder.Decompress(frame, large, out _, out _) != OperationStatus.Done)
                {
                    failures++;
                }

                decoder.Reset();
                int position = 0;
                OperationStatus status;
                do
                {
                    status = decoder.Decompress(frame.AsSpan(position, Math.Min(7777, frame.Length - position)), small, out int consumed, out _);
                    position += consumed;
                }
                while (status != OperationStatus.Done);
            }
        }

        // The fewest bytes over a few rounds: the JIT's tiering allocates in the first ones.
        long allocated = long.MaxValue;
        for (int round = 0; round < 6; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            DecodeAll();
            allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.Equal(0, failures);
        Assert.True(TestBuild.Debug || allocated == 0, $"{allocated} bytes allocated");
    }
}
