using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using ManagedCompressions.Brotli.Tests.Support;
using ManagedCompressions.Tests;
using Xunit;

namespace ManagedCompressions.Brotli.Tests;

/// <summary>
/// An encoder, a compressor or a stream one of whose allocations failed, used again once there is memory:
/// its buffers grow with the contents, and none may be thought larger than it is, and a stream one call of
/// which threw is not gone on with.
/// </summary>
public sealed class AfterOutOfMemoryTests
{
    /// <summary>The smallest window that compresses a block of 64 KiB: the tables take a few mebibytes at every quality.</summary>
    private const int Window = 16;

    /// <summary>
    /// What an encoder compresses before the memory runs out: its tables and its window are allocated, and
    /// what the next block needs first is more room for its commands.
    /// </summary>
    private static ReadOnlySpan<int> FirstPieces => [100, 1000, 1000];

    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    public Task An_encoder_whose_commands_had_no_room_writes_the_next_stream(int quality) =>
        Run(() =>
        {
            byte[] large = DataKinds.Generate("json", 60_000);
            byte[] output = new byte[BrotliCompressor.GetMaxCompressedLength(large.Length)];
            byte[] expected = Encode(new BrotliStreamEncoder(quality, Window), large, output).ToArray();
            Assert.Equal(large, NativeBrotli.Decompress(expected, large.Length).Output);
            var encoder = new BrotliStreamEncoder(quality, Window);
            int position = 0;
            foreach (int size in FirstPieces)
            {
                Assert.Equal(OperationStatus.Done, encoder.Compress(large.AsSpan(position, size), output, out _, out _, isFinalBlock: false));
                Assert.Equal(OperationStatus.Done, encoder.Flush(output, out _));
                position += size;
            }

            List<byte[]> neighbours = Neighbours();
            Assert.True(RunsOutOfMemory(0, () => encoder.Compress(large, output, out _, out _, isFinalBlock: true)));
            encoder.Reset();
            for (int i = 0; i < 2; i++)
            {
                Assert.True(expected.AsSpan().SequenceEqual(Encode(encoder, large, output)), $"q{quality}: another stream");
            }

            AssertIntact(neighbours);
        });

    /// <summary>The same encoder, handed by the pool from the stream that ran out of memory to the next ones.</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    public Task A_stream_that_ran_out_of_memory_leaves_the_next_one_a_whole_encoder(int quality) =>
        Run(() =>
        {
            byte[] large = DataKinds.Generate("json", 60_000);
            var stream = new BrotliCompressionStream(new MemoryStream(1 << 20), quality, Window, leaveOpen: true);
            int position = 0;
            foreach (int size in FirstPieces)
            {
                stream.Write(large, position, size);
                stream.Flush();
                position += size;
            }

            List<byte[]> neighbours = Neighbours();
            Assert.True(RunsOutOfMemory(0, () =>
            {
                // Twice, for the qualities that wait for a block of 64 KiB.
                stream.Write(large);
                stream.Write(large);
            }));
            try
            {
                stream.Dispose();
            }
            catch (InvalidOperationException)
            {
                // The encoder refuses to end what it cut short.
            }

            for (int i = 0; i < 2; i++)
            {
                var output = new MemoryStream();
                using (var next = new BrotliCompressionStream(output, quality, Window, leaveOpen: true))
                {
                    next.Write(large);
                }

                Assert.Equal(large, NativeBrotli.Decompress(output.ToArray(), large.Length).Output);
            }

            AssertIntact(neighbours);
        });

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    public Task A_compressor_whose_buffers_could_not_grow_compresses_the_next_content(int quality) =>
        Run(() =>
        {
            byte[] small = DataKinds.Generate("json", 1000);
            byte[] large = DataKinds.Generate("mixed", 60_000);
            byte[] expected = NativeBrotli.Compress(large, quality, Window);
            byte[] output = new byte[BrotliCompressor.GetMaxCompressedLength(large.Length)];
            int failures = 0;
            for (int kibibytes = 0; kibibytes < 1024; kibibytes += 32)
            {
                var compressor = new BrotliCompressor(quality, Window);
                Assert.Equal(OperationStatus.Done, compressor.Compress(small, output, out _, out _));
                failures += RunsOutOfMemory(kibibytes, () => compressor.Compress(large, output, out _, out _)) ? 1 : 0;
                for (int i = 0; i < 2; i++)
                {
                    Assert.Equal(OperationStatus.Done, compressor.Compress(large, output, out _, out int written));
                    Assert.True(expected.AsSpan().SequenceEqual(output.AsSpan(0, written)), $"q{quality}, {kibibytes} KiB left: not brotli's bytes");
                }
            }

            Assert.True(failures > 0, $"q{quality}: no failure");
        });

    /// <summary>
    /// What an encoder took, or wrote, before an allocation failed is lost to its caller: a stream that went on
    /// would lack it, or hold it twice, and be reported done.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    public Task An_encoder_that_ran_out_of_memory_refuses_to_go_on_until_Reset(int quality) =>
        Run(() =>
        {
            byte[] small = DataKinds.Generate("json", 1000);
            byte[] large = DataKinds.Generate("mixed", 150_000);
            byte[] output = new byte[BrotliCompressor.GetMaxCompressedLength(large.Length)];
            byte[] expected = Encode(new BrotliStreamEncoder(quality, Window), large, output).ToArray();
            Assert.Equal(large, NativeBrotli.Decompress(expected, large.Length).Output);

            // Qualities 0 and 1 compress straight into a destination with room, without an allocation.
            int room = quality <= 1 ? 1000 : output.Length;
            int failures = 0;
            for (int kibibytes = 0; kibibytes < 1024; kibibytes += 64)
            {
                var encoder = new BrotliStreamEncoder(quality, Window);
                Encode(encoder, small, output);
                if (RunsOutOfMemory(kibibytes, () => encoder.Compress(large, output.AsSpan(0, room), out _, out _, isFinalBlock: true)))
                {
                    failures++;
                    Assert.False(encoder.IsFinished);
                    Assert.Throws<InvalidOperationException>(() => encoder.Compress(large, output, out _, out _, isFinalBlock: true));
                    Assert.Throws<InvalidOperationException>(() => encoder.Compress([], output, out _, out _, isFinalBlock: false));
                    Assert.Throws<InvalidOperationException>(() => encoder.Compress([], output, out _, out _, isFinalBlock: true));
                    Assert.Throws<InvalidOperationException>(() => encoder.Flush(output, out _));
                }

                encoder.Reset();
                for (int i = 0; i < 2; i++)
                {
                    Assert.True(expected.AsSpan().SequenceEqual(Encode(encoder, large, output)), $"q{quality}, {kibibytes} KiB left: another stream");
                }
            }

            Assert.True(failures > 0, $"q{quality}: no failure");
        });

    /// <summary>
    /// What a decoder took of its source before an allocation failed is unknown to its caller, who would give
    /// it again. <see cref="BrotliStreamDecoder.Dispose"/> makes it whole as <see cref="BrotliStreamDecoder.Reset"/> does.
    /// </summary>
    [Theory]
    [InlineData(3)]
    [InlineData(700)]
    [InlineData(1 << 20)]
    public Task A_decoder_that_ran_out_of_memory_refuses_to_go_on_until_Reset(int pieces) =>
        Run(() =>
        {
            byte[] content = DataKinds.Generate("mixed", 400_000);
            byte[] stream = NativeBrotli.Compress(content, 5, 18);
            byte[] decoded = new byte[content.Length];
            int failures = 0;
            for (int kibibytes = 0; kibibytes < 1024; kibibytes += 64)
            {
                var decoder = new BrotliStreamDecoder();
                if (RunsOutOfMemory(kibibytes, () => Decode(decoder, stream, decoded, pieces)))
                {
                    failures++;
                    Assert.False(decoder.IsFinished);
                    Assert.Throws<InvalidOperationException>(() => decoder.Decompress(stream, decoded, out _, out _));
                    Assert.Throws<InvalidOperationException>(() => decoder.Decompress([], decoded, out _, out _));
                    if (failures % 2 == 0)
                    {
                        decoder.Dispose();
                    }
                }

                decoder.Reset();
                Assert.Equal(content.Length, Decode(decoder, stream, decoded, pieces));
                Assert.True(content.AsSpan().SequenceEqual(decoded), $"{kibibytes} KiB left: another content");
                decoder.Dispose();
            }

            Assert.True(failures > 0, "no failure");
        });

    /// <summary>
    /// The test in a limited heap, with a limit for each of the runtime's three: small objects, large ones, and
    /// pinned ones, which the codecs' buffers are. Under a single limit, what fills the last two leaves nothing
    /// to the first, and the runtime ends the process when a collection needs a region there and gets none.
    /// These limits take the place of the single one, and the process of the test inherits them.
    /// </summary>
    private static Task Run(Action body)
    {
        foreach ((string heap, int mebibytes) in ((string, int)[])[("SOH", 32), ("LOH", 32), ("POH", 64)])
        {
            Environment.SetEnvironmentVariable("DOTNET_GCHeapHardLimit" + heap, (mebibytes << 20).ToString("X", CultureInfo.InvariantCulture));
        }

        return LimitedHeap.Run(128, body);
    }

    /// <summary>
    /// Whether <paramref name="action"/> runs out of memory when the heap has some <paramref name="kibibytes"/>
    /// left. All of the memory is given back when this returns: a method of its own, as a local lives to the
    /// end of its method in Debug.
    /// </summary>
    private static bool RunsOutOfMemory(int kibibytes, Action action)
    {
        List<byte[]> ballast = LimitedHeap.LeaveOnly(kibibytes);
        bool failed = false;
        try
        {
            action();
        }
        catch (OutOfMemoryException)
        {
            failed = true;
        }

        ballast.Clear();
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        return failed;
    }

    /// <summary>Pinned arrays allocated after an encoder's buffers: what it writes past their end, it writes over them.</summary>
    private static List<byte[]> Neighbours()
    {
        var neighbours = new List<byte[]>();
        for (int i = 0; i < 64; i++)
        {
            byte[] neighbour = GC.AllocateUninitializedArray<byte>(8000, pinned: true);
            neighbour.AsSpan().Fill(0x5A);
            neighbours.Add(neighbour);
        }

        return neighbours;
    }

    private static void AssertIntact(List<byte[]> neighbours)
    {
        foreach (byte[] neighbour in neighbours)
        {
            Assert.False(neighbour.AsSpan().ContainsAnyExcept((byte)0x5A), "another array was written over");
        }
    }

    private static ReadOnlySpan<byte> Encode(BrotliStreamEncoder encoder, byte[] content, byte[] output)
    {
        Assert.Equal(OperationStatus.Done, encoder.Compress(content, output, out _, out int written, isFinalBlock: true));
        encoder.Reset();
        return output.AsSpan(0, written);
    }

    private static int Decode(BrotliStreamDecoder decoder, byte[] stream, byte[] output, int pieces)
    {
        int read = 0;
        int written = 0;
        while (true)
        {
            OperationStatus status = decoder.Decompress(
                stream.AsSpan(read, Math.Min(pieces, stream.Length - read)), output.AsSpan(written), out int consumed, out int count);
            Assert.True(status is OperationStatus.Done or OperationStatus.NeedMoreData);
            read += consumed;
            written += count;
            if (status == OperationStatus.Done)
            {
                return written;
            }
        }
    }
}
