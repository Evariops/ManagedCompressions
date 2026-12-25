using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using ManagedCompressions.Zlib.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>
/// <see cref="ZlibCompressor"/>'s guarantee: every stream it writes, at every level, strategy, window and
/// memory level, in the three formats, decodes back to its content through zlib-ng, through .NET's
/// streams and through <see cref="ZlibDecompressor"/>; it holds complete codes only and no match past
/// its window; it fits <see cref="ZlibCompressor.GetMaxCompressedLength"/>, and is refused whole by a
/// destination one byte short.
/// </summary>
public sealed class CompressorTests
{
    private static readonly ZlibFormat[] Formats = [ZlibFormat.Deflate, ZlibFormat.Zlib, ZlibFormat.Gzip];

    public static TheoryData<int, int> LevelsAndStrategies()
    {
        TheoryData<int, int> cases = [];
        for (int level = 0; level <= 9; level++)
        {
            for (int strategy = 0; strategy <= 4; strategy++)
            {
                if (strategy == 0 || level is 1 or 6 or 9)
                {
                    cases.Add(level, strategy);
                }
            }
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(LevelsAndStrategies))]
    public void Every_stream_decodes_back_through_zlib_ng_and_dotnet(int level, int strategy)
    {
        var random = new Random(level * 31 + strategy);
        foreach (ZlibFormat format in Formats)
        {
            foreach (string kind in DataKinds.All)
            {
                foreach (int size in new[] { 0, 1, 2, 3, 7, 100, 1000, 33_000, 70_000, 300_000 })
                {
                    byte[] data = DataKinds.Generate(kind, size, random.Next());
                    int windowLog = random.Next(3) == 0 ? 8 + random.Next(8) : 15;
                    var options = new ZlibCompressionOptions { Level = level, Strategy = (ZlibStrategy)strategy, WindowLog = windowLog, MemoryLevel = random.Next(4) == 0 ? 1 + random.Next(9) : 0 };
                    string what = $"{format} l{level} {options.Strategy} w{windowLog} m{options.MemoryLevel} {kind} {size}";
                    byte[] stream = Compress(new ZlibCompressor(options, format), data, what);
                    Verify(stream, data, format, windowLog, what);
                }
            }
        }
    }

    [Fact]
    public void The_bound_holds_for_every_parameter()
    {
        var random = new Random(4242);
        foreach (ZlibFormat format in Formats)
        {
            foreach (string kind in new[] { "incompressible", "random64", "mixed" })
            {
                foreach (int size in new[] { 0, 1, 10, 1000, 65_535, 65_536, 200_000 })
                {
                    byte[] data = DataKinds.Generate(kind, size, random.Next());
                    int bound = ZlibCompressor.GetMaxCompressedLength(size, format);
                    for (int level = 0; level <= 9; level++)
                    {
                        foreach (ZlibStrategy strategy in Enum.GetValues<ZlibStrategy>())
                        {
                            var options = new ZlibCompressionOptions { Level = level, Strategy = strategy, MemoryLevel = 1 + random.Next(9), WindowLog = 8 + random.Next(8) };
                            byte[] destination = new byte[bound];
                            Assert.True(new ZlibCompressor(options, format).TryCompress(data, destination, out int written), $"{format} l{level} {strategy} {kind} {size}: over the bound {bound}");
                            Assert.True(written <= bound);
                        }
                    }
                }
            }
        }
    }

    [Fact]
    public void A_destination_one_byte_short_is_refused_whole()
    {
        var random = new Random(99);
        foreach (ZlibFormat format in Formats)
        {
            for (int trial = 0; trial < 200; trial++)
            {
                byte[] data = DataKinds.Generate(DataKinds.All[random.Next(DataKinds.All.Length)], random.Next(4) == 0 ? random.Next(100) : random.Next(100_000), random.Next());
                var compressor = new ZlibCompressor(random.Next(10), format);
                byte[] stream = Compress(compressor, data, $"trial {trial}");
                byte[] exact = new byte[stream.Length];
                Assert.Equal(OperationStatus.Done, compressor.Compress(data, exact, out int consumed, out int written));
                Assert.Equal(data.Length, consumed);
                Assert.Equal(stream.Length, written);
                Assert.True(stream.AsSpan().SequenceEqual(exact));

                byte[] shorter = new byte[stream.Length - 1];
                Assert.Equal(OperationStatus.DestinationTooSmall, compressor.Compress(data, shorter, out consumed, out written));
                Assert.Equal(0, consumed);
                Assert.Equal(0, written);
                Assert.False(compressor.TryCompress(data, shorter, out written));
                Assert.Equal(0, written);
            }
        }
    }

    [Fact]
    public void The_wrappers_hold_what_the_RFCs_say()
    {
        byte[] data = DataKinds.Generate("text", 5000, 3);
        for (int level = 0; level <= 9; level++)
        {
            for (int windowLog = 8; windowLog <= 15; windowLog++)
            {
                byte[] zlib = Compress(new ZlibCompressor(level, ZlibFormat.Zlib, windowLog), data, "zlib");
                Assert.Equal((windowLog - 8) << 4 | 8, zlib[0]);
                Assert.Equal(0, ((zlib[0] << 8) | zlib[1]) % 31);
                Assert.Equal(0, zlib[1] & 0x20);
                Assert.Equal(level < 2 ? 0 : level < 6 ? 1 : level == 6 ? 2 : 3, zlib[1] >> 6);
                Assert.Equal(Adler(data), BinaryPrimitives.ReadUInt32BigEndian(zlib.AsSpan(zlib.Length - 4)));
            }

            byte[] gzip = Compress(new ZlibCompressor(level, ZlibFormat.Gzip), data, "gzip");
            Assert.Equal([0x1F, 0x8B, 8, 0, 0, 0, 0, 0], gzip[..8]);
            Assert.Equal(level == 9 ? 2 : level == 1 ? 4 : 0, gzip[8]);
            Assert.Equal(255, gzip[9]);
            Assert.Equal(System.IO.Hashing.Crc32.HashToUInt32(data), BinaryPrimitives.ReadUInt32LittleEndian(gzip.AsSpan(gzip.Length - 8)));
            Assert.Equal((uint)data.Length, BinaryPrimitives.ReadUInt32LittleEndian(gzip.AsSpan(gzip.Length - 4)));
        }
    }

    /// <summary>
    /// <see cref="ZlibStrategy.Filtered"/> takes no match below six bytes, at any level: of a content whose
    /// longest repetition has five, it writes what <see cref="ZlibStrategy.HuffmanOnly"/> writes.
    /// </summary>
    [Fact]
    public void Filtered_takes_no_short_match()
    {
        // Noise below 128, and here and there 3 to 5 bytes of the content before, between two bytes from 128
        // that no repetition near can run on through.
        var random = new Random(1);
        byte[] data = new byte[40_000];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)random.Next(128);
        }

        byte edge = 0;
        for (int at = 1000; at < data.Length - 8; at += 20)
        {
            int length = 3 + random.Next(3);
            data.AsSpan(at - 2 - random.Next(900) - length, length).CopyTo(data.AsSpan(at));
            data[at - 1] = (byte)(128 | edge++);
            data[at + length] = (byte)(128 | edge++);
        }

        for (int level = 1; level <= 9; level++)
        {
            byte[] literals = Compress(new ZlibCompressor(new ZlibCompressionOptions { Level = level, Strategy = ZlibStrategy.HuffmanOnly }, ZlibFormat.Deflate), data, $"l{level}");
            byte[] filtered = Compress(new ZlibCompressor(new ZlibCompressionOptions { Level = level, Strategy = ZlibStrategy.Filtered }, ZlibFormat.Deflate), data, $"l{level}");
            Assert.True(filtered.AsSpan().SequenceEqual(literals), $"l{level}: {filtered.Length} bytes, {literals.Length} without a match");
        }
    }

    [Fact]
    public void The_parameters_are_checked()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ZlibCompressor(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ZlibCompressor(10));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ZlibCompressor(6, (ZlibFormat)3));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ZlibCompressor(6, ZlibFormat.Zlib, 7));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ZlibCompressor(6, ZlibFormat.Zlib, 16));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ZlibCompressor(6, ZlibFormat.Zlib, 15, (ZlibStrategy)5));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ZlibCompressionOptions { MemoryLevel = 10 });
        Assert.Throws<ArgumentNullException>(() => new ZlibCompressor(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => ZlibCompressor.GetMaxCompressedLength(-1));
        var compressor = new ZlibCompressor(new ZlibCompressionOptions { Level = 3, WindowLog = 12, MemoryLevel = 4, Strategy = ZlibStrategy.Filtered }, ZlibFormat.Gzip);
        Assert.Equal((3, 12, 4, ZlibStrategy.Filtered, ZlibFormat.Gzip), (compressor.Level, compressor.WindowLog, compressor.MemoryLevel, compressor.Strategy, compressor.Format));
        Assert.Equal(8, new ZlibCompressor().MemoryLevel);
    }

    /// <summary>The stream into the bound: it fits, and the call says so.</summary>
    internal static byte[] Compress(ZlibCompressor compressor, byte[] data, string what)
    {
        byte[] destination = new byte[ZlibCompressor.GetMaxCompressedLength(data.Length, compressor.Format)];
        OperationStatus status = compressor.Compress(data, destination, out int consumed, out int written);
        Assert.True(status == OperationStatus.Done && consumed == data.Length, $"{what}: {status}");
        return destination.AsSpan(0, written).ToArray();
    }

    /// <summary>
    /// The stream decodes to <paramref name="data"/> through zlib-ng, .NET's stream of the format and the
    /// one-shot decoder, and its DEFLATE data passes the audit.
    /// </summary>
    internal static void Verify(byte[] stream, byte[] data, ZlibFormat format, int windowLog, string what)
    {
        var native = Oracle.Expected(stream, data.Length, format);
        Assert.True(native.Status == OperationStatus.Done && native.Consumed == stream.Length && data.AsSpan().SequenceEqual(native.Content), $"{what}: zlib-ng {native.Status} {native.Error}");

        using (Stream reader = format switch
        {
            ZlibFormat.Deflate => new DeflateStream(new MemoryStream(stream), CompressionMode.Decompress),
            ZlibFormat.Zlib => new ZLibStream(new MemoryStream(stream), CompressionMode.Decompress),
            _ => new GZipStream(new MemoryStream(stream), CompressionMode.Decompress),
        })
        {
            var content = new MemoryStream();
            reader.CopyTo(content);
            Assert.True(data.AsSpan().SequenceEqual(content.ToArray()), $"{what}: .NET's stream reads otherwise");
        }

        byte[] decoded = new byte[data.Length];
        Assert.True(new ZlibDecompressor(format).TryDecompress(stream, decoded, out int written) && written == data.Length && data.AsSpan().SequenceEqual(decoded), $"{what}: the decompressor reads otherwise");

        int header = format switch
        {
            ZlibFormat.Zlib => 2,
            ZlibFormat.Gzip => 10,
            _ => 0,
        };
        int trailer = format switch
        {
            ZlibFormat.Zlib => 4,
            ZlibFormat.Gzip => 8,
            _ => 0,
        };
        DeflateAudit.Report report = DeflateAudit.Check(stream.AsSpan(header, stream.Length - header - trailer), data, windowLog);
        Assert.Equal(stream.Length - header - trailer, report.Size);
    }

    private static uint Adler(byte[] data)
    {
        uint a = 1, b = 0;
        foreach (byte value in data)
        {
            a = (a + value) % 65521;
            b = (b + a) % 65521;
        }

        return (b << 16) | a;
    }
}
