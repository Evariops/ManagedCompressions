using System;
using System.Runtime.InteropServices;
using Xunit;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>
/// A source of <see cref="Array.MaxLength"/> bytes, whose frame bound passes what an array holds, into
/// destinations under that bound: the frame compressor capped its buffer at Array.MaxLength and wrote
/// up to the bound through it, past its end. It now writes the frame a piece at a time, each piece in
/// place or through a buffer of one block. The frame encoder, whose output waits when the destination
/// does not hold it, threw <see cref="NotSupportedException"/>, and now takes the source in several
/// updates. On contents of noise, some 4 GiB of memory: run only when
/// <c>MANAGEDCOMPRESSIONS_LARGE_TESTS=1</c>.
/// </summary>
/// <remarks>Alone in the process: beside the other tests, an array this large could not always be had.</remarks>
[Collection(nameof(AloneCollection))]
public sealed class LargeSourceTests
{
    /// <summary>
    /// As many bytes as the largest array has, which nothing has written to, read as zeros without their
    /// memory being resident: into a destination that holds the whole output, and into one that holds a
    /// piece's at a time.
    /// </summary>
    /// <remarks>
    /// Out of the GC's heap: a collection that verifies the heap makes the whole of an array resident. So
    /// does one that another test causes for the output the encoder keeps waiting, 1984 MiB in the smaller
    /// destination. The CI's run that verifies the heap took up to 7 GiB for both, in each of two processes.
    /// </remarks>
    [Theory]
    [InlineData(1, 64 << 20)]
    [InlineData(1, 100_000)]
    [InlineData(3, 64 << 20)]
    public unsafe void An_encoder_takes_the_largest_array_into_a_destination_below_its_bound(int level, int room)
    {
        void* zeros = NativeMemory.AllocZeroed((nuint)Array.MaxLength);
        try
        {
            Take(new ReadOnlySpan<byte>(zeros, Array.MaxLength), level, room);
        }
        finally
        {
            NativeMemory.Free(zeros);
        }
    }

    private static void Take(ReadOnlySpan<byte> source, int level, int room)
    {
        var options = new Lz4FrameCompressionOptions { Level = level, BlockSize = Lz4BlockSize.Max4MB, ContentChecksum = true, WriteContentSize = true };
        var encoder = new Lz4FrameEncoder(options);
        Assert.True(encoder.GetMaxCompressedLength(source.Length) > Array.MaxLength);

        var frame = new System.IO.MemoryStream();
        byte[] destination = new byte[room];
        int read = 0;
        System.Buffers.OperationStatus status;
        do
        {
            status = encoder.Compress(source[read..], destination, out int consumed, out int written, isFinalBlock: true);
            read += consumed;
            frame.Write(destination, 0, written);
        }
        while (status == System.Buffers.OperationStatus.DestinationTooSmall);

        Assert.Equal(System.Buffers.OperationStatus.Done, status);
        Assert.Equal(source.Length, read);

        // The size the first call knew is in the header; the decoder checks it, and the content's checksum.
        var decoder = new Lz4FrameDecoder();
        ReadOnlySpan<byte> rest = frame.ToArray();
        byte[] content = new byte[4 << 20];
        long total = 0;
        do
        {
            status = decoder.Decompress(rest, content, out int consumed, out int written);
            rest = rest[consumed..];
            Assert.False(content.AsSpan(0, written).ContainsAnyExcept((byte)0));
            total += written;
        }
        while (status == System.Buffers.OperationStatus.DestinationTooSmall);

        Assert.Equal(System.Buffers.OperationStatus.Done, status);
        Assert.Equal((ulong)source.Length, decoder.CurrentFrame?.ContentSize);
        Assert.Equal(source.Length, total);
        Assert.True(rest.IsEmpty);
    }

    private static bool Enabled => Environment.GetEnvironmentVariable("MANAGEDCOMPRESSIONS_LARGE_TESTS") == "1";

    [Fact]
    public void A_frame_whose_bound_passes_what_an_array_holds_is_written_in_pieces_or_refused()
    {
        Assert.SkipUnless(Enabled, "MANAGEDCOMPRESSIONS_LARGE_TESTS=1 runs it: some 4 GiB of memory");
        byte[] source = GC.AllocateUninitializedArray<byte>(Array.MaxLength);
        ulong x = 0x9E3779B97F4A7C15;
        for (int i = 0; i < source.Length; i++)
        {
            x ^= x << 13;
            x ^= x >> 7;
            x ^= x << 17;
            source[i] = (byte)x;
        }

        var options = new Lz4FrameCompressionOptions { BlockSize = Lz4BlockSize.Max4MB, BlockChecksum = true, ContentChecksum = true };
        var compressor = new Lz4FrameCompressor(options);
        Assert.True(compressor.GetMaxCompressedLength(source.Length) > Array.MaxLength);

        // Noise: stored blocks, a frame larger than any destination.
        Assert.False(compressor.TryCompress(source, new byte[1 << 20], out int written));
        Assert.Equal(0, written);
        byte[] large = GC.AllocateUninitializedArray<byte>(Array.MaxLength);
        Assert.False(compressor.TryCompress(source, large, out written));

        // Zeros with a byte every 4 KiB: the whole frame in pieces, up to the last block, which ends at
        // the source's length.
        Array.Clear(source);
        for (long i = 0; i < source.Length; i += 4096)
        {
            source[i] = (byte)((uint)i * 2654435761u >> 24);
        }

        Assert.True(compressor.TryCompress(source, large.AsSpan(0, 64 << 20), out written));
        byte[] frame = large[..written];
        large = [];
        byte[] content = GC.AllocateUninitializedArray<byte>(Array.MaxLength);
        Assert.Equal(System.Buffers.OperationStatus.Done, new Lz4FrameDecoder().Decompress(frame, content, out int consumed, out int produced));
        Assert.Equal(frame.Length, consumed);
        Assert.Equal(source.Length, produced);
        Assert.True(source.AsSpan().SequenceEqual(content));
    }
}
