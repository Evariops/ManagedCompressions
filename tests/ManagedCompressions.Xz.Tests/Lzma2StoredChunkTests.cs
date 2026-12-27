using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using ManagedCompressions.Xz.Internal;
using Xunit;
using static ManagedCompressions.Xz.Tests.NativeLzma;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// A chunk the LZMA2 encoder stores, whose content and the parser's read-ahead come to more than the
/// 65,536 bytes a stored chunk holds: it is written as two. liblzma up to 5.8.4 wrote one, its size cut
/// to 16 bits, and reported success for a file nothing reads (GHSA-vhhh-g38j-pr8q, fixed in 5.8.5 by
/// commit bacd4676); so did ManagedCompressions.Xz 0.5.0. No content met by chance does it: these are
/// made for it.
/// </summary>
public sealed class Lzma2StoredChunkTests
{
    /// <summary>What <see cref="Make"/> takes: a seed, and what sizes the chunk to the byte for that seed.</summary>
    public static TheoryData<int, int, int, int> Contents => new()
    {
        { 77, 107, 7, 264 },
        { 1008, 113, 7, 180 },
        { 9043, 139, 5, 317 },
    };

    [Theory]
    [MemberData(nameof(Contents))]
    public void The_content_and_the_read_ahead_make_two_chunks(int seed, int pairs, int nodes, int cheap)
    {
        byte[] data = Make(seed, pairs, nodes, cheap);
        byte[] raw = Lzma2EncoderTests.Encode(data, Lzma2EncoderTests.ToManaged(Preset(6)), uint.MaxValue);
        Lzma2EncoderTests.AssertSame(RawEncode(data, Preset(6)), raw, "raw LZMA2");

        // The case is still the one it was made for: a full stored chunk, then what is left of it.
        List<int> stored = StoredChunks(raw);
        Assert.Contains(Enumerable.Range(0, stored.Count - 1), i => stored[i] == 1 << 16 && stored[i + 1] == 1);
        byte[] back = new byte[data.Length];
        Assert.Equal(Ret.Ok, RawDecode(raw, 1 << 23, back, out _, out int written));
        Assert.True(data.AsSpan().SequenceEqual(back.AsSpan(0, written)));
    }

    [Theory]
    [MemberData(nameof(Contents))]
    public async Task Every_encoder_writes_a_file_that_reads_back(int seed, int pairs, int nodes, int cheap)
    {
        byte[] data = Make(seed, pairs, nodes, cheap);
        foreach (int preset in (int[])[5, 6, 7, 8, 9])
        {
            byte[] file = new byte[XzCompressor.GetMaxCompressedLength(data.Length)];
            Assert.Equal(OperationStatus.Done, new XzCompressor(preset).Compress(data, file, out _, out int written));
            Lzma2EncoderTests.AssertSame(EasyEncode(data, (uint)preset), file.AsSpan(0, written).ToArray(), $"XzCompressor, preset {preset}");
            AssertReadsBack(data, file.AsSpan(0, written), $"XzCompressor, preset {preset}");
        }

        var stream = new MemoryStream();
        using (var xz = new XzStream(stream, CompressionMode.Compress, leaveOpen: true))
        {
            xz.Write(data);
        }

        AssertReadsBack(data, stream.ToArray(), "XzStream");

        var compressor = new XzCompressor(6);
        byte[] blocks = new byte[XzCompressor.GetMaxCompressedLength(data.Length, compressor.BlockSize)];
        int length = await compressor.CompressAsync(data, blocks, cancellationToken: TestContext.Current.CancellationToken);
        AssertReadsBack(data, blocks.AsSpan(0, length), "CompressAsync");
    }

    /// <summary>The two chunks' headers and contents, cut anywhere between two calls.</summary>
    [Fact]
    public void Small_destinations_cut_the_two_chunks()
    {
        byte[] data = Make(77, 107, 7, 264);
        byte[] expected = StreamEncodeInSteps(data, Preset(6), Check.Crc64, []);
        var random = new Random(7);
        foreach (int most in (int[])[1, 3, 1000, 70_000])
        {
            var encoder = new XzEncoder(6);
            var output = new MemoryStream();
            byte[] buffer = new byte[most];
            int read = 0;
            OperationStatus status;
            do
            {
                status = encoder.Compress(data.AsSpan(read), buffer.AsSpan(0, random.Next(1, most + 1)), out int consumed, out int written, isFinalBlock: true);
                read += consumed;
                output.Write(buffer, 0, written);
            }
            while (status == OperationStatus.DestinationTooSmall);

            Assert.Equal(OperationStatus.Done, status);
            Lzma2EncoderTests.AssertSame(expected, output.ToArray(), $"destinations of at most {most} bytes");
        }
    }

    /// <summary>Dictionaries around the size from which they alone keep what a stored chunk copies.</summary>
    public static TheoryData<uint> SmallDictionaries => [4096, 1 << 15, 60 << 10, 1 << 16, 69_632, 69_633, 1 << 20];

    /// <summary>
    /// A stored chunk is copied from the window, which may move between two pieces of the copy: with a small
    /// dictionary, the window keeps more than the dictionary before its position: a chunk and the longest
    /// read-ahead. The size itself is checked, since no content is known that needs the last bytes of it:
    /// those of <see cref="Make"/> take a dictionary of megabytes.
    /// </summary>
    [Theory]
    [MemberData(nameof(SmallDictionaries))]
    public void The_window_keeps_a_chunk_and_the_read_ahead(uint dictionary)
    {
        OptionsLzma options = Preset(6);
        options.DictSize = dictionary;
        var encoder = new Lzma2Encoder();
        Assert.True(encoder.Start(Lzma2EncoderTests.ToManaged(options), uint.MaxValue));
        var window = (LzWindow)typeof(Lzma2Encoder).GetField("_mf", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(encoder)!;
        Assert.InRange(window.KeepSizeBefore, (uint)(LzmaSymbolEncoder.ChunkMax + LzmaSymbolEncoder.LoopInputMax), uint.MaxValue);
    }

    /// <summary>Stored chunks copied a few bytes at a time, while the window moves twice under them.</summary>
    [Theory]
    [MemberData(nameof(SmallDictionaries))]
    public void Small_dictionaries_and_destinations_write_liblzmas_bytes(uint dictionary)
    {
        var random = new Random((int)dictionary);
        byte[] data = new byte[1_500_000];
        random.NextBytes(data);
        OptionsLzma native = Preset(1);
        native.DictSize = dictionary;
        byte[] expected = RawEncode(data, native);

        LzmaOptions options = LzmaOptions.FromPreset(1);
        options.DictionarySize = (int)dictionary;
        var encoder = new LzmaRawEncoder(LzmaRawFormat.Lzma2, options);
        byte[] output = new byte[expected.Length + 16];
        int read = 0;
        int length = 0;
        OperationStatus status;
        do
        {
            int room = Math.Min(random.Next(1, 8), output.Length - length);
            status = encoder.Compress(data.AsSpan(read), output.AsSpan(length, room), out int consumed, out int written, isFinalBlock: true);
            read += consumed;
            length += written;
        }
        while (status == OperationStatus.DestinationTooSmall && length < output.Length);

        Assert.Equal(OperationStatus.Done, status);
        Lzma2EncoderTests.AssertSame(expected, output.AsSpan(0, length).ToArray(), $"a dictionary of {dictionary} bytes");
    }

    private static void AssertReadsBack(byte[] data, ReadOnlySpan<byte> file, string because)
    {
        byte[] back = new byte[data.Length];
        var decompressor = new XzDecompressor();
        OperationStatus status = decompressor.Decompress(file, back, out _, out int written);
        Assert.True(status == OperationStatus.Done && data.AsSpan().SequenceEqual(back.AsSpan(0, written)), $"{because}: {status} ({decompressor.LastError})");
        Ret native = StreamBufferDecode(file, back, Concatenated, out _, out written);
        Assert.True(native == Ret.Ok && data.AsSpan().SequenceEqual(back.AsSpan(0, written)), $"{because}: liblzma says {native}");
    }

    /// <summary>The sizes of raw LZMA2's chunks, in order: a stored chunk's content, 0 for an LZMA chunk.</summary>
    private static List<int> StoredChunks(byte[] raw)
    {
        var sizes = new List<int>();
        for (int pos = 0; raw[pos] != 0;)
        {
            int control = raw[pos];
            if (control < 0x80)
            {
                int size = ((raw[pos + 1] << 8) | raw[pos + 2]) + 1;
                sizes.Add(size);
                pos += 3 + size;
            }
            else
            {
                sizes.Add(0);
                pos += (control >= 0xC0 ? 6 : 5) + ((raw[pos + 3] << 8) | raw[pos + 4]) + 1;
            }
        }

        return sizes;
    }

    /// <summary>
    /// Two chunks of zeros, then one of 61,443 or 61,444 bytes that LZMA makes no smaller, and whose last
    /// literal, a byte the model was trained against, takes 4 to 6 bytes and opens a repeat of 4,400 bytes
    /// the parser finds 56 at a time: it stands 4,093 or 4,094 bytes ahead when the chunk ends, for 65,537
    /// in all.
    /// </summary>
    private static byte[] Make(int seed, int pairs, int nodes, int cheap)
    {
        var random = new Random(seed);
        byte literal = (byte)random.Next(256);
        int context = random.Next(8);
        byte[] repeat = new byte[4400];
        random.NextBytes(repeat);
        var content = new List<byte> { literal, repeat[0], repeat[1], (byte)~repeat[2], (byte)~repeat[3], 0x5A };
        content.AddRange(new byte[4_193_833 - content.Count]);

        // The repeat in pieces of 56 bytes, less than the length the parser takes without looking further.
        var pieces = new List<byte>();
        for (int start = 0; start < repeat.Length; start += 56)
        {
            int end = Math.Min(start + 56, repeat.Length);
            pieces.AddRange(repeat[start..end]);
            pieces.Add((byte)random.Next(256));
            if (end < repeat.Length)
            {
                pieces.AddRange(repeat[(end - 2)..(end + 3)]);
                pieces.Add((byte)random.Next(256));
            }
        }

        // The literal's probabilities, trained the other way: each bit of it then takes the most.
        var training = new List<byte>();
        for (int bit = nodes - 1; bit >= 0; bit--)
        {
            for (int n = 0; n < pairs; n++)
            {
                training.Add((byte)((context << 5) | random.Next(32)));
                int same = bit == 0 ? 0 : (literal >> (8 - bit)) << (8 - bit);
                int other = ((~literal >> (7 - bit)) & 1) << (7 - bit);
                training.Add((byte)(same | other | random.Next(1 << (7 - bit))));
            }
        }

        training.Add((byte)((context << 5) | random.Next(32)));
        byte[] noise = new byte[61_442 - pieces.Count - training.Count - cheap];
        random.NextBytes(noise);
        content.AddRange(noise[..4000]);
        content.AddRange(Enumerable.Repeat((byte)0x77, cheap));
        content.AddRange(noise[4000..]);
        content.AddRange(pieces);
        content.AddRange(training);
        content.Add(literal);
        content.AddRange(repeat);
        byte[] tail = new byte[3000];
        random.NextBytes(tail);
        content.AddRange(tail);
        return content.ToArray();
    }
}
