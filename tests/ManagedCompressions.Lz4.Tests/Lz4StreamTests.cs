using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using Xunit;
using static ManagedCompressions.Lz4.Tests.NativeLz4;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>
/// <see cref="Lz4Stream"/>: its frame is lz4frame's for the same writes and flushes, it reads back
/// whatever lz4 writes, frame after frame, in any pieces, and it refuses a truncated or invalid stream.
/// </summary>
public sealed class Lz4StreamTests
{
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(9, false)]
    [InlineData(12, true)]
    [InlineData(-4, false)]
    public void ItsFrameIsLz4FramesForTheSameWrites(int level, bool independent)
    {
        Random random = new(11_000 + level);
        for (int round = 0; round < 4; round++)
        {
            int length = random.Next(0, 3_000_000);
            byte[] data = Lz4BlockTests.Shaped(random, length, random.Next(Lz4BlockTests.Shapes));
            (FrameStep Step, int Length)[] steps = Lz4FrameDecoderTests.Steps(random, length);
            Preferences prefs = Lz4FrameDecoderTests.Prefs(4 + (round % 4), independent, round % 2 == 0, false, false, level);

            // The stream cuts writes at 1 MiB: so do lz4's updates here.
            var cut = new List<(FrameStep, int)>();
            foreach ((FrameStep step, int size) in steps)
            {
                for (int left = size; step == FrameStep.Update && left > 0; left -= Math.Min(left, 1 << 20))
                {
                    cut.Add((FrameStep.Update, Math.Min(left, 1 << 20)));
                }

                if (step == FrameStep.Flush)
                {
                    cut.Add((FrameStep.Flush, 0));
                }
            }

            byte[] expected = CompressStream(data, prefs, [.. cut]);
            using var output = new MemoryStream();
            using (var stream = new Lz4Stream(output, Lz4FrameEncoderTests.Options(prefs), leaveOpen: true))
            {
                int position = 0;
                foreach ((FrameStep step, int size) in steps)
                {
                    if (step == FrameStep.Flush)
                    {
                        stream.Flush();
                    }
                    else
                    {
                        stream.Write(data, position, size);
                        position += size;
                    }
                }
            }

            Assert.True(expected.AsSpan().SequenceEqual(output.ToArray()), $"level {level}, round {round}: {output.Length} bytes against lz4's {expected.Length}");
        }
    }

    [Fact]
    public async Task ItReadsBackWhatLz4WritesInAnyPieces()
    {
        Random random = new(12_000);
        for (int round = 0; round < 10; round++)
        {
            // Two frames, a skippable frame between them.
            byte[] first = Lz4BlockTests.Shaped(random, random.Next(0, 2_000_000), random.Next(Lz4BlockTests.Shapes));
            byte[] second = Lz4BlockTests.Shaped(random, random.Next(0, 300_000), random.Next(Lz4BlockTests.Shapes));
            byte[] stream = [
                .. CompressFrame(first, Lz4FrameDecoderTests.Prefs(4 + random.Next(4), random.Next(2) == 0, true, random.Next(2) == 0, true, random.Next(-1, 13))),
                0x55, 0x2A, 0x4D, 0x18, 2, 0, 0, 0, 9, 9,
                .. CompressStream(second, Lz4FrameDecoderTests.Prefs(4, false, false, false, false, 1), Lz4FrameDecoderTests.Steps(random, second.Length)),
            ];
            byte[] content = [.. first, .. second];

            // Read in pieces of every size from a stream that hands out little at a time.
            using (var reader = new Lz4Stream(new TrickleStream(stream, random.Next(1, 100_000)), CompressionMode.Decompress))
            {
                var read = new List<byte>();
                byte[] buffer = new byte[random.Next(1, 200_000)];
                int n;
                while ((n = round % 2 == 0 ? reader.Read(buffer, 0, random.Next(1, buffer.Length + 1)) : await reader.ReadAsync(buffer.AsMemory(0, random.Next(1, buffer.Length + 1)), TestContext.Current.CancellationToken)) > 0)
                {
                    read.AddRange(buffer.AsSpan(0, n));
                }

                Assert.True(content.AsSpan().SequenceEqual(read.ToArray()), $"round {round}");
            }

            // And copied whole.
            using (var reader = new Lz4Stream(new MemoryStream(stream), CompressionMode.Decompress))
            using (var copy = new MemoryStream())
            {
                if (round % 2 == 0)
                {
                    reader.CopyTo(copy);
                }
                else
                {
                    await reader.CopyToAsync(copy, TestContext.Current.CancellationToken);
                }

                Assert.True(content.AsSpan().SequenceEqual(copy.ToArray()), $"round {round}, copied");
            }
        }
    }

    [Fact]
    public async Task ItsOwnStreamsReadBack()
    {
        Random random = new(13_000);
        byte[] data = Lz4BlockTests.Shaped(random, 5_000_000, 2);
        foreach (CompressionLevel level in Enum.GetValues<CompressionLevel>())
        {
            using var output = new MemoryStream();
            await using (var writer = new Lz4Stream(output, level, leaveOpen: true))
            {
                await writer.WriteAsync(data.AsMemory(0, 3_000_000), TestContext.Current.CancellationToken);
                await writer.FlushAsync(TestContext.Current.CancellationToken);
                writer.Write(data, 3_000_000, data.Length - 3_000_000);
            }

            using var reader = new Lz4Stream(new MemoryStream(output.ToArray()), CompressionMode.Decompress);
            using var copy = new MemoryStream();
            reader.CopyTo(copy);
            Assert.True(data.AsSpan().SequenceEqual(copy.ToArray()), level.ToString());
        }

        // Nothing written: an empty frame all the same.
        using var empty = new MemoryStream();
        new Lz4Stream(empty, CompressionMode.Compress, leaveOpen: true).Dispose();
        Assert.True(DecompressFrame(empty.ToArray()).Ended);
    }

    [Fact]
    public void ATruncatedOrInvalidStreamThrows()
    {
        byte[] frame = CompressFrame(new byte[100_000], Lz4FrameDecoderTests.Prefs(4, false, true, false, false, 1));
        using (var reader = new Lz4Stream(new MemoryStream(frame.AsSpan(0, frame.Length - 3).ToArray()), CompressionMode.Decompress))
        {
            Assert.Throws<InvalidDataException>(() => reader.CopyTo(Stream.Null));
        }

        byte[] corrupt = (byte[])frame.Clone();
        corrupt[^1] ^= 1;
        using (var reader = new Lz4Stream(new MemoryStream(corrupt), CompressionMode.Decompress))
        {
            InvalidDataException e = Assert.Throws<InvalidDataException>(() => reader.CopyTo(Stream.Null));
            Assert.Contains(nameof(Lz4Error.ContentChecksumInvalid), e.Message);
        }

        // A content of another size than the one set.
        using var output = new MemoryStream();
        var writer = new Lz4Stream(output, new Lz4FrameCompressionOptions { WriteContentSize = true });
        writer.SetSourceLength(10);
        writer.Write(new byte[9]);
        Assert.Throws<InvalidDataException>(writer.Dispose);
    }

    /// <summary>A stream that hands out at most a few bytes a read.</summary>
    private sealed class TrickleStream(byte[] data, int most) : MemoryStream(data)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, most));

        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, most)]);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, System.Threading.CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, most)], cancellationToken);
    }
}
