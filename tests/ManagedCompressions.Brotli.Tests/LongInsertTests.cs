using System;
using System.Buffers;
using System.IO;
using ManagedCompressions.Brotli.Tests.Support;
using Xunit;

namespace ManagedCompressions.Brotli.Tests;

/// <summary>
/// Commands that insert thousands of literals, given in pieces that end inside them: the stream decoder goes
/// on from where it was, not from the command's start, and decodes what brotli decodes.
/// </summary>
public sealed class LongInsertTests
{
    /// <summary>
    /// 82 bytes that hold 16 MiB, in one command: received a byte at a time, each of the last 63 bytes had the
    /// decoder decode the command from its start.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    public void A_command_received_in_pieces_is_decoded_about_once(int piece)
    {
        const int Length = 1 << 24;
        byte[] stream = LongInsertStreams.OneByte(Length, 21);
        Assert.Equal(82, stream.Length);
        var decoder = new BrotliStreamDecoder();
        byte[] buffer = new byte[1 << 16];
        int position = 0;
        int calls = 0;
        long content = 0;
        long contentBeforeTheEnd = 0;
        OperationStatus status;
        do
        {
            status = decoder.Decompress(stream.AsSpan(position, Math.Min(piece, stream.Length - position)), buffer, out int consumed, out int written);
            Assert.False(buffer.AsSpan(0, written).ContainsAnyExcept((byte)'a'), "other content");
            position += consumed;
            content += written;
            calls++;
            if (position < stream.Length)
            {
                contentBeforeTheEnd = content;
            }
        }
        while (status == OperationStatus.DestinationTooSmall || (status == OperationStatus.NeedMoreData && position < stream.Length));

        Assert.Equal(OperationStatus.Done, status);
        Assert.Equal(Length, content);

        // A thousand literals or so at each call, before its piece and with it.
        Assert.True(decoder.DecodedAgain <= calls * 2048L, $"{decoder.DecodedAgain} bytes decoded again in {calls} calls");

        // And the literals decoded are given at once: all those of the first block, before the stream's end.
        Assert.True(contentBeforeTheEnd >= Length - (21 * 16_625), $"{contentBeforeTheEnd} bytes given before the last piece");
    }

    /// <summary>
    /// The pieces of 65 to 300 bytes have the fast loop, which needs 64 bytes ahead, go on from the middle of a
    /// command; those of one byte end the input at every place.
    /// </summary>
    [Fact]
    public void Decodes_what_brotli_and_DotNet_decode_in_the_same_pieces()
    {
        byte[] buffer = new byte[1 << 17];
        byte[] dotNetBuffer = new byte[1 << 17];
        var decoder = new BrotliStreamDecoder();
        for (int seed = 0; seed < 200; seed++)
        {
            byte[] stream = LongInsertStreams.Random(seed);
            (int result, _, int nativeConsumed, byte[] expected) = NativeBrotli.Decompress(stream, 1 << 17);
            Assert.Equal(1, result);
            Assert.Equal(stream.Length, nativeConsumed);
            foreach ((int least, int most) in ((int, int)[])[(1, 1), (1, 20), (65, 300), (1, 3000), (stream.Length, stream.Length)])
            {
                var random = new Random(seed);
                var dotNet = new System.IO.Compression.BrotliDecoder();
                decoder.Reset();
                int position = 0;
                int dotNetPosition = 0;
                int content = 0;
                int dotNetContent = 0;
                OperationStatus status;
                do
                {
                    int piece = Math.Min(random.Next(least, most + 1), stream.Length - position);
                    status = decoder.Decompress(stream.AsSpan(position, piece), buffer.AsSpan(content), out int consumed, out int written);
                    OperationStatus dotNetStatus = dotNet.Decompress(stream.AsSpan(dotNetPosition, piece), dotNetBuffer.AsSpan(dotNetContent), out int dotNetConsumed, out int dotNetWritten);
                    Assert.True(status == dotNetStatus && consumed == dotNetConsumed, $"stream {seed}, pieces of {least} to {most}, at {position}: {status} {decoder.LastError}, {consumed} bytes read; .NET: {dotNetStatus}, {dotNetConsumed}");
                    position += consumed;
                    content += written;
                    dotNetPosition += dotNetConsumed;
                    dotNetContent += dotNetWritten;
                }
                while (status == OperationStatus.NeedMoreData);

                dotNet.Dispose();
                Assert.Equal(OperationStatus.Done, status);
                Assert.Equal(stream.Length, position);
                Assert.True(expected.AsSpan().SequenceEqual(buffer.AsSpan(0, content)), $"stream {seed}, pieces of {least} to {most}: not brotli's content");
                Assert.True(expected.AsSpan().SequenceEqual(dotNetBuffer.AsSpan(0, dotNetContent)), $"stream {seed}, pieces of {least} to {most}: not .NET's content");
            }
        }
    }

    /// <summary>A stream cut in two at each of its bytes, with a destination that holds the content, and with a small one.</summary>
    [Theory]
    [InlineData(1 << 17)]
    [InlineData(700)]
    public void Decodes_a_stream_cut_in_two_anywhere(int room)
    {
        byte[] content = new byte[1 << 17];
        var decoder = new BrotliStreamDecoder();
        int cuts = 0;
        for (int seed = 0; cuts < 5000; seed++)
        {
            byte[] stream = LongInsertStreams.Random(seed);
            byte[] expected = NativeBrotli.Decompress(stream, 1 << 17).Output;
            for (int cut = 1; cut < stream.Length; cut++, cuts++)
            {
                decoder.Reset();
                int position = 0;
                int length = 0;
                OperationStatus status;
                do
                {
                    int end = position < cut ? cut : stream.Length;
                    status = decoder.Decompress(stream.AsSpan(position..end), content.AsSpan(length, Math.Min(room, content.Length - length)), out int consumed, out int written);
                    position += consumed;
                    length += written;
                }
                while (status is OperationStatus.NeedMoreData or OperationStatus.DestinationTooSmall);

                Assert.True(status == OperationStatus.Done && position == stream.Length, $"stream {seed} cut at {cut}: {status} {decoder.LastError} at {position} of {stream.Length}");
                Assert.True(expected.AsSpan().SequenceEqual(content.AsSpan(0, length)), $"stream {seed} cut at {cut}: other content");
            }
        }
    }

    /// <summary>The verdict and the content do not depend on the pieces, whatever is wrong with the stream.</summary>
    [Fact]
    public void Refuses_in_pieces_what_the_one_shot_decoder_refuses()
    {
        byte[] whole = new byte[1 << 22];
        byte[] buffer = new byte[1 << 16];
        var oneShot = new BrotliDecompressor();
        var decoder = new BrotliStreamDecoder();
        int refused = 0;
        for (int seed = 0; seed < 1000; seed++)
        {
            byte[] stream = LongInsertStreams.Random(seed);
            var random = new Random(seed);

            // Half of the time within the header, whose changes break the most.
            int at = random.Next(random.Next(2) == 0 ? Math.Min(100, stream.Length) : stream.Length);
            stream[at] ^= (byte)(1 << random.Next(8));
            OperationStatus expected = oneShot.Decompress(stream, whole, out int expectedConsumed, out int expectedWritten);
            decoder.Reset();
            var content = new MemoryStream();
            int position = 0;
            OperationStatus status;
            do
            {
                int piece = Math.Min(random.Next(1, seed % 2 == 0 ? 20 : 400), stream.Length - position);
                status = decoder.Decompress(stream.AsSpan(position, piece), buffer, out int consumed, out int written);
                content.Write(buffer, 0, written);
                position += consumed;
            }
            while ((status == OperationStatus.NeedMoreData && position < stream.Length) || status == OperationStatus.DestinationTooSmall);

            // A length changed may give more content than the one-shot decoder has room for here.
            if (expected != OperationStatus.DestinationTooSmall)
            {
                Assert.True(expected == status, $"stream {seed}, bit changed in byte {at}: {status} {decoder.LastError}, whole {expected} {oneShot.LastError}");
            }

            if (expected == OperationStatus.InvalidData)
            {
                refused++;
                Assert.Equal(oneShot.LastError, decoder.LastError);
            }
            else if (expected == OperationStatus.Done)
            {
                Assert.Equal(expectedConsumed, position);
                Assert.True(whole.AsSpan(0, expectedWritten).SequenceEqual(content.ToArray()), $"stream {seed}, bit changed in byte {at}: other content");
            }
        }

        Assert.True(refused > 50, $"only {refused} streams refused");
    }
}
