namespace ManagedCompressions.Zstd;

/// <summary>The frames <see cref="ZstdCompressor.CompressAsync"/> writes from its jobs.</summary>
public enum ZstdJobFrames
{
    /// <summary>
    /// One frame, as libzstd writes with workers (<c>ZSTD_c_nbWorkers</c>): each job starts from the end
    /// of the one before, which keeps the ratio of a frame compressed whole. Its blocks depend on one
    /// another: <see cref="ZstdDecompressor.DecompressAsync"/> decodes it some 2 times as fast on two
    /// threads as on one and 2.5 to 3 times on three, and more add little.
    /// </summary>
    Single,

    /// <summary>
    /// A frame per job, each compressed from its section alone, with its content size and, when asked
    /// for, its checksum: the frames <see cref="ZstdCompressor.Compress"/> writes of each section, one
    /// after the other. A little larger than a single frame, as each section starts without the window of
    /// the ones before (0.1% to 0.3% on silesia at levels 1 to 9); decoded on as many threads as there are
    /// frames by <see cref="ZstdDecompressor.DecompressAsync"/>, some 7x faster on 8 threads.
    /// </summary>
    /// <remarks>
    /// <see cref="ZstdDecompressor.DecompressAsync"/>, <see cref="ZstdStream"/>, the <c>zstd</c> tool and
    /// libzstd's <c>ZSTD_decompress</c> read the frames to the last, as one content. What reads a single
    /// frame stops after the first section, without an error:
    /// <see cref="ZstdDecompressor.Decompress(System.ReadOnlySpan{byte}, System.Span{byte}, out int, out int)"/>
    /// returns <see cref="System.Buffers.OperationStatus.Done"/>, and is called again on what follows the
    /// bytes consumed; <see cref="ZstdDecompressor.TryGetFrameContentSize"/> gives the first section's size.
    /// </remarks>
    Independent,
}
