using System;
using System.Buffers;
using Xunit;

namespace ManagedCompressions.Zstd.Tests.Streaming;

/// <summary>
/// A <see cref="ZstdEncoder"/> that has written gigabytes, then a frame large enough for its raw
/// dictionary to be loaded into the tables rather than attached: the frame started at the encoder's
/// high index without counting the dictionary's. The dictionary then ended past the overflow correction,
/// which dropped it, and the frame was not a new encoder's; or, larger than libzstd's
/// <c>ZSTD_CHUNKSIZE_MAX</c>, past 4 GiB, where its end wrapped and its tables were filled from outside it.
/// </summary>
public sealed class HighIndexDictionaryTests
{
    /// <summary>
    /// A first frame of zeros, its size unknown, the dictionary attached: it starts past the 16 MiB the
    /// attached dictionary's tables index, and ends at 3,476 MiB, below the restart at 3,484 MiB. The
    /// 32 MiB of the dictionary loaded next take the indices past the correction at 3,500 MiB: it came
    /// at the first block, while the frame's matches still reached into the dictionary.
    /// </summary>
    private const long FirstFrame = 3460L << 20;

    [Fact]
    public void A_dictionary_loaded_at_a_high_index_gives_a_new_encoders_frame()
    {
        byte[] dictionary = Dictionary(32 << 20);
        byte[] data = Content(dictionary, 200 << 20);
        var options = new ZstdCompressionOptions { Level = 1, Dictionary = dictionary };

        var reused = new ZstdEncoder(options);
        WriteZeros(reused, FirstFrame);
        byte[] actual = Frame(reused, data);
        byte[] expected = Frame(new ZstdEncoder(options), data);

        Assert.True(expected.AsSpan().SequenceEqual(actual), $"{actual.Length} bytes, a new encoder's {expected.Length}");
        byte[] decoded = new byte[data.Length];
        Assert.Equal(OperationStatus.Done, new ZstdDecompressor(dictionary).Decompress(actual, decoded, out _, out int written));
        Assert.Equal(data.Length, written);
        Assert.True(data.AsSpan().SequenceEqual(decoded));
    }

    [Fact]
    public void A_dictionary_larger_than_libzstds_chunk_loads_at_a_high_index()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("MANAGEDCOMPRESSIONS_LARGE_TESTS") == "1", "MANAGEDCOMPRESSIONS_LARGE_TESTS=1 runs it: some 3 GiB of memory");
        byte[] dictionary = Dictionary(700 << 20);
        var options = new ZstdCompressionOptions { Level = 1, Dictionary = dictionary };
        var reused = new ZstdEncoder(options);
        WriteZeros(reused, 3400L << 20);

        // Pledged at six times the dictionary or more, so that it is loaded; its first megabyte is enough.
        reused.SetSourceLength(4300L << 20);
        byte[] piece = dictionary.AsSpan(123_456, 1 << 20).ToArray();
        byte[] output = new byte[2 << 20];
        Assert.Equal(OperationStatus.Done, reused.Compress(piece, output, out int consumed, out int written, isFinalBlock: false));

        var fresh = new ZstdEncoder(options);
        fresh.SetSourceLength(4300L << 20);
        byte[] expected = new byte[2 << 20];
        Assert.Equal(OperationStatus.Done, fresh.Compress(piece, expected, out _, out int expectedWritten, isFinalBlock: false));
        Assert.Equal(piece.Length, consumed);
        Assert.True(expected.AsSpan(0, expectedWritten).SequenceEqual(output.AsSpan(0, written)));
    }

    /// <summary>Raw content: noise, without zstd's dictionary magic.</summary>
    private static byte[] Dictionary(int size)
    {
        byte[] dictionary = GC.AllocateUninitializedArray<byte>(size);
        new Random(1).NextBytes(dictionary);
        dictionary[0] = 1;
        return dictionary;
    }

    /// <summary>Pieces of the dictionary's end, which its tables index, of the content before, and noise.</summary>
    private static byte[] Content(byte[] dictionary, int size)
    {
        var random = new Random(7);
        byte[] data = new byte[size];
        for (int at = 0; at < size;)
        {
            int length = Math.Min(size - at, random.Next(1, 60_000));
            switch (random.Next(3))
            {
                case 0:
                    dictionary.AsSpan(dictionary.Length - 60_000 + random.Next(0, 60_000 - length), length).CopyTo(data.AsSpan(at));
                    break;
                case 1 when at > 400_000:
                    data.AsSpan(at - random.Next(length, 400_000), length).CopyTo(data.AsSpan(at));
                    break;
                default:
                    random.NextBytes(data.AsSpan(at, length));
                    break;
            }

            at += length;
        }

        return data;
    }

    private static void WriteZeros(ZstdEncoder encoder, long total)
    {
        byte[] zeros = new byte[64 << 20];
        byte[] output = new byte[1 << 20];
        for (long done = 0; done < total;)
        {
            int piece = (int)Math.Min(zeros.Length, total - done);
            bool final = done + piece == total;
            ReadOnlySpan<byte> source = zeros.AsSpan(0, piece);
            OperationStatus status;
            do
            {
                status = encoder.Compress(source, output, out int consumed, out _, final);
                source = source[consumed..];
                done += consumed;
            }
            while (status == OperationStatus.DestinationTooSmall || (!final && !source.IsEmpty));
        }
    }

    private static byte[] Frame(ZstdEncoder encoder, byte[] data)
    {
        encoder.SetSourceLength(data.Length);
        byte[] frame = new byte[ZstdEncoder.GetMaxCompressedLength(data.Length)];
        int read = 0;
        int written = 0;
        for (;;)
        {
            int piece = Math.Min(data.Length - read, 16 << 20);
            bool final = read + piece == data.Length;
            OperationStatus status = encoder.Compress(data.AsSpan(read, piece), frame.AsSpan(written), out int consumed, out int count, final);
            read += consumed;
            written += count;
            if (final && status == OperationStatus.Done)
            {
                return frame[..written];
            }
        }
    }
}
