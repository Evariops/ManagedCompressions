using System;
using ManagedCompressions.Xz.Internal;
using Xunit;
using static ManagedCompressions.Xz.Tests.NativeLzma;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// The LZMA2 decoder's source and destination against inaccessible pages, so that one byte read or
/// written past either end faults: corrupted data, cut anywhere, into destinations of any size.
/// </summary>
public sealed class Lzma2GuardedTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void CorruptedDataIsReadOrRefusedWithoutTouchingPastEitherEnd(int seed)
    {
        var random = new Random(seed * 104729);
        using var source = new GuardedBuffer(1 << 20);
        using var destination = new GuardedBuffer(1 << 21);
        var decoder = new Lzma2Decoder();
        for (int trial = 0; trial < 300; trial++)
        {
            int length = random.Next(4) == 0 ? random.Next(200) : random.Next(600_000);
            byte[] data = Shapes.Make(random, length, random.Next(Shapes.Count));
            int lc = random.Next(5);
            LzmaOptions options = Preset((uint)random.Next(4));
            options.Lc = (uint)lc;
            options.Lp = (uint)random.Next(5 - lc);
            options.Pb = (uint)random.Next(5);
            byte[] raw = RawEncode(data, options);
            for (int e = random.Next(0, 4); e > 0; e--)
            {
                raw[random.Next(raw.Length)] ^= (byte)(1 << random.Next(8));
            }

            int sourceLength = random.Next(3) == 0 ? random.Next(raw.Length + 1) : raw.Length;
            int capacity = random.Next(4) switch
            {
                0 => length,
                1 => Math.Max(0, length - random.Next(1, 100)),
                2 => random.Next(0, 70_000),
                _ => Math.Min(destination.Capacity, length + random.Next(100)),
            };
            bool atEnd = random.Next(2) == 0;
            Span<byte> src = atEnd ? source.AtEnd(sourceLength) : source.AtStart(sourceLength);
            raw.AsSpan(0, sourceLength).CopyTo(src);
            Span<byte> dst = atEnd ? destination.AtEnd(capacity) : destination.AtStart(capacity);

            int position = 0;
            Lzma2Status status = decoder.Decode(src, out int consumed, dst, ref position, Lzma2Decoder.RoundDictionarySize(options.DictSize));
            Assert.InRange(consumed, 0, sourceLength);
            Assert.InRange(position, 0, capacity);
            if (status == Lzma2Status.End && sourceLength == raw.Length && capacity >= length)
            {
                Assert.True(consumed > 0);
            }
        }
    }
}
