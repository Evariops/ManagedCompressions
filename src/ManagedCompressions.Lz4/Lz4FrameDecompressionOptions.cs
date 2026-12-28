using System;

namespace ManagedCompressions.Lz4;

/// <summary>How an <see cref="Lz4FrameDecoder"/> reads its frames.</summary>
public sealed class Lz4FrameDecompressionOptions
{
    /// <summary>
    /// The dictionary the frames were compressed with, if any: <c>LZ4F_decompress_usingDict</c>. Only
    /// its last 64 KiB count. A frame's dictionary identifier, if it has one, is not checked against it.
    /// </summary>
    public ReadOnlyMemory<byte> Dictionary { get; set; }

    /// <summary>Whether the checksums that follow blocks are verified, when the frame has them. On by default.</summary>
    public bool VerifyBlockChecksums { get; set; } = true;

    /// <summary>Whether the checksum that ends a frame is verified, when the frame has one. On by default.</summary>
    public bool VerifyContentChecksum { get; set; } = true;

    /// <summary>
    /// Whether legacy frames (magic number <c>0x184C2102</c>), which the <c>lz4</c> program reads but
    /// <c>LZ4F_decompress</c> refuses, are read too: as the <c>lz4</c> program reads them, a legacy
    /// frame ends at the end of its stream, before another frame's magic number, or at a block size of
    /// zero. Off by default.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Before another frame, <see cref="Lz4FrameDecoder.Decompress"/> returns
    /// <see cref="System.Buffers.OperationStatus.Done"/> once it has seen the whole of that frame's magic number,
    /// and leaves it in the source. The first bytes of a magic number cut between two calls are taken before
    /// they can be told from a block's size: the decoder keeps them, and reads that frame from what follows,
    /// unless it is <see cref="Lz4FrameDecoder.Reset"/> in between.
    /// </para>
    /// <para>
    /// A legacy frame is read wherever it is, after another frame too, as the program reads it frame by
    /// frame when built on one thread. Its multithreaded build, the usual one, hands what follows a frame
    /// to <c>LZ4F_decompress</c> by pieces of its input, and refuses a legacy frame there with
    /// <c>ERROR_frameType_unknown</c> (1.10.0, 1.11.1).
    /// </para>
    /// </remarks>
    public bool LegacyFrames { get; set; }

    /// <summary>
    /// The most threads a call of <see cref="Lz4FrameDecoder.Decompress"/> uses: 1 by default, the
    /// calling thread alone; 0 or less for <see cref="Environment.ProcessorCount"/>. Above 1, threads of
    /// the pool take a part of the work, and the calling thread all that none has taken up: a busy pool
    /// delays nothing. The call returns what it returns on one thread, its content and its verdict.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>The blocks, when they are independent, whole in the source, and their content fits in the
    /// destination: from 256 KiB of content. Past the content written, the destination may then hold bytes
    /// of blocks that a refused or a short one came before.</item>
    /// <item>The content checksum, on a thread of its own, in calls that decode at least 4 MiB straight
    /// into their destination.</item>
    /// </list>
    /// <see cref="Lz4Stream"/> reads its source 64 KiB at a time: its blocks decode on the reading thread,
    /// but for content that compresses well, whose blocks reach 256 KiB of content in one read.
    /// </remarks>
    public int MaxDegreeOfParallelism { get; set; } = 1;
}
