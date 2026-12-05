using System;
using System.Buffers;
using System.Buffers.Binary;
using ManagedCompressions.Zstd.Internal;
using ManagedCompressions.Zstd.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zstd.Tests.Differential;

/// <summary>
/// A zstd-format dictionary is a header (magic number, identifier, entropy tables, repeat offsets) then
/// content, and only the content precedes the frames: an offset into the header is corrupt. Before 1.6.0,
/// libzstd let the frames it decoded with a prepared dictionary reach the whole blob; it starts the
/// history after the header now (zstd's commit 56b0b168), as its one-shot decoder given the dictionary
/// bytes already did. The decoders refuse such an offset, whichever way the dictionary comes, and decode
/// one into the content's first byte.
/// </summary>
public sealed class DictionaryHeaderTests
{
    [Fact]
    public void An_offset_into_a_dictionarys_header_is_refused()
    {
        (byte[] dictionary, _) = Dictionaries.Get("json", "trained");
        int header = new DictionaryEntropy().Load(dictionary);
        int content = dictionary.Length - header;
        uint id = BinaryPrimitives.ReadUInt32LittleEndian(dictionary.AsSpan(4));
        byte[] literals = [1, 2, 3, 4];

        // 4 bytes from the content's first, then 4 bytes from 8 before it: the repeat offsets.
        byte[] valid = Frame(id, literals, 4 + content);
        byte[] intoHeader = Frame(id, literals, 4 + content + 8);
        byte[] expected = [.. literals, .. dictionary.AsSpan(header, 4)];

        foreach ((string how, Func<byte[], (OperationStatus, byte[], ZstdError)> decode) in new (string, Func<byte[], (OperationStatus, byte[], ZstdError)>)[]
        {
            ("prepared", frame => OneShot(new ZstdDecompressor(dictionary), frame, default)),
            ("given with the call", frame => OneShot(new ZstdDecompressor(), frame, dictionary)),
            ("streamed", frame => Stream(new ZstdDecoder(dictionary), frame)),
            ("shared", frame => OneShot(new ZstdDecompressor(ZstdDictionary.Create(dictionary)), frame, default)),
        })
        {
            (OperationStatus status, byte[] decoded, ZstdError error) = decode(valid);
            Assert.True(status == OperationStatus.Done, $"{how}: {status} ({error})");
            Assert.Equal(expected, decoded);

            (status, _, error) = decode(intoHeader);
            Assert.True(status == OperationStatus.InvalidData, $"{how}: {status} into the header");
            Assert.Equal(ZstdError.OffsetTooLarge, error);
        }

        // libzstd, its dictionary prepared.
        using NativeZstdDictionary native = NativeZstdDictionary.Create(dictionary);
        Assert.True(NativeZstd.DecompressStream(valid, 64, native, 27, out byte[] nativeContent), "libzstd decodes the offset into the content");
        Assert.Equal(expected, nativeContent);
        Assert.False(NativeZstd.DecompressStream(intoHeader, 64, native, 27, out _), "libzstd refuses the offset into the header");
    }

    private static byte[] Frame(uint id, byte[] literals, int offset) =>
        new FrameBuilder { WindowLog = 20, ContentSize = 8, DictionaryId = id }
            .Compressed([.. FrameBuilder.RawLiterals(literals), .. FrameBuilder.RleSequences(new Seq(4, 4, (uint)offset + 3))], last: true)
            .Build();

    private static (OperationStatus, byte[], ZstdError) OneShot(ZstdDecompressor decompressor, byte[] frame, byte[]? dictionary)
    {
        byte[] output = new byte[64];
        OperationStatus status = dictionary is null
            ? decompressor.Decompress(frame, output, out _, out int written)
            : decompressor.Decompress(frame, output, dictionary, out _, out written);
        return (status, output.AsSpan(0, written).ToArray(), decompressor.LastError);
    }

    private static (OperationStatus, byte[], ZstdError) Stream(ZstdDecoder decoder, byte[] frame)
    {
        byte[] output = new byte[64];
        OperationStatus status = decoder.Decompress(frame, output, out _, out int written);
        return (status, output.AsSpan(0, written).ToArray(), decoder.LastError);
    }
}
