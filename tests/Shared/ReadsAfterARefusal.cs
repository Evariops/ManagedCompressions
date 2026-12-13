using System;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace ManagedCompressions.Tests;

/// <summary>
/// A library's decompressing stream read again after it refused its data, as a retry policy around a
/// read loop does: every read after the first refusal throws the same exception, and gives out nothing
/// more. The content given out before it is the start of the content, and nothing else. An
/// <c>XzStream</c> read again after a stream cut inside an LZMA chunk decoded the chunk once more from
/// where the first verdict had left it, past the room set aside for it: content that was never there,
/// then writes out of its window. Linked into each library's tests.
/// </summary>
internal static class ReadsAfterARefusal
{
    /// <summary>The cuts tried, as fractions of the compressed data.</summary>
    private static readonly double[] Cuts = [0.1, 0.5003, 0.9, 0.97];

    /// <summary>
    /// <paramref name="compressed"/>, of <paramref name="content"/>, cut at a few points and with a byte
    /// changed at a few others, read through <paramref name="open"/> until it refuses, then
    /// <paramref name="retries"/> times again, synchronously and asynchronously. A cut stream must be
    /// refused, after the start of the content alone; a changed one, which may decode to other content
    /// and need not be refused (a format without a check), is checked only once it is.
    /// </summary>
    public static async Task CheckAsync(Func<Stream, Stream> open, byte[] content, byte[] compressed, int retries = 8)
    {
        foreach (double cut in Cuts)
        {
            byte[] truncated = compressed[..(int)(compressed.Length * cut)];
            Check(open, content, truncated, retries, cut: true, $"cut at {truncated.Length} of {compressed.Length}");
            await CheckAsync(open, content, truncated, retries, cut: true, $"cut at {truncated.Length} of {compressed.Length}, asynchronously");
        }

        foreach (double at in Cuts)
        {
            byte[] changed = (byte[])compressed.Clone();
            int position = (int)(compressed.Length * at);
            changed[position] ^= 0x5A;
            Check(open, content, changed, retries, cut: false, $"byte {position} of {compressed.Length} changed");
            await CheckAsync(open, content, changed, retries, cut: false, $"byte {position} of {compressed.Length} changed, asynchronously");
        }
    }

    private static void Check(Func<Stream, Stream> open, byte[] content, byte[] data, int retries, bool cut, string what)
    {
        using Stream stream = open(new MemoryStream(data));
        byte[] buffer = new byte[1 << 16];
        int total = 0;
        string? refusal = null;
        while (refusal is null)
        {
            int read;
            try
            {
                read = stream.Read(buffer);
            }
            catch (InvalidDataException e)
            {
                refusal = e.Message;
                break;
            }

            if (read == 0)
            {
                Assert.False(cut, $"{what}: the stream ended without a refusal, after {total} bytes");
                return;
            }

            if (cut)
            {
                AssertStartOfContent(content, buffer.AsSpan(0, read), total, what);
            }

            total += read;
        }

        for (int retry = 1; retry <= retries; retry++)
        {
            int read = 0;
            InvalidDataException again = Assert.Throws<InvalidDataException>(() => read = stream.Read(buffer));
            Assert.True(read == 0, $"{what}: read {retry} after the refusal gave out {read} bytes");
            Assert.Equal(refusal, again.Message);
        }
    }

    private static async Task CheckAsync(Func<Stream, Stream> open, byte[] content, byte[] data, int retries, bool cut, string what)
    {
        await using Stream stream = open(new MemoryStream(data));
        byte[] buffer = new byte[1 << 16];
        int total = 0;
        string? refusal = null;
        while (refusal is null)
        {
            int read;
            try
            {
                read = await stream.ReadAsync(buffer);
            }
            catch (InvalidDataException e)
            {
                refusal = e.Message;
                break;
            }

            if (read == 0)
            {
                Assert.False(cut, $"{what}: the stream ended without a refusal, after {total} bytes");
                return;
            }

            if (cut)
            {
                AssertStartOfContent(content, buffer.AsSpan(0, read), total, what);
            }

            total += read;
        }

        for (int retry = 1; retry <= retries; retry++)
        {
            int read = 0;
            InvalidDataException again = await Assert.ThrowsAsync<InvalidDataException>(async () => read = await stream.ReadAsync(buffer));
            Assert.True(read == 0, $"{what}: read {retry} after the refusal gave out {read} bytes");
            Assert.Equal(refusal, again.Message);
        }
    }

    private static void AssertStartOfContent(byte[] content, ReadOnlySpan<byte> read, int at, string what)
    {
        Assert.True(at + read.Length <= content.Length, $"{what}: {at + read.Length} bytes given out, of a content of {content.Length}");
        int same = read.CommonPrefixLength(content.AsSpan(at, read.Length));
        Assert.True(same == read.Length, $"{what}: byte {at + same} given out is not the content's");
    }
}
