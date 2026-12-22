using System;

namespace ManagedCompressions.Zlib;

/// <summary>
/// The parameters of a compressor: the four zlib's <c>deflateInit2</c> takes, with the defaults of zlib and of
/// .NET's <c>ZLibCompressionOptions</c>.
/// </summary>
public sealed class ZlibCompressionOptions
{
    private int _level = ZlibCompressor.DefaultLevel;
    private int _windowLog = ZlibCompressor.DefaultWindowLog;
    private int _memoryLevel;
    private ZlibStrategy _strategy;

    /// <summary>From <see cref="ZlibCompressor.MinLevel"/> (stored) to <see cref="ZlibCompressor.MaxLevel"/>; 6 by default.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is out of that range.</exception>
    public int Level
    {
        get => _level;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, ZlibCompressor.MinLevel);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, ZlibCompressor.MaxLevel);
            _level = value;
        }
    }

    /// <summary>
    /// The window, as a power of two, from <see cref="ZlibCompressor.MinWindowLog"/> to
    /// <see cref="ZlibCompressor.MaxWindowLog"/>; 15 by default. A zlib header records it, and the
    /// matches reach no farther back.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is out of that range.</exception>
    public int WindowLog
    {
        get => _windowLog;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, ZlibCompressor.MinWindowLog);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, ZlibCompressor.MaxWindowLog);
            _windowLog = value;
        }
    }

    /// <summary>
    /// The memory the match search takes, from 1 to 9, as zlib's <c>memLevel</c>: a hash table of
    /// 2^(level + 7) entries, or twice as many at the compression levels 4 to 8, 64 Ki at most; fewer
    /// entries take less memory, and find fewer matches. 0, the default, picks 8.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is out of that range.</exception>
    public int MemoryLevel
    {
        get => _memoryLevel;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 9);
            _memoryLevel = value;
        }
    }

    /// <summary>How the matches are searched for, and the blocks coded.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a <see cref="ZlibStrategy"/>.</exception>
    public ZlibStrategy Strategy
    {
        get => _strategy;
        set
        {
            if ((uint)value > (uint)ZlibStrategy.Fixed)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "Not a ZlibStrategy.");
            }

            _strategy = value;
        }
    }

    /// <summary>The memory level the compressor uses: <see cref="MemoryLevel"/>, or 8 when it is 0.</summary>
    internal int EffectiveMemoryLevel => _memoryLevel != 0 ? _memoryLevel : 8;
}
