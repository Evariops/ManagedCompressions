using System;
using System.Buffers;
using System.Diagnostics;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Zlib.Internal;

/// <summary>
/// The engine compressing a stream that arrives in pieces: the input gathered in a window buffer, which
/// slides once full, and the compressed bytes kept until the caller's destinations take them.
/// </summary>
/// <remarks>
/// <para>
/// The buffer holds the last <c>2^windowLog</c> bytes searched, which the matches reach into, and the
/// input not searched yet. A search runs once the buffer is full, or for a flush or the end, so that the
/// stream does not depend on how the writes cut the content; it stops <see cref="Lookahead"/> bytes short
/// of the input, so that a match there keeps its length, unless the stream is flushed or ended. When the
/// buffer is full, the bytes
/// past the window move to its start, after the block being gathered is written if its bytes would go
/// with them: a block is stored from the buffer when that is its shortest form.
/// </para>
/// <para>
/// A block is written whole into the pending buffer, which holds the largest a block can take, its bytes
/// stored, then handed out to the destinations as they come. A sync flush writes the block gathered,
/// then an empty stored block, which ends on a byte: everything written so far decodes. The end of the
/// stream writes the last block, final, and the trailer.
/// </para>
/// </remarks>
internal sealed unsafe partial class CompressEngine
{
    /// <summary>What a search keeps ahead of it while more input may come: the longest match and the search's own margin.</summary>
    private const int Lookahead = MaxMatch + SearchMargin;

    /// <summary>The input: the window behind <see cref="_position"/>, and what comes after.</summary>
    private byte[]? _input;
    private int _filled;
    private int _position;
    private int _blockStart;

    /// <summary>The compressed bytes not handed out yet, from <see cref="_pendingStart"/> to <see cref="_pendingEnd"/>.</summary>
    /// <remarks>
    /// <para>
    /// It holds one block at a time, and after it at most a flush's marker or the trailer: a block is
    /// written into it once it is empty, since each turn of <see cref="Encode"/> hands out what it holds
    /// first, and the block a slide writes goes out before the next one gathers. Alone in it, the
    /// header takes 10 bytes at most.
    /// </para>
    /// <para>
    /// A block is written in its shortest form, never longer than stored: <c>n</c> bytes of input in
    /// <c>c = ceil(n / 65,535)</c> stored blocks take <c>n + 5c + 1</c> bytes, the last byte the one the
    /// header's 3 bits and the 7 bits before them at most spill into. Its input lies in the input
    /// buffer: <c>n</c> is at most <see cref="InputCapacity"/>, 65,802 bytes, in two stored blocks, so
    /// <c>n + 11</c>. After it, a flush's marker takes 6 bytes (the 3 bits and the 7 before them, the
    /// padding, <c>LEN</c> and <c>NLEN</c>), the trailer 9 (the padding, then gzip's 8): 20 of the 64
    /// bytes the buffer has past <see cref="InputCapacity"/>. Each write checks it all the same, in
    /// every build (<see cref="Invariant"/>): a block that did not fit would be dropped, and the stream
    /// written on without it.
    /// </para>
    /// </remarks>
    private byte[]? _pending;
    private int _pendingStart;
    private int _pendingEnd;

    /// <summary>The bits written but not their byte yet: below 8.</summary>
    private ulong _bits;
    private int _bitCount;

    /// <summary>The checksum of the input so far, and its size modulo 2^32.</summary>
    private uint _check;
    private uint _size;

    private StreamState _state;

    /// <summary>Whether the last call ended with a sync flush that nothing came after: another one adds nothing.</summary>
    private bool _flushed;

    /// <summary>What a call does once its input is taken.</summary>
    public enum Action
    {
        /// <summary>Nothing more: compress what has a match's length ahead of it, keep the rest.</summary>
        Run,

        /// <summary>A sync flush: everything taken so far, written, ending on a byte.</summary>
        Flush,

        /// <summary>The end of the stream: the last block and the trailer.</summary>
        Finish,
    }

    private enum StreamState
    {
        Header,
        Body,
        Ended,
    }

    /// <summary>For the tests: the most the pending buffer held, since the engine was made.</summary>
    internal int MostPending { get; private set; }

    /// <summary>
    /// For the tests: the shift of the positions in the tables, which a stream reaches after gigabytes,
    /// set directly to bring the next <see cref="Rebase"/> near.
    /// </summary>
    internal int PositionShift
    {
        get => _base;
        set => _base = value;
    }

    /// <summary>For the tests: the shift past which a slide brings the positions down.</summary>
    internal int RebaseThreshold => int.MaxValue - (4 * InputCapacity);

    /// <summary>For the tests: what the pending buffer can hold.</summary>
    internal int PendingCapacity => InputCapacity + 64;

    /// <summary>Whether the stream has ended: its trailer is written, or pending.</summary>
    public bool StreamEnded => _state == StreamState.Ended;

    /// <summary>The bytes of the input buffer: twice the window, 64 KiB at least, and the lookahead.</summary>
    private int InputCapacity => Math.Max(2 << WindowLog, 64 << 10) + Lookahead;

    /// <summary>The memory the streaming buffers hold.</summary>
    public long StreamBytes => (_input?.Length ?? 0) + (_pending?.Length ?? 0);

    /// <summary>The memory the engine holds: its tables, its block's symbols and its streaming buffers.</summary>
    public long RetainedBytes => (4L * _head.Length) + (4L * _rowPositions.Length) + _rowTags.Length + _rowHeads.Length + (2L * _chain.Length) + (4L * BlockSymbols) + (4L * (_three?.Length ?? 0)) + StreamBytes;

    /// <summary>Forgets the stream, written or not: the engine of a new one, which writes what a new engine writes.</summary>
    public void ResetStream()
    {
        _base += _filled + (1 << WindowLog) + 1;
        if (_base > RebaseThreshold)
        {
            Array.Clear(_head);
            Array.Clear(_rowPositions);
            if (_three is not null)
            {
                Array.Clear(_three);
            }

            _base = FirstBase;
        }

        _filled = 0;
        _position = 0;
        _blockStart = 0;
        _pendingStart = 0;
        _pendingEnd = 0;
        _bits = 0;
        _bitCount = 0;
        _check = Format == ZlibFormat.Zlib ? Adler32.Initial : Crc32.Initial;
        _size = 0;
        _state = StreamState.Header;
        _flushed = false;
        ClearBlock();
    }

    /// <summary>
    /// Takes as much of <paramref name="source"/> as the buffer allows, compresses what it can, and hands
    /// out the compressed bytes to <paramref name="destination"/>: <see cref="OperationStatus.Done"/> once
    /// the source is taken and, for a flush or the end, its bytes written; <see cref="OperationStatus.DestinationTooSmall"/>
    /// when the destination filled first.
    /// </summary>
    public OperationStatus Encode(ReadOnlySpan<byte> source, Span<byte> destination, out int consumed, out int written, Action action)
    {
        _input ??= GC.AllocateUninitializedArray<byte>(InputCapacity, pinned: true);
        _pending ??= GC.AllocateUninitializedArray<byte>(PendingCapacity, pinned: true);
        consumed = 0;
        written = 0;
        for (;;)
        {
            // What is pending goes out first.
            int drained = Math.Min(_pendingEnd - _pendingStart, destination.Length - written);
            _pending.AsSpan(_pendingStart, drained).CopyTo(destination[written..]);
            _pendingStart += drained;
            written += drained;
            if (_pendingStart < _pendingEnd)
            {
                return OperationStatus.DestinationTooSmall;
            }

            _pendingStart = 0;
            _pendingEnd = 0;
            if (_state == StreamState.Ended)
            {
                if (consumed < source.Length)
                {
                    throw new InvalidOperationException("The stream has ended: reset the encoder to begin another.");
                }

                return OperationStatus.Done;
            }

            if (_state == StreamState.Header)
            {
                var header = new BitOutput(PendingStart, PendingEnd);
                Invariant.Require(WriteHeader(ref header));
                _pendingEnd = (int)(header.Next - PendingStart);
                _state = StreamState.Body;
                continue;
            }

            // More input, unless the buffer is full and the search has not caught up with it yet.
            bool full = _filled == _input.Length;
            if (consumed < source.Length && (!full || _position >= _filled - Lookahead))
            {
                if (full)
                {
                    Slide();
                    if (_pendingEnd > 0)
                    {
                        // The block the slide wrote goes out first: the pending buffer holds one at a time.
                        continue;
                    }
                }

                int take = Math.Min(source.Length - consumed, _input.Length - _filled);
                ReadOnlySpan<byte> piece = source.Slice(consumed, take);
                piece.CopyTo(_input.AsSpan(_filled));
                Checksum(piece);
                _filled += take;
                consumed += take;
                _flushed = false;
            }

            // The search runs once the buffer is full, or for a flush or the end: wherever the writes
            // cut the content, it stops at the same places, and the stream is the same bytes.
            bool taken = consumed == source.Length;
            int stop = action != Action.Run && taken ? _filled : _filled - Lookahead;
            if (_position < stop && (action != Action.Run || _filled == _input.Length))
            {
                fixed (byte* input = _input)
                {
                    _position = Gather(input, _position, stop, _filled);
                }

                if (_symbols == BlockSymbols)
                {
                    EmitBlock(final: false);
                }

                continue;
            }

            if (!taken)
            {
                continue;
            }

            switch (action)
            {
                case Action.Run:
                    return OperationStatus.Done;

                case Action.Flush:
                    if (_flushed)
                    {
                        return OperationStatus.Done;
                    }

                    if (_symbols != 0 || _position != _blockStart)
                    {
                        EmitBlock(final: false);
                    }

                    // An empty stored block: its header, the padding to the next byte, LEN 0 and NLEN.
                    BitOutput marker = OpenPending();
                    Put(ref marker, 0, 3);
                    marker.Align();
                    Invariant.Require(marker.TryWriteBytes([0, 0, 0xFF, 0xFF]));
                    ClosePending(ref marker);
                    _flushed = true;
                    continue;

                default:
                    EmitBlock(final: true);
                    BitOutput end = OpenPending();
                    end.Align();
                    Invariant.Require(WriteTrailer(ref end, _check, _size));
                    ClosePending(ref end);
                    _state = StreamState.Ended;
                    continue;
            }
        }
    }

    private byte* PendingStart => Pointer(_pending!) + _pendingEnd;

    private byte* PendingEnd => Pointer(_pending!) + _pending!.Length;

    /// <summary>An output into the pending buffer after what it holds, with the bits begun.</summary>
    private BitOutput OpenPending() => new(PendingStart, PendingEnd) { Bits = _bits, Count = _bitCount };

    /// <summary>Takes back the pending buffer's end and the bits begun after a write.</summary>
    private void ClosePending(ref BitOutput o)
    {
        _bits = o.Bits;
        _bitCount = o.Count;
        _pendingEnd = (int)(o.Next - Pointer(_pending!));
        MostPending = Math.Max(MostPending, _pendingEnd);
    }

    /// <summary>
    /// Writes the block gathered, from <see cref="_blockStart"/> to <see cref="_position"/>, and starts the
    /// next: stored at level 0, else in its shortest form.
    /// </summary>
    private void EmitBlock(bool final)
    {
        fixed (byte* input = _input)
        {
            BitOutput o = OpenPending();
            byte* block = input + _blockStart;
            int length = _position - _blockStart;
            Invariant.Require(Level == 0 ? WriteStored(ref o, block, length, final) : WriteBlock(ref o, block, length, final));
            ClosePending(ref o);
        }

        ClearBlock();
        _blockStart = _position;
    }

    /// <summary>
    /// Moves the window and the input not searched yet to the buffer's start: the block gathered is written
    /// first if its bytes would go. The tables keep their positions, the shift taken by <see cref="_base"/>.
    /// </summary>
    private void Slide()
    {
        int shift = _position - (1 << WindowLog);
        Debug.Assert(shift > 0, "a full buffer searched past its window");
        if (_blockStart < shift)
        {
            EmitBlock(final: false);
        }

        _input.AsSpan(shift, _filled - shift).CopyTo(_input);
        _filled -= shift;
        _position -= shift;
        _blockStart -= shift;
        _base += shift;
        if (_base > RebaseThreshold)
        {
            Rebase(_base);
        }
    }

    /// <summary>
    /// Brings the positions of the tables down before they overflow, so that <paramref name="at"/> becomes
    /// at most twice the window: those within the window keep their place, the others become too far back.
    /// </summary>
    /// <remarks>
    /// The shift is a multiple of the window. The chains hold distances, which do not change, at the slot
    /// of their position modulo the window, which must not change either: shifted by anything else, a
    /// position would be looked for in another's slot, and the stream would differ from a new engine's.
    /// </remarks>
    private void Rebase(int at)
    {
        int delta = (at - FirstBase) & ~_windowMask;
        Lower(_head, delta);
        Lower(_rowPositions, delta);
        if (_three is not null)
        {
            Lower(_three, delta);
        }

        _base -= delta;
    }

    private static void Lower(Span<int> positions, int delta)
    {
        for (int i = 0; i < positions.Length; i++)
        {
            positions[i] = Math.Max(positions[i] - delta, 0);
        }
    }

    private void Checksum(ReadOnlySpan<byte> piece)
    {
        if (Format == ZlibFormat.Zlib)
        {
            _check = Adler32.Update(_check, piece);
        }
        else if (Format == ZlibFormat.Gzip)
        {
            _check = Crc32.Update(_check, piece);
        }

        _size += (uint)piece.Length;
    }
}
