using System;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace ManagedCompressions.Tests;

/// <summary>
/// A compressing stream whose underlying stream throws in the middle of a <see cref="Stream.Flush()"/>,
/// once or for good: the exception comes through, and the stream goes on as the six streams do,
/// whatever the format. The next write, flush and disposal finish the flush first: they succeed once the
/// failure has passed, and throw it again while it lasts; the disposal never throws anything else, and a
/// second one does nothing. A stream opened after, with a codec the pool took back, writes what it
/// writes otherwise. <c>XzStream</c> threw <see cref="InvalidOperationException"/> from the next write and
/// from its disposal, which hid the failure; <c>BrotliCompressionStream</c> from its next write.
/// Linked into each library's tests.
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
        foreach (bool lasting in new[] { false, true })
        {
            foreach (bool async in new[] { false, true })
            {
                string where = $"{what}, {(async ? "FlushAsync" : "Flush")} failing at its first write or flush of the underlying stream, {(lasting ? "for good" : "once")}";
                var underlying = new FailingStream();
                Stream stream = openWriter(underlying);
                stream.Write(content);
                underlying.FailFrom(underlying.Calls + 1, lasting);
                Exception? flush = async
                    ? await Record.ExceptionAsync(() => stream.FlushAsync(TestContext.Current.CancellationToken))
                    : Record.Exception(stream.Flush);
                Assert.True(flush is IOException, $"{where}: the flush threw {flush?.GetType().Name ?? "nothing"}, not the underlying stream's IOException");

                Exception? write = Record.Exception(() => stream.Write(text, 0, 10));
                Assert.True(write is null or IOException, $"{where}: the next write threw {write?.GetType().Name}: {write?.Message}");
                Exception? flushAgain = Record.Exception(stream.Flush);
                Exception? dispose = Record.Exception(stream.Dispose);
                Assert.True(lasting ? flushAgain is IOException : flushAgain is null, $"{where}: the next flush threw {flushAgain?.GetType().Name ?? "nothing"}");
                Assert.True(lasting ? dispose is IOException : dispose is null, $"{where}: the disposal threw {dispose?.GetType().Name ?? "nothing"}");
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

        public void FailFrom(int call, bool lasting)
        {
            _failAt = call;
            _lasting = lasting;
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Call();
            _written.Write(buffer);
        }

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

        public override void Flush() => Call();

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
