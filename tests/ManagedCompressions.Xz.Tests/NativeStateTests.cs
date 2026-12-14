using System;
using System.Buffers;
using Xunit;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// What the XZ codecs keep from one use to the next. The SHA-256 states they hash with, native handles (a
/// block's check of that kind, an index past its sixteen kept records), are kept from stream to stream,
/// as the window is, so that a warm codec allocates nothing, and let go of at a refusal. The filtered
/// copy of a large source and the index of a stream of many blocks are not kept.
/// </summary>
public sealed class NativeStateTests
{
    /// <summary>A file of 40 blocks with SHA-256 checks: both states in use while it decodes.</summary>
    private static (byte[] Content, byte[] File) Sample()
    {
        byte[] content = Shapes.Make(new Random(83), 160_000, 2);
        var compressor = new XzCompressor(new XzCompressionOptions { Preset = 0, Check = XzCheck.Sha256, BlockSize = 4000 });
        byte[] file = new byte[XzCompressor.GetMaxCompressedLength(content.Length, compressor.BlockSize)];
        int written = compressor.CompressAsync(content, file, 2).AsTask().GetAwaiter().GetResult();
        return (content, file[..written]);
    }

    [Fact]
    public void A_decoder_keeps_its_hash_states_for_the_next_stream_and_lets_go_of_them_at_a_refusal()
    {
        (byte[] content, byte[] file) = Sample();
        var decoder = new XzDecoder();
        byte[] output = new byte[content.Length];
        Assert.Equal(OperationStatus.Done, decoder.Decompress(file, output, out _, out _));
        Assert.True(content.AsSpan().SequenceEqual(output), "the content reads back");
        Assert.True(decoder.HoldsNativeState, "kept for the next stream");

        byte[] damaged = (byte[])file.Clone();
        damaged[^20] ^= 1;
        decoder.Reset();
        Assert.Equal(OperationStatus.InvalidData, decoder.Decompress(damaged, output, out _, out _));
        Assert.False(decoder.HoldsNativeState, "let go of at a refusal");

        decoder.Reset();
        Assert.Equal(OperationStatus.Done, decoder.Decompress(file, output, out _, out _));
        Assert.True(content.AsSpan().SequenceEqual(output), "the content reads back after a refusal");
    }

    /// <summary>
    /// A compressor with filters keeps the filtered copy of a source up to its dictionary (and 1 MiB), as
    /// it keeps its window; a larger source's copy is the call's alone, rather than stay with the
    /// compressor at the size of the largest source.
    /// </summary>
    [Fact]
    public void A_compressor_keeps_no_filtered_copy_of_a_large_source()
    {
        byte[] content = Shapes.Make(new Random(97), 3 << 20, 2);
        var compressor = new XzCompressor(new XzCompressionOptions { Preset = 0, Filters = { XzFilter.Delta(2) } });
        byte[] file = new byte[XzCompressor.GetMaxCompressedLength(content.Length)];
        Assert.Equal(OperationStatus.Done, compressor.Compress(content, file, out _, out int written));
        Assert.True(compressor.RetainedBytes < content.Length, $"{compressor.RetainedBytes} bytes kept after a source of {content.Length}");
        byte[] back = new byte[content.Length];
        Assert.Equal(OperationStatus.Done, new XzDecompressor().Decompress(file.AsSpan(0, written), back, out _, out _));
        Assert.True(content.AsSpan().SequenceEqual(back), "the content reads back");

        // A small source's copy is kept: a warm compressor allocates nothing.
        Assert.Equal(OperationStatus.Done, compressor.Compress(content.AsSpan(0, 100_000), file, out _, out _));
        long kept = compressor.RetainedBytes;
        Assert.Equal(OperationStatus.Done, compressor.Compress(content.AsSpan(0, 100_000), file, out _, out _));
        Assert.Equal(kept, compressor.RetainedBytes);
    }

    /// <summary>
    /// The workers of a parallel decompression keep no index from block to block: with CRC-32 checks, a
    /// file of many blocks leaves them no SHA-256 state, call after call.
    /// </summary>
    [Fact]
    public async System.Threading.Tasks.Task Parallel_decompression_workers_keep_no_index()
    {
        byte[] content = Shapes.Make(new Random(89), 256 * 4000, 2);
        var compressor = new XzCompressor(new XzCompressionOptions { Preset = 0, BlockSize = 4000 });
        byte[] file = new byte[XzCompressor.GetMaxCompressedLength(content.Length, compressor.BlockSize)];
        // Written on several threads, each block's header declares its sizes: blocks left to the workers.
        int written = await compressor.CompressAsync(content, file, 2, TestContext.Current.CancellationToken);
        var decompressor = new XzDecompressor();
        byte[] back = new byte[content.Length];
        for (int call = 0; call < 2; call++)
        {
            Assert.Equal(content.Length, await decompressor.DecompressAsync(file.AsMemory(0, written), back, 4, TestContext.Current.CancellationToken));
            Assert.True(content.AsSpan().SequenceEqual(back), "the content reads back");
            Assert.False(decompressor.WorkersHoldNativeState, $"a worker holds a SHA-256 state after call {call + 1}");
        }
    }

    /// <summary>The index of a stream of many blocks, written, is not kept for the next stream.</summary>
    [Fact]
    public void An_encoder_lets_go_of_a_large_index_once_written()
    {
        byte[] content = Shapes.Make(new Random(101), 6_000_000, 2);
        var encoder = new XzEncoder(new XzCompressionOptions { Preset = 0, BlockSize = 200 });
        long before = encoder.RetainedBytes;
        byte[] file = new byte[XzCompressor.GetMaxCompressedLength(content.Length, 200) + 1_000_000];
        Assert.Equal(OperationStatus.Done, encoder.Compress(content, file, out _, out int written, isFinalBlock: true));
        byte[] back = new byte[content.Length];
        Assert.Equal(OperationStatus.Done, new XzDecompressor().Decompress(file.AsSpan(0, written), back, out _, out _));
        Assert.True(content.AsSpan().SequenceEqual(back), "the content reads back");
        Assert.True(encoder.PendingLength <= 64 << 10, $"{encoder.PendingLength} bytes of the index kept");
    }

    [Fact]
    public void A_one_shot_decompressor_keeps_its_index_hash_for_the_next_file_and_lets_go_of_it_at_a_refusal()
    {
        (byte[] content, byte[] file) = Sample();
        var decompressor = new XzDecompressor();
        Assert.Equal(OperationStatus.Done, decompressor.Decompress(file, new byte[content.Length], out _, out _));
        Assert.True(decompressor.HoldsNativeState, "kept for the next file");
        byte[] damaged = (byte[])file.Clone();
        damaged[^20] ^= 1;
        Assert.Equal(OperationStatus.InvalidData, decompressor.Decompress(damaged, new byte[content.Length], out _, out _));
        Assert.False(decompressor.HoldsNativeState, "let go of at a refusal");
    }
}
