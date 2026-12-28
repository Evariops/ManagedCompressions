using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using Xunit;
using static ManagedCompressions.Xz.Tests.ChainLaneTests;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// One block of more than 4 GiB, past the positions the match finders count on 32 bits
/// (<see cref="PositionWrapTests"/> brings them there in no time, from the inside): an <see cref="XzStream"/>
/// with its default options, as anyone would write a large file. Some minutes: run only when
/// <c>MANAGEDCOMPRESSIONS_LARGE_TESTS=1</c>.
/// </summary>
public sealed class LargeStreamTests
{
    private const long Total = (4L << 30) + (96L << 20);

    [Fact]
    public void A_stream_of_more_than_4_GiB_reads_back()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("MANAGEDCOMPRESSIONS_LARGE_TESTS") == "1", "MANAGEDCOMPRESSIONS_LARGE_TESTS=1 runs it: some minutes of compression");

        // The same 3 MiB again and again, within the dictionary, a few bytes of them changed each time.
        byte[] piece = Chains(new Random(4), 3 << 20, 60);
        using var written = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var file = new MemoryStream();
        using (var stream = new XzStream(file, CompressionMode.Compress, leaveOpen: true))
        {
            for (long done = 0; done < Total; done += piece.Length)
            {
                BinaryPrimitives.WriteInt64LittleEndian(piece.AsSpan((int)(done / piece.Length * 4099 % (piece.Length - 8))), done);
                stream.Write(piece);
                written.AppendData(piece);
            }
        }

        file.Position = 0;
        using var read = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var reader = new XzStream(file, CompressionMode.Decompress);
        byte[] content = new byte[1 << 20];
        long length = 0;
        for (int count; (count = reader.Read(content)) > 0; length += count)
        {
            read.AppendData(content, 0, count);
        }

        Assert.True(length > Total);
        Assert.Equal(written.GetHashAndReset(), read.GetHashAndReset());
    }
}
