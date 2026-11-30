using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using Xunit;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>
/// What a compressor compressed before has no bearing on what it writes next. lz4 clears its tables
/// before every block; <see cref="Lz4Compressor"/> keeps them, and puts the entries an earlier block left
/// out of the current block's reach; <see cref="Lz4Block.Compress"/> keeps one compressor per thread,
/// which every caller on the thread shares. A block written after any history must be the block a new
/// compressor writes: the same bytes, so the same size, which would otherwise tell something of the data
/// an earlier caller compressed.
/// </summary>
public sealed class IsolationTests
{
    public static TheoryData<int> Levels() => [Lz4Compressor.MinLevel, -100, -2, 1, 2, 3, 6, 9, 10, 12];

    /// <summary>Around the paths of the fast compressor (4 KiB, 64 KiB and 11 bytes) and past them.</summary>
    private static readonly int[] Sizes = [1, 16, 100, 1000, 4095, 4096, 5000, 65_546, 65_547, 70_000, 200_000];

    /// <summary>
    /// A probe compressed by a new compressor, then by one that compressed before it: the probe itself,
    /// blocks of every size, and blocks that hold the probe among other bytes, which an entry left behind
    /// would find again. Into room for any block, then into one byte less than the probe's block.
    /// </summary>
    [Theory]
    [MemberData(nameof(Levels))]
    public void A_block_is_the_same_whatever_the_compressor_compressed_before(int level)
    {
        var random = new Random(level & 0xFFFF);
        var reused = new Lz4Compressor(level);
        int probes = 0;
        foreach (int size in Sizes)
        {
            foreach (int shape in (int[])[0, 1, 2])
            {
                if (level >= 10 && size > 70_000 && shape != 1)
                {
                    continue; // the optimal parser on 200 KB: the shaped data is enough
                }

                byte[] probe = Lz4BlockTests.Shaped(random, size, shape);
                byte[] expected = Compress(new Lz4Compressor(level), probe);
                string name = $"level {level}, {size} bytes of shape {shape}";

                Compress(reused, probe);
                AssertSame(expected, Compress(reused, probe), name + ", after itself");

                foreach (int before in Sizes)
                {
                    if (level >= 10 && before > 70_000)
                    {
                        continue;
                    }

                    Compress(reused, Lz4BlockTests.Shaped(random, before, before % 3));
                }

                AssertSame(expected, Compress(reused, probe), name + ", after blocks of every size");

                byte[] around = [.. Lz4BlockTests.Shaped(random, 3000, 1), .. probe, .. Lz4BlockTests.Shaped(random, 500, 2), .. probe];
                Compress(reused, around);
                AssertSame(expected, Compress(reused, probe), name + ", after a block that holds it twice");

                // One byte less than the block: lz4 gives up, and so must both.
                if (expected.Length > 1)
                {
                    byte[] smallFresh = new byte[expected.Length - 1];
                    byte[] smallReused = new byte[expected.Length - 1];
                    bool fresh = new Lz4Compressor(level).TryCompress(probe, smallFresh, out int freshWritten);
                    Compress(reused, around);
                    bool again = reused.TryCompress(probe, smallReused, out int reusedWritten);
                    Assert.True(fresh == again && freshWritten == reusedWritten, $"{name}, into {smallFresh.Length} bytes: {fresh}/{again}, {freshWritten}/{reusedWritten}");
                    Assert.True(smallFresh.AsSpan(0, freshWritten).SequenceEqual(smallReused.AsSpan(0, reusedWritten)), $"{name}, into {smallFresh.Length} bytes");
                }

                probes++;
            }
        }

        Assert.True(probes > 20);
    }

    /// <summary>
    /// Blocks written as the numbering that tags the tables reaches where it starts over, and past it.
    /// The numbering is set by reflection, above every entry the tables hold, as a long life of blocks
    /// would leave it: each block must still be a new compressor's.
    /// </summary>
    [Theory]
    [MemberData(nameof(Levels))]
    public void A_block_is_the_same_where_the_numbering_starts_over(int level)
    {
        var random = new Random(level & 0xFFFF);
        byte[][] probes = [.. Sizes.Where(s => level < 10 || s <= 70_000).Select(s => Lz4BlockTests.Shaped(random, s, s % 3))];
        byte[][] expected = [.. probes.Select(p => Compress(new Lz4Compressor(level), p))];
        foreach (uint at in (uint[])[(1u << 30) - 70_000, (1u << 30) - 4_000, (1u << 30) - 1, 1u << 30, (1u << 30) + 1])
        {
            var compressor = new Lz4Compressor(level);
            foreach (byte[] probe in probes)
            {
                Compress(compressor, probe);
            }

            SetNumbering(compressor, at);
            for (int i = 0; i < probes.Length; i++)
            {
                AssertSame(expected[i], Compress(compressor, probes[i]), $"level {level}, numbering at {at}, {probes[i].Length} bytes");
            }
        }
    }

    /// <summary>
    /// <see cref="Lz4Block.Compress"/> on a thread whose compressor wrote other blocks before, the probe
    /// among them: the block <c>LZ4_compress_default</c> writes, a new compressor's.
    /// </summary>
    [Fact]
    public void Lz4Block_compresses_alike_on_a_thread_that_compressed_before()
    {
        var random = new Random(7);
        byte[][] probes = [.. Sizes.Select(s => Lz4BlockTests.Shaped(random, s, s % 3))];
        byte[][] expected = [.. probes.Select(p => Compress(new Lz4Compressor(), p))];
        var results = new List<(byte[] Expected, byte[] Actual, string Name)>();
        var thread = new Thread(() =>
        {
            for (int i = 0; i < probes.Length; i++)
            {
                foreach (byte[] other in probes)
                {
                    BlockCompress(other);
                }

                BlockCompress([.. probes[i], .. probes[(i + 1) % probes.Length]]);
                results.Add((expected[i], BlockCompress(probes[i]), $"{probes[i].Length} bytes"));
            }
        });
        thread.Start();
        thread.Join();

        Assert.Equal(probes.Length, results.Count);
        foreach ((byte[] want, byte[] actual, string name) in results)
        {
            AssertSame(want, actual, name);
        }
    }

    /// <summary>
    /// A block written into a destination that held zeros, ones, or random bytes, as a rented buffer may,
    /// is the same bytes: nothing of what the destination held reaches the block.
    /// </summary>
    [Theory]
    [MemberData(nameof(Levels))]
    public void A_block_is_the_same_whatever_its_destination_held(int level)
    {
        var random = new Random(level & 0xFFFF);
        foreach (int size in Sizes.Where(s => level < 10 || s <= 70_000))
        {
            byte[] source = Lz4BlockTests.Shaped(random, size, size % 3);
            byte[]? first = null;
            foreach (int fill in (int[])[0x00, 0xFF, -1])
            {
                byte[] destination = new byte[Lz4Compressor.GetMaxCompressedLength(size)];
                if (fill < 0)
                {
                    random.NextBytes(destination);
                }
                else
                {
                    destination.AsSpan().Fill((byte)fill);
                }

                int written = new Lz4Compressor(level).Compress(source, destination);
                byte[] block = destination.AsSpan(0, written).ToArray();
                first ??= block;
                AssertSame(first, block, $"level {level}, {size} bytes, into a destination of {fill:X}");
            }
        }
    }

    private static byte[] Compress(Lz4Compressor compressor, byte[] source)
    {
        byte[] destination = new byte[Lz4Compressor.GetMaxCompressedLength(source.Length)];
        int written = compressor.Compress(source, destination);
        return destination.AsSpan(0, written).ToArray();
    }

    private static byte[] BlockCompress(byte[] source)
    {
        byte[] destination = new byte[Lz4Block.MaxCompressedLength(source.Length)];
        int written = Lz4Block.Compress(source, destination);
        return destination.AsSpan(0, written).ToArray();
    }

    private static void AssertSame(byte[] expected, byte[] actual, string name) =>
        Assert.True(expected.AsSpan().SequenceEqual(actual), $"{name}: {actual.Length} bytes, a new compressor's {expected.Length}");

    /// <summary>
    /// The numbering of the compressor's encoder: the fast one's next index; the high one's prefix number
    /// (lz4's dictLimit), once <c>ResetFast</c>, the first step of every block, has moved it past the prefix.
    /// </summary>
    private static void SetNumbering(Lz4Compressor compressor, uint value)
    {
        const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
        object encoder = typeof(Lz4Compressor).GetField(compressor.Level >= 2 ? "_high" : "_fast", Private)!.GetValue(compressor)!;
        if (compressor.Level >= 2)
        {
            (encoder.GetType().GetMethod("ResetFast") ?? throw new InvalidOperationException("ResetFast is gone: update the test")).Invoke(encoder, null);
        }

        FieldInfo numbering = encoder.GetType().GetField(compressor.Level >= 2 ? "_prefixIndex" : "_nextIndex", Private)
            ?? throw new InvalidOperationException("the numbering field is gone: update the test");
        uint current = (uint)numbering.GetValue(encoder)!;
        Assert.True(value >= current, $"the numbering only moves up: {current} to {value}");
        numbering.SetValue(encoder, value);
    }
}
