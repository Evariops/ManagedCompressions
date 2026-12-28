using System;
using System.Buffers;
using System.Collections.Generic;
using ManagedCompressions.Brotli.Tests.Support;
using ManagedCompressions.Tests;
using Xunit;

namespace ManagedCompressions.Brotli.Tests;

/// <summary>
/// Many ordinary contents, one after the other on the same compressor, at every quality: brotli's bytes,
/// which decode to the content. What a search leaves behind in its tables, or takes for a match on part of
/// it, may show in one content out of hundreds: their number matters more here than their variety.
/// </summary>
public sealed class OrdinaryMessageTests
{
    public static TheoryData<string> Kinds => new(OrdinaryMessages.Kinds);

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Contents_compress_to_brotlis_streams(string kind)
    {
        for (int quality = BrotliCompressor.MinQuality; quality <= BrotliCompressor.MaxQuality; quality++)
        {
            var compressor = new BrotliCompressor(quality);
            var decompressor = new BrotliDecompressor();
            int index = 0;
            foreach (byte[] content in Contents(kind, quality < 10 ? 100 : 15))
            {
                string name = $"{kind}, quality {quality}, content {index++} of {content.Length} bytes";
                byte[] output = new byte[BrotliCompressor.GetMaxCompressedLength(content.Length)];
                Assert.Equal(OperationStatus.Done, compressor.Compress(content, output, out _, out int written));
                byte[] decoded = new byte[content.Length];
                Assert.Equal(OperationStatus.Done, decompressor.Decompress(output.AsSpan(0, written), decoded, out _, out int size));
                Assert.True(content.AsSpan().SequenceEqual(decoded.AsSpan(0, size)), $"{name} decodes to another content");
                byte[] expected = NativeBrotli.Compress(content, quality, BrotliCompressor.DefaultWindowLog);
                Assert.True(expected.AsSpan().SequenceEqual(output.AsSpan(0, written)), $"{name} is not brotli's");
            }
        }
    }

    /// <summary>Messages of 300 bytes and of 4,000, with longer contents among them.</summary>
    private static IEnumerable<byte[]> Contents(string kind, int count) =>
    [
        .. OrdinaryMessages.Create(kind, count, 300, seed: 1),
        OrdinaryVersions.Create(kind, 200 << 10, seed: 2),
        .. OrdinaryMessages.Create(kind, count, 4000, seed: 3),
        OrdinaryVersions.Create(kind, 600 << 10, seed: 4),
        OrdinaryVersions.Create(kind, 300 << 10, seed: 5),
        .. OrdinaryMessages.Create(kind, count, 1000, seed: 6),
    ];
}
