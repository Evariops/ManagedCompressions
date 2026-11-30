using System;
using ManagedCompressions.Xz.Internal;
using Xunit;

namespace ManagedCompressions.Xz.Tests;

/// <summary>The <c>.xz</c> CRC-64 against liblzma's <c>lzma_crc64</c>.</summary>
public sealed class Crc64Tests
{
    [Fact]
    public void TheCheckValueIsCrc64Xz() => Assert.Equal(0x995DC9BBDF1939FAul, Crc64.Append(0, "123456789"u8));

    [Fact]
    public void ComputesLiblzmasCrc64InAnyPieces()
    {
        var random = new Random(64);
        for (int trial = 0; trial < 300; trial++)
        {
            byte[] data = new byte[random.Next(4) == 0 ? random.Next(40) : random.Next(100_000)];
            random.NextBytes(data);
            ulong expected = NativeLzma.Crc64(data);
            Assert.Equal(expected, Crc64.Append(0, data));

            int cut = random.Next(data.Length + 1);
            Assert.Equal(expected, Crc64.Append(Crc64.Append(0, data.AsSpan(0, cut)), data.AsSpan(cut)));
            Assert.Equal(expected, NativeLzma.Crc64(data.AsSpan(cut), NativeLzma.Crc64(data.AsSpan(0, cut))));
        }
    }
}
