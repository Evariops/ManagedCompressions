using System;
using System.Buffers;
using System.Collections.Generic;
using ManagedCompressions.Zlib.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>
/// <see cref="ZlibCompressor"/> against zlib-ng 2.2.5's <c>deflate(Z_FINISH)</c> on a new stream: the
/// same bytes at every level, strategy, window and memory level, in the three formats, into the bound and
/// into less room.
/// </summary>
public sealed class CompressorTests
{
    private static readonly int[] Sizes = [0, 1, 2, 3, 4, 5, 100, 1000, 33_000, 70_000, 300_000];

    public static TheoryData<ZlibFormat, int> FormatsAndLevels()
    {
        TheoryData<ZlibFormat, int> cases = [];
        foreach (ZlibFormat format in new[] { ZlibFormat.Deflate, ZlibFormat.Zlib, ZlibFormat.Gzip })
        {
            for (int level = 0; level <= 9; level++)
            {
                cases.Add(format, level);
            }
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(FormatsAndLevels))]
    public void WritesZlibNgsBytesAtEveryLevel(ZlibFormat format, int level)
    {
        var compressor = new ZlibCompressor(level, format);
        foreach (string kind in DataKinds.All)
        {
            foreach (int size in Sizes)
            {
                Check(compressor, DataKinds.Generate(kind, size), $"{kind} {size}");
            }
        }
    }

    public static TheoryData<ZlibStrategy, int> StrategiesAndLevels()
    {
        TheoryData<ZlibStrategy, int> cases = [];
        foreach (ZlibStrategy strategy in new[] { ZlibStrategy.Filtered, ZlibStrategy.HuffmanOnly, ZlibStrategy.RunLengthEncoding, ZlibStrategy.Fixed })
        {
            foreach (int level in new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 })
            {
                cases.Add(strategy, level);
            }
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(StrategiesAndLevels))]
    public void WritesZlibNgsBytesWithEveryStrategy(ZlibStrategy strategy, int level)
    {
        var compressor = new ZlibCompressor(level, ZlibFormat.Zlib, strategy: strategy);
        foreach (string kind in DataKinds.All)
        {
            foreach (int size in new[] { 0, 1, 4, 1000, 70_000, 300_000 })
            {
                Check(compressor, DataKinds.Generate(kind, size, 7), $"{kind} {size}");
            }
        }
    }

    public static IEnumerable<TheoryDataRow<int, int>> WindowsAndMemoryLevels()
    {
        for (int windowLog = ZlibCompressor.MinWindowLog; windowLog <= ZlibCompressor.MaxWindowLog; windowLog++)
        {
            for (int memLevel = 1; memLevel <= 9; memLevel++)
            {
                yield return new(windowLog, memLevel);
            }
        }
    }

    [Theory]
    [MemberData(nameof(WindowsAndMemoryLevels))]
    public void WritesZlibNgsBytesWithEveryWindowAndMemoryLevel(int windowLog, int memLevel)
    {
        foreach (ZlibFormat format in new[] { ZlibFormat.Deflate, ZlibFormat.Zlib, ZlibFormat.Gzip })
        {
            foreach (int level in new[] { 0, 1, 2, 4, 6, 8, 9 })
            {
                var options = new ZlibCompressionOptions { Level = level, WindowLog = windowLog, MemoryLevel = memLevel };
                var compressor = new ZlibCompressor(options, format);
                foreach (string kind in new[] { "text", "mixed", "repeats", "incompressible" })
                {
                    foreach (int size in new[] { 0, 3, 600, 5000, 140_000 })
                    {
                        Check(compressor, DataKinds.Generate(kind, size, windowLog * 10 + memLevel), $"{format} l{level} {kind} {size}");
                    }
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(FormatsAndLevels))]
    public void FitsOrRefusesAsZlibNgInLessRoom(ZlibFormat format, int level)
    {
        var compressor = new ZlibCompressor(level, format);
        var random = new Random(level * 31 + (int)format);
        foreach (string kind in new[] { "text", "incompressible", "zeros", "json" })
        {
            foreach (int size in new[] { 0, 10, 3000, 70_000, 200_000 })
            {
                byte[] data = DataKinds.Generate(kind, size, size);
                int bound = ZlibCompressor.GetMaxCompressedLength(size, format);
                byte[] exact = NativeZlib.TryCompress(data, level, format, 15, level == 0 ? 7 : 8, 0, bound)!;
                var capacities = new List<int> { exact.Length, exact.Length - 1, exact.Length + 1, 1, 0, bound - 1 };
                for (int i = 0; i < 6; i++)
                {
                    capacities.Add(random.Next(bound + 1));
                }

                foreach (int capacity in capacities)
                {
                    if (capacity < 0)
                    {
                        continue;
                    }

                    Check(compressor, data, $"{kind} {size} into {capacity}", capacity);
                }
            }
        }
    }

    [Fact]
    public void TheBoundIsDotNets()
    {
        foreach (int n in new[] { 0, 1, 7, 8, 63, 64, 100, 1000, 65_535, 65_536, 1_000_000, int.MaxValue / 2 })
        {
            long zlib = n == 0 ? 13 : n + ((n + 7L) >> 3) + ((n + 63L) >> 6) + 11;
            Assert.Equal(zlib, NativeZlib.Bound(n, ZlibFormat.Zlib));
            if (zlib <= Array.MaxLength)
            {
                Assert.Equal(zlib, ZlibCompressor.GetMaxCompressedLength(n, ZlibFormat.Deflate));
                Assert.Equal(zlib, ZlibCompressor.GetMaxCompressedLength(n, ZlibFormat.Zlib));
                Assert.Equal(zlib + 12, ZlibCompressor.GetMaxCompressedLength(n, ZlibFormat.Gzip));
            }
        }
    }

    [Fact]
    public void TheStreamsDecodeBack()
    {
        var decompressors = new[] { new ZlibDecompressor(ZlibFormat.Deflate), new ZlibDecompressor(ZlibFormat.Zlib), new ZlibDecompressor(ZlibFormat.Gzip) };
        foreach (ZlibFormat format in new[] { ZlibFormat.Deflate, ZlibFormat.Zlib, ZlibFormat.Gzip })
        {
            for (int level = 0; level <= 9; level++)
            {
                var compressor = new ZlibCompressor(level, format);
                foreach (string kind in DataKinds.All)
                {
                    byte[] data = DataKinds.Generate(kind, 100_000, level);
                    byte[] stream = new byte[ZlibCompressor.GetMaxCompressedLength(data.Length, format)];
                    Assert.True(compressor.TryCompress(data, stream, out int written));
                    byte[] back = new byte[data.Length];
                    Assert.True(decompressors[(int)format].TryDecompress(stream.AsSpan(0, written), back, out int read));
                    Assert.Equal(data.Length, read);
                    Assert.True(data.AsSpan().SequenceEqual(back));
                }
            }
        }
    }

    /// <summary>The managed stream into <paramref name="capacity"/> bytes (the bound by default) is zlib-ng's, or both refuse.</summary>
    internal static void Check(ZlibCompressor compressor, byte[] data, string what, int capacity = -1)
    {
        if (capacity < 0)
        {
            capacity = ZlibCompressor.GetMaxCompressedLength(data.Length, compressor.Format);
        }

        byte[]? expected = NativeZlib.TryCompress(data, compressor.Level, compressor.Format, compressor.WindowLog, compressor.MemoryLevel, (int)compressor.Strategy, capacity);
        byte[] output = new byte[capacity];
        OperationStatus status = compressor.Compress(data, output, out int consumed, out int written);
        string where = $"{compressor.Format} l{compressor.Level} w{compressor.WindowLog} m{compressor.MemoryLevel} {compressor.Strategy} {what}";
        if (expected is null)
        {
            Assert.True(status == OperationStatus.DestinationTooSmall, $"{where}: zlib-ng does not fit, managed {status} with {written} bytes");
            Assert.Equal(0, consumed);
            Assert.Equal(0, written);
            return;
        }

        Assert.True(status == OperationStatus.Done, $"{where}: zlib-ng writes {expected.Length} bytes, managed {status}");
        Assert.Equal(data.Length, consumed);
        if (!expected.AsSpan().SequenceEqual(output.AsSpan(0, written)))
        {
            int at = expected.AsSpan().CommonPrefixLength(output.AsSpan(0, written));
            Assert.Fail($"{where}: {written} bytes against zlib-ng's {expected.Length}, first difference at {at}");
        }
    }
}
