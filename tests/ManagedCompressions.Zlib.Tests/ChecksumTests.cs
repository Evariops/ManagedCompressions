using System;
using System.Runtime.InteropServices;
using ManagedCompressions.Zlib.Internal;
using ManagedCompressions.Zlib.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>Adler-32 and CRC-32 against references, at every length around the vector paths' steps.</summary>
public sealed class ChecksumTests
{
    /// <summary>
    /// The checksums go 512 bits at a time only where the runtime accelerates 512-bit vectors: with
    /// <c>DOTNET_PreferredVectorBitWidth=256</c>, as on the processors that slow down for them, AVX-512
    /// is there and they keep to 256 bits (a CI leg).
    /// </summary>
    [Fact]
    public void The_checksums_take_512_bits_only_where_the_runtime_accelerates_them()
    {
        if (!System.Runtime.Intrinsics.Vector512.IsHardwareAccelerated)
        {
            Assert.False(Adler32.Takes512Bits);
            Assert.False(Crc32.Folds512Bits);
        }
    }

    /// <summary>The definition of RFC 1950, one byte at a time and reduced every time.</summary>
    private static uint ReferenceAdler32(uint adler, ReadOnlySpan<byte> data)
    {
        uint s1 = adler & 0xFFFF;
        uint s2 = adler >> 16;
        foreach (byte b in data)
        {
            s1 = (s1 + b) % 65521;
            s2 = (s2 + s1) % 65521;
        }

        return s1 | (s2 << 16);
    }

    public static TheoryData<int> Lengths()
    {
        TheoryData<int> lengths = [];
        int[] steps = [0, 1, 7, 8, 15, 16, 17, 31, 32, 33, 63, 64, 65, 127, 128, 255, 256, 257, 511, 512, 513, 1023, 4096, 5551, 5552, 5553, 11104, 65536, 100_003];
        foreach (int length in steps)
        {
            lengths.Add(length);
        }

        return lengths;
    }

    [Theory]
    [MemberData(nameof(Lengths))]
    public void Adler32MatchesTheDefinition(int length)
    {
        foreach (string kind in new[] { "incompressible", "zeros", "text" })
        {
            byte[] data = DataKinds.Generate(kind, length);
            if (kind == "zeros")
            {
                // All 0xFF: the largest sums, where an overflow would show.
                data.AsSpan().Fill(0xFF);
            }

            foreach (int offset in new[] { 0, 1, 3 })
            {
                ReadOnlySpan<byte> slice = data.AsSpan(Math.Min(offset, data.Length));
                Assert.Equal(ReferenceAdler32(1, slice), Adler32.Update(Adler32.Initial, slice));
                Assert.Equal(ReferenceAdler32(0xFFF0FFF0, slice), Adler32.Update(0xFFF0FFF0, slice));
            }
        }
    }

    [Theory]
    [MemberData(nameof(Lengths))]
    public void Crc32MatchesSystemIOHashingAndZlibNg(int length)
    {
        foreach (string kind in new[] { "incompressible", "zeros", "text" })
        {
            byte[] data = DataKinds.Generate(kind, length);
            foreach (int offset in new[] { 0, 1, 5 })
            {
                ReadOnlySpan<byte> slice = data.AsSpan(Math.Min(offset, data.Length));
                uint crc = Crc32.Update(Crc32.Initial, slice);
                Assert.Equal(System.IO.Hashing.Crc32.HashToUInt32(slice), crc);
                Assert.Equal(NativeZlib.Crc32(slice), crc);

                // Continued in two parts, as a stream would.
                int half = slice.Length / 3;
                uint first = Crc32.Update(Crc32.Initial, slice[..half]);
                Assert.Equal(crc, Crc32.Update(first, slice[half..]));
            }
        }
    }

    /// <summary>
    /// The longest span: the folds' positions passed <see cref="int.MaxValue"/> a step before its end, and a
    /// gzip stream of such a content was refused with an exception.
    /// </summary>
    [Fact]
    public unsafe void The_checksums_take_the_longest_span()
    {
        // Zeros nothing has written to, out of the GC's heap, and a few bytes at the end.
        void* memory = NativeMemory.AllocZeroed(int.MaxValue);
        try
        {
            var data = new Span<byte>(memory, int.MaxValue);
            new Random(6).NextBytes(data[^1000..]);
            Assert.Equal(NativeZlib.Crc32(data), Crc32.Update(Crc32.Initial, data));

            uint first = Adler32.Update(Adler32.Initial, data[..(1 << 30)]);
            Assert.Equal(Adler32.Update(first, data[(1 << 30)..]), Adler32.Update(Adler32.Initial, data));
        }
        finally
        {
            NativeMemory.Free(memory);
        }
    }

    [Fact]
    public void Crc32FoldingConstantsAreThePolynomialsPowers()
    {
        // Each pair moves 128 bits of data D bits forward: x^(D+32) and x^(D-32) modulo the polynomial.
        Assert.Equal(0x1751997D0UL, Crc32.FoldConstant(128 + 32));
        Assert.Equal(0xCCAA009EUL, Crc32.FoldConstant(128 - 32));
        Assert.Equal(0xF1DA05AAUL, Crc32.FoldConstant(256 + 32));
        Assert.Equal(0x15A546366UL, Crc32.FoldConstant(256 - 32));
        Assert.Equal(0x3DB1ECDCUL, Crc32.FoldConstant(384 + 32));
        Assert.Equal(0x174359406UL, Crc32.FoldConstant(384 - 32));
        Assert.Equal(0x154442BD4UL, Crc32.FoldConstant(512 + 32));
        Assert.Equal(0x1C6E41596UL, Crc32.FoldConstant(512 - 32));
        Assert.Equal(0x11542778AUL, Crc32.FoldConstant(2048 + 32));
        Assert.Equal(0x1322D1430UL, Crc32.FoldConstant(2048 - 32));
        Assert.Equal(0x163CD6124UL, Crc32.FoldConstant(64));
    }
}
