using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace ManagedCompressions.Tests;

/// <summary>
/// An encoder or a decoder of the application's own, lent to one stream after the other. A stream that is
/// disposed of in the middle of its content, a write lost or cancelled, or a read not gone to the end,
/// gives its codec back at rest: the next stream writes and reads what it does with a new one, and nothing
/// of the content before. Linked into the tests of the libraries whose streams take a codec.
/// </summary>
internal static class LentCodecs
{
    /// <param name="openLent">A compressing stream over the underlying stream, left open, with the encoder that is lent each time.</param>
    /// <param name="openNew">The same with a new encoder.</param>
    /// <param name="what">The case, for the messages of the assertions.</param>
    public static async Task CheckEncoderAsync(Func<Stream, Stream> openLent, Func<Stream, Stream> openNew, string what)
    {
        byte[] first = new byte[700_000];
        new Random(1).NextBytes(first);
        byte[] second = new byte[120_000];
        for (int i = 0; i < second.Length; i++)
        {
            second[i] = (byte)"the next stream's own content, "[i % 31];
        }

        byte[] expected = Write(openNew, second);
        for (int variant = 0; variant < 5; variant++)
        {
            string where = $"{what}, {new[] { "ended", "a write lost", "a write lost to a flush", "a write cancelled", "a write lost to the disposal" }[variant]}";
            var underlying = new Interrupted();
            Stream stream = openLent(underlying);
            using var cancellation = new CancellationTokenSource();
            switch (variant)
            {
                case 0:
                    stream.Write(first);
                    stream.Dispose();
                    break;
                case 1:
                    underlying.Fails = true;
                    Assert.Throws<IOException>(() => stream.Write(first));
                    stream.Dispose();
                    break;
                case 2:
                    stream.Write(first);
                    underlying.Fails = true;
                    Assert.Throws<IOException>(() =>
                    {
                        // The .lzma stream's flush writes what its encoder has handed out, which may be nothing.
                        stream.Flush();
                        stream.Write(first);
                    });
                    await stream.DisposeAsync();
                    break;
                case 3:
                    underlying.Cancels = cancellation;
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await stream.WriteAsync(first, cancellation.Token));
                    await stream.DisposeAsync();
                    break;
                default:
                    stream.Write(first, 0, 1000);
                    underlying.Fails = true;
                    Assert.Throws<IOException>(stream.Dispose);
                    break;
            }

            byte[] written = Write(openLent, second);
            Assert.True(expected.AsSpan().SequenceEqual(written), $"{where}: the next stream writes other bytes, {written.Length} and not {expected.Length}");
        }
    }

    /// <param name="openLent">A decompressing stream over the underlying stream, with the decoder that is lent each time.</param>
    /// <param name="openWriter">A compressing stream over the underlying stream, left open.</param>
    /// <param name="what">The case, for the messages of the assertions.</param>
    public static async Task CheckDecoderAsync(Func<Stream, Stream> openLent, Func<Stream, Stream> openWriter, string what)
    {
        byte[] content = new byte[700_000];
        new Random(2).NextBytes(content);
        content.AsSpan(200_000, 200_000).CopyTo(content.AsSpan(450_000));
        byte[] whole = Write(openWriter, content);
        byte[] damaged = whole.AsSpan(0, whole.Length / 2).ToArray();
        for (int variant = 0; variant < 4; variant++)
        {
            string where = $"{what}, {new[] { "read to the end", "left at its start", "left in its middle", "cut short" }[variant]}";
            Stream stream = openLent(new MemoryStream(variant == 3 ? damaged : whole));
            switch (variant)
            {
                case 0:
                    stream.CopyTo(Stream.Null);
                    break;
                case 1:
                    Assert.Equal(100, stream.ReadAtLeast(new byte[100], 100));
                    break;
                case 2:
                    Assert.Equal(500_000, await stream.ReadAtLeastAsync(new byte[500_000], 500_000, cancellationToken: TestContext.Current.CancellationToken));
                    break;
                default:
                    Assert.Throws<InvalidDataException>(() => stream.CopyTo(Stream.Null));
                    break;
            }

            await stream.DisposeAsync();
            var back = new MemoryStream();
            using (Stream next = openLent(new MemoryStream(whole)))
            {
                next.CopyTo(back);
            }

            Assert.True(content.AsSpan().SequenceEqual(back.ToArray()), $"{where}: the next stream reads other content");
        }
    }

    private static byte[] Write(Func<Stream, Stream> openWriter, byte[] content)
    {
        var bytes = new MemoryStream();
        using (Stream stream = openWriter(bytes))
        {
            stream.Write(content);
        }

        return bytes.ToArray();
    }

    /// <summary>A stream whose writes throw while <see cref="Fails"/>, and the first of which <see cref="Cancels"/>.</summary>
    private sealed class Interrupted : MemoryStream
    {
        public bool Fails { get; set; }

        public CancellationTokenSource? Cancels { get; set; }

        // A class derived from MemoryStream gets the writes of spans here too.
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Fails)
            {
                throw new IOException("The disk is full (test).");
            }

            base.Write(buffer, offset, count);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Cancels?.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer.ToArray(), 0, buffer.Length);
            return ValueTask.CompletedTask;
        }
    }
}
