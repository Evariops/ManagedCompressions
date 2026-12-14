using System;
using System.Collections.Generic;
using ManagedCompressions.Internal;
using Xunit;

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
    /// Collections of gen 0 and gen 1 release nothing, though the trimming callback, which starts in gen 0,
    /// runs at them: only gen 2 collections count, two of them for a codec no stream took. The tests of
    /// the assembly run in parallel, and some collect gen 2: an attempt that one ran into is made again.
    /// </summary>
    [Fact]
    public void Ephemeral_collections_release_nothing()
    {
        for (int attempt = 0; attempt < 20; attempt++)
        {
            var codec = new Stub(1000);
            int gen2 = GC.CollectionCount(2);
            CodecPool<EphemeralKey, Stub>.Return(new EphemeralKey(0), codec);
            for (int i = 0; i < 4; i++)
            {
                GC.Collect(i % 2);
                GC.WaitForPendingFinalizers();
            }

            Stub? rented = CodecPool<EphemeralKey, Stub>.Rent(new EphemeralKey(0));
            if (GC.CollectionCount(2) == gen2)
            {
                Assert.Same(codec, rented);
                return;
            }
        }

        Assert.Skip("A gen 2 collection of another test ran into each of 20 attempts.");
    }

    [Fact]
    public void The_settings_together_keep_no_more_than_one_setting_may()
    {
        long size = CodecPool<Key, Stub>.MaxRetainedBytes;
        long budget = CodecPool<Key, Stub>.Budget;
        int perSetting = (int)(budget / size);
        Assert.True(perSetting >= 2, $"{budget} bytes for codecs of {size}");

        var returned = new List<Stub>[4];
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

        // The last setting returned is kept whole, the others let go of; a gen 2 collection meanwhile
        // only lets go of more.
        for (int i = 0; i < perSetting; i++)
        {
            Stub? rented = CodecPool<Key, Stub>.Rent(new Key(3));
            if (rented is not null)
            {
                Assert.Contains(rented, returned[3]);
            }
        }

        for (int setting = 0; setting < 3; setting++)
        {
            Assert.Null(CodecPool<Key, Stub>.Rent(new Key(setting)));
        }

        Assert.Equal(0, CodecPool<Key, Stub>.KeptBytes);
    }

    [Fact]
    public void A_small_codec_drops_no_more_than_it_needs()
    {
        long size = CodecPool<SmallKey, Stub>.MaxRetainedBytes;
        long budget = CodecPool<SmallKey, Stub>.Budget;
        int perSetting = (int)(budget / size);

        // One setting full, then a codec of a tenth of the size in another: one large codec makes room.
        for (int i = 0; i < perSetting; i++)
        {
            CodecPool<SmallKey, Stub>.Return(new SmallKey(10), new Stub(size));
        }

        CodecPool<SmallKey, Stub>.Return(new SmallKey(11), new Stub(size / 10));
        Assert.Equal(((perSetting - 1) * size) + (size / 10), CodecPool<SmallKey, Stub>.KeptBytes);

        int left = 0;
        while (CodecPool<SmallKey, Stub>.Rent(new SmallKey(10)) is not null)
        {
            left++;
        }

        Assert.Equal(perSetting - 1, left);
        Assert.NotNull(CodecPool<SmallKey, Stub>.Rent(new SmallKey(11)));
        Assert.Equal(0, CodecPool<SmallKey, Stub>.KeptBytes);
    }
}
