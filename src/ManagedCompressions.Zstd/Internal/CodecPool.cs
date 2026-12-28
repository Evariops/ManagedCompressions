using System;
using System.Collections.Generic;
using System.Threading;

namespace ManagedCompressions.Zstd.Internal;

/// <summary>
/// The encoders and decoders of the <see cref="ZstdStream"/>s that create their own, kept for the next
/// streams of the same settings: an encoder's tables and buffers take some megabytes, pinned, which a
/// stream per request or per file would otherwise allocate, clear and leave to the garbage collector
/// each time. A codec comes back reset (a reused one writes the frames a new one writes, and reads
/// what it reads); one that holds more than <see cref="MaxRetainedBytes"/> is left to the collector.
/// </summary>
/// <remarks>
/// Each setting keeps up to <see cref="PerSetting"/> codecs, and all the settings together, encoders
/// and decoders, no more than <see cref="Budget"/>, what one setting may hold: past it, a codec returned
/// takes the place of those returned longest ago, whatever their settings, so that an application that
/// varies its levels or prepares dictionaries as it goes does not keep a full setting's worth of each. A
/// codec not taken again between two gen 2 collections is released at the second: an application that
/// stops streaming gets its memory back.
/// </remarks>
internal static class CodecPool
{
    /// <summary>The most a codec may hold to be kept: the level 3 encoder of a long stream holds some 4 MiB.</summary>
    public const long MaxRetainedBytes = 16L << 20;

    private static readonly int PerSetting = Math.Clamp(Environment.ProcessorCount, 2, 16);

    /// <summary>The most the codecs kept hold together, of all settings: what one setting may hold.</summary>
    internal static readonly long Budget = PerSetting * MaxRetainedBytes;

    private static readonly Lock Gate = new();
    private static readonly Dictionary<EncoderKey, List<Entry<ZstdEncoder>>> Encoders = [];
    private static readonly Dictionary<DecoderKey, List<Entry<ZstdDecoder>>> Decoders = [];

    /// <summary>The gen 2 collections seen, counted by the trimming callback.</summary>
    private static int s_epoch;
    private static bool s_trimming;

    /// <summary>What the codecs kept hold, as each held it when returned.</summary>
    private static long s_keptBytes;

    /// <summary>The codecs returned so far: the order in which they were kept.</summary>
    private static long s_returned;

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

    /// <summary>
    /// The settings of an encoder: what <see cref="ZstdCompressionOptions"/> holds, a prepared dictionary
    /// by reference; none given as bytes, which each encoder would prepare again.
    /// </summary>
    public readonly record struct EncoderKey(
        int Level, int WindowLog, bool AppendChecksum, bool? LongDistanceMatching, bool WriteContentSize, bool WriteDictionaryId,
        ZstdExperimentalOptions Experimental, ZstdDictionary? Dictionary)
    {
        /// <summary>An encoder at <paramref name="level"/>, every other option at its default.</summary>
        public static EncoderKey Of(int level) =>
            new(level == 0 ? ZstdCompressor.DefaultLevel : level, 0, false, null, true, true, ZstdExperimentalOptions.None, null);

        /// <summary>The options' settings; null with a dictionary given as bytes, whose encoders are not kept.</summary>
        public static EncoderKey? Of(ZstdCompressionOptions options) => options.Dictionary.IsEmpty
            ? new(options.PreparedDictionary?.Level ?? (options.Level == 0 ? ZstdCompressor.DefaultLevel : options.Level), options.WindowLog,
                options.AppendChecksum, options.LongDistanceMatching, options.WriteContentSize, options.WriteDictionaryId, options.Experimental,
                options.PreparedDictionary)
            : null;
    }

    /// <summary>The settings of a decoder: its largest window, a prepared dictionary by reference.</summary>
    public readonly record struct DecoderKey(int MaxWindowLog, ZstdDictionary? Dictionary)
    {
        /// <summary>The options' settings; null with a dictionary given as bytes, whose decoders are not kept.</summary>
        public static DecoderKey? Of(ZstdDecompressionOptions options) =>
            options.Dictionary.IsEmpty ? new(options.MaxWindowLog, options.PreparedDictionary) : null;
    }

    private readonly record struct Entry<T>(T Codec, int Epoch, long Bytes, long Order);

    /// <summary>An encoder of these settings: a kept one, or a new one, of <paramref name="options"/> when given.</summary>
    public static ZstdEncoder RentEncoder(EncoderKey key, ZstdCompressionOptions? options)
    {
        lock (Gate)
        {
            if (Encoders.TryGetValue(key, out List<Entry<ZstdEncoder>>? kept) && kept.Count > 0)
            {
                Entry<ZstdEncoder> entry = kept[^1];
                kept.RemoveAt(kept.Count - 1);
                s_keptBytes -= entry.Bytes;
                return entry.Codec;
            }
        }

        return options is null ? new ZstdEncoder(key.Level) : new ZstdEncoder(options);
    }

    /// <summary>
    /// An encoder a stream is done with, reset and kept unless it holds too much or enough are kept, or there is
    /// no memory for the pool's own entries: the caller, a disposal, has its underlying stream to let go of still.
    /// </summary>
    public static void Return(EncoderKey key, ZstdEncoder encoder)
    {
        if (encoder.RetainedBytes > MaxRetainedBytes)
        {
            return;
        }

        try
        {
            encoder.Reset();
            long bytes = encoder.RetainedBytes;
            lock (Gate)
            {
                if (!Encoders.TryGetValue(key, out List<Entry<ZstdEncoder>>? kept))
                {
                    Encoders[key] = kept = [];
                }

                Keep(kept, encoder, bytes);
            }
        }
        catch (OutOfMemoryException)
        {
            // The encoder goes to the collector.
        }
    }

    /// <summary>A decoder of these settings: a kept one, or a new one.</summary>
    public static ZstdDecoder RentDecoder(DecoderKey key)
    {
        lock (Gate)
        {
            if (Decoders.TryGetValue(key, out List<Entry<ZstdDecoder>>? kept) && kept.Count > 0)
            {
                Entry<ZstdDecoder> entry = kept[^1];
                kept.RemoveAt(kept.Count - 1);
                s_keptBytes -= entry.Bytes;
                return entry.Codec;
            }
        }

        return new ZstdDecoder(new ZstdDecompressionOptions { MaxWindowLog = key.MaxWindowLog, PreparedDictionary = key.Dictionary });
    }

    /// <summary>
    /// A decoder a stream is done with, reset and kept unless it holds too much or enough are kept, or there is
    /// no memory for the pool's own entries: the caller, a disposal, has its underlying stream to let go of still.
    /// </summary>
    public static void Return(DecoderKey key, ZstdDecoder decoder)
    {
        if (decoder.RetainedBytes > MaxRetainedBytes)
        {
            return;
        }

        try
        {
            decoder.Reset();
            long bytes = decoder.RetainedBytes;
            lock (Gate)
            {
                if (!Decoders.TryGetValue(key, out List<Entry<ZstdDecoder>>? kept))
                {
                    Decoders[key] = kept = [];
                }

                Keep(kept, decoder, bytes);
            }
        }
        catch (OutOfMemoryException)
        {
            // The decoder goes to the collector.
        }
    }

    /// <summary>Called under the lock.</summary>
    private static void Keep<T>(List<Entry<T>> kept, T codec, long bytes)
    {
        if (kept.Count < PerSetting)
        {
            while (s_keptBytes + bytes > Budget && DropOldest())
            {
            }

            kept.Add(new Entry<T>(codec, s_epoch, bytes, s_returned++));
            s_keptBytes += bytes;
        }

        if (!s_trimming)
        {
            _ = new Gen2Callback();
            s_trimming = true;
        }
    }

    /// <summary>
    /// Called under the lock: the codec returned longest ago, encoder or decoder of any setting, let go
    /// of; false when none is kept. The oldest of each setting is at the bottom of its list, which is
    /// taken from the top. Its setting, left empty, stays until the next trim, as after a rent.
    /// </summary>
    private static bool DropOldest()
    {
        List<Entry<ZstdEncoder>>? encoders = Oldest(Encoders.Values);
        List<Entry<ZstdDecoder>>? decoders = Oldest(Decoders.Values);
        if (encoders is not null && (decoders is null || encoders[0].Order < decoders[0].Order))
        {
            s_keptBytes -= encoders[0].Bytes;
            encoders.RemoveAt(0);
            return true;
        }

        if (decoders is not null)
        {
            s_keptBytes -= decoders[0].Bytes;
            decoders.RemoveAt(0);
            return true;
        }

        return false;
    }

    /// <summary>The list whose bottom codec was returned longest ago; null when all are empty.</summary>
    private static List<Entry<T>>? Oldest<T>(IEnumerable<List<Entry<T>>> lists)
    {
        List<Entry<T>>? oldest = null;
        foreach (List<Entry<T>> kept in lists)
        {
            if (kept.Count > 0 && (oldest is null || kept[0].Order < oldest[0].Order))
            {
                oldest = kept;
            }
        }

        return oldest;
    }

    /// <summary>Called under the lock: the entries kept since before <see cref="s_epoch"/>, let go of.</summary>
    private static void DropStale<T>(List<Entry<T>> kept)
    {
        int stale = 0;
        while (stale < kept.Count && kept[stale].Epoch < s_epoch)
        {
            s_keptBytes -= kept[stale++].Bytes;
        }

        kept.RemoveRange(0, stale);
    }

    /// <summary>
    /// At a gen 2 collection: the codecs kept since before the last one, and not taken since, released.
    /// They are at the bottom of their lists, which are taken from the top. A setting left without a
    /// codec goes too: its key holds its dictionary, which an application that prepares dictionaries as
    /// it goes would otherwise find kept for good. Allocates nothing: it runs in a finalizer, often because
    /// memory is short, and an exception there would end the process.
    /// </summary>
    private static void Trim()
    {
        lock (Gate)
        {
            // Removing an entry does not invalidate the enumeration of a dictionary.
            foreach ((EncoderKey key, List<Entry<ZstdEncoder>> kept) in Encoders)
            {
                DropStale(kept);
                if (kept.Count == 0)
                {
                    Encoders.Remove(key);
                }
            }

            foreach ((DecoderKey key, List<Entry<ZstdDecoder>> kept) in Decoders)
            {
                DropStale(kept);
                if (kept.Count == 0)
                {
                    Decoders.Remove(key);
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
