using System;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace ManagedCompressions.Brotli.Tests;

/// <summary>
/// What a <see cref="BrotliCompressionStream"/> does with input that ends early, input past its stream,
/// arguments out of range, and calls after it is disposed of: other wrappers looped forever on input
/// past the stream (Envoy, CVE-2024-32976) or on a negative length (zstd-jni, CVE-2026-89045). The
/// decoder's buffers go back to the shared array pool when the stream is disposed of: none of its calls
/// may reach them again.
/// </summary>
public sealed class StreamMisuseTests
{
    private static readonly byte[] Content = MakeContent();
    private static readonly byte[] Compressed = Compress(Content);

    [Fact]
    public void A_stream_that_ends_early_is_refused()
    {
        foreach (int length in new[] { 1, 4, Compressed.Length / 2, Compressed.Length - 1 })
        {
            using var brotli = new BrotliCompressionStream(new MemoryStream(Compressed[..length]), CompressionMode.Decompress);
            Assert.Throws<InvalidDataException>(() => brotli.CopyTo(Stream.Null));
        }
    }

    [Fact]
    public void Bytes_past_the_stream_end_the_read_rather_than_loop()
    {
        foreach (int extra in new[] { 1, 9, 100_000 })
        {
            byte[] input = [.. Compressed, .. new byte[extra]];
            using var brotli = new BrotliCompressionStream(new MemoryStream(input), CompressionMode.Decompress);
            var read = new MemoryStream();
            brotli.CopyTo(read);
            Assert.True(Content.AsSpan().SequenceEqual(read.ToArray()));
            Assert.Equal(0, brotli.Read(new byte[16]));
        }
    }

    public static TheoryData<int, string> WhatFollows()
    {
        var rows = new TheoryData<int, string>();
        foreach (int length in new[] { 0, 1, 1000, 300_000 })
        {
            foreach (string tail in new[] { "a zero", "junk", "more than a buffer", "another stream" })
            {
                rows.Add(length, tail);
            }
        }

        return rows;
    }

    /// <summary>
    /// The content ends where the Brotli stream ends, whatever follows it, and a seekable underlying
    /// stream is left just after the Brotli stream, as .NET 11's <see cref="BrotliStream"/> leaves it: what
    /// follows can be read from there. Through every way of reading, the underlying stream giving all it
    /// has, a byte at a time, or pieces that are not the stream's buffer.
    /// </summary>
    [Theory]
    [MemberData(nameof(WhatFollows))]
    public async Task What_follows_the_stream_is_left_to_a_seekable_underlying_stream(int length, string tail)
    {
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        byte[] content = Content[..length];
        byte[] compressed = Compress(content);
        byte[] after = After(tail);
        byte[] input = [.. compressed, .. after];

        foreach (string way in new[] { "Read", "ReadAsync", "ReadByte", "CopyTo", "CopyToAsync" })
        {
            foreach (int most in new[] { int.MaxValue, 1, 1000 })
            {
                if (most == 1 && way == "ReadByte" && length > 1000)
                {
                    continue;   // a byte at a time on both sides: slow, and covered by the shorter contents
                }

                foreach (bool seekable in new[] { true, false })
                {
                    var underlying = new Pieces(input, most, seekable);
                    using var brotli = new BrotliCompressionStream(underlying, CompressionMode.Decompress, leaveOpen: true);
                    byte[] read = await ReadAsync(brotli, way, cancellation);
                    Assert.True(content.AsSpan().SequenceEqual(read), $"{way}, {most} at a time, seekable {seekable}");
                    Assert.Equal(0, brotli.Read(new byte[16]));
                    Assert.Equal(-1, brotli.ReadByte());
                    if (!seekable)
                    {
                        Assert.True(underlying.Taken >= compressed.Length);
                        continue;
                    }

                    Assert.Equal(compressed.Length, underlying.Position);
                    byte[] rest = new byte[after.Length];
                    underlying.ReadExactly(rest);
                    Assert.True(after.AsSpan().SequenceEqual(rest));

                    if (Environment.Version.Major >= 11)
                    {
                        var dotnetUnderlying = new Pieces(input, most, seekable: true);
                        using var dotnet = new BrotliStream(dotnetUnderlying, CompressionMode.Decompress, leaveOpen: true);
                        byte[] dotnetRead = await ReadAsync(dotnet, way, cancellation);
                        Assert.True(content.AsSpan().SequenceEqual(dotnetRead));
                        Assert.Equal(compressed.Length, dotnetUnderlying.Position);
                    }
                }
            }
        }
    }

    /// <summary>Two Brotli streams one after the other in a file, each read by a stream of its own.</summary>
    [Fact]
    public void Two_streams_in_a_row_are_read_one_after_the_other()
    {
        byte[] first = Content[..200_000];
        byte[] second = Content[150_000..];
        var file = new MemoryStream([.. Compress(first), .. Compress(second)]);
        foreach (byte[] expected in new[] { first, second })
        {
            using var brotli = new BrotliCompressionStream(file, CompressionMode.Decompress, leaveOpen: true);
            var content = new MemoryStream();
            brotli.CopyTo(content);
            Assert.True(expected.AsSpan().SequenceEqual(content.ToArray()));
        }

        Assert.Equal(file.Length, file.Position);
    }

    /// <summary>
    /// <see cref="BrotliCompressionStream.BaseStream"/> is the underlying stream until the stream is
    /// disposed of, then throws, as the other libraries' streams and .NET 11's <see cref="BrotliStream"/> do,
    /// whether the underlying stream is left open or not.
    /// </summary>
    [Fact]
    public async Task The_underlying_stream_is_not_given_out_once_the_stream_is_disposed_of()
    {
        foreach (CompressionMode mode in new[] { CompressionMode.Compress, CompressionMode.Decompress })
        {
            foreach (bool leaveOpen in new[] { false, true })
            {
                var underlying = Underlying(mode);
                var brotli = new BrotliCompressionStream(underlying, mode, leaveOpen);
                Assert.Same(underlying, brotli.BaseStream);
                brotli.Dispose();
                Assert.Throws<ObjectDisposedException>(() => brotli.BaseStream);
                brotli.Dispose();
                Assert.Throws<ObjectDisposedException>(() => brotli.BaseStream);

                underlying = Underlying(mode);
                brotli = new BrotliCompressionStream(underlying, mode, leaveOpen);
                Assert.Same(underlying, brotli.BaseStream);
                await brotli.DisposeAsync();
                Assert.Throws<ObjectDisposedException>(() => brotli.BaseStream);

                if (Environment.Version.Major >= 11)
                {
                    var dotnet = new BrotliStream(Underlying(mode), mode, leaveOpen);
                    dotnet.Dispose();
                    Assert.Throws<ObjectDisposedException>(() => dotnet.BaseStream);
                }
            }
        }

        var level = new BrotliCompressionStream(new MemoryStream(), CompressionLevel.Fastest);
        level.Dispose();
        Assert.Throws<ObjectDisposedException>(() => level.BaseStream);
        var quality = new BrotliCompressionStream(new MemoryStream(), 5, 20, BrotliMode.Text);
        quality.Dispose();
        Assert.Throws<ObjectDisposedException>(() => quality.BaseStream);
    }

    /// <summary>
    /// The library's messages are sentences, worded as the other libraries word theirs for the same
    /// refusals.
    /// </summary>
    [Fact]
    public void Refusals_say_why_in_a_sentence()
    {
        using var writeOnly = new BrotliCompressionStream(new MemoryStream(), CompressionMode.Compress);
        var readOnly = new MemoryStream(Compressed, writable: false);
        Says("The stream cannot be read.", () => new BrotliCompressionStream(writeOnly, CompressionMode.Decompress));
        Says("The stream cannot be written.", () => new BrotliCompressionStream(readOnly, CompressionMode.Compress));
        Says("The stream cannot be written.", () => new BrotliCompressionStream(readOnly, 5));
        Says("Not a compression mode.", () => new BrotliCompressionStream(readOnly, (CompressionMode)7));
        Says("Not a compression level.", () => new BrotliCompressionStream(new MemoryStream(), (CompressionLevel)9));
        Says("Not a BrotliMode.", () => new BrotliCompressionStream(new MemoryStream(), 5, 22, (BrotliMode)9));
        Says("Not a BrotliMode.", () => new BrotliCompressor(5, 22, (BrotliMode)9));
        Says("Not a BrotliMode.", () => new BrotliStreamEncoder(5, 22, (BrotliMode)9));
        Says("The bound exceeds the largest array.", () => BrotliCompressor.GetMaxCompressedLength(int.MaxValue));
        Says("A compression stream cannot be read.", () => writeOnly.ReadByte());
        using var reader = new BrotliCompressionStream(new MemoryStream(Compressed[..^1]), CompressionMode.Decompress);
        Says("A decompression stream cannot be written.", () => reader.Write(new byte[1]));
        Says("The Brotli stream ends before its end.", () => reader.CopyTo(Stream.Null));

        // An empty last meta-block, then padding bits that are not zeros.
        using var invalid = new BrotliCompressionStream(new MemoryStream([0xFF]), CompressionMode.Decompress);
        Says($"The data is not valid Brotli: {BrotliError.Padding}.", () => invalid.CopyTo(Stream.Null));

        static void Says(string expected, Action call) =>
            Assert.StartsWith(expected, Assert.ThrowsAny<Exception>(call).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Arguments_out_of_range_are_refused()
    {
        using var brotli = new BrotliCompressionStream(new MemoryStream(Compressed), CompressionMode.Decompress);
        byte[] buffer = new byte[16];
        Assert.ThrowsAny<ArgumentException>(() => brotli.Read(buffer, 0, -1));
        Assert.ThrowsAny<ArgumentException>(() => brotli.Read(buffer, -1, 4));
        Assert.ThrowsAny<ArgumentException>(() => brotli.Read(buffer, 8, 9));
        Assert.ThrowsAny<ArgumentException>(() => brotli.Read(null!, 0, 1));
        using var compress = new BrotliCompressionStream(Stream.Null, CompressionMode.Compress);
        Assert.ThrowsAny<ArgumentException>(() => compress.Write(buffer, 0, -1));
        Assert.ThrowsAny<ArgumentException>(() => compress.Write(buffer, 12, 5));
    }

    [Fact]
    public void A_stream_disposed_of_reaches_its_buffers_no_more()
    {
        var first = new BrotliCompressionStream(new MemoryStream(Compressed), CompressionMode.Decompress);
        byte[] some = new byte[1000];
        first.ReadExactly(some);
        first.Dispose();

        // Another stream takes from the shared pool the buffers the first returned.
        using var second = new BrotliCompressionStream(new MemoryStream(Compressed), CompressionMode.Decompress);
        byte[] half = new byte[Content.Length / 2];
        second.ReadExactly(half);

        byte[] buffer = new byte[64];
        Assert.Throws<ObjectDisposedException>(() => first.Read(buffer));
        Assert.Throws<ObjectDisposedException>(() => first.Read(buffer, 0, buffer.Length));
        Assert.Throws<ObjectDisposedException>(() => first.ReadByte());
        Assert.Throws<ObjectDisposedException>(() => first.CopyTo(Stream.Null));
        Assert.Throws<ObjectDisposedException>(() => first.ReadAsync(buffer, TestContext.Current.CancellationToken).AsTask().GetAwaiter().GetResult());
        Assert.False(first.CanRead);
        first.Dispose();

        byte[] rest = new byte[Content.Length - half.Length];
        second.ReadExactly(rest);
        Assert.True(Content.AsSpan(0, half.Length).SequenceEqual(half));
        Assert.True(Content.AsSpan(half.Length).SequenceEqual(rest));

        var compress = new BrotliCompressionStream(new MemoryStream(), CompressionMode.Compress);
        compress.Write(Content.AsSpan(0, 1000));
        compress.Dispose();
        Assert.Throws<ObjectDisposedException>(() => compress.Write(Content));
        Assert.Throws<ObjectDisposedException>(() => compress.WriteByte(1));
        Assert.Throws<ObjectDisposedException>(() => compress.Flush());
    }

    /// <summary>
    /// A stream cut short, or with a byte changed, read again after its refusal, as a retry policy
    /// around a read loop does: the same refusal each time, nothing more given out (see
    /// <see cref="ManagedCompressions.Tests.ReadsAfterARefusal"/>).
    /// </summary>
    [Fact]
    public async Task A_stream_read_again_after_its_refusal_is_refused_again_with_nothing_more_given_out()
    {
        byte[] content = new byte[1_500_000];
        new Random(79).NextBytes(content.AsSpan(0, 500_000));
        await ManagedCompressions.Tests.ReadsAfterARefusal.CheckAsync(s => new BrotliCompressionStream(s, CompressionMode.Decompress), content, Compress(content));
    }

    /// <summary>
    /// An underlying stream that holds nothing at all reads as empty, through every read, as .NET's
    /// streams read it; the first byte of a stream alone is still refused (see
    /// <see cref="ManagedCompressions.Tests.EmptyUnderlyingStreams"/>).
    /// </summary>
    [Fact]
    public async Task An_empty_underlying_stream_reads_as_empty() =>
        await ManagedCompressions.Tests.EmptyUnderlyingStreams.CheckAsync(s => new BrotliCompressionStream(s, CompressionMode.Decompress), Compress(new byte[1000]));

    /// <summary>
    /// A stream used in the direction it was not opened for throws what .NET's streams throw, member by
    /// member: an invalid operation for a read or a write, not supported for a copy (see
    /// <see cref="ManagedCompressions.Tests.WrongDirection"/>).
    /// </summary>
    [Fact]
    public async System.Threading.Tasks.Task The_wrong_direction_throws_as_with_dotnets_streams() =>
        await ManagedCompressions.Tests.WrongDirection.CheckAsync(s => new BrotliCompressionStream(s, CompressionMode.Compress), s => new BrotliCompressionStream(s, CompressionMode.Decompress));

    /// <summary>
    /// Disposed of on one thread while a read or a write runs on another, blocked in the underlying
    /// stream: the call keeps its codec and the decoder's pooled buffers, another call is refused, and the
    /// streams opened next get none of them (see <see cref="ManagedCompressions.Tests.DisposalDuringACall"/>).
    /// </summary>
    [Fact]
    public void A_stream_disposed_of_during_a_call_on_another_thread_leaves_the_call_its_codec()
    {
        byte[] content = new byte[3_000_000];
        new Random(77).NextBytes(content.AsSpan(0, 1_000_000));
        ManagedCompressions.Tests.DisposalDuringACall.Read(s => new BrotliCompressionStream(s, CompressionMode.Decompress), "_decoder", content, Compress(content));
        byte[] noise = new byte[3_000_000];
        new Random(78).NextBytes(noise);
        ManagedCompressions.Tests.DisposalDuringACall.Write(s => new BrotliCompressionStream(s, CompressionLevel.Fastest), "_encoder", noise, Decompress);
        ManagedCompressions.Tests.DisposalDuringACall.Flush(s => new BrotliCompressionStream(s, CompressionLevel.Fastest), "_encoder", noise, Decompress);
        ManagedCompressions.Tests.DisposalDuringACall.Flush(s => new BrotliCompressionStream(s, CompressionLevel.Fastest, leaveOpen: true), "_encoder", noise, Decompress);
    }

    private static byte[] Decompress(byte[] stream)
    {
        using var brotli = new BrotliCompressionStream(new MemoryStream(stream), CompressionMode.Decompress);
        var content = new MemoryStream();
        brotli.CopyTo(content);
        return content.ToArray();
    }

    private static MemoryStream Underlying(CompressionMode mode) =>
        mode == CompressionMode.Compress ? new MemoryStream() : new MemoryStream(Compressed);

    private static byte[] After(string tail) => tail switch
    {
        "a zero" => [0],
        "junk" => [0xFF, 0x00, 0x42, 0x1F, 0x8B, 0x06, 0x00, 0x21, 0x03],
        "more than a buffer" => Content[100_000..230_000],
        _ => Compress(Content[..5000]),
    };

    private static async Task<byte[]> ReadAsync(Stream stream, string way, CancellationToken cancellation)
    {
        var content = new MemoryStream();
        byte[] buffer = new byte[3000];
        int read;
        switch (way)
        {
            case "Read":
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    content.Write(buffer, 0, read);
                }

                break;
            case "ReadAsync":
                while ((read = await stream.ReadAsync(buffer, cancellation)) > 0)
                {
                    content.Write(buffer, 0, read);
                }

                break;
            case "ReadByte":
                while ((read = stream.ReadByte()) >= 0)
                {
                    content.WriteByte((byte)read);
                }

                break;
            case "CopyTo":
                stream.CopyTo(content);
                break;
            default:
                await stream.CopyToAsync(content, cancellation);
                break;
        }

        return content.ToArray();
    }

    /// <summary>A stream that gives at most so many bytes a read, and seeks or not.</summary>
    private sealed class Pieces : Stream
    {
        private readonly MemoryStream _data;
        private readonly int _most;
        private readonly bool _seekable;

        public Pieces(byte[] data, int most, bool seekable)
        {
            _data = new MemoryStream(data);
            _most = most;
            _seekable = seekable;
        }

        /// <summary>The bytes read from the stream, less those it was moved back over.</summary>
        public long Taken => _data.Position;

        public override bool CanRead => true;

        public override bool CanSeek => _seekable;

        public override bool CanWrite => false;

        public override long Length => _seekable ? _data.Length : throw new NotSupportedException();

        public override long Position
        {
            get => _seekable ? _data.Position : throw new NotSupportedException();
            set => Seek(value, SeekOrigin.Begin);
        }

        public override int Read(byte[] buffer, int offset, int count) => _data.Read(buffer, offset, Math.Min(count, _most));

        public override int Read(Span<byte> buffer) => _data.Read(buffer[..Math.Min(buffer.Length, _most)]);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            new(Read(buffer.Span));

        public override long Seek(long offset, SeekOrigin origin) => _seekable ? _data.Seek(offset, origin) : throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static byte[] MakeContent()
    {
        byte[] content = new byte[300_000];
        new Random(5).NextBytes(content.AsSpan(0, 100_000));
        return content;
    }

    private static byte[] Compress(byte[] content)
    {
        byte[] stream = new byte[BrotliCompressor.GetMaxCompressedLength(content.Length)];
        Assert.True(new BrotliCompressor(5).TryCompress(content, stream, out int written));
        return stream[..written];
    }
}
