using System;
using System.Buffers;
using System.Security.Cryptography;
using ManagedCompressions.Brotli.Tests.Support;
using Xunit;

namespace ManagedCompressions.Brotli.Tests;

/// <summary>
/// A stream longer than its positions count: the encoder keeps them on 32 bits, brought back by 2 GiB
/// each time they reach 3 GiB (brotli's <c>WrapPosition</c>), and the decoder's pass 4 GiB. Some minutes
/// of compression: run only when <c>MANAGEDCOMPRESSIONS_LARGE_TESTS=1</c>.
/// </summary>
public sealed class LargeStreamTests
{
    /// <summary>Past the second wrap, at 5 GiB.</summary>
    private const int Mebibytes = (5 << 10) + 64;

    private static bool Enabled => Environment.GetEnvironmentVariable("MANAGEDCOMPRESSIONS_LARGE_TESTS") == "1";

    /// <summary>One quality of each family of match finders fast enough for it: the two passes, H54, and H5.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(5)]
    public void A_stream_of_5_GiB_is_brotli_s_and_reads_back(int quality)
    {
        Assert.SkipUnless(Enabled, "MANAGEDCOMPRESSIONS_LARGE_TESTS=1 runs it: some minutes of compression");

        // Pieces of a mebibyte, each seen again 61 MiB later: past the window, so that the matches are
        // those within a piece and with its neighbours.
        byte[][] pieces = new byte[61][];
        for (int i = 0; i < pieces.Length; i++)
        {
            pieces[i] = DataKinds.Generate("text", 1 << 20, quality * 100 + i);
        }

        using var managedHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var nativeHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var contentHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var readHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var native = new NativeBrotli.StreamEncoder(quality, 22);
        using var decoder = new BrotliStreamDecoder();
        var encoder = new BrotliStreamEncoder(quality, 22);
        byte[] compressed = new byte[1 << 16];
        byte[] content = new byte[1 << 20];
        long read = 0;

        for (int i = 0; i < Mebibytes; i++)
        {
            byte[] piece = pieces[i % pieces.Length];
            bool last = i == Mebibytes - 1;
            contentHash.AppendData(piece);
            native.Compress(piece, last, nativeHash.AppendData);

            ReadOnlySpan<byte> rest = piece;
            OperationStatus status;
            do
            {
                status = encoder.Compress(rest, compressed, out int consumed, out int written, last);
                rest = rest[consumed..];
                managedHash.AppendData(compressed, 0, written);
                read += Read(compressed.AsSpan(0, written));
            }
            while (status == OperationStatus.DestinationTooSmall);

            Assert.Equal(OperationStatus.Done, status);
            Assert.True(rest.IsEmpty);
            if (last || i % 256 == 255)
            {
                Assert.True(managedHash.GetCurrentHash().AsSpan().SequenceEqual(nativeHash.GetCurrentHash()), $"not brotli's bytes within the {i + 1} first MiB");
            }
        }

        Assert.True(decoder.IsFinished);
        Assert.Equal((long)Mebibytes << 20, read);
        Assert.Equal(contentHash.GetCurrentHash(), readHash.GetCurrentHash());

        long Read(ReadOnlySpan<byte> source)
        {
            long total = 0;
            OperationStatus status;
            do
            {
                status = decoder.Decompress(source, content, out int consumed, out int written);
                source = source[consumed..];
                readHash.AppendData(content, 0, written);
                total += written;
                Assert.NotEqual(OperationStatus.InvalidData, status);
            }
            while (status == OperationStatus.DestinationTooSmall);

            return total;
        }
    }
}
