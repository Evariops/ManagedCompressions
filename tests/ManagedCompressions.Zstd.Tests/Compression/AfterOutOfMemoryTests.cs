using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ManagedCompressions.Tests;
using ManagedCompressions.Zstd.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zstd.Tests.Compression;

/// <summary>
/// A compressor or an encoder one of whose allocations failed, used again once there is memory: its
/// buffers grow with the contents, and none may be thought larger than it is.
/// </summary>
public sealed class AfterOutOfMemoryTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(6)]
    [InlineData(16)]
    public Task A_compressor_whose_buffers_could_not_grow_compresses_the_next_content(int level) =>
        LimitedHeap.Run(96, () =>
        {
            byte[] small = DataKinds.Generate("json", 1000, 1);
            byte[] large = DataKinds.Generate("mixed", 128 << 10, 2);
            byte[] output = new byte[ZstdCompressor.GetMaxCompressedLength(large.Length)];
            byte[] decoded = new byte[large.Length];
            var decompressor = new ZstdDecompressor();
            int failures = 0;
            for (int kibibytes = 0; kibibytes < 1600; kibibytes += 32)
            {
                var compressor = new ZstdCompressor(level);
                Assert.Equal(OperationStatus.Done, compressor.Compress(small, output, out _, out _));
                List<byte[]>? ballast = LimitedHeap.LeaveOnly(kibibytes);
                try
                {
                    compressor.Compress(large, output, out _, out _);
                }
                catch (OutOfMemoryException)
                {
                    failures++;
                }

                GC.KeepAlive(ballast);
                ballast = null;
                GC.Collect();
                for (int i = 0; i < 2; i++)
                {
                    Assert.Equal(OperationStatus.Done, compressor.Compress(large, output, out _, out int written));
                    Assert.Equal(OperationStatus.Done, decompressor.Decompress(output.AsSpan(0, written), decoded, out _, out int size));
                    Assert.True(large.AsSpan().SequenceEqual(decoded.AsSpan(0, size)), $"L{level}, {kibibytes} KiB left: another content");
                }
            }

            Assert.True(failures > 5, $"L{level}: {failures} failures");
        });

    /// <summary>
    /// What the encoder gathered, or wrote, before an allocation failed is lost to its caller: a frame that
    /// went on without it would lack it, or hold it twice, and be reported done.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(16)]
    public Task An_encoder_that_ran_out_of_memory_refuses_to_go_on_until_Reset(int level) =>
        LimitedHeap.Run(96, () =>
        {
            byte[] small = DataKinds.Generate("json", 1000, 1);
            byte[] large = DataKinds.Generate("mixed", 400_000, 2);
            byte[] output = new byte[ZstdCompressor.GetMaxCompressedLength(large.Length)];
            byte[] decoded = new byte[large.Length];
            var decompressor = new ZstdDecompressor();
            int failures = 0;
            for (int kibibytes = 0; kibibytes < 3200; kibibytes += 64)
            {
                var encoder = new ZstdEncoder(new ZstdCompressionOptions { Level = level, WindowLog = 18, AppendChecksum = true });
                Stream(encoder, small, output);
                List<byte[]>? ballast = LimitedHeap.LeaveOnly(kibibytes);
                bool failed = false;
                try
                {
                    Stream(encoder, large, output);
                }
                catch (OutOfMemoryException)
                {
                    failed = true;
                    failures++;
                }

                GC.KeepAlive(ballast);
                ballast = null;
                GC.Collect();
                if (failed)
                {
                    Assert.Throws<InvalidOperationException>(() => encoder.Compress(large, output, out _, out _, isFinalBlock: false));
                    Assert.Throws<InvalidOperationException>(() => encoder.Compress([], output, out _, out _, isFinalBlock: false));
                    Assert.Throws<InvalidOperationException>(() => encoder.Compress([], output, out _, out _, isFinalBlock: true));
                    Assert.Throws<InvalidOperationException>(() => encoder.Flush(output, out _));
                    encoder.Reset();
                }

                for (int i = 0; i < 2; i++)
                {
                    int written = Stream(encoder, large, output);
                    Assert.Equal(OperationStatus.Done, decompressor.Decompress(output.AsSpan(0, written), decoded, out _, out int size));
                    Assert.True(large.AsSpan().SequenceEqual(decoded.AsSpan(0, size)), $"L{level}, {kibibytes} KiB left: another content");
                }
            }

            Assert.True(failures > 5, $"L{level}: {failures} failures");
        });

    /// <summary>The jobs' compressors are kept from one call to the next, one whose allocation failed among them.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public Task Jobs_whose_compressors_could_not_grow_leave_the_next_call_right(int level) =>
        LimitedHeap.Run(96, () =>
        {
            byte[] small = DataKinds.Generate("json", 600_000, 1);
            byte[] large = DataKinds.Generate("mixed", 2_500_000, 2);
            byte[] output = new byte[ZstdCompressor.GetMaxCompressedLength(large.Length)];
            byte[] decoded = new byte[large.Length];
            var decompressor = new ZstdDecompressor();
            int failures = 0;
            for (int kibibytes = 256; kibibytes < 4096; kibibytes += 128)
            {
                var compressor = new ZstdCompressor(level);
                List<byte[]>? ballast = LimitedHeap.LeaveOnly(kibibytes);
                try
                {
                    Compress(compressor, large, output);
                }
                catch (OutOfMemoryException)
                {
                    failures++;
                }

                GC.KeepAlive(ballast);
                ballast = null;
                GC.Collect();
                foreach (byte[] content in (byte[][])[large, small, large])
                {
                    int written = Compress(compressor, content, output);
                    Assert.Equal(OperationStatus.Done, decompressor.Decompress(output.AsSpan(0, written), decoded, out _, out int size));
                    Assert.True(content.AsSpan().SequenceEqual(decoded.AsSpan(0, size)), $"L{level}, {kibibytes} KiB left: another content");
                }
            }

            Assert.True(failures > 5, $"L{level}: {failures} failures");
        });

    [Theory]
    [InlineData(3)]
    [InlineData(700)]
    [InlineData(1 << 20)]
    public Task A_decoder_that_ran_out_of_memory_refuses_to_go_on_until_Reset(int pieces) =>
        LimitedHeap.Run(96, () =>
        {
            byte[] content = DataKinds.Generate("mixed", 400_000, 3);
            byte[] output = new byte[ZstdCompressor.GetMaxCompressedLength(content.Length)];
            byte[] frame = output.AsSpan(0, Stream(new ZstdEncoder(new ZstdCompressionOptions { Level = 3, AppendChecksum = true }), content, output)).ToArray();
            byte[] decoded = new byte[content.Length];
            int failures = 0;
            for (int kibibytes = 0; kibibytes < 2600; kibibytes += 64)
            {
                var decoder = new ZstdDecoder();
                List<byte[]>? ballast = LimitedHeap.LeaveOnly(kibibytes);
                bool failed = false;
                try
                {
                    Decode(decoder, frame, decoded, pieces);
                }
                catch (OutOfMemoryException)
                {
                    failed = true;
                    failures++;
                }

                GC.KeepAlive(ballast);
                ballast = null;
                GC.Collect();
                if (failed)
                {
                    Assert.Throws<InvalidOperationException>(() => decoder.Decompress(frame, decoded, out _, out _));
                    Assert.Throws<InvalidOperationException>(() => decoder.Decompress([], decoded, out _, out _));
                    decoder.Reset();
                }

                Assert.Equal(content.Length, Decode(decoder, frame, decoded, pieces));
                Assert.True(content.AsSpan().SequenceEqual(decoded), $"{kibibytes} KiB left: another content");
            }

            Assert.True(failures > 5, $"{failures} failures");
        });

    /// <summary>
    /// The frame of <paramref name="content"/>, in pieces, most of its blocks too large for the room each call
    /// gives. Allocates nothing of its own: what throws is the encoder.
    /// </summary>
    private static int Stream(ZstdEncoder encoder, byte[] content, byte[] output)
    {
        int written = 0;
        int read = 0;
        while (true)
        {
            int size = Math.Min(70_000, content.Length - read);
            bool final = read + size == content.Length;
            OperationStatus status = encoder.Compress(
                content.AsSpan(read, size), output.AsSpan(written, Math.Min(30_000, output.Length - written)), out int consumed, out int count, final);
            Assert.True(status is OperationStatus.Done or OperationStatus.DestinationTooSmall);
            read += consumed;
            written += count;
            if (final && status == OperationStatus.Done)
            {
                return written;
            }
        }
    }

    private static int Decode(ZstdDecoder decoder, byte[] frame, byte[] output, int pieces)
    {
        int read = 0;
        int written = 0;
        while (true)
        {
            OperationStatus status = decoder.Decompress(
                frame.AsSpan(read, Math.Min(pieces, frame.Length - read)), output.AsSpan(written), out int consumed, out int count);
            Assert.True(status is OperationStatus.Done or OperationStatus.NeedMoreData);
            read += consumed;
            written += count;
            if (status == OperationStatus.Done)
            {
                return written;
            }
        }
    }

    private static int Compress(ZstdCompressor compressor, byte[] content, byte[] output) =>
        compressor.CompressAsync(content, output, 3, CancellationToken.None).AsTask().GetAwaiter().GetResult();
}
