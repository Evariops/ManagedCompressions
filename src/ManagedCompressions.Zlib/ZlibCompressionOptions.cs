using System;

namespace ManagedCompressions.Zlib;

/// <summary>
/// The parameters of a compressor, as zlib's <c>deflateInit2</c> takes them, with .NET's defaults: those
/// of <c>ZLibCompressionOptions</c>, and the memory level <c>DeflateEncoder</c> picks.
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
    /// <see cref="ZlibCompressor.MaxWindowLog"/>; 15 by default. zlib-ng uses 9 for 8.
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
    /// zlib's <c>memLevel</c>, from 1 to 9: the symbols a block holds at most, 2^(level + 6). 0, the
    /// default, picks .NET's: 8, or 7 at level 0.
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

    /// <summary>The memory level the compressor uses: <see cref="MemoryLevel"/>, or .NET's when it is 0.</summary>
    internal int EffectiveMemoryLevel => _memoryLevel != 0 ? _memoryLevel : _level == 0 ? 7 : 8;
}
