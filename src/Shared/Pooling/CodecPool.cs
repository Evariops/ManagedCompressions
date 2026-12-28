using System;
using System.Collections.Generic;
using System.Threading;

namespace ManagedCompressions.Internal;

/// <summary>A codec <see cref="CodecPool{TKey, TCodec}"/> can keep.</summary>
internal interface IPooledCodec
{
    /// <summary>The memory the codec holds on to.</summary>
    long RetainedBytes { get; }

    /// <summary>Lets go of the buffers that grew with the content, when they hold more than <paramref name="limit"/>.</summary>
    void Trim(long limit);

    /// <summary>Forgets the content in progress: the codec of a new stream, which writes and reads what a new one does.</summary>
    void Reset();
}

/// <summary>
/// The encoders and decoders of the streams that create their own (<c>BrotliCompressionStream</c>,
/// <c>Lz4Stream</c>, <c>XzStream</c> and <c>LzmaStream</c>, <c>ZlibCompressionStream</c>), kept for the next
/// streams of the same settings, as ZstdStream's are: tables, windows and buffers that a stream per request
/// or per file would otherwise allocate each time. A codec comes back reset, as a new one, the buffers that
/// grew with a large call let go of (<see cref="PoolLimits.GrownLimit"/>); one that still holds more than
/// <see cref="PoolLimits.MaxRetainedBytes"/> is left to the collector. The limits are each library's.
/// </summary>
/// <remarks>
/// Each setting keeps up to <see cref="PerSetting"/> codecs, and all the settings together no more than
/// <see cref="Budget"/>, what one setting may hold: past it, a codec returned takes the place of those
/// returned longest ago, whatever their settings, so that an application that varies its settings does
/// not keep a full setting's worth of each. A codec not taken again between two gen 2 collections is
/// released at the second: an application that stops streaming gets its memory back. Compiled into the
/// libraries that pool their streams' codecs (src/Directory.Build.props).
/// </remarks>
internal static class CodecPool<TKey, TCodec>
    where TKey : notnull
    where TCodec : class, IPooledCodec
{
    /// <inheritdoc cref="PoolLimits.MaxRetainedBytes"/>
    public const long MaxRetainedBytes = PoolLimits.MaxRetainedBytes;

    private static readonly int PerSetting = Math.Clamp(Environment.ProcessorCount, 2, 16);

    /// <summary>The most the codecs kept hold together, of all settings: what one setting may hold.</summary>
    internal static readonly long Budget = PerSetting * MaxRetainedBytes;

    private static readonly Lock Gate = new();
    private static readonly Dictionary<TKey, List<Entry>> Kept = [];

    /// <summary>The gen 2 collections seen, counted by the trimming callback.</summary>
    private static int s_epoch;
    private static bool s_trimming;

    /// <summary>What the codecs kept hold, as each held it when returned.</summary>
    private static long s_keptBytes;

    /// <summary>The codecs returned so far: the order in which they were kept.</summary>
    private static long s_returned;

    private readonly record struct Entry(TCodec Codec, int Epoch, long Bytes, long Order);

    /// <summary>For the tests: what the codecs kept hold together.</summary>
    internal static long KeptBytes
    {
        get
        {
            lock (Gate)
            {
                return s_keptBytes;
            }
        }
    }

    /// <summary>A kept codec of these settings, or null.</summary>
    public static TCodec? Rent(TKey key)
    {
        lock (Gate)
        {
            if (Kept.TryGetValue(key, out List<Entry>? kept) && kept.Count > 0)
            {
                Entry entry = kept[^1];
                kept.RemoveAt(kept.Count - 1);
                s_keptBytes -= entry.Bytes;
                return entry.Codec;
            }
        }

        return null;
    }

    /// <summary>
    /// A codec a stream is done with: reset, its grown buffers trimmed, and kept unless it holds too much or
    /// enough are kept. Nor is it when there is no memory for the pool's own entries: the caller, a
    /// disposal, has its underlying stream to let go of still.
    /// </summary>
    public static void Return(TKey key, TCodec codec)
    {
        try
        {
            Keep(key, codec);
        }
        catch (OutOfMemoryException)
        {
            // The codec goes to the collector.
        }
    }

    private static void Keep(TKey key, TCodec codec)
    {
        codec.Trim(PoolLimits.GrownLimit);
        if (codec.RetainedBytes > MaxRetainedBytes)
        {
            return;
        }

        codec.Reset();
        long bytes = codec.RetainedBytes;
        lock (Gate)
        {
            if (!Kept.TryGetValue(key, out List<Entry>? kept))
            {
                Kept[key] = kept = [];
            }

            if (kept.Count < PerSetting)
            {
                while (s_keptBytes + bytes > Budget && DropOldest())
                {
                }

                kept.Add(new Entry(codec, s_epoch, bytes, s_returned++));
                s_keptBytes += bytes;
            }

            if (!s_trimming)
            {
                _ = new Gen2Callback();
                s_trimming = true;
            }
        }
    }

    /// <summary>
    /// Called under the lock: the codec returned longest ago, of any setting, let go of; false when none
    /// is kept. The oldest of each setting is at the bottom of its list, which is taken from the top.
    /// </summary>
    private static bool DropOldest()
    {
        List<Entry>? oldest = null;
        foreach (List<Entry> kept in Kept.Values)
        {
            if (kept.Count > 0 && (oldest is null || kept[0].Order < oldest[0].Order))
            {
                oldest = kept;
            }
        }

        if (oldest is null)
        {
            return false;
        }

        s_keptBytes -= oldest[0].Bytes;
        oldest.RemoveAt(0);
        return true;
    }

    /// <summary>
    /// At a gen 2 collection: the codecs kept since before the last one, and not taken since, released.
    /// They are at the bottom of their lists, which are taken from the top. Allocates nothing: it runs in a
    /// finalizer, often because memory is short, and an exception there would end the process.
    /// </summary>
    private static void Trim()
    {
        lock (Gate)
        {
            // Removing an entry does not invalidate the enumeration of a dictionary.
            foreach ((TKey key, List<Entry> kept) in Kept)
            {
                int stale = 0;
                while (stale < kept.Count && kept[stale].Epoch < s_epoch)
                {
                    s_keptBytes -= kept[stale++].Bytes;
                }

                kept.RemoveRange(0, stale);
                if (kept.Count == 0)
                {
                    Kept.Remove(key);
                }
            }

            s_epoch++;
        }
    }

    /// <summary>
    /// The runtime's Gen2GcCallback pattern: an object that resurrects itself from its finalizer, which
    /// then runs at every collection of the generation it lives in, gen 2 once it gets there.
    /// </summary>
    private sealed class Gen2Callback
    {
        /// <summary>
        /// The gen 2 collections counted at the last trim: the object starts in gen 0, and its finalizer
        /// runs at the gen 0 and gen 1 collections before it gets to gen 2, which trim nothing.
        /// </summary>
        private int _gen2Collections = GC.CollectionCount(2);

        ~Gen2Callback()
        {
            if (Environment.HasShutdownStarted)
            {
                return;
            }

            int collections = GC.CollectionCount(2);
            if (collections != _gen2Collections)
            {
                _gen2Collections = collections;
                Trim();
            }

            GC.ReRegisterForFinalize(this);
        }
    }
}
