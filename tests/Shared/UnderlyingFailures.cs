using System;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace ManagedCompressions.Tests;

/// <summary>
/// A compressing stream whose underlying stream throws in the middle of a <see cref="Stream.Flush()"/>,
/// once or for good: the exception comes through, and the six streams go on alike, whatever the format.
/// When a write threw, its bytes are lost: every write and flush throws an <see cref="IOException"/> from
/// then on, the failure passed or not. When only the underlying stream's own flush threw, nothing is: the
/// next ones succeed once the failure has passed, and throw it again while it lasts. The disposal writes
/// nothing more after a lost write and throws nothing, and a second one does nothing. A stream opened
/// after, with a codec the pool took back, writes what it writes otherwise. What the stream wrote before a
/// lost write never reads back as whole (<see cref="CheckLostWritesAsync"/>). Linked into each library's tests.
/// </summary>
internal static class UnderlyingFailures
{
    /// <summary>The rule, through <see cref="Stream.Flush()"/> and through <see cref="Stream.FlushAsync(System.Threading.CancellationToken)"/>.</summary>
    /// <param name="openWriter">A compressing stream over the underlying stream; it disposes of it or not.</param>
    /// <param name="openReader">A decompressing stream over the bytes written.</param>
    /// <param name="what">The case, for the messages of the assertions.</param>
    public static async Task CheckAsync(Func<Stream, Stream> openWriter, Func<Stream, Stream> openReader, string what)
    {
        // Noise: what the streams hold of it, the flush writes in one write or several.
        byte[] content = new byte[3 << 20];
        new Random(5).NextBytes(content);
        byte[] text = new byte[100_000];
        for (int i = 0; i < text.Length; i++)
        {
            text[i] = (byte)"failing underlying stream, "[i % 27];
        }

        byte[] reference = Write(openWriter, text);
        for (int variant = 0; variant < 8; variant++)
        {
            (bool lasting, bool async, bool writes) = ((variant & 1) != 0, (variant & 2) != 0, (variant & 4) == 0);
            string where = $"{what}, {(async ? "FlushAsync" : "Flush")} failing at its first {(writes ? "write or flush" : "flush")} of the underlying stream, {(lasting ? "for good" : "once")}";
            var underlying = new FailingStream { CountsWrites = writes };
            Stream stream = openWriter(underlying);
            stream.Write(content);
            underlying.FailFrom(underlying.Calls + 1, lasting);
            Exception? flush = async
                ? await Record.ExceptionAsync(() => stream.FlushAsync(TestContext.Current.CancellationToken))
                : Record.Exception(stream.Flush);
            Assert.True(flush is IOException, $"{where}: the flush threw {flush?.GetType().Name ?? "nothing"}, not the underlying stream's IOException");

            bool lost = underlying.WritesLost > 0;
            Exception? write = Record.Exception(() => stream.Write(text, 0, 10));
            Assert.True(lost ? write is IOException : write is null, $"{where}: the next write threw {write?.GetType().Name ?? "nothing"}: {write?.Message}");
            Exception? flushAgain = Record.Exception(stream.Flush);
            Exception? dispose = Record.Exception(stream.Dispose);
            Assert.True(lost || lasting ? flushAgain is IOException : flushAgain is null, $"{where}: the next flush threw {flushAgain?.GetType().Name ?? "nothing"}");
            Assert.True(dispose is null, $"{where}: the disposal threw {dispose?.GetType().Name}");
            Assert.Null(Record.Exception(stream.Dispose));

            // The pool's codecs, the failed stream's among them, write what they write otherwise.
            for (int i = 0; i < 3; i++)
            {
                byte[] again = Write(openWriter, text);
                Assert.True(again.AsSpan().SequenceEqual(reference), $"{where}: a stream opened after writes other bytes");
                using Stream reader = openReader(new MemoryStream(again));
                var decoded = new MemoryStream();
                reader.CopyTo(decoded);
                Assert.True(decoded.ToArray().AsSpan().SequenceEqual(text), $"{where}: a stream opened after does not read back");
            }
        }
    }

    /// <summary>
    /// A write of the underlying stream throws, having taken none of its bytes or half of them: the
    /// content is lost, and the output, which the disposal does not end, is refused by the reader, or
    /// empty if nothing reached it. The writer goes on writing after the exception, and each of its calls
    /// throws and writes nothing, or disposes at once, as <c>using</c> does; it flushes after each write or
    /// never. Up to 0.5.0, the disposal ended the output
    /// all the same, which could then read back without an error and without that content: from
    /// <c>Lz4Stream</c>, <c>ZstdStream</c>, <c>BrotliCompressionStream</c>, <c>LzmaStream</c>, and
    /// <c>ZlibCompressionStream</c> in raw DEFLATE.
    /// </summary>
    /// <param name="openWriter">A compressing stream over the underlying stream, left open.</param>
    /// <param name="openReader">A decompressing stream over the bytes written.</param>
    /// <param name="what">The case, for the messages of the assertions.</param>
    public static async Task CheckLostWritesAsync(Func<Stream, Stream> openWriter, Func<Stream, Stream> openReader, string what)
    {
        // Half noise: large enough for a dozen writes to the underlying stream, whatever the format.
        var random = new Random(9);
        byte[] content = new byte[1 << 20];
        for (int i = 0; i < content.Length; i++)
        {
            content[i] = (byte)(random.Next(2) == 0 ? random.Next(256) : i >> 9);
        }

        int lost = 0;
        for (int variant = 0; variant < 20; variant++)
        {
            (bool async, bool half, bool flush, bool goOn) = ((variant & 1) != 0, (variant & 2) != 0, (variant & 4) != 0, (variant & 8) != 0);

            // Pieces whose flush is one write of the underlying stream, so that the write lost is a whole
            // block; or one write of it all, whose end the stream never reaches.
            int length = variant < 16 ? 40_000 : content.Length;
            foreach (int failing in (int[])[1, 2, 3, 6, 9])
            {
                string where = $"{what}, write {failing} of the underlying stream throwing{(half ? " half-way" : string.Empty)}, {(async ? "asynchronous" : "synchronous")}{(flush ? ", flushed" : string.Empty)}, pieces of {length}, {(goOn ? "written on" : "disposed of at once")}";
                var underlying = new FailingStream { TakesHalf = half, CountsFlushes = false };
                underlying.FailFrom(failing, lasting: false);
                Stream stream = openWriter(underlying);
                Exception? thrown = null;
                int reached = 0;
                for (int pos = 0; pos < content.Length && (thrown is null || goOn); pos += length)
                {
                    ReadOnlyMemory<byte> piece = content.AsMemory(pos, Math.Min(length, content.Length - pos));
                    try
                    {
                        if (async)
                        {
                            await stream.WriteAsync(piece, TestContext.Current.CancellationToken);
                            await (flush ? stream.FlushAsync(TestContext.Current.CancellationToken) : Task.CompletedTask);
                        }
                        else
                        {
                            stream.Write(piece.Span);
                            if (flush)
                            {
                                stream.Flush();
                            }
                        }
                    }
                    catch (IOException e)
                    {
                        reached = thrown is null ? underlying.Written.Length : reached;
                        thrown = e;
                        continue;
                    }

                    Assert.True(thrown is null, $"{where}: a write at {pos} after the failure threw nothing");
                }

                Exception? disposal = async ? await Record.ExceptionAsync(() => stream.DisposeAsync().AsTask()) : Record.Exception(stream.Dispose);
                if (thrown is null && disposal is null)
                {
                    continue; // The stream ended before that write.
                }

                // The first failure comes through, from the disposal when it is the one to meet it.
                lost++;
                Assert.True(thrown is null ? disposal is IOException : disposal is null, $"{where}: the disposal threw {disposal?.GetType().Name ?? "nothing"}");
                byte[] output = underlying.Written;
                Assert.True(thrown is null || output.Length == reached, $"{where}: {output.Length - reached} bytes written after the failure");
                var back = new MemoryStream();
                Exception? read = Record.Exception(() =>
                {
                    using Stream reader = openReader(new MemoryStream(output));
                    reader.CopyTo(back);
                });
                Assert.True(output.Length == 0 ? read is null && back.Length == 0 : read is InvalidDataException,
                    $"{where}: {output.Length} bytes written, {back.Length} read back with {read?.GetType().Name ?? "no error"}");
            }
        }

        Assert.True(lost >= 60, $"{what}: {lost} lost writes, too few for the test to mean anything");
    }

    private static byte[] Write(Func<Stream, Stream> openWriter, byte[] text)
    {
        var bytes = new MemoryStream();
        using (Stream stream = openWriter(bytes))
        {
            stream.Write(text);
        }

        return bytes.ToArray();
    }

    /// <summary>
    /// <see cref="Stream.CanRead"/> and <see cref="Stream.CanWrite"/> tell what the stream still can do: neither
    /// once its underlying stream is closed, as .NET's streams answer.
    /// </summary>
    public static void CheckClosedUnderlying(Func<Stream, Stream> openWriter, Func<Stream, Stream> openReader)
    {
        foreach (bool writes in new[] { true, false })
        {
            var underlying = new MemoryStream();
            Stream stream = (writes ? openWriter : openReader)(underlying);
            Assert.Equal((!writes, writes, false), (stream.CanRead, stream.CanWrite, stream.CanSeek));
            underlying.Dispose();
            Assert.Equal((false, false, false), (stream.CanRead, stream.CanWrite, stream.CanSeek));
        }
    }

    /// <summary>
    /// An underlying stream whose writes and flushes throw <see cref="IOException"/> from one on, once or
    /// for good.
    /// </summary>
    private sealed class FailingStream : Stream
    {
        private readonly MemoryStream _written = new();
        private int _failAt = int.MaxValue;
        private bool _lasting;

        /// <summary>The writes and flushes so far.</summary>
        public int Calls { get; private set; }

        /// <summary>The writes that threw.</summary>
        public int WritesLost { get; private set; }

        public void FailFrom(int call, bool lasting)
        {
            _failAt = call;
            _lasting = lasting;
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            try
            {
                if (CountsWrites)
                {
                    Call();
                }
            }
            catch (IOException)
            {
                WritesLost++;
                _written.Write(buffer[..(TakesHalf ? buffer.Length / 2 : 0)]);
                throw;
            }

            _written.Write(buffer);
        }

        /// <summary>Whether a write that throws has taken half of its bytes, rather than none.</summary>
        public bool TakesHalf { get; init; }

        /// <summary>Whether <see cref="Calls"/> counts the writes, which then fail as the flushes do.</summary>
        public bool CountsWrites { get; init; } = true;

        /// <summary>Whether <see cref="Calls"/> counts the flushes, which then fail as the writes do.</summary>
        public bool CountsFlushes { get; init; } = true;

        public byte[] Written => _written.ToArray();

        private void Call()
        {
            Calls++;
            if (Calls == _failAt || (_lasting && Calls > _failAt))
            {
                throw new IOException("The disk is full (test).");
            }
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, System.Threading.CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, System.Threading.CancellationToken cancellationToken)
        {
            Write(buffer.AsSpan(offset, count));
            return Task.CompletedTask;
        }

        public override void Flush()
        {
            if (CountsFlushes)
            {
                Call();
            }
        }

        public override Task FlushAsync(System.Threading.CancellationToken cancellationToken)
        {
            Flush();
            return Task.CompletedTask;
        }

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => _written.Length;

        public override long Position
        {
            get => _written.Length;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
