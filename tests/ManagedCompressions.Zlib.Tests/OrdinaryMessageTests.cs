using System;
using System.Buffers;
using System.Collections.Generic;
using ManagedCompressions.Tests;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>
/// Many ordinary contents, one after the other on the same compressor, at every level and in every format:
/// zlib-ng, .NET's streams and the decompressor read them back. What a search leaves behind in its tables
/// may show in one content out of hundreds: their number matters more here than their variety.
/// </summary>
public sealed class OrdinaryMessageTests
{
    public static MatrixTheoryData<string, ZlibFormat> KindsAndFormats() => new(OrdinaryMessages.Kinds, [ZlibFormat.Deflate, ZlibFormat.Zlib, ZlibFormat.Gzip]);

    [Theory]
    [MemberData(nameof(KindsAndFormats))]
    public void Contents_read_back(string kind, ZlibFormat format)
    {
        for (int level = ZlibCompressor.MinLevel; level <= ZlibCompressor.MaxLevel; level++)
        {
            var compressor = new ZlibCompressor(level, format);
            var decompressor = new ZlibDecompressor(format);
            int index = 0;
            foreach (byte[] content in Contents(kind, 100))
            {
                string name = $"{kind}, {format}, level {level}, content {index++} of {content.Length} bytes";
                byte[] output = new byte[ZlibCompressor.GetMaxCompressedLength(content.Length, format)];
                Assert.Equal(OperationStatus.Done, compressor.Compress(content, output, out _, out int written));
                CompressorTests.Verify(output[..written], content, format, ZlibCompressor.DefaultWindowLog, name);
                byte[] decoded = new byte[content.Length];
                Assert.Equal(OperationStatus.Done, decompressor.Decompress(output.AsSpan(0, written), decoded, out _, out int size));
                Assert.True(content.AsSpan().SequenceEqual(decoded.AsSpan(0, size)), $"{name} decodes to another content");
            }
        }
    }

    /// <summary>Messages of 300 bytes and of 4,000, with longer contents among them.</summary>
    private static IEnumerable<byte[]> Contents(string kind, int count) =>
    [
        .. OrdinaryMessages.Create(kind, count, 300, seed: 1),
        OrdinaryVersions.Create(kind, 100 << 10, seed: 2),
        .. OrdinaryMessages.Create(kind, count, 4000, seed: 3),
        OrdinaryVersions.Create(kind, 600 << 10, seed: 4),
        .. OrdinaryMessages.Create(kind, count, 1000, seed: 5),
    ];
}
