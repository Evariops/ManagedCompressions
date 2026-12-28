using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using ManagedCompressions.Zstd.Internal;
using ManagedCompressions.Zstd.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zstd.Tests.Differential;

/// <summary>
/// The start of a frame's content, decoded alone: as many bytes as the destination holds, the same
/// as the whole frame's first ones, and not one written past them. libzstd writes the frames.
/// </summary>
public sealed class PrefixDecodeTests
{
    private static readonly int[] Levels = [1, 3, 9, 19];

    private static readonly int[] Sizes = [100, 131_072, 400_000];

    /// <summary>The kinds of content, a theory row each: raw blocks, runs and short sequences among them.</summary>
    public static TheoryData<string> Kinds() => [.. DataKinds.All];

    [Theory]
    [MemberData(nameof(Kinds))]
    public void The_start_of_a_frame_is_its_content_s_start(string kind) =>
        Cases.CheckAll(
            from size in Sizes from level in Levels select (Size: size, Level: level),
            @case => CheckPrefixes(
                DataKinds.Generate(kind, @case.Size), new NativeZstdOptions { Quality = @case.Level }, default),
            @case => $"{kind}, {@case.Size} bytes, level {@case.Level}");

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(19)]
    public void The_start_of_a_frame_with_a_dictionary_is_its_content_s_start(int level)
    {
        // The edges of the dictionary first, so that a prefix ends inside a match that copies from it.
        (byte[] dictionary, _) = Dictionaries.Get("json", "raw");
        byte[] data = [.. DictionaryEdgeTests.EdgeContent(dictionary), .. DataKinds.Generate("json", 200 * 1024, 9)];
        using NativeZstdDictionary prepared = NativeZstdDictionary.Create(dictionary, level);
        CheckPrefixes(data, new NativeZstdOptions { Quality = level, Dictionary = prepared }, dictionary);
    }

    [Fact]
    public void A_frame_with_a_checksum_is_not_checked_past_the_prefix()
    {
        // The checksum covers the whole content: a prefix stops before it, a whole decode checks it.
        byte[] data = DataKinds.Generate("text", 300_000);
        byte[] frame = NativeZstd.Compress(data, new NativeZstdOptions { Quality = 3, AppendChecksum = true });
        frame[^1] ^= 0xFF;
        var decompressor = new ZstdDecompressor();
        byte[] prefix = new byte[200_000];
        Assert.Equal(OperationStatus.Done, decompressor.DecompressPrefix(frame, prefix, default, out int written));
        Assert.Equal(prefix.Length, written);
        Assert.True(data.AsSpan(0, prefix.Length).SequenceEqual(prefix));

        Assert.Equal(OperationStatus.InvalidData, decompressor.DecompressPrefix(frame, new byte[data.Length], default, out _));
    }

    /// <summary>
    /// A prefix that ends with a raw block, or a run: the block after it, a compressed one, has nothing to
    /// add, and is not decoded, nor asked for of a source cut there.
    /// </summary>
    [Theory]
    [InlineData("incompressible", 3)]
    [InlineData("incompressible", 19)]
    [InlineData("zeros", 3)]
    [InlineData("zeros", 19)]
    public void A_prefix_may_end_where_a_block_that_is_not_compressed_does(string kind, int level)
    {
        const int Block = 128 << 10;
        byte[] data = [.. DataKinds.Generate(kind, 2 * Block), .. DataKinds.Generate("text", 2 * Block)];
        byte[] frame = NativeZstd.Compress(data, new NativeZstdOptions { Quality = level });
        CheckPrefixes(data, new NativeZstdOptions { Quality = level }, default);
        var decompressor = new ZstdDecompressor();
        foreach (int length in (int[])[Block - 1, Block, Block + 1, (2 * Block) - 1, 2 * Block, (2 * Block) + 1])
        {
            byte[] prefix = new byte[length];
            Assert.Equal(OperationStatus.Done, decompressor.DecompressPrefix(frame, prefix, default, out int written));
            Assert.Equal(length, written);
            Assert.True(data.AsSpan(0, length).SequenceEqual(prefix), $"a prefix of {length} bytes");
        }

        // The source cut after its second block, raw or a run: all that a prefix of two blocks reads.
        Assert.Equal(ZstdError.None, FrameHeader.Parse(frame, out FrameHeader header));
        int at = header.HeaderSize;
        int type = 0;
        for (int i = 0; i < 2; i++)
        {
            int blockHeader = frame[at] | (frame[at + 1] << 8) | (frame[at + 2] << 16);
            type = (blockHeader >> 1) & 3;
            at += FrameFormat.BlockHeaderSize + (type == 1 ? 1 : blockHeader >> 3);
        }

        Assert.InRange(type, 0, 1);
        Assert.Equal(OperationStatus.Done, decompressor.DecompressPrefix(frame.AsSpan(0, at), new byte[2 * Block], default, out _));
        Assert.NotEqual(OperationStatus.Done, decompressor.DecompressPrefix(frame.AsSpan(0, at - 1), new byte[2 * Block], default, out _));
    }

    /// <summary>
    /// Every prefix the boundaries make interesting, and random ones, against a guard page that
    /// faults on the first byte written past the destination; each followed, on the same
    /// decompressor, by a decode of the whole frame.
    /// </summary>
    private static void CheckPrefixes(byte[] data, NativeZstdOptions options, ReadOnlySpan<byte> dictionary)
    {
        byte[] frame = NativeZstd.Compress(data, options);
        var decompressor = new ZstdDecompressor();
        using var guarded = new GuardedBuffer(Math.Max(data.Length + 1, 1));
        byte[] whole = new byte[data.Length];
        foreach (int length in Lengths(data.Length))
        {
            Span<byte> destination = guarded.AtEnd(length);
            OperationStatus status = decompressor.DecompressPrefix(frame, destination, dictionary, out int written);
            Assert.True(status == OperationStatus.Done, $"a prefix of {length} bytes: {status} ({decompressor.LastError})");
            int expected = Math.Min(length, data.Length);
            Assert.Equal(expected, written);
            int differs = data.AsSpan(0, expected).CommonPrefixLength(destination[..expected]);
            Assert.True(differs == expected, $"a prefix of {length} bytes differs at byte {differs}");

            status = decompressor.Decompress(frame, whole, dictionary, out _, out written);
            Assert.True(status == OperationStatus.Done && written == data.Length && whole.AsSpan().SequenceEqual(data),
                $"the whole frame after a prefix of {length} bytes: {status} ({decompressor.LastError})");
        }
    }

    /// <summary>The prefix lengths of a content: its edges, the block's, the fast loop's margin, and some at random.</summary>
    private static IEnumerable<int> Lengths(int size)
    {
        var lengths = new SortedSet<int> { 0, 1, 7, 8, 31, 32, 33, 64, 131_071, 131_072, 131_073, size - 33, size - 32, size - 1, size, size + 1 };
        var random = new Random(size);
        for (int i = 0; i < 24; i++)
        {
            lengths.Add(random.Next(size + 1));
        }

        return lengths.Where(length => length >= 0 && length <= size + 1);
    }
}
