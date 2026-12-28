using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Threading;
using Xunit;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// What an encoder and a decoder on several threads hold to: no more blocks worked on at once than
/// their degree, though twice as many may be in flight; no more memory in the decoder's blocks than
/// its limit, counted as the array pool hands it out; and no stream that goes on, whole, past a block
/// a worker lost.
/// </summary>
public sealed class ParallelLimitTests
{
    /// <summary>A worker's fault, for the tests: what no compression throws on its own.</summary>
    private sealed class WorkerFault() : Exception("A worker's fault, for the test.");

    /// <summary>Text, which compresses slowly enough at preset 6 that the blocks of a wave overlap.</summary>
    private static byte[] Content(int length) => Shapes.Make(new Random(length), length, 2);

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void An_encoder_compresses_no_more_blocks_at_once_than_its_degree(int degree)
    {
        byte[] content = Content(6 << 20);
        var encoder = new XzEncoder(new XzCompressionOptions { Preset = 6, BlockSize = 128 << 10, MaxDegreeOfParallelism = degree });
        var file = new MemoryStream();
        Write(encoder, content, file);

        // Every block out, none compressing: a compressor is made only when the others are busy.
        Flush(encoder, file);
        Assert.InRange(encoder.IdleWorkerCount, 1, degree);

        Finish(encoder, file);
        Assert.Equal(content, Decode(file.ToArray()));
    }

    /// <summary>
    /// The compressors of the workers are counted in what the encoder holds, and the large ones let go of
    /// when a stream is abandoned, as when it ends, or when the pool trims the encoder.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_encoder_lets_go_of_its_large_workers_at_a_reset_or_a_trim(bool trim)
    {
        byte[] content = Content(3 << 20);
        var encoder = new XzEncoder(new XzCompressionOptions { Preset = 6, BlockSize = 256 << 10, MaxDegreeOfParallelism = 3 });
        long before = encoder.RetainedBytes;
        var file = new MemoryStream();
        Write(encoder, content, file);
        Flush(encoder, file);
        Assert.InRange(encoder.IdleWorkerCount, 1, 3);
        Assert.True(encoder.RetainedBytes > before + (encoder.IdleWorkerCount * (8L << 20)), $"{encoder.RetainedBytes} bytes counted with {encoder.IdleWorkerCount} workers");

        if (trim)
        {
            ((ManagedCompressions.Internal.IPooledCodec)encoder).Trim(0);
        }
        else
        {
            encoder.Reset();
        }

        Assert.Equal(0, encoder.IdleWorkerCount);
        Assert.True(encoder.RetainedBytes < before + (8L << 20), $"{encoder.RetainedBytes} bytes counted after, {before} before");

        // The encoder goes on: a stream after reads back.
        encoder.Reset();
        file.SetLength(0);
        Write(encoder, content, file);
        Finish(encoder, file);
        Assert.Equal(content, Decode(file.ToArray()));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void A_decoder_decodes_no_more_blocks_at_once_than_its_degree(int degree)
    {
        byte[] content = Content(16 << 20);
        byte[] file = Blocks(content, 512 << 10);
        var decoder = new XzDecoder(new XzDecompressionOptions { MaxDegreeOfParallelism = degree });
        Assert.Equal(content, Decode(decoder, file));

        // Every block out, none decoding: a decompressor is made only when the others are busy.
        Assert.InRange(decoder.IdleWorkerCount, 1, degree);
    }

    /// <summary>As the fuzzing has it: the blocks left to workers decoded on the calling thread, one after the other.</summary>
    [Fact]
    public void A_decoder_decodes_its_blocks_in_line_when_asked_to()
    {
        byte[] content = Content(2 << 20);
        byte[] file = Blocks(content, 128 << 10);
        int caller = Environment.CurrentManagedThreadId;
        int blocks = 0;
        var decoder = new XzDecoder(new XzDecompressionOptions { MaxDegreeOfParallelism = 2 })
        {
            InlineJobs = true,
            BlockFault = () =>
            {
                Assert.Equal(caller, Environment.CurrentManagedThreadId);
                blocks++;
            },
        };
        Assert.Equal(content, Decode(decoder, file));
        Assert.Equal(16, blocks);
        Assert.Equal(1, decoder.IdleWorkerCount);
    }

    /// <summary>
    /// Blocks of 100,000 bytes, whose content the pool hands out in 131,072 bytes, and their compressed
    /// bytes, some 21,000, in 32,768: 163,840 a block. Two of them fit in 400,000, three do not; one
    /// does not fit in 150,000, though the 121,000 or so it asks for do, and it is decoded on the
    /// calling thread.
    /// </summary>
    [Theory]
    [InlineData(400_000, true)]
    [InlineData(150_000, false)]
    public void A_decoder_holds_no_more_in_its_blocks_than_its_memory(long memory, bool parallel)
    {
        byte[] content = Content(4 << 20);
        byte[] file = Blocks(content, 100_000);
        var decoder = new XzDecoder(new XzDecompressionOptions { MaxDegreeOfParallelism = 8, MaxParallelMemory = memory });
        Assert.Equal(content, Decode(decoder, file));
        if (parallel)
        {
            Assert.InRange(decoder.MostInFlight, 163_840, memory);
            Assert.InRange(decoder.IdleWorkerCount, 1, 2);
        }
        else
        {
            Assert.Equal(0, decoder.MostInFlight);
            Assert.Equal(0, decoder.IdleWorkerCount);
        }
    }

    /// <summary>
    /// The largest degree a caller can ask for, whose double, the blocks in flight, no <see cref="int"/>
    /// holds: the same bytes as at any other, and more than one block decoding at once.
    /// </summary>
    [Fact]
    public void The_largest_degree_runs_as_any_other()
    {
        const int BlockSize = 128 << 10;
        byte[] content = Content(8 * BlockSize);
        byte[] expected = Blocks(content, BlockSize);
        var encoder = new XzEncoder(new XzCompressionOptions { Preset = 1, BlockSize = BlockSize, MaxDegreeOfParallelism = int.MaxValue });
        var file = new MemoryStream();
        Write(encoder, content, file);
        Finish(encoder, file);
        Assert.Equal(expected, file.ToArray());

        using var two = new CountdownEvent(2);
        int blocks = 0;
        bool together = true;
        var decoder = new XzDecoder(new XzDecompressionOptions { MaxDegreeOfParallelism = int.MaxValue })
        {
            BlockFault = () =>
            {
                // The first block waits for the second one to begin.
                if (Interlocked.Increment(ref blocks) <= 2)
                {
                    two.Signal();
                    together &= two.Wait(TimeSpan.FromSeconds(20));
                }
            },
        };
        Assert.Equal(content, Decode(decoder, expected));
        Assert.True(together, "one block at a time");
    }

    /// <summary>
    /// A block's worker throws: the exception comes out of a call, and every call after it refuses,
    /// rather than go on to a valid stream without that block. A reset begins a stream anew.
    /// </summary>
    [Fact]
    public void An_encoder_whose_worker_throws_goes_no_further_until_reset()
    {
        byte[] content = Content(2 << 20);
        var encoder = new XzEncoder(new XzCompressionOptions { Preset = 0, BlockSize = 64 << 10, MaxDegreeOfParallelism = 2 });
        int blocks = 0;
        encoder.BlockFault = () =>
        {
            if (Interlocked.Increment(ref blocks) == 5)
            {
                throw new WorkerFault();
            }
        };

        var file = new MemoryStream();
        Assert.Throws<WorkerFault>(() =>
        {
            Write(encoder, content, file);
            Finish(encoder, file);
        });

        byte[] room = new byte[1 << 16];
        Assert.Throws<InvalidOperationException>(() => encoder.Compress(content.AsSpan(0, 1000), room, out _, out _, isFinalBlock: false));
        Assert.Throws<InvalidOperationException>(() => encoder.Compress([], room, out _, out _, isFinalBlock: true));
        Assert.Throws<InvalidOperationException>(() => encoder.Flush(room, out _));
        Assert.Throws<InvalidOperationException>(() => encoder.FlushBlock(room, out _));

        encoder.BlockFault = null;
        encoder.Reset();
        file.SetLength(0);
        Write(encoder, content, file);
        Finish(encoder, file);
        Assert.Equal(content, Decode(file.ToArray()));
    }

    /// <summary>
    /// The same through a stream: the header and four blocks out, the next block's worker throws, out
    /// of the call that hands that block out, before it writes anything. Disposing of the stream does
    /// not end it, which would leave a valid file without that block: readers refuse it, cut short.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async System.Threading.Tasks.Task A_stream_whose_worker_throws_is_left_cut_short(bool async)
    {
        const int BlockSize = 64 << 10;
        byte[] content = Content(5 * BlockSize);
        var encoder = new XzEncoder(new XzCompressionOptions { Preset = 0, BlockSize = BlockSize, MaxDegreeOfParallelism = 2 });
        bool armed = false;
        encoder.BlockFault = () =>
        {
            if (Volatile.Read(ref armed))
            {
                throw new WorkerFault();
            }
        };

        var sink = new MemoryStream();
        var xz = new XzStream(sink, encoder, leaveOpen: true);
        CancellationToken token = TestContext.Current.CancellationToken;
        if (async)
        {
            await xz.WriteAsync(content.AsMemory(0, 4 * BlockSize), token);
            await xz.FlushAsync(token);
            Volatile.Write(ref armed, true);
            await Assert.ThrowsAsync<WorkerFault>(async () =>
            {
                await xz.WriteAsync(content.AsMemory(4 * BlockSize), token);
                await xz.FlushAsync(token);
            });
            await xz.DisposeAsync();
        }
        else
        {
            xz.Write(content, 0, 4 * BlockSize);
            xz.Flush();
            Volatile.Write(ref armed, true);
            Assert.Throws<WorkerFault>(() =>
            {
                xz.Write(content, 4 * BlockSize, BlockSize);
                xz.Flush();
            });
            xz.Dispose();
        }

        using var reader = new XzStream(new MemoryStream(sink.ToArray()), CompressionMode.Decompress);
        var read = new MemoryStream();
        InvalidDataException refusal = Assert.Throws<InvalidDataException>(() => reader.CopyTo(read));
        Assert.Equal("The .xz data ends inside a stream.", refusal.Message);
        Assert.Equal(content[..(4 * BlockSize)], read.ToArray());
    }

    /// <summary>
    /// A block's worker runs out of memory, which a worker may: the block is decoded again on the
    /// calling thread, alone, and the content comes out whole all the same.
    /// </summary>
    [Fact]
    public void A_decoder_whose_worker_runs_out_of_memory_decodes_the_block_itself()
    {
        byte[] content = Content(4 << 20);
        byte[] file = Blocks(content, 128 << 10);
        var decoder = new XzDecoder(new XzDecompressionOptions { MaxDegreeOfParallelism = 2 });
        int blocks = 0;
        decoder.BlockFault = () =>
        {
            if (Interlocked.Increment(ref blocks) % 3 == 0)
            {
                throw new OutOfMemoryException("A worker's fault, for the test.");
            }
        };

        Assert.Equal(content, Decode(decoder, file));
        Assert.True(blocks >= 3, $"{blocks} blocks went to workers");
    }

    /// <summary>
    /// A block a worker refused is decoded again on the calling thread, in a window of its own:
    /// counted in what the decoder holds, and let go of with the stream. The pool of the streams' decoders,
    /// which keeps those that hold little, would otherwise keep it for as long as they serve.
    /// </summary>
    [Fact]
    public void A_decoder_lets_go_of_the_window_of_a_block_it_decoded_again()
    {
        const int BlockSize = 4 << 20;
        byte[] block = Content(BlockSize);
        byte[] damaged = Blocks([.. block, .. block, .. block], BlockSize);

        // The last byte of the first block, its check's: the second one, the same, starts after it.
        ReadOnlySpan<byte> header = damaged.AsSpan(12, 12);
        damaged[24 + damaged.AsSpan(24).IndexOf(header) - 1] ^= 1;
        var decoder = new XzDecoder(new XzDecompressionOptions { MaxDegreeOfParallelism = 3 });
        byte[] room = new byte[1 << 16];
        long most = 0;
        for (int stream = 0; stream < 2; stream++)
        {
            int position = 0;
            OperationStatus status;
            do
            {
                status = decoder.Decompress(damaged.AsSpan(position), room, out int consumed, out _);
                position += consumed;
                most = Math.Max(most, decoder.RetainedBytes);
            }
            while (status == OperationStatus.DestinationTooSmall);
            Assert.Equal(OperationStatus.InvalidData, status);
            Assert.Equal(XzError.CheckMismatch, decoder.LastError);

            // Preset 1's dictionary, 1 MiB, and room for a chunk after it, 2 MiB.
            Assert.InRange(most, 3 << 20, BlockSize);
            decoder.Reset();
            Assert.InRange(decoder.RetainedBytes, 0, 1 << 20);
        }
    }

    /// <summary><paramref name="content"/> in blocks of <paramref name="blockSize"/>, both sizes in their headers.</summary>
    private static byte[] Blocks(byte[] content, int blockSize)
    {
        var encoder = new XzEncoder(new XzCompressionOptions { Preset = 1, BlockSize = blockSize, MaxDegreeOfParallelism = 4 });
        var file = new MemoryStream();
        Write(encoder, content, file);
        Finish(encoder, file);
        return file.ToArray();
    }

    private static void Write(XzEncoder encoder, ReadOnlySpan<byte> content, MemoryStream file)
    {
        byte[] room = new byte[1 << 16];
        while (!content.IsEmpty)
        {
            encoder.Compress(content[..Math.Min(content.Length, 100_000)], room, out int consumed, out int written, isFinalBlock: false);
            content = content[consumed..];
            file.Write(room, 0, written);
        }
    }

    private static void Flush(XzEncoder encoder, MemoryStream file)
    {
        byte[] room = new byte[1 << 16];
        OperationStatus status;
        do
        {
            status = encoder.Flush(room, out int written);
            file.Write(room, 0, written);
        }
        while (status == OperationStatus.DestinationTooSmall);
    }

    private static void Finish(XzEncoder encoder, MemoryStream file)
    {
        byte[] room = new byte[1 << 16];
        OperationStatus status;
        do
        {
            status = encoder.Compress([], room, out _, out int written, isFinalBlock: true);
            file.Write(room, 0, written);
        }
        while (status == OperationStatus.DestinationTooSmall);
    }

    private static byte[] Decode(byte[] file)
    {
        using var xz = new XzStream(new MemoryStream(file), CompressionMode.Decompress);
        var content = new MemoryStream();
        xz.CopyTo(content);
        return content.ToArray();
    }

    private static byte[] Decode(XzDecoder decoder, byte[] file)
    {
        var content = new MemoryStream();
        byte[] room = new byte[1 << 20];
        int position = 0;
        while (true)
        {
            OperationStatus status = decoder.Decompress(file.AsSpan(position), room, out int consumed, out int written);
            position += consumed;
            content.Write(room, 0, written);
            Assert.NotEqual(OperationStatus.InvalidData, status);
            if (position == file.Length && status is OperationStatus.Done or OperationStatus.NeedMoreData)
            {
                Assert.Equal(XzError.None, decoder.EndOfInput());
                return content.ToArray();
            }
        }
    }
}
