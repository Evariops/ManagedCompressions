using System;

namespace ManagedCompressions.Xz;

/// <summary>How the LZMA encoder chooses its symbols: liblzma's <c>lzma_mode</c>, with its values.</summary>
public enum LzmaMode
{
    /// <summary>A quick choice among the longest matches: presets 0 to 3.</summary>
    Fast = 1,

    /// <summary>An optimal parse by the prices of the symbols: presets 4 to 9, and extreme.</summary>
    Normal = 2,
}

/// <summary>How the encoder finds matches: liblzma's <c>lzma_match_finder</c>, with its values.</summary>
public enum LzmaMatchFinder
{
    /// <summary>Hash chains on 3 bytes (and 2): preset 0.</summary>
    Hc3 = 0x03,

    /// <summary>Hash chains on 4 bytes (and 2, 3): presets 1 to 3.</summary>
    Hc4 = 0x04,

    /// <summary>Binary trees on 2 bytes.</summary>
    Bt2 = 0x12,

    /// <summary>Binary trees on 3 bytes (and 2).</summary>
    Bt3 = 0x13,

    /// <summary>Binary trees on 4 bytes (and 2, 3): presets 4 to 9.</summary>
    Bt4 = 0x14,
}

/// <summary>
/// The LZMA2 filter's options, as liblzma's <c>lzma_options_lzma</c> holds them: start from a preset
/// (<see cref="FromPreset"/>) and change what you need. The encoder writes liblzma 5.8.5's bytes for any
/// valid combination.
/// </summary>
public sealed class LzmaOptions
{
    /// <summary>The smallest dictionary: 4 KiB.</summary>
    public const int MinDictionarySize = 4096;

    /// <summary>
    /// The largest dictionary: 1 GiB, the most the decoders take (<see cref="XzDecompressionOptions.MaxDictionarySizeLimit"/>).
    /// liblzma's encoder takes 1.5 GiB, whose window, half as much again, an array cannot hold.
    /// </summary>
    public const int MaxDictionarySize = 1 << 30;

    /// <summary>
    /// The largest dictionary of the binary-tree match finders (<see cref="LzmaMatchFinder.Bt2"/>,
    /// <see cref="LzmaMatchFinder.Bt3"/>, <see cref="LzmaMatchFinder.Bt4"/>): 1 GiB less 30 bytes. Their
    /// trees hold two entries for each position of the dictionary and one more, in an array, which
    /// holds <see cref="Array.MaxLength"/> of them at most.
    /// </summary>
    public const int MaxBinaryTreeDictionarySize = (0x7FFFFFC7 / 2) - 1;

    private static readonly byte[] DictionaryLogs = [18, 20, 21, 22, 22, 23, 23, 24, 25, 26];
    private static readonly byte[] FastDepths = [4, 8, 24, 48];

    /// <summary>What each preset sets: a stream made at one then looks its settings up, and allocates nothing for them.</summary>
    private static readonly Internal.LzmaEncoderOptions[] Presets =
        Array.ConvertAll([0, 1, 2, 3, 4, 5, 6, 7, 8, 9], preset => FromPreset(preset).ToEncoderOptions());

    /// <summary>What <paramref name="preset"/> sets, as a compressor keeps it.</summary>
    internal static Internal.LzmaEncoderOptions PresetOptions(int preset) => Presets[preset];

    private int _dictionarySize = 1 << 23;
    private int _lc = 3;
    private int _lp;
    private int _pb = 2;
    private LzmaMode _mode = LzmaMode.Normal;
    private int _niceLength = 64;
    private LzmaMatchFinder _matchFinder = LzmaMatchFinder.Bt4;
    private int _depth;

    /// <summary>The options of preset 6, xz's default.</summary>
    public LzmaOptions()
    {
    }

    /// <summary>The options of a preset, 0 to 9, extreme or not: <c>lzma_lzma_preset</c>.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="preset"/> is not 0 to 9.</exception>
    public static LzmaOptions FromPreset(int preset, bool extreme = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(preset);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(preset, 9);
        var options = new LzmaOptions { DictionarySize = 1 << DictionaryLogs[preset] };
        if (preset <= 3)
        {
            options.Mode = LzmaMode.Fast;
            options.MatchFinder = preset == 0 ? LzmaMatchFinder.Hc3 : LzmaMatchFinder.Hc4;
            options.NiceLength = preset <= 1 ? 128 : 273;
            options.Depth = FastDepths[preset];
        }
        else
        {
            options.Mode = LzmaMode.Normal;
            options.MatchFinder = LzmaMatchFinder.Bt4;
            options.NiceLength = preset == 4 ? 16 : preset == 5 ? 32 : 64;
            options.Depth = 0;
        }

        if (extreme)
        {
            options.Mode = LzmaMode.Normal;
            options.MatchFinder = LzmaMatchFinder.Bt4;
            if (preset is 3 or 5)
            {
                options.NiceLength = 192;
                options.Depth = 0;
            }
            else
            {
                options.NiceLength = 273;
                options.Depth = 512;
            }
        }

        return options;
    }

    /// <summary>
    /// The dictionary: how far back matches reach, and what the decoder must hold. 4 KiB to 1 GiB; with a
    /// binary-tree match finder, up to <see cref="MaxBinaryTreeDictionarySize"/>, which the encoders
    /// check when they are created.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is out of range.</exception>
    public int DictionarySize
    {
        get => _dictionarySize;
        set => _dictionarySize = value is >= MinDictionarySize and <= MaxDictionarySize
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, $"The dictionary is {MinDictionarySize} to {MaxDictionarySize} bytes.");
    }

    /// <summary>The literal context bits, <c>lc</c>: 0 to 4, 3 by default; <c>lc + lp</c> at most 4.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not 0 to 4.</exception>
    public int LiteralContextBits
    {
        get => _lc;
        set => _lc = Bits(value);
    }

    /// <summary>The literal position bits, <c>lp</c>: 0 to 4, 0 by default; <c>lc + lp</c> at most 4.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not 0 to 4.</exception>
    public int LiteralPositionBits
    {
        get => _lp;
        set => _lp = Bits(value);
    }

    /// <summary>The position bits, <c>pb</c>: 0 to 4, 2 by default.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not 0 to 4.</exception>
    public int PositionBits
    {
        get => _pb;
        set => _pb = Bits(value);
    }

    /// <summary>The encoder's mode.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a mode.</exception>
    public LzmaMode Mode
    {
        get => _mode;
        set => _mode = Enum.IsDefined(value) ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "Not a mode.");
    }

    /// <summary>The length at which a match is taken without looking further: 2 to 273.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not 2 to 273.</exception>
    public int NiceLength
    {
        get => _niceLength;
        set => _niceLength = value is >= 2 and <= 273
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "The nice length is 2 to 273.");
    }

    /// <summary>The match finder.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a match finder.</exception>
    public LzmaMatchFinder MatchFinder
    {
        get => _matchFinder;
        set => _matchFinder = Enum.IsDefined(value) ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "Not a match finder.");
    }

    /// <summary>How many candidates the match finder looks at; 0 lets it choose from the nice length.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public int Depth
    {
        get => _depth;
        set => _depth = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "The depth is not negative.");
    }

    /// <summary>The options <paramref name="options"/> is the copy of.</summary>
    internal LzmaOptions(in Internal.LzmaEncoderOptions options)
    {
        _dictionarySize = (int)options.DictSize;
        _lc = options.Lc;
        _lp = options.Lp;
        _pb = options.Pb;
        _mode = options.Mode;
        _niceLength = (int)options.NiceLen;
        _matchFinder = options.MatchFinder;
        _depth = (int)options.Depth;
    }

    /// <summary>A copy, for a compressor to keep.</summary>
    internal Internal.LzmaEncoderOptions ToEncoderOptions()
    {
        if (_lc + _lp > 4)
        {
            throw new ArgumentException("lc + lp is at most 4.");
        }

        // Checked here, where both are known, rather than when either is set: the trees would fail to
        // allocate once the input reached the dictionary's size, gigabytes later.
        if (((int)_matchFinder & 0x10) != 0 && _dictionarySize > MaxBinaryTreeDictionarySize)
        {
            throw new ArgumentException($"With a binary-tree match finder, the dictionary is at most {MaxBinaryTreeDictionarySize} bytes: its trees hold two entries for each position, in an array.");
        }

        return new Internal.LzmaEncoderOptions
        {
            DictSize = (uint)_dictionarySize,
            Lc = _lc,
            Lp = _lp,
            Pb = _pb,
            Mode = _mode,
            NiceLen = (uint)_niceLength,
            MatchFinder = _matchFinder,
            Depth = (uint)_depth,
        };
    }

    private static int Bits(int value) => value is >= 0 and <= 4
        ? value
        : throw new ArgumentOutOfRangeException(nameof(value), value, "The value is 0 to 4.");
}

/// <summary>How an <see cref="XzCompressor"/> writes its files.</summary>
public sealed class XzCompressionOptions
{
    private int _preset = 6;
    private XzCheck _check = XzCheck.Crc64;

    /// <summary>The preset, 0 to 9: 6 by default, as xz's. <see cref="Lzma2"/> replaces it when set.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not 0 to 9.</exception>
    public int Preset
    {
        get => _preset;
        set => _preset = value is >= 0 and <= 9 ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "The preset is 0 to 9.");
    }

    /// <summary>Whether the preset is extreme (<c>-e</c>): slower, a little smaller.</summary>
    public bool Extreme { get; set; }

    /// <summary>The LZMA2 options, in place of <see cref="Preset"/> and <see cref="Extreme"/>; null for the preset's.</summary>
    public LzmaOptions? Lzma2 { get; set; }

    /// <summary>The check each block ends with: CRC64 by default, as xz's.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a check the format defines.</exception>
    public XzCheck Check
    {
        get => _check;
        set => _check = Enum.IsDefined(value) ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "Not a check.");
    }

    /// <summary>The filters before LZMA2, at most three, applied in this order at compression: none by default.</summary>
    public System.Collections.Generic.IList<XzFilter> Filters { get; } = new System.Collections.Generic.List<XzFilter>();

    /// <summary>The largest <see cref="BlockSize"/>: 1 GiB.</summary>
    public const long MaxBlockSize = 1L << 30;

    private long? _blockSize;

    /// <summary>
    /// The content of each block, but the last, of the files written in blocks (liblzma's
    /// <c>lzma_mt.block_size</c>), 1 byte to <see cref="MaxBlockSize"/>; null by default.
    /// </summary>
    /// <remarks>
    /// <see cref="XzCompressor.CompressAsync"/> writes blocks of this size, or of liblzma's own when
    /// null (<c>lzma_mt_block_size</c>: three times the dictionary, at least 1 MiB, and here at most
    /// <see cref="MaxBlockSize"/>). <see cref="XzEncoder"/>
    /// and <see cref="XzStream"/> write them when it is set or when <see cref="MaxDegreeOfParallelism"/>
    /// is above 1, the bytes of <c>lzma_stream_encoder_mt</c>, which decoders can share out among
    /// threads; otherwise one block, as <c>lzma_stream_encoder</c>.
    /// <see cref="XzCompressor.Compress"/> always writes one.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is not 1 to <see cref="MaxBlockSize"/>.</exception>
    public long? BlockSize
    {
        get => _blockSize;
        set => _blockSize = value is null or (>= 1 and <= MaxBlockSize)
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, $"A block is 1 to {MaxBlockSize} bytes.");
    }

    /// <summary>
    /// liblzma's block size for LZMA2 (<c>lzma_lzma2_block_size</c>): three times the dictionary, at least
    /// 1 MiB; and at most <see cref="MaxBlockSize"/>, which liblzma does not cap: a block is gathered in
    /// an array, and compressed into another. Over a dictionary of 341 MiB, the blocks are therefore
    /// smaller than liblzma's, and the files written in blocks other than <c>xz -T</c>'s.
    /// </summary>
    internal static long DefaultBlockSize(uint dictSize) => Math.Min(Math.Max(3L * dictSize, 1L << 20), MaxBlockSize);

    /// <summary>
    /// The most blocks <see cref="XzEncoder"/> and <see cref="XzStream"/> compress at once, on the
    /// thread pool: 1 by default, the calling thread alone; 0 or less for
    /// <see cref="Environment.ProcessorCount"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Above 1, the encoder writes in blocks, those of <see cref="BlockSize"/> or of liblzma's own
    /// when it is null (<c>lzma_mt_block_size</c>): the bytes of <c>lzma_stream_encoder_mt</c>, the same
    /// whatever the number of threads, as <c>xz -T</c> writes them. A full block goes to the pool while
    /// the next one gathers; the blocks come out in their order.
    /// </para>
    /// <para>
    /// Each block compressing holds a compressor, the memory liblzma's takes (some 94 MiB at preset 6),
    /// and each block in flight its content and its output: up to twice the degree of them, as
    /// <c>xz -T</c> keeps its output queue, the degree of them compressing at once. A call blocks its
    /// thread once that many are in flight, that of <see cref="XzStream.WriteAsync(ReadOnlyMemory{byte}, System.Threading.CancellationToken)"/>
    /// included, until the oldest one is done, and compresses that one itself if no thread of the pool has
    /// begun it. <see cref="XzCompressor.CompressAsync"/> takes its degree
    /// as an argument instead, and waits without blocking.
    /// </para>
    /// <para>
    /// The memory is therefore the degree's compressors and twice the degree's blocks with their output,
    /// some 1.5 GiB at preset 6 on 8 threads (blocks of 24 MiB). The degree is what bounds it, as in
    /// <c>lzma_stream_encoder_mt</c>: no option caps it otherwise, where <see cref="XzDecompressionOptions.MaxParallelMemory"/>
    /// caps the decoder's. With 0 or less, the degree is the machine's processors, and so is the memory.
    /// A degree over 16,384, the most threads liblzma takes, counts as 16,384.
    /// </para>
    /// </remarks>
    public int MaxDegreeOfParallelism { get; set; } = 1;

    /// <summary>The degree the encoder runs at.</summary>
    internal int Degree => Internal.WorkerSlots.DegreeOf(MaxDegreeOfParallelism);

    internal Internal.LzmaEncoderOptions EncoderOptions() =>
        Lzma2 is null && !Extreme ? LzmaOptions.PresetOptions(_preset) : (Lzma2 ?? LzmaOptions.FromPreset(_preset, extreme: true)).ToEncoderOptions();

    /// <summary>A copy of <see cref="Filters"/>, checked.</summary>
    internal XzFilter[] FilterChain()
    {
        XzFilter[] filters = [.. Filters];
        return filters.Length <= 3 && Array.IndexOf(filters, null) < 0
            ? filters
            : throw new ArgumentException("At most three filters, none of them null, come before LZMA2.", "options");
    }
}
