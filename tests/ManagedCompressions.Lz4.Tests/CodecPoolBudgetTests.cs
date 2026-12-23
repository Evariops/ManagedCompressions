using System;
using System.Collections.Generic;
using ManagedCompressions.Internal;
using Xunit;
using Xunit.Sdk;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>
/// The codec pool the libraries share keeps no more, all settings together, than one setting may hold:
/// past that, a codec returned takes the place of those returned longest ago, of any setting.
/// </summary>
public sealed class CodecPoolBudgetTests
{
    /// <summary>A codec that holds what it is told to, of a pool of its own.</summary>
    private sealed class Stub(long bytes) : IPooledCodec
    {
        public long RetainedBytes { get; } = bytes;

        public void Trim(long limit)
        {
        }

        public void Reset()
        {
        }
    }

    /// <summary>
    /// The settings of a stub: each test's own, so that no other test, running meanwhile, shares its pool.
    /// </summary>
    private readonly record struct Key(int Setting);

    /// <inheritdoc cref="Key"/>
    private readonly record struct SmallKey(int Setting);

    /// <inheritdoc cref="Key"/>
    private readonly record struct EphemeralKey(int Setting);

    /// <summary>
    /// Runs <paramref name="attempt"/> until it passes, or fails with no gen 2 collection meanwhile. The pool
    /// lets go of a codec no stream took at the second one, which only a change of the count brings; the
    /// tests of the assembly run in parallel, and some collect gen 2: an attempt that one ran into and that
    /// failed is made again.
    /// </summary>
    private static void AgainAfterGen2Collections(Action attempt)
    {
        for (int i = 0; i < 20; i++)
        {
            int gen2 = GC.CollectionCount(2);
            try
            {
                attempt();
                return;
            }
            catch (XunitException) when (GC.CollectionCount(2) != gen2)
            {
            }
        }

        Assert.Skip("A gen 2 collection of another test ran into each of 20 attempts.");
    }

    /// <summary>The codecs the pool keeps for <paramref name="setting"/>, taken from it: how many, and that they are those of <paramref name="returned"/>.</summary>
    private static int TakeAll<TKey>(TKey setting, List<Stub>? returned = null)
        where TKey : notnull
    {
        int count = 0;
        while (CodecPool<TKey, Stub>.Rent(setting) is { } codec)
        {
            count++;
            if (returned is not null)
            {
                Assert.Contains(codec, returned);
            }
        }

        return count;
    }

    /// <summary>
    /// Collections of gen 0 and gen 1 release nothing, though the trimming callback, which starts in gen 0,
    /// runs at them: only gen 2 collections count, two of them for a codec no stream took.
    /// </summary>
    [Fact]
    public void Ephemeral_collections_release_nothing() => AgainAfterGen2Collections(() =>
    {
        var codec = new Stub(1000);
        CodecPool<EphemeralKey, Stub>.Return(new EphemeralKey(0), codec);
        for (int i = 0; i < 4; i++)
        {
            GC.Collect(i % 2);
            GC.WaitForPendingFinalizers();
        }

        Assert.Same(codec, CodecPool<EphemeralKey, Stub>.Rent(new EphemeralKey(0)));
    });

    [Fact]
    public void The_settings_together_keep_no_more_than_one_setting_may() => AgainAfterGen2Collections(() =>
    {
        long size = CodecPool<Key, Stub>.MaxRetainedBytes;
        long budget = CodecPool<Key, Stub>.Budget;
        int perSetting = (int)(budget / size);
        Assert.True(perSetting >= 2, $"{budget} bytes for codecs of {size}");

        var returned = new List<Stub>[4];
        for (int setting = 0; setting < returned.Length; setting++)
        {
            // What an attempt before this one left.
            TakeAll(new Key(setting));
        }

        for (int setting = 0; setting < returned.Length; setting++)
        {
            returned[setting] = [];
            for (int i = 0; i < perSetting; i++)
            {
                var codec = new Stub(size);
                returned[setting].Add(codec);
                CodecPool<Key, Stub>.Return(new Key(setting), codec);
                Assert.InRange(CodecPool<Key, Stub>.KeptBytes, size, budget);
            }
        }

        // The last setting returned is kept whole, the others let go of.
        Assert.Equal(perSetting, TakeAll(new Key(3), returned[3]));
        for (int setting = 0; setting < 3; setting++)
        {
            Assert.Equal(0, TakeAll(new Key(setting)));
        }

        Assert.Equal(0, CodecPool<Key, Stub>.KeptBytes);
    });

    [Fact]
    public void A_small_codec_drops_no_more_than_it_needs() => AgainAfterGen2Collections(() =>
    {
        long size = CodecPool<SmallKey, Stub>.MaxRetainedBytes;
        long budget = CodecPool<SmallKey, Stub>.Budget;
        int perSetting = (int)(budget / size);

        // What an attempt before this one left.
        TakeAll(new SmallKey(10));
        TakeAll(new SmallKey(11));

        // One setting full, then a codec of a tenth of the size in another: one large codec makes room.
        for (int i = 0; i < perSetting; i++)
        {
            CodecPool<SmallKey, Stub>.Return(new SmallKey(10), new Stub(size));
        }

        CodecPool<SmallKey, Stub>.Return(new SmallKey(11), new Stub(size / 10));
        Assert.Equal(((perSetting - 1) * size) + (size / 10), CodecPool<SmallKey, Stub>.KeptBytes);
        Assert.Equal(perSetting - 1, TakeAll(new SmallKey(10)));
        Assert.Equal(1, TakeAll(new SmallKey(11)));
        Assert.Equal(0, CodecPool<SmallKey, Stub>.KeptBytes);
    });
}
