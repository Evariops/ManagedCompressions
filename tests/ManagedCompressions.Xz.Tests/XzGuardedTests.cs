using System;
using System.Buffers;
using Xunit;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// The decompressor's source and destination against inaccessible pages, so that one byte read or
/// written past either end faults: files corrupted, cut anywhere, into destinations of any size.
/// </summary>
public sealed class XzGuardedTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void ACorruptedFileIsReadOrRefusedWithoutTouchingPastEitherEnd(int seed)
    {
        var random = new Random(seed * 104729);
        using var source = new GuardedBuffer(1 << 20);
        using var destination = new GuardedBuffer(1 << 21);
        var decompressor = new XzDecompressor();
        for (int trial = 0; trial < 200; trial++)
        {
            ulong filter = XzSamples.Filters[random.Next(XzSamples.Filters.Length)];
            int length = random.Next(4) == 0 ? random.Next(200) : random.Next(400_000);
            byte[] data = Shapes.Make(random, length, filter == 0 ? random.Next(Shapes.Count) : 8);
            byte[] file = XzSamples.Encode(data, random.Next(4), XzSamples.Checks[random.Next(4)], filter, XzSamples.Option(filter, random), (XzSamples.Layout)random.Next(4), random);
            for (int e = random.Next(0, 4); e > 0; e--)
            {
                file[random.Next(file.Length)] ^= (byte)(1 << random.Next(8));
            }

            int sourceLength = random.Next(3) == 0 ? random.Next(file.Length + 1) : file.Length;
            int capacity = random.Next(4) switch
            {
                0 => length,
                1 => Math.Max(0, length - random.Next(1, 100)),
                2 => random.Next(0, 70_000),
                _ => Math.Min(destination.Capacity, length + random.Next(100)),
            };
            bool atEnd = random.Next(2) == 0;
            Span<byte> src = atEnd ? source.AtEnd(sourceLength) : source.AtStart(sourceLength);
            file.AsSpan(0, sourceLength).CopyTo(src);
            Span<byte> dst = atEnd ? destination.AtEnd(capacity) : destination.AtStart(capacity);

            OperationStatus status = decompressor.Decompress(src, dst, out int consumed, out int written);
            Assert.Equal(status == OperationStatus.Done ? sourceLength : 0, consumed);
            Assert.InRange(written, 0, capacity);
        }
    }
}
