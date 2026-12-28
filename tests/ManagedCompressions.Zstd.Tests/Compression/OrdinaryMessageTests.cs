using System;
using System.Buffers;
using ManagedCompressions.Tests;
using ManagedCompressions.Zstd.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zstd.Tests.Compression;

/// <summary>
/// Many ordinary messages, one after the other on the same compressor, with a dictionary of their kind
/// and without: libzstd's bytes, which decode to the message. One frame in a hundred or fewer may meet a
/// fault of a search, so the number of messages matters more here than their variety.
/// </summary>
public sealed class OrdinaryMessageTests
{
    private const int Size = 4000;

    /// <summary>Every kind with each size of dictionary: none, one that fits the caches, one of the usual size.</summary>
    public static MatrixTheoryData<string, int> KindsAndDictionaries() => new(OrdinaryMessages.Kinds, [0, 4 << 10, 110 << 10]);

    [Theory]
    [MemberData(nameof(KindsAndDictionaries))]
    public void Messages_compress_to_libzstds_frames(string kind, int dictionarySize)
    {
        byte[] output = new byte[ZstdCompressor.GetMaxCompressedLength(Size)];
        byte[] decoded = new byte[Size];
        foreach (int level in (int[])[-1, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 15])
        {
            byte[]? dictionary = dictionarySize == 0 ? null : OrdinaryMessages.Create(kind, dictionarySize, seed: 1);
            using NativeZstdDictionary? native = dictionary is null ? null : NativeZstdDictionary.Create(dictionary, level);
            ZstdCompressor compressor = dictionary is null ? new ZstdCompressor(level) : new ZstdCompressor(level, dictionary);
            ZstdDecompressor decompressor = dictionary is null ? new ZstdDecompressor() : new ZstdDecompressor(dictionary);
            int index = 0;
            foreach (byte[] message in OrdinaryMessages.Create(kind, level < 13 ? 1000 : 100, Size, seed: 2))
            {
                string name = $"{kind}, a dictionary of {dictionarySize} bytes, level {level}, message {index++}";
                Assert.Equal(OperationStatus.Done, compressor.Compress(message, output, out _, out int written));
                Assert.Equal(OperationStatus.Done, decompressor.Decompress(output.AsSpan(0, written), decoded, out _, out int size));
                Assert.True(message.AsSpan().SequenceEqual(decoded.AsSpan(0, size)), $"{name} decodes to another content");
                byte[] expected = NativeZstd.Compress(message, new NativeZstdOptions { Quality = level, Dictionary = native });
                Assert.True(expected.AsSpan().SequenceEqual(output.AsSpan(0, written)), $"{name} is not libzstd's");
            }
        }
    }
}
