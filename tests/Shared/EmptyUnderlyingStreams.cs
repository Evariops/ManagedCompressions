using System;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace ManagedCompressions.Tests;

/// <summary>
/// A library's decompressing stream over an underlying stream that holds nothing at all: it reads as
/// empty, through every read, as .NET's <c>GZipStream</c>, <c>ZLibStream</c>, <c>DeflateStream</c> and
/// <c>BrotliStream</c> read it, an empty HTTP body that says it is compressed. The <c>xz</c>,
/// <c>gzip</c> and <c>zstd</c> programs refuse an empty file; the stream classes follow .NET's. Data cut
/// short is still refused: a stream's first byte alone throws. Linked into each library's tests.
/// </summary>
internal static class EmptyUnderlyingStreams
{
    /// <summary>
    /// Streams of <paramref name="open"/> over nothing, read each way, read empty, and again after;
    /// over the first byte of <paramref name="compressed"/>, a stream of some content, each way throws
    /// <see cref="InvalidDataException"/>.
    /// </summary>
    public static async Task CheckAsync(Func<Stream, Stream> open, byte[] compressed)
    {
        Assert.True(compressed.Length > 1, "a stream of some content");
        byte[] buffer = new byte[64];
        foreach (bool cut in new[] { false, true })
        {
            byte[] data = cut ? compressed[..1] : [];
            string what = cut ? "the first byte of a stream" : "nothing";
            await Each(open, data, what, (stream, ct) => Task.FromResult(stream.Read(buffer, 0, buffer.Length) + stream.Read(buffer, 0, buffer.Length)));
            await Each(open, data, what, (stream, ct) => Task.FromResult(stream.Read(buffer.AsSpan()) + stream.Read(buffer.AsSpan())));
            await Each(open, data, what, (stream, ct) => Task.FromResult(stream.ReadByte() + stream.ReadByte() + 2));
            await Each(open, data, what, async (stream, ct) => await stream.ReadAsync(buffer, ct) + await stream.ReadAsync(buffer, ct));
            await Each(open, data, what, async (stream, ct) => await stream.ReadAsync(buffer, 0, buffer.Length, ct) + await stream.ReadAsync(buffer, 0, buffer.Length, ct));
            await Each(open, data, what, (stream, ct) =>
            {
                var content = new MemoryStream();
                stream.CopyTo(content);
                stream.CopyTo(content);
                return Task.FromResult((int)content.Length);
            });
            await Each(open, data, what, async (stream, ct) =>
            {
                var content = new MemoryStream();
                await stream.CopyToAsync(content, ct);
                await stream.CopyToAsync(content, ct);
                return (int)content.Length;
            });
        }
    }

    /// <summary>One way of reading, twice, on a new stream: nothing read, or the refusal for a cut stream.</summary>
    private static async Task Each(Func<Stream, Stream> open, byte[] data, string what, Func<Stream, System.Threading.CancellationToken, Task<int>> read)
    {
        using Stream stream = open(new MemoryStream(data));
        System.Threading.CancellationToken ct = TestContext.Current.CancellationToken;
        if (data.Length == 0)
        {
            Assert.True(await read(stream, ct) == 0, $"{what}: read as empty");
        }
        else
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => read(stream, ct));
        }
    }
}
