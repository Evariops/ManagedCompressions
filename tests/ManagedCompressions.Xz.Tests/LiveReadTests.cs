using System.IO;
using System.IO.Compression;
using Xunit;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// What an <see cref="XzStream"/> writer flushes is read before it writes on (<see cref="ManagedCompressions.Tests.LiveReads"/>).
/// An LZMA chunk was decoded only once the byte after it had come: liblzma decodes what it has. A
/// reader on several threads decodes a block that declares its sizes on the thread pool, and reads on
/// while it does, as liblzma's <c>lzma_stream_decoder_mt</c> under the usual loop: such blocks are not
/// read live.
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
}
