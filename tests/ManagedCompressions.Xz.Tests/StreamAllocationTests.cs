using System;
using System.IO;
using System.IO.Compression;
using ManagedCompressions.Tests;
using Xunit;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// A ratchet: a new <see cref="XzStream"/> or <see cref="LzmaStream"/> allocates nothing but itself once the pool holds its codec and the
/// shared array pool its buffers, whatever the content's size, and the bounds below only ever go down.
/// The settings are those whose codec the pool keeps: a codec that holds more than the pool's limit is
/// left to the garbage collector, and the next stream makes its own.
/// </summary>
[Collection(nameof(PoolCollection))]
public sealed class StreamAllocationTests
{
    /// <summary>Bytes a new warm <see cref="XzStream"/> may allocate: the stream object. Never raise it.</summary>
    private const long MaxBytesPerXzStream = 112;

    /// <summary>Bytes a new warm <see cref="LzmaStream"/> may allocate: the stream object. Never raise it.</summary>
    private const long MaxBytesPerLzmaStream = 96;

    /// <summary>
    /// At <see cref="CompressionLevel.Optimal"/>, preset 6, the window and the trees take 9 bytes per byte
    /// of content: those of a content of 1 MiB are more than the pool keeps of the buffers that grow, and
    /// the next stream grows its own. The contents here stay under that.
    /// </summary>
    [Theory]
    [InlineData(CompressionLevel.Fastest, 1 << 10)]
    [InlineData(CompressionLevel.Fastest, 64 << 10)]
    [InlineData(CompressionLevel.Fastest, 4 << 20)]
    [InlineData(CompressionLevel.Optimal, 1 << 10)]
    [InlineData(CompressionLevel.Optimal, 64 << 10)]
    [InlineData(CompressionLevel.Optimal, 256 << 10)]
    public void A_new_compressing_stream_allocates_only_itself(CompressionLevel level, int size)
    {
        Assert.SkipWhen(TestBuild.Debug, "allocations are a property of the optimized build");
        byte[] data = StreamAllocations.Content(size);
        long xz = StreamAllocations.Compressing(s => new XzStream(s, level, leaveOpen: true), s => new XzStream(s, CompressionMode.Decompress, leaveOpen: true), data, 4);
        long lzma = StreamAllocations.Compressing(s => new LzmaStream(s, level, leaveOpen: true), s => new LzmaStream(s, CompressionMode.Decompress, leaveOpen: true), data, 4);
        Assert.True(xz <= MaxBytesPerXzStream && lzma <= MaxBytesPerLzmaStream, $"{level}, {size} bytes: {xz} bytes allocated per XzStream, {lzma} per LzmaStream");
    }

    /// <summary>The options object is the caller's, kept here from one stream to the next.</summary>
    [Theory]
    [InlineData(0, false, 1 << 10)]
    [InlineData(3, false, 64 << 10)]
    [InlineData(5, true, 64 << 10)]
    [InlineData(6, false, 256 << 10)]
    public void A_new_compressing_stream_with_options_allocates_only_itself(int preset, bool extreme, int size)
    {
        Assert.SkipWhen(TestBuild.Debug, "allocations are a property of the optimized build");
        byte[] data = StreamAllocations.Content(size);
        LzmaOptions options = LzmaOptions.FromPreset(preset, extreme);
        XzCompressionOptions xzOptions = extreme ? new() { Lzma2 = options, Check = XzCheck.Crc32 } : new() { Preset = preset };
        long xz = StreamAllocations.Compressing(s => new XzStream(s, xzOptions, leaveOpen: true), s => new XzStream(s, CompressionMode.Decompress, leaveOpen: true), data, 4);
        long lzma = StreamAllocations.Compressing(s => new LzmaStream(s, options, leaveOpen: true), s => new LzmaStream(s, CompressionMode.Decompress, leaveOpen: true), data, 4);
        Assert.True(xz <= MaxBytesPerXzStream && lzma <= MaxBytesPerLzmaStream, $"preset {preset}, {size} bytes: {xz} bytes allocated per XzStream, {lzma} per LzmaStream");
    }

    /// <summary>
    /// Streams of settings one apart from each other, in turn: each writes what an encoder of its own
    /// does, whatever the streams before it returned to the pool. Those with filters, blocks or threads
    /// take none from it.
    /// </summary>
    [Fact]
    public void A_stream_with_options_takes_an_encoder_of_its_settings_from_the_pool()
    {
        static LzmaOptions Lzma(Action<LzmaOptions> set)
        {
            LzmaOptions options = LzmaOptions.FromPreset(1);
            set(options);
            return options;
        }

        LzmaOptions[] lzma =
        [
            LzmaOptions.FromPreset(0),
            LzmaOptions.FromPreset(1),
            LzmaOptions.FromPreset(6),
            Lzma(o => o.DictionarySize = 4096),
            Lzma(o => o.LiteralContextBits = 0),
            Lzma(o => o.LiteralPositionBits = 1),
            Lzma(o => o.PositionBits = 0),
            Lzma(o => o.Mode = LzmaMode.Normal),
            Lzma(o => o.NiceLength = 8),
            Lzma(o => o.MatchFinder = LzmaMatchFinder.Bt3),
            Lzma(o => o.Depth = 1),
        ];
        var delta = new XzCompressionOptions { Preset = 1 };
        delta.Filters.Add(XzFilter.Delta(4));
        XzCompressionOptions[] xz =
        [
            .. Array.ConvertAll(lzma, o => new XzCompressionOptions { Lzma2 = o }),
            new() { Preset = 1 },
            new() { Preset = 1, Extreme = true },
            new() { Preset = 1, Check = XzCheck.None },
            new() { Preset = 1, Check = XzCheck.Sha256 },
            new() { Preset = 1, BlockSize = 50_000 },
            new() { Preset = 1, MaxDegreeOfParallelism = 2 },
            delta,
        ];
        byte[] data = StreamAllocations.Content(120_000);
        byte[][] expectedLzma = Array.ConvertAll(lzma, o => StreamAllocations.Compress(s => new LzmaStream(s, new LzmaEncoder(o), leaveOpen: true), data));
        byte[][] expectedXz = Array.ConvertAll(xz, o => StreamAllocations.Compress(s => new XzStream(s, new XzEncoder(o), leaveOpen: true), data));
        var random = new Random(8);
        for (int round = 0; round < 150; round++)
        {
            int i = random.Next(lzma.Length);
            Assert.True(expectedLzma[i].AsSpan().SequenceEqual(StreamAllocations.Compress(s => new LzmaStream(s, lzma[i], leaveOpen: true), data)), $"round {round}: lzma {i}");
            int k = random.Next(xz.Length);
            Assert.True(expectedXz[k].AsSpan().SequenceEqual(StreamAllocations.Compress(s => new XzStream(s, xz[k], leaveOpen: true), data)), $"round {round}: xz {k}");
        }
    }

    /// <summary>
    /// A stream refused for its underlying stream, null or that cannot be read, takes no codec from the
    /// pool: the decoder the stream before it put back is there for the stream after.
    /// </summary>
    [Fact]
    public void A_refused_stream_takes_no_codec_from_the_pool()
    {
        var xzOptions = new XzDecompressionOptions { MaxParallelMemory = 123_456_789 };
        var lzmaOptions = new XzDecompressionOptions { MaxDictionarySize = 123_456_789 };
        byte[] data = StreamAllocations.Content(1 << 10);
        Check(s => new XzStream(s, xzOptions), StreamAllocations.Compress(s => new XzStream(s, CompressionLevel.Fastest, leaveOpen: true), data));
        Check(s => new LzmaStream(s, lzmaOptions), StreamAllocations.Compress(s => new LzmaStream(s, CompressionLevel.Fastest, leaveOpen: true), data));

        static void Check(Func<Stream, Stream> open, byte[] file)
        {
            object kept;
            using (Stream first = open(new MemoryStream(file)))
            {
                first.CopyTo(Stream.Null);
                kept = Decoder(first);
            }

            var unreadable = new MemoryStream(file);
            unreadable.Dispose();
            Assert.Throws<ArgumentException>(() => open(unreadable));
            Assert.Throws<ArgumentNullException>(() => open(null!));
            using Stream next = open(new MemoryStream(file));
            Assert.Same(kept, Decoder(next));
        }

        static object Decoder(Stream stream) =>
            stream.GetType().GetField("_decoder", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(stream)!;
    }

    [Theory]
    [InlineData(CompressionLevel.Fastest, 1 << 10)]
    [InlineData(CompressionLevel.Fastest, 64 << 10)]
    [InlineData(CompressionLevel.Fastest, 4 << 20)]
    [InlineData(CompressionLevel.Optimal, 64 << 10)]
    [InlineData(CompressionLevel.Optimal, 1 << 20)]
    public void A_new_decompressing_stream_allocates_only_itself(CompressionLevel level, int size)
    {
        Assert.SkipWhen(TestBuild.Debug, "allocations are a property of the optimized build");
        byte[] data = StreamAllocations.Content(size);
        byte[] file = StreamAllocations.Compress(s => new XzStream(s, level, leaveOpen: true), data);
        long xz = StreamAllocations.Decompressing(s => new XzStream(s, CompressionMode.Decompress, leaveOpen: true), file, data, 4);
        file = StreamAllocations.Compress(s => new LzmaStream(s, level, leaveOpen: true), data);
        long lzma = StreamAllocations.Decompressing(s => new LzmaStream(s, CompressionMode.Decompress, leaveOpen: true), file, data, 4);
        Assert.True(xz <= MaxBytesPerXzStream && lzma <= MaxBytesPerLzmaStream, $"{level}, {size} bytes: {xz} bytes allocated per XzStream, {lzma} per LzmaStream");
    }
}
