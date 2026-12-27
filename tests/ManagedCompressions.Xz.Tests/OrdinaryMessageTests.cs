using System;
using System.Buffers;
using System.Collections.Generic;
using ManagedCompressions.Tests;
using Xunit;
using static ManagedCompressions.Xz.Tests.NativeLzma;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// Many ordinary contents, one after the other on the same compressor, at every preset: liblzma's bytes,
/// which decode to the content. What a search leaves behind in its tables may show in one content out of
/// hundreds: their number matters more here than their variety.
/// </summary>
public sealed class OrdinaryMessageTests
{
    /// <summary>For both encoders: the presets' go to 64 MiB, whose tables would take most of the time.</summary>
    private const int DictionarySize = 1 << 20;

    public static TheoryData<string> Kinds => new(OrdinaryMessages.Kinds);

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Contents_compress_to_liblzmas_streams(string kind)
    {
        for (int preset = 0; preset <= 9; preset++)
        {
            LzmaOptions options = LzmaOptions.FromPreset(preset);
            options.DictionarySize = DictionarySize;
            OptionsLzma native = Preset((uint)preset);
            native.DictSize = DictionarySize;
            var compressor = new XzCompressor(new XzCompressionOptions { Lzma2 = options });
            var decompressor = new XzDecompressor();
            int index = 0;
            foreach (byte[] content in Contents(kind, 80))
            {
                string name = $"{kind}, preset {preset}, content {index++} of {content.Length} bytes";
                byte[] output = new byte[XzCompressor.GetMaxCompressedLength(content.Length)];
                Assert.Equal(OperationStatus.Done, compressor.Compress(content, output, out _, out int written));
                byte[] decoded = new byte[content.Length];
                Assert.Equal(OperationStatus.Done, decompressor.Decompress(output.AsSpan(0, written), decoded, out _, out int size));
                Assert.True(content.AsSpan().SequenceEqual(decoded.AsSpan(0, size)), $"{name} decodes to another content");
                Assert.True(StreamEncode(content, native, Check.Crc64).AsSpan().SequenceEqual(output.AsSpan(0, written)), $"{name} is not liblzma's");
            }
        }
    }

    /// <summary>Messages of 300 bytes and of 4,000, with longer contents among them.</summary>
    private static IEnumerable<byte[]> Contents(string kind, int count) =>
    [
        .. OrdinaryMessages.Create(kind, count, 300, seed: 1),
        OrdinaryVersions.Create(kind, 200 << 10, seed: 2),
        .. OrdinaryMessages.Create(kind, count, 4000, seed: 3),
        OrdinaryVersions.Create(kind, 400 << 10, seed: 4),
        .. OrdinaryMessages.Create(kind, count, 1000, seed: 5),
    ];
}
