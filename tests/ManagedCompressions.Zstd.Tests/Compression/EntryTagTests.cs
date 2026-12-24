using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using ManagedCompressions.Zstd.Internal;
using ManagedCompressions.Zstd.Tests.Differential;
using ManagedCompressions.Zstd.Tests.Streaming;
using ManagedCompressions.Zstd.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zstd.Tests.Compression;

/// <summary>
/// The tagged entries (<see cref="EntryTags"/>) of the fast strategies and of the rows, which tell a tag
/// from a distance under 2^24 only: contents, and successions of frames, longer than that.
/// </summary>
public sealed class EntryTagTests
{
    private const int Range = 1 << 24;

    /// <summary>
    /// Entries left the range behind, each found by other bytes whose tag is one less: taken for the
    /// distance less the range, where those bytes do lie, stepped over by the search as by libzstd's,
    /// which finds no match there.
    /// </summary>
    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void An_entry_the_range_behind_is_not_taken_for_a_near_one(int level)
    {
        const int Pairs = 16;
        const int First = 100_000;
        var random = new Random(level);
        byte[] data = new byte[Range + (1 << 20)];
        int hashLog = CompressionParameters.ForFrame(level, data.Length).HashLog;

        // After 60 KB of noise, the search steps by more than 200 bytes: it stores none of the pairs there.
        random.NextBytes(data.AsSpan(First + Range - 60_000, 60_000 + (16 * Pairs)));
        random.NextBytes(data.AsSpan(First, 16 * Pairs));
        for (int i = 0; i < Pairs; i++)
        {
            // Two products alike in the table's index, their tags one apart, and the bytes they are of.
            ulong product = (ulong)random.NextInt64() << 1;
            ulong older = (product & ~(0xFFUL << 24) & (ulong.MaxValue << (64 - hashLog)))
                | ((uint)random.Next(1 << 24) | ((ulong)(byte)((product >> 24) + 1) << 24));
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(First + (16 * i)), older * Inverse(Hash8.Multiplier));
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(First + Range + (16 * i)), product * Inverse(Hash8.Multiplier));

            // Searched again further, after zeros, position by position.
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(First + Range + 100_000 + (200 * i)), product * Inverse(Hash8.Multiplier));
        }

        AssertLikeLibzstd(data, level);

        // The same in frames of a megabyte, whose indices follow each other.
        byte[] output = new byte[ZstdCompressor.GetMaxCompressedLength(1 << 20)];
        var compressor = new ZstdCompressor(level);
        for (int start = 0; start < data.Length; start += 1 << 20)
        {
            ReadOnlySpan<byte> frame = data.AsSpan(start, 1 << 20);
            Assert.Equal(OperationStatus.Done, compressor.Compress(frame, output, out _, out int written));
            Corpus.AssertSameBytes(CompressionCorpus.Libzstd(frame, level, checksum: false), output.AsSpan(0, written), $"the frame at {start}, level {level}");
        }
    }

    /// <summary>
    /// The same for the fast strategy, whose tag is of four of the bytes hashed: found among random bytes.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void An_entry_of_the_fast_table_the_range_behind_is_not_taken_for_a_near_one(int level)
    {
        const int Pairs = 8;
        const int First = 100_000;
        var random = new Random(level);
        byte[] data = new byte[Range + (1 << 20)];
        CompressionParameters parameters = CompressionParameters.ForFrame(level, data.Length);
        Assert.Equal(Strategy.Fast, parameters.Strategy);

        // After 60 KB of noise, the search steps by more than 200 bytes: it stores none of the pairs there.
        random.NextBytes(data.AsSpan(First + Range - 60_000, 60_000 + (16 * Pairs)));
        random.NextBytes(data.AsSpan(First, 16 * Pairs));
        for (int i = 0; i < Pairs; i++)
        {
            ulong bytes = (ulong)random.NextInt64();
            ulong older = (ulong)random.NextInt64();
            while (Slot(older) != Slot(bytes) || EntryTags.Short((uint)older) != EntryTags.Short((uint)bytes) + Range)
            {
                older = (older * 0x5851F42D4C957F2D) + 0x14057B7EF767814F;
            }

            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(First + (16 * i)), older);
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(First + Range + (16 * i)), bytes);
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(First + Range + 100_000 + (200 * i)), bytes);
        }

        AssertLikeLibzstd(data, level);

        nuint Slot(ulong bytes) => parameters.MinMatch == 7 ? Hash7.Hash(bytes, parameters.HashLog) : Hash6.Hash(bytes, parameters.HashLog);
    }

    /// <summary>
    /// The same for the rows of 16, 32 and 64 entries, whose hash, of five bytes, is salted: an entry whose tag is
    /// one more, the range behind, is as far as the bytes searched lie, where the search steps over them.
    /// </summary>
    [Theory]
    [InlineData(5)]
    [InlineData(10)]
    [InlineData(12)]
    public void An_entry_of_a_row_the_range_behind_is_not_taken_for_a_near_one(int level)
    {
        const int Pairs = 64;
        const int First = 100_000;
        var random = new Random(level);
        byte[] data = new byte[Range + (1 << 20)];
        CompressionParameters parameters = CompressionParameters.ForFrame(level, data.Length);
        Assert.Equal(5, parameters.MinMatch);
        int shift = 64 - (parameters.HashLog - Math.Clamp(parameters.SearchLog, 4, 6) + 8);
        ulong salt = ZstdCompressor.NextSalt(0);

        // After 60 KB of noise, the search steps by more than 200 bytes: it stores few of the pairs there.
        random.NextBytes(data.AsSpan(First + Range - 60_000, 61_000 + (16 * Pairs)));
        random.NextBytes(data.AsSpan(First, 16 * Pairs));
        for (int i = 0; i < Pairs; i++)
        {
            ulong hash = (ulong)random.NextInt64() >> shift;
            ulong older = (hash & ~0xFFUL) | (byte)(hash + 1);
            Hashed(older).CopyTo(data.AsSpan(First + (16 * i)));
            byte[] bytes = Hashed(hash);
            bytes.CopyTo(data.AsSpan(First + Range + (16 * i)));
            bytes.CopyTo(data.AsSpan(First + Range + 100_000 + (200 * i)));
        }

        AssertLikeLibzstd(data, level);

        // Eight bytes, the first five of the hash asked for.
        byte[] Hashed(ulong hash)
        {
            byte[] bytes = new byte[8];
            random.NextBytes(bytes);
            ulong product = ((hash << shift) | ((ulong)random.NextInt64() & ((1UL << shift) - 1))) ^ salt;
            ulong five = ((product >> 24) * Inverse(Hash5.Multiplier >> 24)) & ((1UL << 40) - 1);
            for (int i = 0; i < 5; i++)
            {
                bytes[i] = (byte)(five >> (8 * i));
            }

            Assert.Equal(hash, ((BinaryPrimitives.ReadUInt64LittleEndian(bytes) * Hash5.Multiplier) ^ salt) >> shift);
            return bytes;
        }
    }

    /// <summary>The inverse of an odd number modulo 2^64, by Newton's steps.</summary>
    private static ulong Inverse(ulong odd)
    {
        ulong inverse = odd;
        for (int i = 0; i < 5; i++)
        {
            inverse *= 2 - (odd * inverse);
        }

        return inverse;
    }

    /// <summary>One content of more than twice the range, in one call and streamed.</summary>
    [Theory]
    [InlineData(1, 3)]
    [InlineData(2, 4)]
    [InlineData(3, 5)]
    [InlineData(4, 8)]
    [InlineData(5, 10)]
    [InlineData(6, 12)]
    [InlineData(7, 1)]
    [InlineData(8, 2)]
    [InlineData(9, -4)]
    public void A_content_longer_than_the_range_compresses_like_libzstd(int seed, int level)
    {
        AssertLikeLibzstd(Generate(new Random(seed), (2 * Range) + (5 << 20)), level);
    }

    /// <summary>
    /// Frames of every size from one compressor, whose tables go on from one to the next, sized for
    /// each and tagged for some only: levels 1 and 2 past 64 KiB, level 4 has another strategy up to 256 KiB, and the sizes of the others
    /// have rows of 16, 32 and 64 entries, trees, and chains.
    /// </summary>
    [Theory]
    [InlineData(1, 3)]
    [InlineData(2, 4)]
    [InlineData(3, 5)]
    [InlineData(4, 9)]
    [InlineData(5, 10)]
    [InlineData(6, 11)]
    [InlineData(7, 1)]
    [InlineData(8, 2)]
    [InlineData(9, -4)]
    public void Frames_past_the_range_compress_like_libzstd(int seed, int level)
    {
        var random = new Random(seed);
        byte[] data = Generate(random, 3 << 20);
        byte[] output = new byte[ZstdCompressor.GetMaxCompressedLength(data.Length)];
        var compressor = new ZstdCompressor(level);
        for (long total = 0; total < 2L * Range;)
        {
            int size = random.Next(4) switch
            {
                0 => random.Next(1 << 12),
                1 => random.Next(1 << 17),
                2 => random.Next(1 << 19),
                _ => random.Next(data.Length),
            };
            ReadOnlySpan<byte> content = data.AsSpan(random.Next(data.Length - size + 1), size);
            Assert.Equal(OperationStatus.Done, compressor.Compress(content, output, out _, out int written));
            Corpus.AssertSameBytes(CompressionCorpus.Libzstd(content, level, checksum: false), output.AsSpan(0, written), $"{size} bytes at level {level}, after {total}");
            total += size;
        }
    }

    private static void AssertLikeLibzstd(byte[] data, int level)
    {
        byte[] output = new byte[ZstdCompressor.GetMaxCompressedLength(data.Length)];
        var compressor = new ZstdCompressor(level);
        Assert.Equal(OperationStatus.Done, compressor.Compress(data, output, out _, out int written));
        Corpus.AssertSameBytes(CompressionCorpus.Libzstd(data, level, checksum: false), output.AsSpan(0, written), $"{data.Length} bytes at level {level}");

        var calls = new List<StreamCall>();
        for (int offered = 0; offered < data.Length; offered += 200_000)
        {
            calls.Add(new StreamCall(StreamOp.Continue, 200_000, 1 << 19));
            calls.Add(new StreamCall(StreamOp.Flush, 0, 1 << 19));
        }

        using var native = new NativeZstdEncoder(new NativeZstdOptions { Quality = level });
        EncoderScript.Run(new ZstdEncoder(level), native, data, calls, $"{data.Length} bytes streamed at level {level}");
    }

    /// <summary>Noise, and pieces of what precedes, from any distance, the window's and beyond.</summary>
    private static byte[] Generate(Random random, int size)
    {
        byte[] data = new byte[size];
        for (int i = 0; i < size;)
        {
            int length = Math.Min(size - i, 1 + random.Next(random.Next(3) == 0 ? 40_000 : 300));
            if (i == 0 || random.Next(4) == 0)
            {
                random.NextBytes(data.AsSpan(i, length));
            }
            else
            {
                length = Math.Min(length, i);
                data.AsSpan(random.Next(i - length + 1), length).CopyTo(data.AsSpan(i));
            }

            i += length;
        }

        return data;
    }
}
