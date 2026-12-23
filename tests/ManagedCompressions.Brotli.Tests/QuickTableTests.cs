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
