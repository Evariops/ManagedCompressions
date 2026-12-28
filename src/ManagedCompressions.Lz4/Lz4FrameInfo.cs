namespace ManagedCompressions.Lz4;

/// <summary>The largest content an LZ4 frame's block holds: the descriptor's Block Maximum Size, with its code as value.</summary>
public enum Lz4BlockSize
{
    /// <summary>
    /// No block size declared: the <see cref="Lz4FrameInfo.BlockSize"/> of a legacy frame, whose blocks
    /// hold 8 MiB at most, and of a skippable frame, which has no blocks. Not a size a frame can be
    /// written with.
    /// </summary>
    None = 0,

    /// <summary>64 KiB: lz4frame's default.</summary>
    Max64KB = 4,

    /// <summary>256 KiB.</summary>
    Max256KB = 5,

    /// <summary>1 MiB.</summary>
    Max1MB = 6,

    /// <summary>4 MiB: the <c>lz4</c> program's default before 1.12.0, which writes 256 KiB.</summary>
    Max4MB = 7,
}

/// <summary>What starts a frame of an LZ4 stream.</summary>
public enum Lz4FrameKind
{
    /// <summary>An LZ4 frame, magic number <c>0x184D2204</c>.</summary>
    Frame,

    /// <summary>A skippable frame, magic numbers <c>0x184D2A50</c> to <c>0x184D2A5F</c>: user data, which decoders skip.</summary>
    Skippable,

    /// <summary>A legacy frame, magic number <c>0x184C2102</c>: blocks of 8 MiB, no checksum, no end mark.</summary>
    Legacy,
}

/// <summary>An LZ4 frame's header, as its descriptor declares it: <c>LZ4F_frameInfo_t</c>.</summary>
public readonly struct Lz4FrameInfo
{
    internal Lz4FrameInfo(Lz4FrameKind kind, int headerLength, Lz4BlockSize blockSize, bool independentBlocks, bool blockChecksum, bool contentChecksum, ulong? contentSize, uint? dictionaryId)
    {
        Kind = kind;
        HeaderLength = headerLength;
        BlockSize = blockSize;
        IndependentBlocks = independentBlocks;
        BlockChecksum = blockChecksum;
        ContentChecksum = contentChecksum;
        ContentSize = contentSize;
        DictionaryId = dictionaryId;
    }

    /// <summary>An LZ4 frame, a skippable frame or a legacy frame.</summary>
    public Lz4FrameKind Kind { get; }

    /// <summary>The bytes of the header: magic number and descriptor, 7 to 19 for an LZ4 frame, 8 for a skippable one, 4 for a legacy one.</summary>
    public int HeaderLength { get; }

    /// <summary>
    /// The largest content a block holds, as the descriptor of an LZ4 frame declares it;
    /// <see cref="Lz4BlockSize.None"/> for a legacy frame, whose blocks hold 8 MiB at most, and for a
    /// skippable frame.
    /// </summary>
    public Lz4BlockSize BlockSize { get; }

    /// <summary>Whether each block decodes on its own, rather than from the 64 KiB of content before it.</summary>
    public bool IndependentBlocks { get; }

    /// <summary>Whether each block is followed by the XXH32 of its bytes.</summary>
    public bool BlockChecksum { get; }

    /// <summary>Whether the frame ends with the XXH32 of its content.</summary>
    public bool ContentChecksum { get; }

    /// <summary>
    /// The content's size, when the header declares it; for a skippable frame, the size of its user
    /// data. A claim: the decoder checks it at the end of the frame, unless it is 0, which lz4 reads as
    /// unknown. Allocate from it only up to a limit of your own.
    /// </summary>
    public ulong? ContentSize { get; }

    /// <summary>The dictionary's identifier, when the header carries one. The format leaves it to the application to map it to a dictionary.</summary>
    public uint? DictionaryId { get; }
}
