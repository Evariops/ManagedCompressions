using System;

namespace ManagedCompressions.Lz4;

/// <summary>
/// How an <see cref="Lz4FrameEncoder"/> or an <see cref="Lz4FrameCompressor"/> writes its frames:
/// <c>LZ4F_preferences_t</c>. The defaults are lz4frame's: blocks of 64 KiB, linked, no checksum, no
/// content size, level 0, the bytes <c>LZ4F_compressFrame</c> writes with no preferences.
/// </summary>
public sealed class Lz4FrameCompressionOptions
{
    private int _level;
    private Lz4BlockSize _blockSize = Lz4BlockSize.Max64KB;

    /// <summary>
    /// The level, as lz4frame takes it: below 2 the fast compressor, 1 and 0 at acceleration 1, below
    /// 0 at an acceleration of 1 - level; 2 to 12 high compression. 0 by default.
    /// </summary>
    public int Level
    {
        get => _level;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, Lz4Compressor.MinLevel);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, Lz4Compressor.MaxLevel);
            _level = value;
        }
    }

    /// <summary>The largest content a block holds. 64 KiB by default, lz4frame's; the <c>lz4</c> program writes 256 KiB.</summary>
    public Lz4BlockSize BlockSize
    {
        get => _blockSize;
        set
        {
            if (value is < Lz4BlockSize.Max64KB or > Lz4BlockSize.Max4MB)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "A block size the frame format defines.");
            }

            _blockSize = value;
        }
    }

    /// <summary>
    /// Whether each block is compressed on its own, rather than from the 64 KiB of content before it:
    /// a little larger, and decodable apart. Off by default: blocks are linked.
    /// </summary>
    public bool IndependentBlocks { get; set; }

    /// <summary>Whether the frame ends with the XXH32 of its content. Off by default; recommended for storage.</summary>
    public bool ContentChecksum { get; set; }

    /// <summary>Whether each block is followed by the XXH32 of its bytes. Off by default.</summary>
    public bool BlockChecksum { get; set; }

    /// <summary>
    /// Whether the header carries the content's size, when it is known: always to
    /// <see cref="Lz4FrameCompressor"/>; to <see cref="Lz4FrameEncoder"/> from
    /// <see cref="Lz4FrameEncoder.SetSourceLength"/>, or from a first call that ends the frame. A size of
    /// zero is never written, as lz4frame reads zero as unknown. Off by default.
    /// </summary>
    public bool WriteContentSize { get; set; }

    /// <summary>The dictionary's identifier the header carries; 0, the default, writes none.</summary>
    public uint DictionaryId { get; set; }

    /// <summary>
    /// A dictionary the frames are compressed with, and must be decompressed with
    /// (<see cref="Lz4FrameDecompressionOptions.Dictionary"/>): <c>LZ4F_compressBegin_usingDict</c>.
    /// Only its last 64 KiB count.
    /// </summary>
    public ReadOnlyMemory<byte> Dictionary { get; set; }

    /// <summary>
    /// Whether each call's input is compressed at once, partial blocks included, rather than gathered
    /// into whole blocks: lz4frame's <c>autoFlush</c>. Off by default.
    /// </summary>
    public bool AutoFlush { get; set; }

    /// <summary>
    /// Whether levels 10 to 12 favor the decompression speed over the ratio: lz4frame's
    /// <c>favorDecSpeed</c>. No effect below level 10. Off by default.
    /// </summary>
    public bool FavorDecompressionSpeed { get; set; }

    /// <summary>
    /// The most threads a call of <see cref="Lz4FrameCompressor"/> uses: 1 by default, the calling
    /// thread alone; 0 or less for <see cref="Environment.ProcessorCount"/>. Above 1, threads of the pool
    /// take a part of the work, and the calling thread all that none has taken up: a busy pool delays
    /// nothing. The frame's bytes are the same.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>The blocks, when they are independent (<see cref="IndependentBlocks"/>, off by default) and
    /// the destination holds <see cref="Lz4FrameCompressor.GetMaxCompressedLength"/>: from 256 KiB of
    /// content at levels up to 1, from two blocks above. Each thread holds its level's tables.</item>
    /// <item>The content checksum, on a thread of its own: of a frame whose blocks are shared, or of at
    /// least 4 MiB.</item>
    /// </list>
    /// A linked block needs those before it: with the defaults, only the checksum leaves the calling thread.
    /// <see cref="Lz4FrameEncoder"/> and <see cref="Lz4Stream"/> compress on the calling thread alone.
    /// </remarks>
    public int MaxDegreeOfParallelism { get; set; } = 1;

    internal Lz4FrameCompressionOptions Clone() => (Lz4FrameCompressionOptions)MemberwiseClone();
}
