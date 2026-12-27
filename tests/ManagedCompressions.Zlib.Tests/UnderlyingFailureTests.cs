using System;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>An underlying stream that fails in the middle of a flush, or of a write (<see cref="ManagedCompressions.Tests.UnderlyingFailures"/>).</summary>
public sealed class UnderlyingFailureTests
{
    [Theory]
    [InlineData(CompressionLevel.Fastest, ZlibFormat.Gzip)]
    [InlineData(CompressionLevel.Optimal, ZlibFormat.Zlib)]
    public Task A_flush_the_underlying_stream_interrupts_goes_on_only_if_nothing_is_lost(CompressionLevel level, ZlibFormat format) =>
        ManagedCompressions.Tests.UnderlyingFailures.CheckAsync(
            s => new ZlibCompressionStream(s, level, format, leaveOpen: true), s => new ZlibCompressionStream(s, CompressionMode.Decompress, format), $"ZlibCompressionStream, {level}, {format}");

    /// <summary>Raw DEFLATE, which has no checksum to betray what is missing, above all.</summary>
    [Theory]
    [InlineData(CompressionLevel.Fastest, ZlibFormat.Deflate)]
    [InlineData(CompressionLevel.Optimal, ZlibFormat.Deflate)]
    [InlineData(CompressionLevel.Optimal, ZlibFormat.Gzip)]
    [InlineData(CompressionLevel.Fastest, ZlibFormat.Zlib)]
    public Task An_output_that_lost_a_write_is_never_ended(CompressionLevel level, ZlibFormat format) =>
        ManagedCompressions.Tests.UnderlyingFailures.CheckLostWritesAsync(
            s => new ZlibCompressionStream(s, level, format, leaveOpen: true), s => new ZlibCompressionStream(s, CompressionMode.Decompress, format), $"ZlibCompressionStream, {level}, {format}");

    /// <summary>
    /// Once a write is lost, the output gets nothing more, from a write, a flush or the disposal: in raw
    /// DEFLATE, what follows a gap can read as a last block, by chance, and the content end there.
    /// </summary>
    [Theory]
    [InlineData(CompressionLevel.Fastest)]
    [InlineData(CompressionLevel.Optimal)]
    public void Nothing_follows_a_lost_write(CompressionLevel level)
    {
        byte[] content = new byte[40_000];
        new Random(3).NextBytes(content);
        var underlying = new OneFailure();
        var stream = new ZlibCompressionStream(underlying, level, ZlibFormat.Deflate, leaveOpen: true);
        stream.Write(content);
        stream.Flush();
        long before = underlying.Length;
        underlying.Fails = true;
        Assert.Throws<IOException>(() =>
        {
            stream.Write(content);
            stream.Flush();
        });
        underlying.Fails = false;
        for (int i = 0; i < 5; i++)
        {
            Assert.Throws<IOException>(() => stream.Write(content));
            Assert.Throws<IOException>(stream.Flush);
        }

        stream.Dispose();
        Assert.True(before > 0);
        Assert.Equal(before, underlying.Length);
    }

    [Fact]
    public Task A_cancelled_call_throws_and_does_nothing() => ManagedCompressions.Tests.Cancellations.CheckAsync(
        s => new ZlibCompressionStream(s, CompressionLevel.Optimal, ZlibFormat.Gzip, leaveOpen: true), s => new ZlibCompressionStream(s, CompressionMode.Decompress, ZlibFormat.Gzip));

    [Theory]
    [InlineData(CompressionLevel.Fastest, ZlibFormat.Deflate)]
    [InlineData(CompressionLevel.Optimal, ZlibFormat.Deflate)]
    [InlineData(CompressionLevel.Optimal, ZlibFormat.Gzip)]
    public Task A_content_that_met_no_memory_is_not_left_out_of_a_whole_file(CompressionLevel level, ZlibFormat format) => ManagedCompressions.Tests.StreamsOutOfMemory.CheckWriterAsync(
        64,
        s => new ZlibCompressionStream(s, level, format, leaveOpen: true),
        s => new ZlibCompressionStream(s, CompressionMode.Decompress, format),
        kibibytes: 1000);

    [Fact]
    public void A_stream_over_a_closed_one_neither_reads_nor_writes() => ManagedCompressions.Tests.UnderlyingFailures.CheckClosedUnderlying(
        s => new ZlibCompressionStream(s, CompressionMode.Compress, ZlibFormat.Zlib), s => new ZlibCompressionStream(s, CompressionMode.Decompress, ZlibFormat.Zlib));

    /// <summary>A stream whose writes throw while <see cref="Fails"/>, having taken nothing.</summary>
    private sealed class OneFailure : MemoryStream
    {
        public bool Fails { get; set; }

        // A class derived from MemoryStream gets the writes of spans here too.
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Fails)
            {
                throw new IOException("The disk is full (test).");
            }

            base.Write(buffer, offset, count);
        }
    }
}
