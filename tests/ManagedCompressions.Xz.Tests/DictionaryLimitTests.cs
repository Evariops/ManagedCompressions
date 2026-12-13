using System;
using System.Buffers;
using Xunit;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// The dictionaries the encoders take are those they can hold: the window, the dictionary and half as
/// much again, and with a binary-tree match finder the trees, two entries for each position, each in
/// an array. The options took up to liblzma's 1.5 GiB, whose window no array holds, and the binary
/// trees of a 1 GiB dictionary, which none holds either: the encoder failed once the input reached
/// them, gigabytes later. The options now refuse the first, and the encoders the second when they are
/// created. A file written in blocks takes blocks of 1 GiB at most, where three times a dictionary over
/// 341 MiB passed what an array holds.
/// </summary>
public sealed class DictionaryLimitTests
{
    [Fact]
    public void A_dictionary_past_what_the_decoders_take_is_refused()
    {
        Assert.Equal(XzDecompressionOptions.MaxDictionarySizeLimit, LzmaOptions.MaxDictionarySize);
        Assert.Throws<ArgumentOutOfRangeException>(() => new LzmaOptions { DictionarySize = LzmaOptions.MaxDictionarySize + 1 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new LzmaOptions { DictionarySize = (1 << 30) + (1 << 29) });
        Assert.Equal(LzmaOptions.MaxDictionarySize, new LzmaOptions { DictionarySize = LzmaOptions.MaxDictionarySize }.DictionarySize);
    }

    [Theory]
    [InlineData(LzmaMatchFinder.Bt2)]
    [InlineData(LzmaMatchFinder.Bt3)]
    [InlineData(LzmaMatchFinder.Bt4)]
    public void Binary_trees_past_what_an_array_holds_are_refused_when_an_encoder_is_created(LzmaMatchFinder finder)
    {
        Assert.True(2L * (LzmaOptions.MaxBinaryTreeDictionarySize + 1) <= Array.MaxLength);
        Assert.True(2L * (LzmaOptions.MaxBinaryTreeDictionarySize + 2) > Array.MaxLength);
        var over = new LzmaOptions { MatchFinder = finder, DictionarySize = LzmaOptions.MaxBinaryTreeDictionarySize + 1 };
        Assert.Throws<ArgumentException>(() => new LzmaEncoder(over));
        Assert.Throws<ArgumentException>(() => new LzmaRawEncoder(LzmaRawFormat.Lzma1, over));
        Assert.Throws<ArgumentException>(() => new LzmaRawEncoder(LzmaRawFormat.Lzma2, over));
        Assert.Throws<ArgumentException>(() => new XzCompressor(new XzCompressionOptions { Lzma2 = over }));
        Assert.Throws<ArgumentException>(() => new XzEncoder(new XzCompressionOptions { Lzma2 = over }));

        // At the limit, and for the hash chains up to the largest dictionary: created, and they compress.
        var limit = new LzmaOptions { MatchFinder = finder, DictionarySize = LzmaOptions.MaxBinaryTreeDictionarySize };
        var chains = new LzmaOptions { MatchFinder = LzmaMatchFinder.Hc4, DictionarySize = LzmaOptions.MaxDictionarySize };
        foreach (LzmaOptions options in new[] { limit, chains })
        {
            byte[] content = new byte[100_000];
            new Random(5).NextBytes(content.AsSpan(0, 50_000));
            var compressor = new XzCompressor(new XzCompressionOptions { Lzma2 = options });
            byte[] file = new byte[XzCompressor.GetMaxCompressedLength(content.Length)];
            Assert.Equal(OperationStatus.Done, compressor.Compress(content, file, out _, out int written));
            byte[] back = new byte[content.Length];
            var decompressor = new XzDecompressor(new XzDecompressionOptions { MaxDictionarySize = XzDecompressionOptions.MaxDictionarySizeLimit });
            Assert.Equal(OperationStatus.Done, decompressor.Decompress(file.AsSpan(0, written), back, out _, out int produced));
            Assert.True(content.AsSpan().SequenceEqual(back.AsSpan(0, produced)));
        }
    }

    [Fact]
    public void Blocks_of_three_times_a_large_dictionary_are_capped_at_the_largest_block()
    {
        var large = new LzmaOptions { MatchFinder = LzmaMatchFinder.Hc4, DictionarySize = 512 << 20 };
        Assert.Equal(XzCompressionOptions.MaxBlockSize, new XzCompressor(new XzCompressionOptions { Lzma2 = large }).BlockSize);
        var small = new LzmaOptions { MatchFinder = LzmaMatchFinder.Hc4, DictionarySize = 64 << 20 };
        Assert.Equal(3L * (64 << 20), new XzCompressor(new XzCompressionOptions { Lzma2 = small }).BlockSize);
        Assert.Equal(1L << 20, new XzCompressor(new XzCompressionOptions { Lzma2 = new LzmaOptions { DictionarySize = 4096 } }).BlockSize);
    }

    /// <summary>
    /// The largest dictionary, fed more input than it holds: the window and the hash chains at their
    /// whole size. It failed after 1 GiB of input with a dictionary of 1.5 GiB. Some 12 GiB of memory:
    /// run only when <c>MANAGEDCOMPRESSIONS_LARGE_TESTS=1</c>.
    /// </summary>
    [Fact]
    public void The_largest_dictionary_takes_more_input_than_it_holds()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("MANAGEDCOMPRESSIONS_LARGE_TESTS") == "1", "MANAGEDCOMPRESSIONS_LARGE_TESTS=1 runs it: some 12 GiB of memory");
        var options = new LzmaOptions { DictionarySize = LzmaOptions.MaxDictionarySize, Mode = LzmaMode.Fast, MatchFinder = LzmaMatchFinder.Hc3, NiceLength = 273, Depth = 1 };
        var encoder = new LzmaRawEncoder(LzmaRawFormat.Lzma2, options);
        var decoder = new LzmaRawDecoder(LzmaRawFormat.Lzma2, encoder.Properties, options: new XzDecompressionOptions { MaxDictionarySize = XzDecompressionOptions.MaxDictionarySizeLimit });
        byte[] piece = new byte[1 << 20];
        byte[] packed = new byte[1 << 20];
        byte[] content = new byte[4 << 20];
        long produced = 0;
        void Decode(ReadOnlySpan<byte> data)
        {
            while (true)
            {
                OperationStatus status = decoder.Decompress(data, content, out int consumed, out int written);
                Assert.NotEqual(OperationStatus.InvalidData, status);
                Assert.True(content.AsSpan(0, written).IndexOfAnyExcept((byte)0) < 0);
                produced += written;
                data = data[consumed..];
                if (status != OperationStatus.DestinationTooSmall && data.IsEmpty)
                {
                    return;
                }
            }
        }

        const long Total = (LzmaOptions.MaxDictionarySize + (512L << 20)) / (1 << 20) * (1 << 20);
        for (long fed = 0; fed <= Total; fed += piece.Length)
        {
            bool final = fed == Total;
            ReadOnlySpan<byte> source = final ? default : piece;
            OperationStatus status;
            do
            {
                status = encoder.Compress(source, packed, out int consumed, out int written, final);
                source = source[consumed..];
                Decode(packed.AsSpan(0, written));
            }
            while (status == OperationStatus.DestinationTooSmall || !source.IsEmpty);
        }

        Assert.Equal(Total, produced);
    }
}
