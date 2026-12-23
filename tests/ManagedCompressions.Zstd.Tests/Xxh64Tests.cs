using System;
using System.IO.Hashing;
using System.Runtime.Intrinsics.X86;
using ManagedCompressions.Zstd.Internal;
using Xunit;

namespace ManagedCompressions.Zstd.Tests;

/// <summary>The frames' XXH64 against System.IO.Hashing's, in one call and appended to in pieces of every size.</summary>
public sealed class Xxh64Tests
{
    [Fact]
    public void OneCallHashesAsSystemIOHashing()
    {
        Random random = new(64);

        // Past the 2 KiB from which the lines ahead are prefetched, in a loop of its own.
        byte[] data = new byte[2300];
        random.NextBytes(data);
        for (int length = 0; length <= data.Length; length++)
        {
            Assert.Equal(XxHash64.HashToUInt64(data.AsSpan(0, length)), Xxh64.HashToUInt64(data.AsSpan(0, length)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BothWaysOverTheStripesHashAsSystemIOHashing(bool vector)
    {
        Assert.SkipWhen(vector && !Avx512DQ.VL.IsSupported, "the stripes in one vector need AVX-512 DQ and VL");
        Random random = new(67);

        // Past the 2 KiB from which the lines ahead are prefetched, in a loop of its own.
        byte[] data = new byte[2300];
        random.NextBytes(data);
        for (int length = 0; length <= data.Length; length++)
        {
            Assert.Equal(XxHash64.HashToUInt64(data.AsSpan(0, length)), Xxh64.HashToUInt64(data.AsSpan(0, length), vector));
        }

        byte[] large = new byte[(1 << 20) + 13];
        random.NextBytes(large);
        Assert.Equal(XxHash64.HashToUInt64(large), Xxh64.HashToUInt64(large, vector));
    }

    [Fact]
    public void AppendedPiecesHashAsOneCall()
    {
        Random random = new(65);
        byte[] data = new byte[300];
        random.NextBytes(data);
        var hash = new Xxh64();
        for (int length = 0; length <= data.Length; length++)
        {
            ulong expected = XxHash64.HashToUInt64(data.AsSpan(0, length));
            for (int first = 0; first <= length; first++)
            {
                // Two pieces cut anywhere, then three with a middle of any size from 0 to 33.
                hash.Reset();
                hash.Append(data.AsSpan(0, first));
                hash.Append(data.AsSpan(first, length - first));
                Assert.Equal(expected, hash.GetCurrentHashAsUInt64());

                int middle = Math.Min(first % 34, length - first);
                hash.Reset();
                hash.Append(data.AsSpan(0, first));
                hash.Append(data.AsSpan(first, middle));
                hash.Append(data.AsSpan(first + middle, length - first - middle));
                Assert.Equal(expected, hash.GetCurrentHashAsUInt64());
            }
        }
    }

    [Fact]
    public void TheCurrentHashLeavesTheStateToAppendTo()
    {
        Random random = new(66);
        byte[] data = new byte[1 << 20];
        random.NextBytes(data);
        var hash = new Xxh64();
        var reference = new XxHash64();
        int position = 0;
        while (position < data.Length)
        {
            int piece = Math.Min(random.Next(0, 3) == 0 ? random.Next(0, 70) : random.Next(0, 70000), data.Length - position);
            hash.Append(data.AsSpan(position, piece));
            reference.Append(data.AsSpan(position, piece));
            position += piece;
            Assert.Equal(reference.GetCurrentHashAsUInt64(), hash.GetCurrentHashAsUInt64());
        }

        Assert.Equal(XxHash64.HashToUInt64(data), hash.GetCurrentHashAsUInt64());
        hash.Reset();
        Assert.Equal(XxHash64.HashToUInt64([]), hash.GetCurrentHashAsUInt64());
    }
}
