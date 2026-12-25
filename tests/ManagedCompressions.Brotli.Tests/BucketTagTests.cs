using System;
using System.Buffers;
using ManagedCompressions.Brotli.Tests.Support;
using Xunit;
using DotNetBrotliEncoder = System.IO.Compression.BrotliEncoder;

namespace ManagedCompressions.Brotli.Tests;

/// <summary>
/// The contents long enough for qualities 5 to 9 to search by tags (<c>BucketTags</c>): brotli's streams, from
/// matches of a few bytes at any distance, whose tags differ in one byte, and from blocks of a few bytes, whose
/// last positions are stored before the bytes of their tags are known.
/// </summary>
public sealed class BucketTagTests
{
    /// <summary>Enough for a megabyte past the position each quality takes tags from.</summary>
    private static int Size(int quality) => (quality switch { 5 => 5, 6 => 3, _ => 2 }) << 20;

    [Theory]
    [InlineData(5, 22)]
    [InlineData(6, 22)]
    [InlineData(7, 22)]
    [InlineData(8, 20)]
    [InlineData(9, 22)]
    [InlineData(9, 17)]
    public void OneCallWritesBrotlisStream(int quality, int window)
    {
        byte[] data = ShortMatches(Size(quality), quality);
        byte[] output = new byte[BrotliCompressor.GetMaxCompressedLength(data.Length)];
        Assert.Equal(OperationStatus.Done, new BrotliCompressor(quality, window).Compress(data, output, out _, out int written));
        Assert.True(NativeBrotli.Compress(data, quality, window).AsSpan().SequenceEqual(output.AsSpan(0, written)), "not brotli's stream");
    }

    [Theory]
    [InlineData(5, 22, 80_000)]
    [InlineData(5, 17, 80_000)]
    [InlineData(6, 22, 80_000)]
    [InlineData(6, 20, 2_000_000)]
    [InlineData(7, 22, 80_000)]
    [InlineData(8, 18, 80_000)]
    [InlineData(9, 22, 80_000)]
    [InlineData(9, 22, 2_000_000)]
    public void SmallBlocksWriteBrotlisStream(int quality, int window, int firstWrite)
    {
        byte[] data = ShortMatches(Size(quality), quality + window);
        var random = new Random(quality);
        using var native = new DotNetBrotliEncoder(quality, window);
        var managed = new BrotliStreamEncoder(quality, window);
        byte[] expected = new byte[1 << 22];
        byte[] actual = new byte[1 << 22];
        int small = Size(quality) - (1 << 19);
        for (int position = 0; position < data.Length;)
        {
            // Whole blocks up to the last half megabyte, then a few bytes at a time, flushed.
            int length = position == 0 ? firstWrite : position < small ? 80_000 : random.Next(8) == 0 ? random.Next(3000) : random.Next(1, 24);
            length = Math.Min(length, data.Length - position);
            bool final = position + length == data.Length;
            ReadOnlySpan<byte> source = data.AsSpan(position, length);
            Assert.Equal(OperationStatus.Done, native.Compress(source, expected, out int nativeConsumed, out int nativeWritten, final));
            Assert.Equal(OperationStatus.Done, managed.Compress(source, actual, out int managedConsumed, out int managedWritten, final));
            Assert.Equal(length, nativeConsumed);
            Assert.Equal(length, managedConsumed);
            if (!final && position >= small)
            {
                Assert.Equal(OperationStatus.Done, native.Flush(expected.AsSpan(nativeWritten), out int nativeFlushed));
                Assert.Equal(OperationStatus.Done, managed.Flush(actual.AsSpan(managedWritten), out int managedFlushed));
                nativeWritten += nativeFlushed;
                managedWritten += managedFlushed;
            }

            Assert.True(expected.AsSpan(0, nativeWritten).SequenceEqual(actual.AsSpan(0, managedWritten)), $"not brotli's bytes for the {length} at {position}");
            position += length;
        }
    }

    /// <summary>Copies of 3 to 12 bytes from anywhere before, half of them with one byte changed, between new ones.</summary>
    private static byte[] ShortMatches(int size, int seed)
    {
        var random = new Random(seed);
        byte[] data = new byte[size];
        random.NextBytes(data.AsSpan(0, 1 << 16));
        for (int position = 1 << 16; position < size;)
        {
            int length = Math.Min(random.Next(3, 13), size - position);
            int distance = random.Next(3) == 0 ? random.Next(length, 1 << 14) : random.Next(length, position);
            data.AsSpan(position - distance, length).CopyTo(data.AsSpan(position));
            if (random.Next(2) == 0)
            {
                data[position + random.Next(length)] = (byte)random.Next(256);
            }

            position += length;
            if (random.Next(4) == 0 && position < size)
            {
                data[position++] = (byte)random.Next(256);
            }
        }

        return data;
    }
}
