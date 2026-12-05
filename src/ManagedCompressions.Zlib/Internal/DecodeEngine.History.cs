using System;
using System.Runtime.CompilerServices;

namespace ManagedCompressions.Zlib.Internal;

/// <summary>
/// The content of the calls before, which a stream decoder's matches may reach back into: the last
/// 32 KiB of it, DEFLATE's farthest distance. The one-shot decoder, whose destination holds the whole
/// content, has none.
/// </summary>
/// <remarks>
/// The history is kept at the end of a buffer twice its size: each call's content is added after it,
/// and once the buffer is full, its last 32 KiB move to the start. Each byte of content is therefore
/// copied once into the history, and at most once more when it moves, whatever the size of the calls.
/// </remarks>
internal sealed unsafe partial class DecodeEngine
{
    /// <summary>DEFLATE's farthest distance.</summary>
    private const int HistorySize = 32 * 1024;

    /// <summary>The buffer of the history, pinned; null for the one-shot decoder.</summary>
    private readonly byte[]? _history;

    /// <summary>Where the history ends in its buffer, and how much of it there is: 32 KiB at most.</summary>
    private int _historyEnd;
    private int _historyHave;

    public DecodeEngine(ZlibFormat format, bool streaming)
        : this(format)
    {
        if (streaming)
        {
            _history = Pinned<byte>(2 * HistorySize);
        }
    }

    private void ResetHistory()
    {
        _historyEnd = 0;
        _historyHave = 0;
    }

    /// <summary>Adds a call's content to the history, the last 32 KiB of it.</summary>
    private void AppendHistory(byte* start, byte* end)
    {
        if (_history is null || end == start)
        {
            return;
        }

        int length = (int)(end - start);
        Span<byte> buffer = _history;
        if (length >= HistorySize)
        {
            new ReadOnlySpan<byte>(end - HistorySize, HistorySize).CopyTo(buffer);
            _historyEnd = HistorySize;
            _historyHave = HistorySize;
            return;
        }

        if (_historyEnd + length > buffer.Length)
        {
            int keep = Math.Min(_historyHave, HistorySize - length);
            buffer.Slice(_historyEnd - keep, keep).CopyTo(buffer);
            _historyEnd = keep;
            _historyHave = keep;
        }

        new ReadOnlySpan<byte>(start, length).CopyTo(buffer[_historyEnd..]);
        _historyEnd += length;
        _historyHave = Math.Min(_historyHave + length, HistorySize);
    }

    /// <summary>
    /// Writes a match that starts before the destination's start, <paramref name="outStart"/>: its bytes
    /// from the history, then those that follow in the destination.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CopyFromHistory(byte* to, byte* outStart, nuint distance, nuint length)
    {
        nuint back = distance - (nuint)(to - outStart);
        nuint fromHistory = Math.Min(back, length);
        byte[] history = _history!;
        new ReadOnlySpan<byte>(history, _historyEnd - (int)back, (int)fromHistory).CopyTo(new Span<byte>(to, (int)fromHistory));
        if (length > fromHistory)
        {
            CopyExact(to + fromHistory, distance, length - fromHistory);
        }
    }
}
