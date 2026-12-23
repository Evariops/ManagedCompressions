using System;
using System.IO.Hashing;
using ManagedCompressions.Lz4.Internal;
using Xunit;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>The frames' XXH32 against System.IO.Hashing's, in one call and appended to in pieces of every size.</summary>
public sealed class Xxh32Tests
{
    [Fact]
    public void OneCallHashesAsSystemIOHashing()
    {
        Random random = new(32);

        // Past the 2 KiB from which the lines ahead are prefetched, in a loop of its own.
        byte[] data = new byte[2300];
        random.NextBytes(data);
        for (int length = 0; length <= data.Length; length++)
        {
            Assert.Equal(XxHash32.HashToUInt32(data.AsSpan(0, length)), Xxh32.HashToUInt32(data.AsSpan(0, length)));
        }
    }

    [Fact]
    public void AppendedPiecesHashAsOneCall()
    {
        Random random = new(33);
        byte[] data = new byte[300];
        random.NextBytes(data);
        var hash = new Xxh32();
        for (int length = 0; length <= data.Length; length++)
        {
            uint expected = XxHash32.HashToUInt32(data.AsSpan(0, length));
            for (int first = 0; first <= length; first++)
            {
                // Two pieces cut anywhere, then three with a middle of any size from 0 to 17.
                hash.Reset();
                hash.Append(data.AsSpan(0, first));
                hash.Append(data.AsSpan(first, length - first));
                Assert.Equal(expected, hash.GetCurrentHashAsUInt32());

                int middle = Math.Min(first % 18, length - first);
                hash.Reset();
                hash.Append(data.AsSpan(0, first));
                hash.Append(data.AsSpan(first, middle));
                hash.Append(data.AsSpan(first + middle, length - first - middle));
                Assert.Equal(expected, hash.GetCurrentHashAsUInt32());
            }
        }
    }

    [Fact]
    public void TheCurrentHashLeavesTheStateToAppendTo()
    {
        Random random = new(34);
        byte[] data = new byte[1 << 20];
        random.NextBytes(data);
        var hash = new Xxh32();
        var reference = new XxHash32();
        int position = 0;
        while (position < data.Length)
        {
            int piece = Math.Min(random.Next(0, 3) == 0 ? random.Next(0, 40) : random.Next(0, 70000), data.Length - position);
            hash.Append(data.AsSpan(position, piece));
            reference.Append(data.AsSpan(position, piece));
            position += piece;
            Assert.Equal(reference.GetCurrentHashAsUInt32(), hash.GetCurrentHashAsUInt32());
        }

        Assert.Equal(XxHash32.HashToUInt32(data), hash.GetCurrentHashAsUInt32());
        hash.Reset();
        Assert.Equal(XxHash32.HashToUInt32([]), hash.GetCurrentHashAsUInt32());
    }
}
