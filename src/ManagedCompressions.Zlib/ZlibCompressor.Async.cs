using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ManagedCompressions.Zlib.Internal;

namespace ManagedCompressions.Zlib;

/// <summary>Compression in sections, on several threads, into one ordinary stream.</summary>
public sealed partial class ZlibCompressor
{
    /// <summary>The engines that compress the sections of <see cref="CompressAsync"/>, kept from one call to the next.</summary>
    private Stack<CompressEngine>? _idleWorkers;

    /// <summary>
    /// Compresses <paramref name="source"/> into one stream at the start of <paramref name="destination"/>,
    /// which every decoder reads as it reads those of <see cref="Compress"/>: the source cut into sections
    /// of 256 KiB, compressed on the thread pool, up to <paramref name="maxDegreeOfParallelism"/> at a time.
    /// </summary>
    /// <param name="source">The content.</param>
    /// <param name="destination">Where the stream is written; <see cref="GetMaxCompressedLength"/> bytes always suffice.</param>
    /// <param name="maxDegreeOfParallelism">
    /// The most sections compressed at once; 0 or less for <see cref="Environment.ProcessorCount"/>, 1 for
    /// the calling thread alone.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the sections not started yet; the stream is then abandoned. A section already compressing runs
    /// to its end, which the call waits for, since it writes into the destination.
    /// </param>
    /// <returns>The size of the stream.</returns>
    /// <remarks>
    /// <para>
    /// The stream is the same whatever the degree of parallelism and the machine, but not the one
    /// <see cref="Compress"/> writes: a section's matches reach back into the one before, and each section
    /// but the last ends on a byte, with an empty block. It is about as small: within 0.2 % on large content,
    /// up to 1 % larger on some of a few sections. Up to 256 KiB of content, and at level 0, the call is
    /// <see cref="Compress"/>, on the calling thread.
    /// </para>
    /// <para>
    /// Each thread holds the memory of a compressor, 470 KiB with the default options and 720 KiB at most,
    /// at level 9, which this one keeps for the next call. The source and the destination must not change until the task completes, and the compressor
    /// must not be used meanwhile.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// The stream does not fit in <paramref name="destination"/>: the call stops at the first section that
    /// does not, and throws once the sections running have ended.
    /// </exception>
    /// <exception cref="OperationCanceledException">The call was cancelled before its last section started.</exception>
    public async ValueTask<int> CompressAsync(
        ReadOnlyMemory<byte> source, Memory<byte> destination, int maxDegreeOfParallelism = -1, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Level == 0 || source.Length <= CompressEngine.SectionSize)
        {
            return Compress(source.Span, destination.Span, out _, out int stream) == OperationStatus.Done ? stream : throw DoesNotFit();
        }

        int written = _engine.WriteHeader(destination.Span);
        if (written < 0)
        {
            throw DoesNotFit();
        }

        int sections = ((source.Length - 1) / CompressEngine.SectionSize) + 1;
        int degree = Math.Min(maxDegreeOfParallelism > 0 ? maxDegreeOfParallelism : Environment.ProcessorCount, sections);
        uint check = _engine.InitialCheck;
        if (degree == 1)
        {
            // One after the other, on this thread, by this compressor.
            for (int section = 0; section < sections; section++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                SectionOutput result = RunSection(_engine, source, section, destination, written);
                Place(result, destination.Span, ref written);
                check = _engine.Checksum(check, Content(source, section).Span);
            }
        }
        else
        {
            (written, check) = await CompressSectionsAsync(source, destination, written, sections, degree, cancellationToken).ConfigureAwait(false);
        }

        int trailer = _engine.WriteTrailer(destination.Span[written..], check, (uint)source.Length);
        return trailer >= 0 ? written + trailer : throw DoesNotFit();
    }

    /// <summary>
    /// The sections on the thread pool, from <paramref name="written"/> in the destination: where the last
    /// ends there, and the checksum of the content, which each section is added to as it is placed.
    /// </summary>
    private async Task<(int Written, uint Check)> CompressSectionsAsync(
        ReadOnlyMemory<byte> source, Memory<byte> destination, int written, int sections, int degree, CancellationToken cancellationToken)
    {
        _idleWorkers ??= new Stack<CompressEngine>();
        using var slots = new SemaphoreSlim(degree);
        var jobs = new Task<SectionOutput>?[sections];
        int started = 0;
        uint check = _engine.InitialCheck;
        try
        {
            // Each section writes into the destination itself, at the sum of the capacities of the sections
            // before it (its slot), and is moved down to the end of the stream so far once those are.
            long slot = written;
            for (int placed = 0; placed < sections; placed++)
            {
                // The sections placed oldest first, up to twice the degree of them started, the degree of
                // them running: one held back by a slow core leaves the others running.
                while (started < sections && started < placed + (2 * degree))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    jobs[started] = RunSectionAsync(slots, source, started, destination, slot, cancellationToken);
                    slot += CompressEngine.SectionCapacity(Content(source, started).Length, started == sections - 1);
                    started++;
                }

                SectionOutput result = await jobs[placed]!.ConfigureAwait(false);
                jobs[placed] = null;
                Place(result, destination.Span, ref written);
                check = _engine.Checksum(check, Content(source, placed).Span);
            }
        }
        finally
        {
            // A section left running would read the source, or write the destination, after the call.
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
        }

        return (written, check);
    }

    /// <summary>A section on the thread pool once one of the <paramref name="slots"/> is free, in the order asked; cancelled while it waits, it never runs.</summary>
    private async Task<SectionOutput> RunSectionAsync(
        SemaphoreSlim slots, ReadOnlyMemory<byte> source, int section, Memory<byte> destination, long slot, CancellationToken cancellationToken)
    {
        await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(
                () =>
                {
                    CompressEngine worker = RentWorker();
                    try
                    {
                        return RunSection(worker, source, section, destination, slot);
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
    /// Section <paramref name="section"/> by <paramref name="worker"/>: into its slot of the destination, at
    /// <paramref name="slot"/>, when its capacity fits there, which no other section's overlaps; otherwise
    /// into a rented buffer, returned once copied out.
    /// </summary>
    private static SectionOutput RunSection(CompressEngine worker, ReadOnlyMemory<byte> source, int section, Memory<byte> destination, long slot)
    {
        int start = section * CompressEngine.SectionSize;
        int length = Content(source, section).Length;
        int history = Math.Min(start, worker.HistorySize);
        bool last = start + length == source.Length;
        int capacity = CompressEngine.SectionCapacity(length, last);
        byte[]? buffer = capacity <= destination.Length - slot ? null : ArrayPool<byte>.Shared.Rent(capacity);
        try
        {
            Span<byte> output = buffer is null ? destination.Span.Slice((int)slot, capacity) : buffer.AsSpan(0, capacity);
            int size = worker.CompressSection(source.Span.Slice(start - history, history + length), history, output, last);
            return new SectionOutput(buffer, buffer is null ? (int)slot : 0, size);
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
    /// Moves a section down to the end of the stream so far, <paramref name="written"/>, which ends at or
    /// before its slot, and throws when it does not fit there.
    /// </summary>
    private static void Place(in SectionOutput result, Span<byte> destination, ref int written)
    {
        try
        {
            if (result.Size > destination.Length - written)
            {
                throw DoesNotFit();
            }

            if (result.Buffer is not null || result.Offset != written)
            {
                ReadOnlySpan<byte> section = result.Buffer is null ? destination.Slice(result.Offset, result.Size) : result.Buffer.AsSpan(0, result.Size);
                section.CopyTo(destination[written..]);
            }

            written += result.Size;
        }
        finally
        {
            result.Return();
        }
    }

    /// <summary>The content of section <paramref name="section"/>.</summary>
    private static ReadOnlyMemory<byte> Content(ReadOnlyMemory<byte> source, int section)
    {
        int start = section * CompressEngine.SectionSize;
        return source.Slice(start, Math.Min(CompressEngine.SectionSize, source.Length - start));
    }

    private static ArgumentException DoesNotFit() => new("The stream does not fit in the destination.", "destination");

    private CompressEngine RentWorker()
    {
        Stack<CompressEngine> idle = _idleWorkers!;
        lock (idle)
        {
            if (idle.TryPop(out CompressEngine? worker))
            {
                return worker;
            }
        }

        return new CompressEngine(_engine);
    }

    private void ReturnWorker(CompressEngine worker)
    {
        Stack<CompressEngine> idle = _idleWorkers!;
        lock (idle)
        {
            idle.Push(worker);
        }
    }

    /// <summary>Where a section's bytes are: at <see cref="Offset"/> in the destination, or at the start of a rented <see cref="Buffer"/>.</summary>
    private readonly record struct SectionOutput(byte[]? Buffer, int Offset, int Size)
    {
        /// <summary>The rented buffer, if any, returned once the section is copied out.</summary>
        public void Return()
        {
            if (Buffer is not null)
            {
                ArrayPool<byte>.Shared.Return(Buffer);
            }
        }
    }
}
