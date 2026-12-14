using System;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace ManagedCompressions.Tests;

/// <summary>
/// A writer that sends messages, each followed by <see cref="Stream.Flush()"/>, and a reader on the
/// other side of a live connection, which has nothing more to give until the next message: the reader
/// must read each message whole as soon as it is flushed, as liblzma, zlib, libzstd, liblz4 and brotli
/// give it. A request and its reply over a compressed stream would otherwise wait on each other.
/// Linked into each library's tests.
/// </summary>
internal static class LiveReads
{
    private static readonly int[] Sizes = [1, 10, 100, 1000, 5000, 70_000, 100_000, 1 << 20, 7, 300_000];

    /// <summary>
    /// Messages written through <paramref name="openWriter"/>, flushed one by one, are read back through
    /// <paramref name="openReader"/> on a source that holds only what was flushed so far.
    /// </summary>
    /// <param name="openWriter">A compressing stream over the underlying stream, which it leaves open.</param>
    /// <param name="openReader">A decompressing stream over the live source.</param>
    /// <param name="what">The case, for the messages of the assertions.</param>
    /// <param name="sizes">The sizes of the messages, in their order; a mix from 1 byte to 1 MiB by default.</param>
    public static void Check(Func<Stream, Stream> openWriter, Func<Stream, Stream> openReader, string what, int[]? sizes = null)
    {
        sizes ??= Sizes;
        foreach (bool text in new[] { true, false })
        {
            var random = new Random(text ? 1 : 2);
            var written = new MemoryStream();
            var live = new LiveSource();
            using Stream writer = openWriter(written);
            using Stream reader = openReader(live);
            byte[] buffer = new byte[sizes.Max()];
            int sent = 0;
            foreach (int size in sizes)
            {
                byte[] message = Message(random, size, text);
                writer.Write(message);
                writer.Flush();
                live.Arrive(written.GetBuffer().AsSpan(sent, (int)written.Length - sent));
                sent = (int)written.Length;

                int total = 0;
                try
                {
                    while (total < size)
                    {
                        int count = reader.Read(buffer, total, size - total);
                        Assert.True(count > 0, $"{what}: the stream ended {total} bytes into a message of {size}");
                        total += count;
                    }
                }
                catch (LiveSource.WouldWait)
                {
                    Assert.Fail($"{what}, {(text ? "text" : "noise")}: {total} of a flushed message of {size} bytes read, then the reader waits for the writer");
                }

                Assert.True(buffer.AsSpan(0, size).SequenceEqual(message), $"{what}: a message of {size} bytes read back differs");
            }
        }
    }

    private static byte[] Message(Random random, int size, bool text)
    {
        byte[] message = new byte[size];
        if (!text)
        {
            random.NextBytes(message);
            return message;
        }

        string[] words = ["stream", "flush", "reader", "writer", "message", "block", "window", "the", "a", "of", "compressed", "live"];
        var builder = new StringBuilder(size + 16);
        while (builder.Length < size)
        {
            builder.Append(words[random.Next(words.Length)]).Append(random.Next(8) == 0 ? ".\n" : " ");
        }

        Encoding.ASCII.GetBytes(builder.ToString(0, size), message);
        return message;
    }

    /// <summary>A connection's receiving end: it gives what has arrived, and throws rather than wait for more.</summary>
    private sealed class LiveSource : Stream
    {
        private readonly MemoryStream _arrived = new();
        private int _read;

        public void Arrive(ReadOnlySpan<byte> bytes) => _arrived.Write(bytes);

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int available = (int)_arrived.Length - _read;
            if (available == 0)
            {
                throw new WouldWait();
            }

            int count = Math.Min(available, buffer.Length);
            _arrived.GetBuffer().AsSpan(_read, count).CopyTo(buffer);
            _read += count;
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

        /// <summary>The reader asked for more than has arrived: on a real connection, it would wait.</summary>
        public sealed class WouldWait : Exception
        {
        }
    }
}
