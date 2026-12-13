using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using Xunit;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>
/// The history of linked blocks, kept in the decoder's window across calls: a reader of small pieces
/// of blocks stored as they are moves about a byte of it for each byte it reads, not 64 KiB a call,
/// and reads the content whole, the blocks after them reaching back into it.
/// </summary>
public sealed class HistoryWindowTests
{
    /// <summary>
    /// Stored blocks, of noise, each followed by a compressed one made of pieces of the content before
    /// it, up to 64 KiB back: the second reaches into the first through the window's history.
    /// </summary>
    private static byte[] Content(int pairs, int seed)
    {
        var random = new Random(seed);
        const int Half = 64 << 10;
        byte[] content = new byte[pairs * 2 * Half];
        for (int pair = 0; pair < pairs; pair++)
        {
            int start = pair * 2 * Half;
            random.NextBytes(content.AsSpan(start, Half));
            int position = start + Half;
            int end = position + Half;
            while (position < end)
            {
                int length = Math.Min(end - position, random.Next(4, 300));
                int distance = random.Next(length, Math.Min(position, 65535) + 1);
                content.AsSpan(position - distance, length).CopyTo(content.AsSpan(position));
                position += length;
            }
        }

        return content;
    }

    private static byte[] Frame(byte[] content, Lz4BlockSize blockSize)
    {
        var options = new Lz4FrameCompressionOptions { BlockSize = blockSize, IndependentBlocks = false, ContentChecksum = true };
        var compressor = new Lz4FrameCompressor(options);
        byte[] frame = new byte[compressor.GetMaxCompressedLength(content.Length)];
        return frame[..compressor.Compress(content, frame)];
    }

    [Theory]
    [InlineData(Lz4BlockSize.Max64KB, 1)]
    [InlineData(Lz4BlockSize.Max64KB, 7)]
    [InlineData(Lz4BlockSize.Max64KB, 100)]
    [InlineData(Lz4BlockSize.Max64KB, 4096)]
    [InlineData(Lz4BlockSize.Max256KB, 1)]
    [InlineData(Lz4BlockSize.Max256KB, 333)]
    [InlineData(Lz4BlockSize.Max4MB, 13)]
    [InlineData(Lz4BlockSize.Max4MB, 70_000)]
    [InlineData(Lz4BlockSize.Max64KB, 0)]
    [InlineData(Lz4BlockSize.Max1MB, 0)]
    public void A_reader_of_small_pieces_moves_about_a_byte_of_history_for_each_byte_it_reads(Lz4BlockSize blockSize, int room)
    {
        byte[] content = Content(pairs: 3, seed: room + (int)blockSize);
        byte[] frame = Frame(content, blockSize);
        var decoder = new Lz4FrameDecoder();
        var random = new Random(room);
        byte[] read = new byte[content.Length];
        byte[] output = new byte[70_000];
        int consumed = 0;
        int written = 0;
        OperationStatus status;
        do
        {
            // Room 0: a mix of sizes, from 1 to past a 64 KiB block.
            int size = room > 0 ? room : random.Next(1, output.Length + 1);
            int input = Math.Min(frame.Length - consumed, random.Next(1, 3000));
            status = decoder.Decompress(frame.AsSpan(consumed, input), output.AsSpan(0, size), out int taken, out int wrote);
            Assert.NotEqual(OperationStatus.InvalidData, status);
            output.AsSpan(0, wrote).CopyTo(read.AsSpan(written));
            consumed += taken;
            written += wrote;
        }
        while (status != OperationStatus.Done);

        Assert.Equal(frame.Length, consumed);
        Assert.Equal(content.Length, written);
        Assert.True(content.AsSpan().SequenceEqual(read), "the content reads back");
        Assert.True(
            decoder.HistoryMoved <= 2L * content.Length,
            $"{decoder.HistoryMoved} bytes of history moved for {content.Length} bytes read");
    }

    [Fact]
    public void A_stream_read_a_byte_at_a_time_moves_about_a_byte_of_history_for_each()
    {
        byte[] content = Content(pairs: 2, seed: 5);
        using var stream = new Lz4Stream(new MemoryStream(Frame(content, Lz4BlockSize.Max64KB)), CompressionMode.Decompress);
        for (int i = 0; i < content.Length; i++)
        {
            Assert.Equal(content[i], stream.ReadByte());
        }

        Assert.Equal(-1, stream.ReadByte());
        Assert.True(
            stream.Decoder!.HistoryMoved <= 2L * content.Length,
            $"{stream.Decoder.HistoryMoved} bytes of history moved for {content.Length} bytes read");
    }
}
