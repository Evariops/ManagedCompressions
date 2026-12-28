using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ManagedCompressions.Xz.Internal;

namespace ManagedCompressions.Xz;

/// <summary>
/// liblzma's multithreaded encoder (<c>lzma_stream_encoder_mt</c>): the content cut into blocks of
/// <see cref="BlockSize"/>, each compressed alone, its header written after with both sizes. The
/// files depend neither on the number of threads nor on the order the blocks finish in.
/// </summary>
public sealed partial class XzCompressor
{
    /// <summary>The most a compressor kept for the blocks of <see cref="CompressAsync"/> may hold from one call to the next.</summary>
    private const long MaxIdleWorkerBytes = 16L << 20;

    /// <summary>The compressors that run the blocks of <see cref="CompressAsync"/>, those small enough kept from one call to the next.</summary>
    private Stack<XzCompressor>? _idleWorkers;

    /// <summary>
    /// The largest file <see cref="CompressAsync"/>, or an <see cref="XzEncoder"/> with a
    /// <see cref="XzCompressionOptions.BlockSize"/>, writes for an input of <paramref name="length"/>
    /// bytes in blocks of <paramref name="blockSize"/> (<see cref="BlockSize"/>).
    /// </summary>
    /// <remarks>
    /// A block takes at most liblzma's bound for a block of <paramref name="blockSize"/>
    /// (<c>lzma_block_buffer_bound64</c>), past which it is stored; the last, shorter, a little more
    /// than the bound of its own content, LZMA2 at its worst.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="length"/> is negative, or <paramref name="blockSize"/> is not positive, or the
    /// content too large for a bound, as for <see cref="GetMaxCompressedLength(long)"/>: a block's LZMA2
    /// bound past <c>COMPRESSED_SIZE_MAX</c>, or the file's past <see cref="long.MaxValue"/>.
    /// </exception>
    public static long GetMaxCompressedLength(long length, long blockSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(blockSize);
        long blocks = length == 0 ? 0 : ((length - 1) / blockSize) + 1;
        Int128 total = (2 * XzFormat.StreamHeaderSize) + XzWriter.IndexBound((Int128)blocks);
        if (blocks > 0)
        {
            long last = length - ((blocks - 1) * blockSize);
            total += ((blocks - 1) * XzWriter.BlockBound((Int128)blockSize)) + BlockCapacity((Int128)last, blockSize);
        }

        return Bounded(total, Math.Min(length, blockSize), length);
    }

    /// <summary>
    /// <paramref name="bound"/>, a file's, or the refusal of <paramref name="length"/> when it exceeds
    /// <see cref="long.MaxValue"/> or its largest block, of <paramref name="largestBlock"/> bytes, takes
    /// more than a block may: liblzma's 0 (<c>lzma2_bound</c>, <c>lzma_stream_buffer_bound</c>).
    /// </summary>
    private static long Bounded(Int128 bound, long largestBlock, long length) =>
        bound <= long.MaxValue && XzWriter.Lzma2Bound((Int128)largestBlock) <= XzFormat.CompressedSizeMax
            ? (long)bound
            : throw new ArgumentOutOfRangeException(nameof(length), length, "The content is too large for a bound.");

    /// <summary>
    /// The most a block of <paramref name="length"/> bytes takes in a file of blocks of
    /// <paramref name="blockSize"/>: the bound of a whole block, past which the content is stored;
    /// for a shorter one, LZMA2's most for its content, which goes over the content's own bound by
    /// 6 bytes a chunk of LZMA data (61 KiB at least, but the last) and 3 a stored chunk, which LZMA
    /// expands 10 times at most.
    /// </summary>
    internal static long BlockCapacity(long length, long blockSize) =>
        Math.Min(XzWriter.BlockBound(blockSize), XzWriter.BlockBound(length) + (length >> 10) + 64);

    /// <inheritdoc cref="BlockCapacity(long, long)"/>
    /// <remarks>For a bound that may not fit in a <see langword="long"/>.</remarks>
    private static Int128 BlockCapacity(Int128 length, long blockSize) =>
        Int128.Min(XzWriter.BlockBound((Int128)blockSize), XzWriter.BlockBound(length) + (length >> 10) + 64);

    /// <summary>
    /// Compresses <paramref name="source"/> into a whole <c>.xz</c> file at the start of
    /// <paramref name="destination"/>, the bytes liblzma's <c>lzma_stream_encoder_mt</c> writes: blocks
    /// of <see cref="BlockSize"/> bytes, compressed on the thread pool, up to
    /// <paramref name="maxDegreeOfParallelism"/> at a time, by compressors this one keeps for them.
    /// </summary>
    /// <param name="source">The content.</param>
    /// <param name="destination">
    /// Where the file goes: <see cref="GetMaxCompressedLength(long, long)"/> of the source's length and
    /// <see cref="BlockSize"/> bytes always hold it; those of <see cref="GetMaxCompressedLength(long)"/>,
    /// the bound of <see cref="Compress"/>, may not.
    /// </param>
    /// <param name="maxDegreeOfParallelism">
    /// The most blocks compressed at once; 0 or less for <see cref="Environment.ProcessorCount"/>, 1 for
    /// the calling thread alone. Over 16,384, it counts as 16,384.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the blocks not started yet; the file is then abandoned. A block already compressing runs to
    /// its end, which the call waits for, since it writes into the destination.
    /// </param>
    /// <returns>The size of the file.</returns>
    /// <remarks>
    /// <para>
    /// Each block's header holds both its sizes, which lets decoders share the blocks out among threads:
    /// <see cref="XzDecompressor.DecompressAsync"/>, and <c>xz</c> since 5.4. The blocks are those of
    /// <c>xz -T</c>, whatever the number of threads; a file of one block is not the one
    /// <see cref="Compress"/> writes, whose block header is sized for its content alone.
    /// </para>
    /// <para>
    /// Each thread holds a compressor, the memory liblzma's takes: some 94 MiB at preset 6. Blocks
    /// compressed one after the other, a single block among them, are compressed on the calling thread,
    /// by this compressor, before the call returns its task, completed. The source and the destination
    /// must not change until the task completes, and the compressor must not be used meanwhile.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// The file does not fit in <paramref name="destination"/>: the call stops at the first block that
    /// does not, and throws once the blocks running have ended.
    /// </exception>
    /// <exception cref="OperationCanceledException">The call was cancelled before its last block started.</exception>
    public async ValueTask<int> CompressAsync(
        ReadOnlyMemory<byte> source, Memory<byte> destination, int maxDegreeOfParallelism = -1, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        long blockSize = _blockSize;
        int blocks = source.Length == 0 ? 0 : (int)(((long)source.Length - 1) / blockSize) + 1;
        if (destination.Length < XzFormat.StreamHeaderSize)
        {
            throw DoesNotFit();
        }

        XzWriter.WriteStreamHeader(destination.Span, _check);
        int written = XzFormat.StreamHeaderSize;
        var records = new BlockRecord[blocks];
        int degree = Math.Min(WorkerSlots.DegreeOf(maxDegreeOfParallelism), blocks);
        if (degree <= 1)
        {
            // One after the other, on this thread, by this compressor.
            for (int block = 0; block < blocks; block++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                BlockOutput result = RunBlock(this, Content(source, block, blockSize), destination, written, blockSize);
                if (!Place(result, destination.Span, ref written))
                {
                    throw DoesNotFit();
                }

                records[block] = result.Record;
            }
        }
        else
        {
            written = await CompressBlocksAsync(source, destination, records, degree, cancellationToken).ConfigureAwait(false);
        }

        if (destination.Length - written < XzWriter.TrailerSize(records))
        {
            throw DoesNotFit();
        }

        return written + XzWriter.WriteTrailer(destination.Span[written..], records, _check);
    }

    /// <summary>The blocks on the thread pool, their records into <paramref name="records"/>: the end of the last in the destination.</summary>
    private async Task<int> CompressBlocksAsync(
        ReadOnlyMemory<byte> source, Memory<byte> destination, BlockRecord[] records, int degree, CancellationToken cancellationToken)
    {
        long blockSize = _blockSize;
        int blocks = records.Length;
        _idleWorkers ??= new Stack<XzCompressor>();
        using var slots = new SemaphoreSlim(degree);
        var jobs = new Task<BlockOutput>[blocks];
        int started = 0;
        int written = XzFormat.StreamHeaderSize;
        bool fits = true;
        try
        {
            // Each block writes into the destination itself, at the sum of the capacities of the blocks
            // before it (its slot), and is moved down to the end of the file so far once those are.
            long slot = written;
            for (int placed = 0; placed < blocks; placed++)
            {
                // The blocks placed oldest first, up to twice the degree of them started, the degree of
                // them running: one held back by a slow core leaves the others running.
                while (started < blocks && started < placed + (2 * degree))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    jobs[started] = RunBlockAsync(slots, Content(source, started, blockSize), destination, slot, cancellationToken);
                    slot += BlockCapacity(Content(source, started, blockSize).Length, blockSize);
                    started++;
                }

                BlockOutput result = await jobs[placed].ConfigureAwait(false);
                jobs[placed] = null!;
                fits = Place(result, destination.Span, ref written);
                records[placed] = result.Record;
                if (!fits)
                {
                    // The file does not fit: no more block starts, and those running are waited for below.
                    break;
                }
            }
        }
        finally
        {
            // A block left running would read the source, or write the destination, after the call.
            for (int job = 0; job < started; job++)
            {
                if (jobs[job] is { } running)
                {
                    try
                    {
                        (await running.ConfigureAwait(false)).Return();
                    }
                    catch (Exception)
                    {
                        // Its failure is not the one reported.
                    }
                }
            }

            TrimIdleWorkers();
        }

        return fits ? written : throw DoesNotFit();
    }

    /// <summary>A block on the thread pool once one of the <paramref name="slots"/> is free, in the order asked; cancelled while it waits, it never runs.</summary>
    private async Task<BlockOutput> RunBlockAsync(
        SemaphoreSlim slots, ReadOnlyMemory<byte> content, Memory<byte> destination, long slot, CancellationToken cancellationToken)
    {
        await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(
                () =>
                {
                    XzCompressor worker = RentWorker();
                    try
                    {
                        return RunBlock(worker, content, destination, slot, _blockSize);
                    }
                    finally
                    {
                        ReturnWorker(worker);
                    }
                },
                CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            slots.Release();
        }
    }

    /// <summary>
    /// A block of <paramref name="content"/>, by <paramref name="worker"/>: into its slot of the
    /// destination, at <paramref name="slot"/>, when its capacity fits there, which no other block's
    /// overlaps; otherwise into a rented buffer, returned once copied out.
    /// </summary>
    private static BlockOutput RunBlock(XzCompressor worker, ReadOnlyMemory<byte> content, Memory<byte> destination, long slot, long blockSize)
    {
        long bound = BlockCapacity(content.Length, blockSize);
        int capacity = (int)Math.Min(bound, Array.MaxLength);
        byte[]? buffer = capacity <= destination.Length - slot ? null : ArrayPool<byte>.Shared.Rent(capacity);
        try
        {
            Span<byte> output = buffer is null ? destination.Span.Slice((int)slot, capacity) : buffer.AsSpan(0, capacity);
            int size = worker.EncodeBlockInBlocks(content.Span, output, blockSize, out ulong unpadded);
            if (size < 0)
            {
                // Only a block of nearly 2 GiB, whose capacity no array holds, may be refused.
                throw capacity < bound ? DoesNotFit() : new InvalidOperationException("A block exceeded its bound.");
            }

            return new BlockOutput(buffer, buffer is null ? (int)slot : 0, size, new BlockRecord(unpadded, (ulong)content.Length));
        }
        catch
        {
            if (buffer is not null)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            throw;
        }
    }

    /// <summary>
    /// Moves a block down to the end of the file so far, <paramref name="written"/>, which ends at or
    /// before its slot: false when it does not fit there.
    /// </summary>
    private static bool Place(in BlockOutput result, Span<byte> destination, ref int written)
    {
        try
        {
            if (result.Size > destination.Length - written)
            {
                return false;
            }

            if (result.Buffer is not null || result.Offset != written)
            {
                ReadOnlySpan<byte> block = result.Buffer is null ? destination.Slice(result.Offset, result.Size) : result.Buffer.AsSpan(0, result.Size);
                block.CopyTo(destination[written..]);
            }

            written += result.Size;
            return true;
        }
        finally
        {
            result.Return();
        }
    }

    /// <summary>The content of block <paramref name="block"/>.</summary>
    private static ReadOnlyMemory<byte> Content(ReadOnlyMemory<byte> source, int block, long blockSize)
    {
        long start = block * blockSize;
        return source.Slice((int)start, (int)Math.Min(blockSize, source.Length - start));
    }

    private static ArgumentException DoesNotFit() => new("The file does not fit in the destination.", "destination");

    /// <summary>
    /// A block as a thread of <c>lzma_stream_encoder_mt</c> writes it (<c>worker_encode</c>): its header
    /// sized for the sizes of a whole block (the compressed one <c>lzma_block_buffer_bound64</c> of
    /// <paramref name="blockSize"/>), padded to that size once the actual sizes are written in; the
    /// data through the filters and LZMA2, held to that bound, past which the content is stored, LZMA2
    /// alone in the header (<c>lzma_block_uncomp_encode</c>); padding, check. The block's bytes, or -1
    /// when they need more than <paramref name="destination"/>.
    /// </summary>
    internal int EncodeBlockInBlocks(ReadOnlySpan<byte> source, Span<byte> destination, long blockSize, out ulong unpadded)
    {
        unpadded = 0;
        long allocated = XzWriter.BlockBound(blockSize);
        int checkSize = XzFormat.CheckSizes[_check];
        int headerSize = XzWriter.BlockHeaderSize((ulong)allocated, (ulong)blockSize, _filters);

        // The data and its padding end where the check still fits in the bound (a multiple of 4).
        long limit = allocated - headerSize - checkSize;
        int room = destination.Length - headerSize - checkSize;
        if (room < 0)
        {
            return -1;
        }

        int dataRoom = (int)Math.Min(limit, room);
        int outPos = 0;
        if (EncodeData(source, destination.Slice(headerSize, dataRoom), ref outPos))
        {
            return EndBlock(
                source, destination, headerSize, outPos, (ulong)outPos, (ulong)source.Length, _filters, Lzma2Encoder.PropertiesByte(_options.DictSize), out unpadded);
        }

        if (dataRoom < limit)
        {
            // More room might have held it.
            return -1;
        }

        long bound = XzWriter.Lzma2Bound(source.Length);
        int storedHeaderSize = XzWriter.BlockHeaderSize((ulong)bound, (ulong)source.Length, []);
        if (storedHeaderSize + bound + checkSize > destination.Length)
        {
            return -1;
        }

        int stored = XzWriter.WriteStored(source, destination.Slice(storedHeaderSize, (int)bound));
        return EndBlock(source, destination, storedHeaderSize, stored, (ulong)stored, (ulong)source.Length, [], 0, out unpadded);
    }

    /// <summary>The compressors kept for blocks compressed on other threads, made before any thread rents one.</summary>
    internal void PrepareWorkers() => _idleWorkers ??= new Stack<XzCompressor>();

    /// <summary>
    /// For the tests: the compressors kept, idle. One is made only when every other is busy: with no
    /// block compressing, and none let go of, the most blocks that compressed at once.
    /// </summary>
    internal int IdleWorkerCount
    {
        get
        {
            Stack<XzCompressor> idle = _idleWorkers!;
            lock (idle)
            {
                return idle.Count;
            }
        }
    }

    /// <summary>What the compressors kept idle hold, roughly; 0 before any block compressed on another thread.</summary>
    internal long IdleWorkerBytes
    {
        get
        {
            Stack<XzCompressor>? idle = _idleWorkers;
            if (idle is null)
            {
                return 0;
            }

            lock (idle)
            {
                long bytes = 0;
                foreach (XzCompressor worker in idle)
                {
                    bytes += worker.RetainedBytes;
                }

                return bytes;
            }
        }
    }

    /// <summary>Lets go of every compressor kept idle.</summary>
    internal void ClearIdleWorkers()
    {
        if (_idleWorkers is { } idle)
        {
            lock (idle)
            {
                idle.Clear();
            }
        }
    }

    internal XzCompressor RentWorker()
    {
        Stack<XzCompressor> idle = _idleWorkers!;
        lock (idle)
        {
            if (idle.TryPop(out XzCompressor? worker))
            {
                return worker;
            }
        }

        return new XzCompressor(this);
    }

    internal void ReturnWorker(XzCompressor worker)
    {
        Stack<XzCompressor> idle = _idleWorkers!;
        lock (idle)
        {
            idle.Push(worker);
        }
    }

    /// <summary>
    /// Once a call's blocks are done, lets go of the compressors that hold more than
    /// <see cref="MaxIdleWorkerBytes"/>: those of preset 2 and up, whose blocks take seconds against
    /// the milliseconds of making them again. The others are kept for the next call.
    /// </summary>
    internal void TrimIdleWorkers()
    {
        Stack<XzCompressor> idle = _idleWorkers!;
        lock (idle)
        {
            XzCompressor[] kept = [.. idle];
            idle.Clear();
            for (int i = kept.Length - 1; i >= 0; i--)
            {
                if (kept[i].RetainedBytes <= MaxIdleWorkerBytes)
                {
                    idle.Push(kept[i]);
                }
            }
        }
    }

    /// <summary>Where a block's bytes are: at <see cref="Offset"/> in the destination, or at the start of a rented <see cref="Buffer"/>.</summary>
    private readonly record struct BlockOutput(byte[]? Buffer, int Offset, int Size, BlockRecord Record)
    {
        /// <summary>The rented buffer, if any, returned once the block is copied out.</summary>
        public void Return()
        {
            if (Buffer is not null)
            {
                ArrayPool<byte>.Shared.Return(Buffer);
            }
        }
    }
}
