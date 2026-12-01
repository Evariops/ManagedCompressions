using System;
using System.Collections.Generic;
using System.Threading;

namespace ManagedCompressions.Xz.Internal;

/// <summary>A codec <see cref="CodecPool{TKey, TCodec}"/> can keep.</summary>
internal interface IPooledCodec
{
    /// <summary>The memory the codec holds on to.</summary>
    long RetainedBytes { get; }

    /// <summary>Lets go of the buffers that grew with the content, when they hold more than <paramref name="limit"/>.</summary>
    void Trim(long limit);

    /// <summary>Forgets the content in progress: the codec of a new stream.</summary>
    void Reset();
}

/// <summary>
/// The encoders and decoders of the <see cref="XzStream"/>s and <see cref="LzmaStream"/>s that create
/// their own, kept for the next streams of the same settings, as ZstdStream's are: an encoder's hash
/// tables take megabytes (16 MiB at preset 6), allocated and cleared, which a stream per request or per
/// file would otherwise pay for each time. A codec comes back reset, the buffers that grew with a large
/// content let go of; one that still holds more than <see cref="MaxRetainedBytes"/> (presets 7 to 9,
/// whose hash tables alone take 32 MiB and more) is left to the collector.
/// </summary>
/// <remarks>
/// Each setting keeps up to <see cref="PerSetting"/> codecs. A codec not taken again between two gen 2
/// collections is released at the second: an application that stops streaming gets its memory back.
/// </remarks>
internal static class CodecPool<TKey, TCodec>
    where TKey : notnull
    where TCodec : class, IPooledCodec
{
    /// <summary>The most a codec may hold to be kept: the hash tables of preset 6 and the buffers of a small content.</summary>
    public const long MaxRetainedBytes = 24L << 20;

    /// <summary>What the buffers that grew with the content may keep: those of a content of a few megabytes.</summary>
    private const long GrownLimit = 4L << 20;

    private static readonly int PerSetting = Math.Clamp(Environment.ProcessorCount, 2, 16);
    private static readonly Lock Gate = new();
    private static readonly Dictionary<TKey, List<Entry>> Kept = [];

    /// <summary>The gen 2 collections seen, counted by the trimming callback.</summary>
    private static int s_epoch;
    private static bool s_trimming;

    private readonly record struct Entry(TCodec Codec, int Epoch);

    /// <summary>A kept codec of these settings, or null.</summary>
    public static TCodec? Rent(TKey key)
    {
        lock (Gate)
        {
            if (Kept.TryGetValue(key, out List<Entry>? kept) && kept.Count > 0)
            {
                TCodec codec = kept[^1].Codec;
                kept.RemoveAt(kept.Count - 1);
                return codec;
            }
        }

        return null;
    }

    /// <summary>A codec a stream is done with: reset, its grown buffers trimmed, and kept unless it holds too much or enough are kept.</summary>
    public static void Return(TKey key, TCodec codec)
    {
        codec.Trim(GrownLimit);
        if (codec.RetainedBytes > MaxRetainedBytes)
        {
            return;
        }

        codec.Reset();
        lock (Gate)
        {
            if (!Kept.TryGetValue(key, out List<Entry>? kept))
            {
                Kept[key] = kept = [];
            }

            if (kept.Count < PerSetting)
            {
                kept.Add(new Entry(codec, s_epoch));
            }

            if (!s_trimming)
            {
                s_trimming = true;
                _ = new Gen2Callback();
            }
        }
    }

    /// <summary>
    /// At a gen 2 collection: the codecs kept since before the last one, and not taken since, released.
    /// They are at the bottom of their lists, which are taken from the top.
    /// </summary>
    private static void Trim()
    {
        lock (Gate)
        {
            // Removing an entry does not invalidate the enumeration of a dictionary.
            foreach ((TKey key, List<Entry> kept) in Kept)
            {
                kept.RemoveAll(entry => entry.Epoch < s_epoch);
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
        ~Gen2Callback()
        {
            if (Environment.HasShutdownStarted)
            {
                return;
            }

            Trim();
            GC.ReRegisterForFinalize(this);
        }
    }
}
