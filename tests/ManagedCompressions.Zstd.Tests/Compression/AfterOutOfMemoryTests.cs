using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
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
    /// <summary>
    /// In one frame, and in the jobs of <see cref="ZstdCompressor.CompressAsync"/>, whose compressors are kept
    /// from one call to the next: here one after the other on this thread, as the runtime itself ends the
    /// process when its thread pool has no memory.
    /// </summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(3, false)]
    [InlineData(6, false)]
    [InlineData(16, false)]
    [InlineData(1, true)]
    [InlineData(3, true)]
    [InlineData(16, true)]
    public Task A_compressor_whose_buffers_could_not_grow_compresses_the_next_content(int level, bool jobs) =>
        Run(() =>
        {
            byte[] small = DataKinds.Generate("json", 1000, 1);
            byte[] large = DataKinds.Generate("mixed", jobs ? 1_300_000 : 128 << 10, 2);
            byte[] output = new byte[ZstdCompressor.GetMaxCompressedLength(large.Length)];
            byte[] decoded = new byte[large.Length];
            var decompressor = new ZstdDecompressor();
            int failures = 0;
            for (int kibibytes = 0; kibibytes < 1600; kibibytes += 32)
            {
                var compressor = new ZstdCompressor(level, jobs ? 18 : 0) { JobSizeOverride = ZstdCompressor.MinJobsSourceSize };
                Assert.Equal(OperationStatus.Done, compressor.Compress(small, output, out _, out _));
                List<byte[]> ballast = LimitedHeap.LeaveOnly(kibibytes);
                try
                {
                    Compress(compressor, large, output, out _);
                }
                catch (OutOfMemoryException)
                {
                    failures++;
                }

                // Emptied, as a local lives to the end of its method in Debug; and the memory given back, as what
                // the heap keeps counts against its limit.
                ballast.Clear();
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                for (int i = 0; i < 2; i++)
                {
                    Assert.Equal(OperationStatus.Done, Compress(compressor, large, output, out int written));
                    Assert.Equal(OperationStatus.Done, decompressor.Decompress(output.AsSpan(0, written), decoded, out _, out int size));
                    Assert.True(large.AsSpan().SequenceEqual(decoded.AsSpan(0, size)), $"L{level}, {kibibytes} KiB left: another content");
                }
            }

            Assert.True(failures > 5, $"L{level}: {failures} failures");

            OperationStatus Compress(ZstdCompressor compressor, byte[] source, byte[] destination, out int written) =>
                jobs ? compressor.CompressInJobs(source, destination, out written) : compressor.Compress(source, destination, out _, out written);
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
        Run(() =>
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
                List<byte[]> ballast = LimitedHeap.LeaveOnly(kibibytes);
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

                // Emptied, as a local lives to the end of its method in Debug; and the memory given back, as what
                // the heap keeps counts against its limit.
                ballast.Clear();
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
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

    [Theory]
    [InlineData(3)]
    [InlineData(700)]
    [InlineData(1 << 20)]
    public Task A_decoder_that_ran_out_of_memory_refuses_to_go_on_until_Reset(int pieces) =>
        Run(() =>
        {
            byte[] content = DataKinds.Generate("mixed", 400_000, 3);
            byte[] output = new byte[ZstdCompressor.GetMaxCompressedLength(content.Length)];
            byte[] frame = output.AsSpan(0, Stream(new ZstdEncoder(new ZstdCompressionOptions { Level = 3, AppendChecksum = true }), content, output)).ToArray();
            byte[] decoded = new byte[content.Length];
            int failures = 0;
            for (int kibibytes = 0; kibibytes < 2600; kibibytes += 64)
            {
                var decoder = new ZstdDecoder();
                List<byte[]> ballast = LimitedHeap.LeaveOnly(kibibytes);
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

                // Emptied, as a local lives to the end of its method in Debug; and the memory given back, as what
                // the heap keeps counts against its limit.
                ballast.Clear();
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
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
    /// The window grows with the content: a frame that begins in memory enough, and needs a larger window
    /// once there is none. The decoder goes no further, and decodes the next frame as a new one does, in the
    /// window it has or in a larger one.
    /// </summary>
    [Fact]
    public Task A_decoder_whose_window_could_not_grow_decodes_the_next_frame() =>
        Run(() =>
        {
            byte[] small = DataKinds.Generate("json", 1000, 1);
            byte[] large = DataKinds.Generate("mixed", 1_500_000, 3);
            byte[] output = new byte[ZstdCompressor.GetMaxCompressedLength(large.Length)];
            byte[] frame = output.AsSpan(0, Stream(new ZstdEncoder(new ZstdCompressionOptions { Level = 1, WindowLog = 21, AppendChecksum = true }), large, output)).ToArray();
            byte[] smallFrame = output.AsSpan(0, Stream(new ZstdEncoder(new ZstdCompressionOptions { Level = 1, WindowLog = 21 }), small, output)).ToArray();
            byte[] decoded = new byte[large.Length];
            var windows = new HashSet<long>();
            for (int kibibytes = 0; kibibytes < 2400; kibibytes += 80)
            {
                var decoder = new ZstdDecoder();
                int start = frame.Length * (1 + (kibibytes / 80 % 4)) / 10;
                Assert.Equal(OperationStatus.NeedMoreData, decoder.Decompress(frame.AsSpan(0, start), decoded, out _, out int written));
                List<byte[]> ballast = LimitedHeap.LeaveOnly(kibibytes);
                bool failed = false;
                try
                {
                    decoder.Decompress(frame.AsSpan(start), decoded.AsSpan(written), out _, out _);
                }
                catch (OutOfMemoryException)
                {
                    failed = true;
                }

                // Emptied, as a local lives to the end of its method in Debug; and the memory given back, as what
                // the heap keeps counts against its limit.
                ballast.Clear();
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                if (failed)
                {
                    windows.Add(decoder.RetainedBytes);
                    Assert.Throws<InvalidOperationException>(() => decoder.Decompress(frame.AsSpan(start), decoded, out _, out _));
                }

                decoder.Reset();
                Assert.Equal(small.Length, Decode(decoder, smallFrame, decoded, 1 << 20));
                Assert.True(small.AsSpan().SequenceEqual(decoded.AsSpan(0, small.Length)), $"{kibibytes} KiB left: another small content");
                Assert.Equal(large.Length, Decode(decoder, frame, decoded, 1 << 20));
                Assert.True(large.AsSpan().SequenceEqual(decoded), $"{kibibytes} KiB left: another content");
            }

            Assert.True(windows.Count >= 3, $"failures from windows of {string.Join(", ", windows)} bytes");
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
}
