using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ManagedCompressions.Xz.Internal;

namespace ManagedCompressions.Xz;

/// <summary>Decompression of a whole file, its blocks on several threads.</summary>
public sealed partial class XzDecompressor
{
    /// <summary>
    /// The decompressors the blocks of <see cref="DecompressAsync"/> run on, kept from one call to the
    /// next: each holds LZMA's probabilities, some 30 KiB.
    /// </summary>
    private Stack<XzDecompressor>? _idleWorkers;

    /// <summary>
    /// Whether <see cref="DecompressAsync"/> decodes the blocks it leaves to workers on the calling
    /// thread, one after the other: for the fuzzing, whose coverage threads would blur.
    /// </summary>
    internal bool InlineJobs { get; set; }

    /// <summary>For the tests: what <see cref="DecompressAsync"/> runs on the calling thread before it starts each worker.</summary>
    internal Action? WorkerFault { get; set; }

    /// <summary>
    /// Decompresses the <c>.xz</c> file <paramref name="source"/> into the start of
    /// <paramref name="destination"/>, its blocks on up to <paramref name="maxDegreeOfParallelism"/> threads.
    /// </summary>
    /// <param name="source">The file: one or more streams, and the padding after each.</param>
    /// <param name="destination">Where the content is written, the streams' one after the other.</param>
    /// <param name="maxDegreeOfParallelism">
    /// The most threads the call uses at once; 0 or less for <see cref="Environment.ProcessorCount"/>, 1
    /// for the calling thread alone.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the blocks not started yet, on the calling thread too; those being decoded run to their end,
    /// which the call waits for, since they write into the destination.
    /// </param>
    /// <returns>The size of the content.</returns>
    /// <remarks>
    /// <para>
    /// The file is gone through first on the calling thread: its headers, indexes and footers read and
    /// checked as <see cref="Decompress"/> does. A block whose header declares both its sizes, as those
    /// of <c>xz -T</c> (the default since xz 5.6), of <see cref="XzCompressor.CompressAsync"/> and of
    /// <see cref="XzCompressor.Compress"/> do, has its place in the destination known: it is left to the
    /// workers, which then decode those blocks at once, each into its place. A block without sizes, as
    /// those of <c>xz -T1</c> and of <see cref="XzEncoder"/> by default, is decoded where it is met. A
    /// file of one block decodes on one thread.
    /// </para>
    /// <para>
    /// The result is that of <see cref="Decompress"/>: the same content, and on invalid data the same
    /// error, which <see cref="LastError"/> then records (a file that fails is decoded again on the
    /// calling thread, to find the first error in its order). The destination's content is then
    /// unspecified. The source and the destination must not change until the task completes, and the
    /// decompressor must not be used meanwhile.
    /// </para>
    /// <para>
    /// The pass through the file, and the blocks without sizes, run on the calling thread before the
    /// call returns: a file whose blocks all lack sizes is decoded whole by then, and the task comes
    /// back completed. To keep the calling thread free of it, start the call on the thread pool. Every
    /// error, a refusal, a destination too small or a token cancelled before the call, comes in the
    /// task, as an <see langword="async"/> method's; none is thrown by the call itself.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidDataException">The source is not a valid <c>.xz</c> file, or it ends inside a stream.</exception>
    /// <exception cref="ArgumentException">The content does not fit in <paramref name="destination"/>.</exception>
    /// <exception cref="OperationCanceledException">The call was cancelled before its last block started.</exception>
    public ValueTask<int> DecompressAsync(
        ReadOnlyMemory<byte> source, Memory<byte> destination, int maxDegreeOfParallelism = -1, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<int>(cancellationToken);
        }

        try
        {
            return Start(source, destination, maxDegreeOfParallelism, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<int>(cancellationToken);
        }
        catch (Exception e)
        {
            // In the task, as an async method has it: a refusal on the calling thread too.
            return ValueTask.FromException<int>(e);
        }
    }

    /// <summary>
    /// The part of <see cref="DecompressAsync"/> on the calling thread: the pass through the file, the
    /// blocks without sizes, and the workers started.
    /// </summary>
    private ValueTask<int> Start(ReadOnlyMemory<byte> source, Memory<byte> destination, int maxDegreeOfParallelism, CancellationToken cancellationToken)
    {
        int degree = maxDegreeOfParallelism > 0 ? maxDegreeOfParallelism : Environment.ProcessorCount;
        if (degree < 2)
        {
            return new ValueTask<int>(DecompressInOrder(source.Span, destination.Span, cancellationToken));
        }

        var jobs = new List<BlockJob>();
        XzError error = DecodeFile(source.Span, destination.Span, out int written, jobs, cancellationToken);
        if (error != XzError.None)
        {
            // With no block left to the workers, the file went as Decompress goes: its error is that one.
            return new ValueTask<int>(jobs.Count == 0 ? Refuse(error) : DecompressInOrder(source.Span, destination.Span, cancellationToken));
        }

        if (jobs.Count == 1 || InlineJobs)
        {
            foreach (BlockJob job in jobs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (DecodeJob(job, source.Span, destination.Span) != XzError.None)
                {
                    return new ValueTask<int>(DecompressInOrder(source.Span, destination.Span, cancellationToken));
                }
            }

            return new ValueTask<int>(Accept(written));
        }

        return jobs.Count == 0
            ? new ValueTask<int>(Accept(written))
            : new ValueTask<int>(DecodeJobsAsync(jobs, source, destination, written, Math.Min(degree, jobs.Count), cancellationToken));
    }

    /// <summary>The blocks left to the workers, decoded on the thread pool; the file again on this thread if one fails.</summary>
    private async Task<int> DecodeJobsAsync(List<BlockJob> jobs, ReadOnlyMemory<byte> source, Memory<byte> destination, int written, int workers, CancellationToken cancellationToken)
    {
        _idleWorkers ??= new Stack<XzDecompressor>();
        var shared = new SharedBlocks(jobs);
        var tasks = new Task[workers];
        int started = 0;
        try
        {
            while (started < workers)
            {
                WorkerFault?.Invoke();
                XzDecompressor worker = TakeWorker();
                tasks[started] = Task.Run(
                    () =>
                    {
                        try
                        {
                            worker.DecodeShared(shared, source, destination, cancellationToken);
                        }
                        finally
                        {
                            ReturnWorker(worker);
                        }
                    },
                    CancellationToken.None);
                started++;
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch
        {
            // Short of memory for the next worker, most likely. Those at work would write into the
            // destination after the call: they take no other block, and are waited for.
            shared.Stop();
            for (int w = 0; w < started; w++)
            {
                await tasks[w].ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }

            throw;
        }

        if (shared.FirstFailed is not null)
        {
            return DecompressInOrder(source.Span, destination.Span, cancellationToken);
        }

        if (shared.Decoded < jobs.Count)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        return Accept(written);
    }

    /// <summary>A worker's part of a parallel call: the blocks it takes, one at a time, until none is left.</summary>
    private void DecodeShared(SharedBlocks shared, ReadOnlyMemory<byte> source, Memory<byte> destination, CancellationToken cancellationToken)
    {
        while (shared.TryTake(out int index))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (DecodeJob(shared.Jobs[index], source.Span, destination.Span) == XzError.None)
            {
                shared.Done();
            }
            else
            {
                shared.Fail(index);
            }
        }
    }

    /// <summary>
    /// A block left to a worker, decoded as <see cref="Decompress"/> decodes it, into its place: the
    /// source and the destination hold it whole, as its header declares it.
    /// </summary>
    private XzError DecodeJob(in BlockJob job, ReadOnlySpan<byte> source, Span<byte> destination)
    {
        // The pass through the file has checked the index; the block's record here would only grow a
        // worker's own index from call to call, and hash it with SHA-256 past sixteen records, as
        // DecodeLoneBlock's does not.
        _index.Reset();
        int pos = job.Position;
        int outPos = job.OutPosition;
        return DecodeBlock(source, ref pos, destination, ref outPos, job.Check);
    }

    /// <summary>
    /// A block whose header declares both sizes, and which the source and the destination hold whole:
    /// left to a worker, listed in <paramref name="jobs"/>, and gone past. False for any other block,
    /// which the caller decodes, its header read again.
    /// </summary>
    private bool TryPlanBlock(ReadOnlySpan<byte> source, ref int pos, int destinationLength, ref int outPos, int check, List<BlockJob> jobs)
    {
        int headerSize = (source[pos] + 1) * 4;
        if (source.Length - pos < headerSize
            || XzHeaders.ReadBlockHeader(source.Slice(pos, headerSize), check, out BlockHeader block) != XzError.None
            || block.CompressedSize == ulong.MaxValue || block.UncompressedSize == ulong.MaxValue
            || block.CompressedSize > (ulong)(source.Length - pos - headerSize)
            || block.UncompressedSize > (ulong)(destinationLength - outPos))
        {
            return false;
        }

        int checkSize = XzFormat.CheckSizes[check];
        long end = pos + headerSize + (((long)block.CompressedSize + 3) & ~3L) + checkSize;
        if (end > source.Length)
        {
            return false;
        }

        jobs.Add(new BlockJob(pos, outPos, check));
        _index.AppendBlock((ulong)headerSize + block.CompressedSize + (ulong)checkSize, block.UncompressedSize);
        pos = (int)end;
        outPos += (int)block.UncompressedSize;
        return true;
    }

    /// <summary>The file on one thread, as <see cref="Decompress"/> decodes it, unless it is cancelled between two blocks.</summary>
    private int DecompressInOrder(ReadOnlySpan<byte> source, Span<byte> destination, CancellationToken cancellationToken)
    {
        XzError error = DecodeFile(source, destination, out int written, null, cancellationToken);
        return error == XzError.None ? Accept(written) : Refuse(error);
    }

    private int Accept(int written)
    {
        LastError = XzError.None;
        return written;
    }

    /// <summary>Records <paramref name="error"/> and throws the exception it becomes in <see cref="DecompressAsync"/>.</summary>
    private int Refuse(XzError error)
    {
        LastError = error;
        throw error switch
        {
            XzError.DestinationTooSmall => new ArgumentException("The content does not fit in the destination.", "destination"),
            XzError.Truncated => new InvalidDataException("The .xz source ends inside a stream."),
            _ => new InvalidDataException($"The data is not a valid .xz file: {error}."),
        };
    }

    /// <summary>For the tests: whether an idle worker holds a native hash state.</summary>
    internal bool WorkersHoldNativeState
    {
        get
        {
            if (_idleWorkers is null)
            {
                return false;
            }

            lock (_idleWorkers)
            {
                foreach (XzDecompressor worker in _idleWorkers)
                {
                    if (worker.HoldsNativeState)
                    {
                        return true;
                    }
                }

                return false;
            }
        }
    }

    private XzDecompressor TakeWorker()
    {
        lock (_idleWorkers!)
        {
            return _idleWorkers.Count > 0 ? _idleWorkers.Pop() : new XzDecompressor(_ignoreChecks, _rejectUnsupportedChecks);
        }
    }

    private void ReturnWorker(XzDecompressor worker)
    {
        lock (_idleWorkers!)
        {
            _idleWorkers.Push(worker);
        }
    }

    /// <summary>A block left to a worker: its header's place in the source, its content's in the destination, the stream's check.</summary>
    private readonly record struct BlockJob(int Position, int OutPosition, int Check);

    /// <summary>The blocks of a parallel call, handed out one at a time, and the first that failed in their order.</summary>
    private sealed class SharedBlocks(List<BlockJob> jobs)
    {
        private readonly Lock _lock = new();
        private int _next = -1;
        private int _firstFailed = int.MaxValue;
        private int _decoded;

        public List<BlockJob> Jobs { get; } = jobs;

        /// <summary>The first block in the file that failed; null when none did.</summary>
        public int? FirstFailed => _firstFailed == int.MaxValue ? null : _firstFailed;

        /// <summary>The blocks decoded without an error.</summary>
        public int Decoded => Volatile.Read(ref _decoded);

        public void Done() => Interlocked.Increment(ref _decoded);

        /// <summary>The next block to decode; none once they are all taken, or past a block that failed.</summary>
        public bool TryTake(out int index)
        {
            index = Interlocked.Increment(ref _next);
            return index < Jobs.Count && index < Volatile.Read(ref _firstFailed);
        }

        /// <summary>Hands out no block any more.</summary>
        public void Stop() => Fail(-1);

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
