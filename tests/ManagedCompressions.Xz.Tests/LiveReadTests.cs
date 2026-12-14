using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using Xunit;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// What an <see cref="XzStream"/> writer flushes is read before it writes on (<see cref="ManagedCompressions.Tests.LiveReads"/>).
/// An LZMA chunk was decoded only once the byte after it had come: liblzma decodes what it has. A
/// reader on several threads decodes a block that declares its sizes on the thread pool, and reads on
/// while it does, as liblzma's <c>lzma_stream_decoder_mt</c> under the usual loop: such blocks are not
/// read live, the one exception to the convention (docs/conventions.md, "Reading live").
/// </summary>
public sealed class LiveReadTests
{
    [Theory]
    [InlineData(0, null, 1)]
    [InlineData(6, null, 1)]
    [InlineData(1, 256L << 10, 1)]
    [InlineData(1, null, 4)]
    public void What_a_writer_flushes_is_read_before_it_writes_on(int preset, long? blockSize, int readerThreads) =>
        ManagedCompressions.Tests.LiveReads.Check(
            s => new XzStream(s, new XzCompressionOptions { Preset = preset, BlockSize = blockSize }, leaveOpen: true),
            s => new XzStream(s, new XzDecompressionOptions { MaxDegreeOfParallelism = readerThreads }),
            $"XzStream, preset {preset}, blocks of {blockSize?.ToString() ?? "any size"}, read on {readerThreads} threads");

    /// <summary>
    /// The exception, pinned: in blocks that declare their sizes, a reader on several threads sends a
    /// flushed block to the thread pool, and gives its content at once only if the block is decoded by
    /// the time the reader looks; otherwise it asks the underlying stream for more first, which on a
    /// live connection waits for the writer. Which of the two happens depends on the threads, so on
    /// several threads only the content is checked, and that no read takes more than the stream holds.
    /// On one thread, the content comes as soon as the block's own bytes have.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void A_flushed_block_reads_live_on_one_thread_and_maybe_not_on_several(int readerThreads)
    {
        var random = new Random(3);
        int[] sizes = [1000, 5000, 300];
        var messages = new List<byte[]>();
        var pieces = new List<byte[]>();
        var written = new MemoryStream();
        int sent = 0;
        using (var writer = new XzStream(written, new XzCompressionOptions { Preset = 1, BlockSize = 256 << 10 }, leaveOpen: true))
        {
            foreach (int size in sizes)
            {
                byte[] message = new byte[size];
                random.NextBytes(message);
                messages.Add(message);
                writer.Write(message);
                writer.Flush();
                pieces.Add(written.ToArray()[sent..]);
                sent = (int)written.Length;
            }
        }

        pieces.Add(written.ToArray()[sent..]);
        var source = new PieceSource(pieces);
        using var reader = new XzStream(source, new XzDecompressionOptions { MaxDegreeOfParallelism = readerThreads });
        for (int i = 0; i < messages.Count; i++)
        {
            byte[] read = new byte[messages[i].Length];
            reader.ReadExactly(read);
            Assert.Equal(messages[i], read);
            if (readerThreads == 1)
            {
                Assert.Equal(i + 1, source.Taken);
            }
            else
            {
                Assert.InRange(source.Taken, i + 1, pieces.Count);
            }
        }

        Assert.Equal(0, reader.Read(new byte[1]));
    }

    /// <summary>Gives the pieces one after the other, taking the next only once the last one is read whole.</summary>
    private sealed class PieceSource(List<byte[]> pieces) : Stream
    {
        private int _offset;

        /// <summary>The pieces taken so far: what the writer had sent when the reader asked.</summary>
        public int Taken { get; private set; }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            while (Taken == 0 || _offset == pieces[Taken - 1].Length)
            {
                if (Taken == pieces.Count)
                {
                    return 0;
                }

                Taken++;
                _offset = 0;
            }

            byte[] piece = pieces[Taken - 1];
            int count = Math.Min(buffer.Length, piece.Length - _offset);
            piece.AsSpan(_offset, count).CopyTo(buffer);
            _offset += count;
            return count;
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
