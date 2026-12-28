using System;
using System.Threading;

namespace ManagedCompressions.Lz4.Internal;

/// <summary>
/// A frame's content checksum (XXH32) computed on a thread of the pool while its blocks decode on the
/// calling thread, as ManagedCompressions.Zstd's <c>ParallelChecksum</c>: the decoder publishes how far
/// the content it has written into the destination goes after each block, and the helper appends it to
/// the frame's hash as it comes, a megabyte at a time. <see cref="Complete"/> waits for the helper
/// before the destination goes back to the caller, or hashes on the calling thread what no thread of
/// the pool took up: a busy pool delays nothing. Nothing interrupts that wait (<see cref="Uninterrupted"/>):
/// left there, the helper would still read a destination the caller has back, and the frame after would
/// give its content to a helper that has ended.
/// </summary>
/// <remarks>
/// XXH32 runs at some 10 GB/s whatever the size, about as fast as LZ4 decodes, and does not vectorize
/// usefully: hashing a block once it is decoded, while it is in the caches, gains nothing. On one
/// thread, the block decoder takes the stripes as it writes them instead
/// (<see cref="Lz4Decoder.DecodeHashing"/>), which hides most of the hash; another core takes it off
/// the decoding thread altogether. Blocks of 4 MiB with a content checksum, the <c>lz4</c> program's
/// default before 1.12.0, decoded at 3,870 MB/s with it and 6,232 MB/s without (Ryzen 9 7950X), before the block
/// decoder took the stripes.
/// </remarks>
internal sealed unsafe class ParallelContentHash : IThreadPoolWorkItem
{
    private const int Pending = 0;
    private const int Running = 1;
    private const int Reclaimed = 2;

    /// <summary>The helper hashes at least this much at a time, but the last bytes.</summary>
    private const int Chunk = 1 << 20;

    private readonly ManualResetEventSlim _progress = new(initialState: false);
    private readonly ManualResetEventSlim _done = new(initialState: false);
    private Xxh32? _hash;
    private byte* _content;
    private long _published;
    private long _hashed;
    private int _state;
    private bool _final;
    private bool _abandoned;

    /// <summary>Whether the helper is between <see cref="Start"/> and <see cref="Complete"/>: the hash is its.</summary>
    public bool Active { get; private set; }

    /// <summary>
    /// Queues the helper, which appends to <paramref name="hash"/> the content that will be written from
    /// <paramref name="content"/>: the memory must stay where it is, and the hash untouched, until
    /// <see cref="Complete"/>.
    /// </summary>
    public void Start(Xxh32 hash, byte* content)
    {
        _hash = hash;
        _content = content;
        _published = 0;
        _hashed = 0;
        _final = false;
        _abandoned = false;
        _progress.Reset();
        _done.Reset();
        Volatile.Write(ref _state, Pending);
        Active = true;
        ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
    }

    /// <summary>The content is written up to <paramref name="end"/> bytes from where it started.</summary>
    public void Publish(long end)
    {
        Volatile.Write(ref _published, end);
        if (end - Volatile.Read(ref _hashed) >= Chunk)
        {
            Uninterrupted.Set(_progress);
        }
    }

    /// <summary>All the content published appended to the hash, by the helper or here; the hash is the caller's again.</summary>
    public void Complete()
    {
        Volatile.Write(ref _final, true);
        Uninterrupted.Set(_progress);
        if (Interlocked.CompareExchange(ref _state, Reclaimed, Pending) == Running)
        {
            Uninterrupted.Wait(_done);
        }
        else
        {
            // No thread took the work: all of it here, as without a helper.
            _hash!.Append(new ReadOnlySpan<byte>(_content, checked((int)_published)));
        }

        Active = false;
    }

    /// <summary>
    /// The content left unhashed, for a frame that will not end: the helper stops at its next piece, and
    /// what no thread took up is not hashed here. The hash is the caller's again, and worth nothing.
    /// </summary>
    public void Abandon()
    {
        Volatile.Write(ref _abandoned, true);
        Volatile.Write(ref _final, true);
        Uninterrupted.Set(_progress);
        if (Interlocked.CompareExchange(ref _state, Reclaimed, Pending) == Running)
        {
            Uninterrupted.Wait(_done);
        }

        Active = false;
    }

    void IThreadPoolWorkItem.Execute()
    {
        if (Interlocked.CompareExchange(ref _state, Running, Pending) != Pending)
        {
            return;
        }

        try
        {
            while (true)
            {
                // The flag first: once it is set, the last end published is visible.
                bool final = Volatile.Read(ref _final);
                if (Volatile.Read(ref _abandoned))
                {
                    break;
                }

                long available = Volatile.Read(ref _published) - _hashed;
                if (available >= Chunk || (final && available > 0))
                {
                    // A piece at a time, so that an abandon stops it within one, the whole content of a
                    // compressor being published at once.
                    int piece = (int)Math.Min(available, Chunk);
                    _hash!.Append(new ReadOnlySpan<byte>(_content + _hashed, piece));
                    Volatile.Write(ref _hashed, _hashed + piece);
                    continue;
                }

                if (final)
                {
                    break;
                }

                // Reset, then look again: a Publish between the two would otherwise be lost.
                _progress.Reset();
                if (Volatile.Read(ref _published) - _hashed < Chunk && !Volatile.Read(ref _final))
                {
                    Uninterrupted.Wait(_progress);
                }
            }
        }
        finally
        {
            Uninterrupted.Set(_done);
        }
    }
}
