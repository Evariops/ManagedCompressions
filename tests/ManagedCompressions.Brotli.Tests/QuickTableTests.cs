using System;
using ManagedCompressions.Brotli.Internal;
using ManagedCompressions.Brotli.Tests.Support;
using Xunit;

namespace ManagedCompressions.Brotli.Tests;

/// <summary>
/// Qualities 2 to 4 on small inputs: the table of the last positions goes from one input to the next without
/// being cleared, and must not show it, whatever used the same memory in between.
/// </summary>
public sealed unsafe class QuickTableTests
{
    private static readonly string[] Kinds = ["text", "json", "mixed", "repeats"];

    /// <summary>
    /// Small inputs by the hundred, enough for the table to be cleared then kept, among larger ones, which
    /// clear it, and other qualities, whose tables share its memory: brotli's bytes for each.
    /// </summary>
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void InputsInARowAreCompressedAsAlone(int quality)
    {
        var random = new Random(quality);
        var encoder = new EncoderState();
        for (int i = 0; i < 700; i++)
        {
            int size = random.Next(12) switch { 0 => random.Next(1, 16), 1 => (1 << 14) + random.Next(-1, 2), 2 => random.Next(1 << 14, 1 << 17), _ => random.Next(1, 6000) };
            int used = random.Next(25) == 0 ? random.Next(2, 8) : quality;
            int window = random.Next(8) == 0 ? 16 : 22;
            byte[] data = DataKinds.Generate(Kinds[random.Next(Kinds.Length)], size, random.Next(40));
            byte[] expected = NativeBrotli.Compress(data, used, window);
            byte[] actual = Compress(encoder, data, used, window);
            Assert.True(expected.AsSpan().SequenceEqual(actual), $"input {i}, quality {used}, window {window}, {size} bytes");
        }
    }

    /// <summary>The table goes on only from positions known to be lower than the input's.</summary>
    [Fact]
    public void TheTableIsKeptOnlyWhileItsPositionsAreKnown()
    {
        const int Size = 1 << 18;
        var memory = new HasherMemory();
        memory.QuickTable(Size);
        Assert.False(memory.TryContinueQuickTable(Size, 100, out _), "nothing was cleared");

        memory.StartQuickTable(Size, 100);
        memory.QuickTable(Size);
        Assert.True(memory.TryContinueQuickTable(Size, 50, out nuint origin));
        Assert.Equal((nuint)100, origin);
        Assert.True(memory.TryContinueQuickTable(Size / 2, 50, out origin), "a smaller table is a part of it");
        Assert.Equal((nuint)150, origin);
        Assert.False(memory.TryContinueQuickTable(Size * 2, 50, out _), "a larger one is not");
        Assert.False(memory.TryContinueQuickTable(Size, 50, out _), "which leaves it unknown");

        memory.StartQuickTable(Size, 100);
        memory.Get(0, 1000);
        Assert.False(memory.TryContinueQuickTable(Size, 50, out _), "another hasher took the memory");

        memory.StartQuickTable(Size, 100);
        memory.Get(1, 1000);
        Assert.True(memory.TryContinueQuickTable(Size, 50, out _), "another array is not the table's");
        memory.QuickTable(Size * 4);
        Assert.False(memory.TryContinueQuickTable(Size, 50, out _), "the memory grew");

        memory.StartQuickTable(Size, int.MaxValue - 10);
        Assert.True(memory.TryContinueQuickTable(Size, 10, out _));
        Assert.False(memory.TryContinueQuickTable(Size, 1, out _), "the positions run out");
    }

    /// <summary>
    /// A cleared slot is the input's first position, where brotli looks for a match as anywhere: words that begin
    /// as the content does, and go on otherwise, so that their hashes are new.
    /// </summary>
    [Fact]
    public void AClearedSlotIsTheFirstPosition()
    {
        var random = new Random(3);
        byte[] data = DataKinds.Generate("text", (1 << 20) + 100, 1);
        random.NextBytes(data.AsSpan(0, 12_000));
        for (int i = 0; i < 12_000; i += random.Next(12, 60))
        {
            "word"u8.CopyTo(data.AsSpan(i));
        }

        byte[] expected = NativeBrotli.Compress(data, 4, 22);
        byte[] actual = Compress(new EncoderState(), data, 4, 22);
        Assert.True(expected.AsSpan().SequenceEqual(actual), "not brotli's bytes");
    }

    /// <summary>
    /// The tags pass over candidates that are no match, and the positions beside them, on fewer bits, are as good
    /// as whole ones: block after block, some of them megabytes after the last, over contents that repeat, so that
    /// a position taken for another would match all the same.
    /// </summary>
    [Fact]
    public void TagsChangeNoMatch()
    {
        const nuint Mask = (1 << 14) - 1;
        const nuint MaxBackward = (1 << 24) - 16;
        const uint Wrap = 3u << 30;
        byte[] data = new byte[(2 * Mask) + 64];
        byte[] text = DataKinds.Generate("text", (int)Mask + 1, 7);
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = text[i & (int)Mask];
        }

        var random = new Random(5);
        var plainMemory = new HasherMemory();
        var taggedMemory = new HasherMemory();
        HashLongestMatchQuickly<H54> plain = default;
        HashLongestMatchQuickly<Tagged<H54>> tagged = default;
        plain.Initialize(plainMemory);
        tagged.Initialize(taggedMemory);
        int* distances = stackalloc int[4] { 4, 11, 15, 16 };
        int found = 0;
        int foundFar = 0;
        nuint position = 0;
        fixed (byte* ring = data)
        {
            for (int block = 0; block < 900; block++)
            {
                if (position == 0 || position >= Wrap)
                {
                    // A new input, then past 3 GiB the positions 2 GiB lower, as brotli has them.
                    position = position == 0 ? 0 : position - (2u << 30);
                    plain.Prepare(plainMemory, oneShot: false, 0, ring);
                    tagged.Prepare(taggedMemory, oneShot: false, 0, ring);
                }

                nuint size = block < 3 ? 2u : (nuint)random.Next(8, 400);
                plain.StitchToPreviousBlock(size, position, ring, Mask);
                tagged.StitchToPreviousBlock(size, position, ring, Mask);
                for (nuint i = position; i + 8 < position + size; i++)
                {
                    nuint maxLength = position + size - i;
                    nuint maxBackward = Math.Min(i, MaxBackward);
                    distances[0] = random.Next(1, 1 << 14);
                    HasherSearchResult expected = new() { Len = (nuint)random.Next(4), Score = HasherCommon.ScoreBase + 100 };
                    HasherSearchResult actual = expected;
                    plain.FindLongestMatch(ring, Mask, distances, i, maxLength, maxBackward, maxBackward, 1 << 26, ref expected);
                    tagged.FindLongestMatch(ring, Mask, distances, i, maxLength, maxBackward, maxBackward, 1 << 26, ref actual);
                    Assert.True(
                        expected.Len == actual.Len && expected.Distance == actual.Distance && expected.Score == actual.Score,
                        $"block {block}, position {i}: {actual.Len} bytes at {actual.Distance}, not {expected.Len} at {expected.Distance}");
                    found += expected.Distance != 0 ? 1 : 0;
                    foundFar += expected.Distance > 1 << 20 ? 1 : 0;
                }

                // To the next block, or past the bytes between, up to the longest block; and 64 MiB further on now
                // and then, where the bits kept of a position are the same again.
                nuint rest = random.Next(6) switch
                {
                    0 => (nuint)random.Next(1 << 24) - size,
                    1 => (nuint)random.Next(1 << 14),
                    _ => 0,
                };
                position += size + (block < 3 ? 0 : rest);
            }
        }

        Assert.True(found > 10_000, $"{found} matches");
        Assert.True(foundFar > 100, $"{foundFar} far matches");
    }

    /// <summary>As <see cref="BrotliCompressor"/> compresses in one call, but with any quality on the same state.</summary>
    private static byte[] Compress(EncoderState state, byte[] data, int quality, int window)
    {
        byte[] stream = new byte[NativeBrotli.MaxCompressedSize(data.Length)];
        int written = 0;
        nuint position = 0;
        state.Reset(quality, window, BrotliMode.Generic, (nuint)data.Length);
        fixed (byte* source = data)
        {
            while (true)
            {
                nuint length = Math.Min(state.RemainingInputBlockSize, (nuint)data.Length - position);
                if (length != 0)
                {
                    state.CopyInputToRingBuffer(source + position, length);
                    position += length;
                    continue;
                }

                bool isLast = position == (nuint)data.Length;
                int size = (int)state.EncodeData(isLast, false, out byte* output);
                new ReadOnlySpan<byte>(output, size).CopyTo(stream.AsSpan(written));
                written += size;
                if (isLast)
                {
                    return stream[..written];
                }
            }
        }
    }
}
