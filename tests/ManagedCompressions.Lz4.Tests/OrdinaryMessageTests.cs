using System;
using System.Buffers;
using System.Collections.Generic;
using ManagedCompressions.Tests;
using Xunit;
using static ManagedCompressions.Lz4.Tests.NativeLz4;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>
/// Many ordinary contents, one after the other on the same codec, at every level, as blocks and as frames
/// with a dictionary of their kind: lz4's bytes, which decode to the content. What a search leaves behind in
/// its tables may show in one content out of hundreds: their number matters more here than their variety.
/// </summary>
public sealed class OrdinaryMessageTests
{
    /// <summary>The levels: three accelerated ones, then every one to the highest.</summary>
    private static readonly int[] Levels = [-20, -3, -1, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12];

    public static MatrixTheoryData<string, int> KindsAndDictionaries() => new(OrdinaryMessages.Kinds, [0, 4 << 10, 64 << 10]);

    [Theory]
    [InlineData("identifiers")]
    [InlineData("measures")]
    [InlineData("numbers")]
    [InlineData("log")]
    public void Contents_compress_to_lz4s_blocks(string kind)
    {
        foreach (int level in Levels)
        {
            var compressor = new Lz4Compressor(level);
            int index = 0;
            foreach (byte[] content in Contents(kind, 400))
            {
                string name = $"{kind}, level {level}, content {index++} of {content.Length} bytes";
                byte[] output = new byte[Lz4Compressor.GetMaxCompressedLength(content.Length)];
                int written = compressor.Compress(content, output);
                byte[] decoded = new byte[content.Length];
                Assert.True(Lz4Block.TryDecompress(output.AsSpan(0, written), decoded, out int size), $"{name} is refused");
                Assert.True(content.AsSpan().SequenceEqual(decoded.AsSpan(0, size)), $"{name} decodes to another content");
                Assert.True(NativeLz4.Compress(content, level).AsSpan().SequenceEqual(output.AsSpan(0, written)), $"{name} is not lz4's");
            }
        }
    }

    [Theory]
    [MemberData(nameof(KindsAndDictionaries))]
    public void Contents_compress_to_lz4s_frames(string kind, int dictionarySize)
    {
        byte[]? dictionary = dictionarySize == 0 ? null : OrdinaryMessages.Create(kind, dictionarySize, seed: 7);
        nint context = CreateCompressionContext();
        try
        {
            foreach (int level in Levels)
            {
                Preferences preferences = Lz4FrameDecoderTests.Prefs(blockSizeId: 4, independent: (level & 1) == 0, contentChecksum: true, blockChecksum: false, contentSize: false, level);
                var encoder = new Lz4FrameEncoder(Lz4FrameEncoderTests.Options(preferences, dictionary));
                var decoder = new Lz4FrameDecoder(new Lz4FrameDecompressionOptions { Dictionary = dictionary });
                int index = 0;
                foreach (byte[] content in Contents(kind, 60))
                {
                    string name = $"{kind}, a dictionary of {dictionarySize} bytes, level {level}, content {index++} of {content.Length} bytes";
                    (FrameStep, int)[] steps = [(FrameStep.Update, content.Length)];
                    byte[] frame = Lz4FrameEncoderTests.Encode(encoder, content, steps, contentSize: false, room: 1 << 20);
                    byte[] decoded = new byte[content.Length];
                    Assert.Equal(OperationStatus.Done, decoder.Decompress(frame, decoded, out _, out int size));
                    Assert.True(content.AsSpan().SequenceEqual(decoded.AsSpan(0, size)), $"{name} decodes to another content");
                    Assert.True(CompressStream(context, content, preferences, steps, dictionary).AsSpan().SequenceEqual(frame), $"{name} is not lz4's");
                }
            }
        }
        finally
        {
            FreeCompressionContext(context);
        }
    }

    /// <summary>Messages of 300 bytes and of 4,000, with longer contents among them.</summary>
    private static IEnumerable<byte[]> Contents(string kind, int count) =>
    [
        .. OrdinaryMessages.Create(kind, count, 300, seed: 1),
        OrdinaryVersions.Create(kind, 100 << 10, seed: 2),
        .. OrdinaryMessages.Create(kind, count, 4000, seed: 3),
        OrdinaryVersions.Create(kind, 300 << 10, seed: 4),
        .. OrdinaryMessages.Create(kind, count, 1000, seed: 5),
    ];
}
