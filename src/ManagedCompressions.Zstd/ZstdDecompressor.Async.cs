using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ManagedCompressions.Internal;
using ManagedCompressions.Zstd.Internal;

namespace ManagedCompressions.Zstd;

/// <summary>Decompression of a whole source, its frames on several threads.</summary>
/// <remarks>
/// Not an unsafe context, unlike the other parts: C# 14 allows no await in one. The methods that take
/// pointers say so themselves.
/// </remarks>
public sealed partial class ZstdDecompressor
{
    /// <summary>
    /// The smallest content whose checksum <see cref="DecompressAsync"/> verifies on a second thread
    /// while its frame decodes on the first; a smaller one is hashed after the frame, as
    /// <see cref="Decompress(ReadOnlySpan{byte}, Span{byte}, out int, out int)"/> does.
    /// </summary>
    /// <remarks>
    /// Measured on a Ryzen 9 7950X, frames of silesia at level 3 with their checksum, the helper against
    /// the hash after the frame: 0.93x at 512 KiB and 0.97x at 1 MiB (handing the work over costs more
    /// than the hash), 1.03x at 2 MiB, 1.04x at 4 MiB, 1.06x at 8 MiB, 1.08x to 1.16x at 424 MB.
    /// </remarks>
    internal const int ParallelChecksumMin = 4 << 20;

    /// <summary>
    /// The decompressors the frames of <see cref="DecompressAsync"/> run on, kept from one call to the next.
    /// Unlike the compressor's workers, whose tables and windows can take megabytes and which it lets go
    /// past <see cref="CodecPool.MaxRetainedBytes"/>, each holds a block's literals at most: none is let go.
    /// </summary>
    private Stack<ZstdDecompressor>? _idleWorkers;

    /// <summary>The helper that verifies a frame's checksum on a second thread, kept from one frame to the next.</summary>
    private ParallelChecksum? _parallelChecksum;

    /// <summary>The helper of the frame being decoded, if its checksum is verified on a second thread.</summary>
    private ParallelChecksum? _checksumHelper;

    /// <summary>A decompressor for the frames of <paramref name="owner"/>'s calls, with its dictionary.</summary>
    private ZstdDecompressor(ZstdDecompressor owner)
        : this()
    {
        _dictionary = owner._dictionary;
    }

    /// <summary>
    /// Decompresses every frame of <paramref name="source"/>, their contents one after the other into
    /// <paramref name="destination"/>, on up to <paramref name="maxDegreeOfParallelism"/> threads.
    /// </summary>
    /// <param name="source">
    /// Zstandard frames, and skippable frames, one after the other and nothing else: what a file
    /// compressed in several frames holds (pzstd's, a seekable archive's, concatenated files).
    /// </param>
    /// <param name="destination">Where the contents go, one after the other.</param>
    /// <param name="maxDegreeOfParallelism">
    /// The most threads the call uses at once; 0 or less for <see cref="Environment.ProcessorCount"/>, 1
    /// for the calling thread alone.
    /// </param>
    /// <param name="cancellationToken">Stops the frames not started yet.</param>
    /// <returns>The size of the contents.</returns>
    /// <remarks>
    /// <para>
    /// The frames are found first, from their headers and their blocks' headers, without decoding them.
    /// When every frame declares its content size, as libzstd's and this library's one-shot frames do,
    /// each one's place in the destination is known and the frames are decoded at once, each by a
    /// decompressor of its own, into its place: a source of several frames decodes as many times faster
    /// as there are threads and frames to share, up to what the memory can carry.
    /// </para>
    /// <para>
    /// A single frame of 512 KiB of content or more, as <see cref="ZstdCompressor.Compress"/> or
    /// <see cref="ZstdCompressor.CompressAsync"/> in its default format write, is decoded on up to four
    /// threads: up to three read its blocks ahead, literals and sequences, which takes most of the time,
    /// while the calling thread executes the sequences in order. Its checksum (XXH64), if it has one, is
    /// verified on one more. It decodes some 2 times as fast on two threads as on one and 2.5 to 3 times on
    /// three, and more add little: <see cref="ZstdCompressor.CompressAsync"/> can write independent
    /// frames for them.
    /// </para>
    /// <para>
    /// Frames decoded one after the other, a single frame among them, are decoded on the calling thread,
    /// before the call returns its task, completed: a caller that must not block runs the call on the
    /// thread pool. The threads that help it are the pool's, and it never waits for one to start. The
    /// decompressor keeps what its frames ran on for its next calls: a decompressor for each thread, some
    /// hundred kilobytes each, and the blocks read ahead, 15 MiB at most.
    /// </para>
    /// <para>
    /// The result is that of decoding the frames one after the other: the same content, and on invalid
    /// data the error of the first frame in the source that has one, which <see cref="LastError"/> then
    /// records. The destination's content past the end of the last frame decoded without an error is
    /// then unspecified. The source and the destination must not change until the task completes, and
    /// the decompressor must not be used meanwhile.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidDataException">The source is not valid Zstandard, or it ends inside a frame.</exception>
    /// <exception cref="ArgumentException">The contents do not fit in <paramref name="destination"/>.</exception>
    /// <exception cref="OperationCanceledException">The call was cancelled before its last frame started.</exception>
    public async ValueTask<int> DecompressAsync(
        ReadOnlyMemory<byte> source, Memory<byte> destination, int maxDegreeOfParallelism = -1, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int degree = maxDegreeOfParallelism > 0 ? maxDegreeOfParallelism : Environment.ProcessorCount;
        List<FrameSpan> frames = FrameScan.Scan(source.Span, out bool complete);
        int zstdFrames = 0;
        int sized = 0;
        long total = 0;
        foreach (FrameSpan frame in frames)
        {
            if (!frame.Skippable)
            {
                zstdFrames++;
                sized += frame.ContentSize >= 0 ? 1 : 0;
                total += Math.Max(frame.ContentSize, 0);
            }
        }

        // In parallel when the scan found every frame, every zstd frame declares its size, and there are
        // two of them at least; otherwise one after the other, which finds and reports any error in order.
        // A source whose contents do not fit goes one frame after the other too, which reports the first
        // error in the source's order, whatever it is.
        if (degree < 2 || !complete || zstdFrames < 2 || sized != zstdFrames || total > destination.Length)
        {
            return DecompressInOrder(source, destination, degree, cancellationToken);
        }

        // The decompressors share the dictionary: its double-symbol Huffman table built once here, they
        // only read it.
        _dictionary?.Entropy?.Huffman.BuildDoubleForSharing();
        _idleWorkers ??= new Stack<ZstdDecompressor>();
        int workers = Math.Min(degree, zstdFrames);
        var places = new long[frames.Count];
        long place = 0;
        for (int i = 0; i < frames.Count; i++)
        {
            places[i] = place;
            place += frames[i].Skippable ? 0 : frames[i].ContentSize;
        }

        // What the workers rely on to decode a frame into its place without a check: the places end with
        // the destination's room or before it.
        Debug.Assert(place == total && total <= destination.Length, "the frames' places within the destination");

        var shared = new SharedFrames(frames, places);
        using MemoryHandle sourcePin = source.Pin();
        using MemoryHandle destinationPin = destination.Pin();
        nint sourceAddress = AddressOf(sourcePin);
        nint destinationAddress = AddressOf(destinationPin);
        var tasks = new Task[workers];
        int started = 0;
        try
        {
            for (; started < workers; started++)
            {
                WorkerFault?.Invoke(started);
                ZstdDecompressor worker = TakeWorker();
                tasks[started] = Task.Run(() =>
                {
                    try
                    {
                        worker.DecompressShared(shared, sourceAddress, source.Length, destinationAddress, cancellationToken);
                    }
                    finally
                    {
                        ReturnWorker(worker);
                    }
                }, CancellationToken.None);
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        finally
        {
            // When a worker could not start, or failed: those left running would read the source after its
            // pin, and write the destination after its own, when it may hold something else. Each ends the
            // frame it is at.
            shared.Stop();
            for (int w = 0; w < started; w++)
            {
                while (!tasks[w].IsCompleted)
                {
                    try
                    {
                        await tasks[w].ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // Its failure is not the one reported; nor is that of the wait itself, begun again.
                    }
                }
            }
        }

        // A frame that failed is decoded again on this thread, and the frames after it: the error, or the
        // contents, are then exactly those of the frames decoded one after the other (a frame decoded into
        // a place of the size it declares fails otherwise than with the whole rest of the destination).
        if (shared.FirstFailed is int failed)
        {
            int done = (int)places[failed];
            return done + DecompressInOrder(source.Slice(frames[failed].Offset), destination.Slice(done), degree: 1, cancellationToken);
        }

        if (shared.Decoded < zstdFrames)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        LastError = ZstdError.None;
        return (int)total;
    }

    /// <summary>
    /// The frames one after the other on the calling thread, each with <see cref="Decompress(ReadOnlySpan{byte}, Span{byte}, out int, out int)"/>'s
    /// result, helped on a large frame by up to <paramref name="degree"/> - 1 other threads.
    /// </summary>
    private unsafe int DecompressInOrder(ReadOnlyMemory<byte> source, Memory<byte> destination, int degree, CancellationToken cancellationToken)
    {
        using MemoryHandle sourcePin = source.Pin();
        using MemoryHandle pin = destination.Pin();
        int ip = 0;
        int op = 0;
        while (ip < source.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> frame = source.Span.Slice(ip);
            OperationStatus status;
            int consumed;
            int written;
            try
            {
                if (degree >= 2 && TryGetFrameSize(frame, destination.Length - op, out FrameHeader header, out ulong size)
                    && (size >= ReadAheadMin || ForcedReaders >= 0))
                {
                    // Two threads read blocks before another verifies the checksum: each saves more. But it
                    // is the checksum that takes the time of a content whose blocks are not worth it.
                    int others = degree - 1;
                    bool hashes = header.HasChecksum && size >= ParallelChecksumMin;
                    bool readsAndHashes = hashes && others > 2;
                    int readers = ForcedReaders >= 0 ? ForcedReaders : readsAndHashes ? others - 1 : others;
                    _heldTables = BlockTables.None;
                    _activeReadAhead = _readAhead ??= new ReadAhead(this);
                    bool reads = _activeReadAhead.Start(
                        (byte*)sourcePin.Pointer + ip, frame.Length, header, _dictionary?.Entropy, readers, always: ForcedReaders >= 0);
                    if (hashes && (readsAndHashes || !reads))
                    {
                        _checksumHelper = _parallelChecksum ??= new ParallelChecksum();
                        _checksumHelper.Start((byte*)pin.Pointer + op);
                        if (!readsAndHashes)
                        {
                            _activeReadAhead.SpareOne();
                        }
                    }
                }

                status = Decompress(frame, destination.Span.Slice(op), out consumed, out written);
            }
            finally
            {
                EndHelp();
            }

            if (status != OperationStatus.Done)
            {
                ThrowFor(LastError, nameof(destination));
            }

            ip += consumed;
            op += written;
        }

        LastError = ZstdError.None;
        return op;
    }

    /// <summary>
    /// The threads that helped with a frame stopped, and those at work waited for: they read the source and
    /// the destination, pinned for the call only, and what the next frame starts them with again. An
    /// interruption (<see cref="Thread.Interrupt"/>) does not cut the wait short: the thread is interrupted
    /// again after it, for its next wait to throw. The helpers are let go of first, so that whatever
    /// happens, the next frame is not taken for this one.
    /// </summary>
    private void EndHelp()
    {
        ParallelChecksum? checksum = _checksumHelper;
        ReadAhead? readers = _activeReadAhead;
        _checksumHelper = null;
        _activeReadAhead = null;
        bool interrupted = false;
        while (true)
        {
            try
            {
                checksum?.Abandon();
                readers?.End();
                break;
            }
            catch (ThreadInterruptedException)
            {
                interrupted = true;
            }
        }

        if (interrupted)
        {
            Thread.CurrentThread.Interrupt();
        }
    }

    /// <summary>
    /// The size of the content of the zstd frame <paramref name="source"/> starts with, as its header
    /// declares it, or else at most the room left for it; false for anything but a valid header.
    /// </summary>
    private static bool TryGetFrameSize(ReadOnlySpan<byte> source, int room, out FrameHeader header, out ulong size)
    {
        size = 0;
        header = default;
        if (source.Length < 4 || BinaryPrimitives.ReadUInt32LittleEndian(source) != FrameFormat.Magic
            || FrameHeader.Parse(source, out header) != ZstdError.None)
        {
            return false;
        }

        size = header.HasContentSize ? header.ContentSize : (ulong)room;
        return true;
    }

    /// <summary>The address of pinned memory, for the workers (an async method takes no pointer).</summary>
    private static unsafe nint AddressOf(in MemoryHandle pin) => (nint)pin.Pointer;

    /// <summary>A worker's part of a parallel call: the frames it takes, one at a time, until none is left.</summary>
    private unsafe void DecompressShared(SharedFrames shared, nint source, int sourceLength, nint destination, CancellationToken cancellationToken)
    {
        while (shared.TryTake(out int index))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            FrameSpan frame = shared.Frames[index];
            if (frame.Skippable)
            {
                continue;
            }

            // SAFETY: the scan found every frame within the source, and the caller placed the contents
            // within the destination, as the sizes the frames declare add up.
            Bounds.Within((byte*)source + frame.Offset, frame.Length, (byte*)source, (byte*)source + sourceLength);
            var input = new ReadOnlySpan<byte>((byte*)source + frame.Offset, frame.Length);
            var output = new Span<byte>((byte*)destination + shared.Places[index], (int)frame.ContentSize);
            if (Decompress(input, output, out int consumed, out int written) != OperationStatus.Done
                || consumed != frame.Length || written != frame.ContentSize)
            {
                shared.Fail(index);
            }
            else
            {
                shared.Done();
            }
        }
    }

    /// <summary>For the tests: what starting each worker of frames decoded in parallel runs first, given its number.</summary>
    internal Action<int>? WorkerFault { get; set; }

    private ZstdDecompressor TakeWorker()
    {
        lock (_idleWorkers!)
        {
            return _idleWorkers.Count > 0 ? _idleWorkers.Pop() : new ZstdDecompressor(this);
        }
    }

    private void ReturnWorker(ZstdDecompressor worker)
    {
        lock (_idleWorkers!)
        {
            _idleWorkers.Push(worker);
        }
    }

    /// <summary>The exception a refusal becomes in <see cref="DecompressAsync"/>.</summary>
    private static void ThrowFor(ZstdError error, string destinationName)
    {
        throw error switch
        {
            ZstdError.DestinationTooSmall => new ArgumentException("The contents do not fit in the destination.", destinationName),
            ZstdError.Truncated => new InvalidDataException("The Zstandard source ends inside a frame."),
            _ => new InvalidDataException($"The data is not valid Zstandard: {error}."),
        };
    }

    /// <summary>The frames of a parallel call, handed out one at a time, and the first error in their order.</summary>
    private sealed class SharedFrames(List<FrameSpan> frames, long[] places)
    {
        private readonly Lock _lock = new();
        private int _next = -1;
        private int _firstFailed = int.MaxValue;
        private int _decoded;

        public List<FrameSpan> Frames { get; } = frames;

        public long[] Places { get; } = places;

        /// <summary>The first frame in the source that failed; null when none did.</summary>
        public int? FirstFailed => _firstFailed == int.MaxValue ? null : _firstFailed;

        /// <summary>The frames decoded without an error.</summary>
        public int Decoded => Volatile.Read(ref _decoded);

        public void Done() => Interlocked.Increment(ref _decoded);

        /// <summary>The next frame to decode; none once they are all taken, past a frame that failed, or after <see cref="Stop"/>.</summary>
        public bool TryTake(out int index)
        {
            index = Interlocked.Increment(ref _next);
            return index < Frames.Count && index < Volatile.Read(ref _firstFailed);
        }

        /// <summary>Leaves no more frame to take: a worker ends after the one it is at.</summary>
        public void Stop() => Volatile.Write(ref _next, Frames.Count);

        public void Fail(int index)
        {
            lock (_lock)
            {
                if (index < _firstFailed)
                {
                    Volatile.Write(ref _firstFailed, index);
                }
            }
        }
    }
}
