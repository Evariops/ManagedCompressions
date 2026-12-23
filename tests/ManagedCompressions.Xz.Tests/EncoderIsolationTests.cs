using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// What an encoder compressed before, and what the memory it allocates without clearing held, have no
/// bearing on what it writes next. The LZMA encoders keep their hash tables from input to input, not
/// cleared: the positions of the next input start past the last ones by the cyclic size, so that every
/// old entry lies as far as an empty one, and the tables are cleared once the positions near half their
/// range, or renumbered (normalized) as they near its end. Their window, trees and prices are allocated
/// uninitialized and grow with the input. <see cref="XzStream"/> and <see cref="LzmaStream"/> take
/// their encoder from a pool every stream of the process shares, and the parallel encoders keep their
/// workers and buffers. A file written after any history is the file a new encoder writes: the same
/// bytes, so the same size, which would otherwise tell something of what an earlier caller compressed.
/// </summary>
public sealed class EncoderIsolationTests
{
    public enum Kind
    {
        XzCompressor,
        XzEncoder,
        XzEncoderInBlocks,
        LzmaEncoder,
        RawLzma1,
        RawLzma2,
    }

    public static TheoryData<Kind, int> Cases()
    {
        var rows = new TheoryData<Kind, int>();
        foreach (Kind kind in Enum.GetValues<Kind>())
        {
            for (int set = 0; set < OptionSets; set++)
            {
                rows.Add(kind, set);
            }
        }

        return rows;
    }

    /// <summary>Around 64 KiB (the window's first growth), and past a dictionary of 256 KiB.</summary>
    private static readonly int[] Sizes = [0, 1, 1000, 70_000, 300_000];

    private const int OptionSets = 4;

    /// <summary>
    /// A probe compressed by a new encoder, then by one that compressed before it: the probe itself,
    /// inputs of every size, and an input that holds the probe twice, which an entry left behind would
    /// find again; abandoned half-way, refused for a destination too small.
    /// </summary>
    [Theory]
    [MemberData(nameof(Cases))]
    public void A_file_is_the_same_whatever_the_encoder_compressed_before(Kind kind, int set)
    {
        var random = new Random(51_000 + ((int)kind * 10) + set);
        object reused = Create(kind, set);
        foreach (int size in Sizes)
        {
            byte[] probe = Content(random, size);
            int seed = random.Next();
            byte[] expected = Run(Create(kind, set), kind, probe, seed);
            string name = $"{kind}, options {set}, {size} bytes";

            Run(reused, kind, probe, random.Next());
            AssertSame(expected, Run(reused, kind, probe, seed), name + ", after itself");

            foreach (int before in Sizes)
            {
                Run(reused, kind, Content(random, before), random.Next());
            }

            AssertSame(expected, Run(reused, kind, probe, seed), name + ", after inputs of every size");

            Run(reused, kind, [.. Content(random, 3000), .. probe, .. Content(random, 500), .. probe], random.Next());
            AssertSame(expected, Run(reused, kind, probe, seed), name + ", after an input that holds it twice");

            Abandon(reused, kind, Content(random, 200_000));
            AssertSame(expected, Run(reused, kind, probe, seed), name + ", after an input abandoned");
        }
    }

    /// <summary>
    /// The tables kept from input to input, near the two places their numbering starts over: an input
    /// whose positions would start past half their range clears them, and positions that reach the end
    /// of it are renumbered in the middle of an input. The numbering moved there by reflection, the
    /// tables' entries with it, as a long life would leave them: each file is still a new encoder's.
    /// </summary>
    [Theory]
    [InlineData(Kind.XzCompressor, 0)]
    [InlineData(Kind.XzCompressor, 2)]
    [InlineData(Kind.XzEncoder, 1)]
    [InlineData(Kind.XzEncoder, 3)]
    [InlineData(Kind.LzmaEncoder, 2)]
    [InlineData(Kind.RawLzma2, 1)]
    public void A_file_is_the_same_where_the_numbering_starts_over(Kind kind, int set)
    {
        var random = new Random(52_000 + ((int)kind * 10) + set);
        byte[][] probes = [.. Sizes.Select(s => Content(random, s))];
        int[] seeds = [.. probes.Select(_ => random.Next())];
        byte[][] expected = [.. probes.Select((p, i) => Run(Create(kind, set), kind, p, seeds[i]))];
        byte[] before = Content(random, 100_000);
        foreach (long target in (long[])[(uint.MaxValue / 2) - 300_000, (uint.MaxValue / 2) - 1, uint.MaxValue / 2, (uint.MaxValue / 2) + 1, uint.MaxValue - 200_000])
        {
            for (int i = 0; i < probes.Length; i++)
            {
                // The next input's positions start where the target puts them, past the input before it
                // by the cyclic size; beyond half the range, the tables are cleared and they start over.
                object encoder = Create(kind, set);
                Run(encoder, kind, before, 5);
                LzWindow window = Window(encoder, kind);
                window.MoveTo((uint)target - window.CyclicSize);
                AssertSame(expected[i], Run(encoder, kind, probes[i], seeds[i]), $"{kind}, options {set}, next positions from {target}, {probes[i].Length} bytes");
            }
        }

        // In the middle of an input, the positions moved to 100 KB short of the end of their range: they
        // are renormalized 100 KB further on, the entries in reach kept.
        if (kind is Kind.XzEncoder or Kind.LzmaEncoder or Kind.RawLzma2)
        {
            foreach (int shape in (int[])[2, 3, 5])
            {
                byte[] data = Shapes.Make(random, 600_000, shape);

                // Preset 1's chains take four lanes in the second call, or in the first.
                foreach (int split in (int[])[250_000, 400_000])
                {
                    byte[] fresh = Streamed(Create(kind, set), kind, data, split, null);
                    byte[] moved = Streamed(Create(kind, set), kind, data, split, encoder => Window(encoder, kind).MoveTo(uint.MaxValue - 100_000));
                    AssertSame(fresh, moved, $"{kind}, options {set}, shape {shape}, renormalized after {split} bytes");
                }
            }
        }
    }

    /// <summary>
    /// A file written into a destination that held zeros, ones, or random bytes, as a rented buffer may,
    /// is the same bytes: whole into the bound or into just enough, and streamed into a few bytes at a time.
    /// </summary>
    [Theory]
    [MemberData(nameof(Cases))]
    public void A_file_is_the_same_whatever_its_destination_held(Kind kind, int set)
    {
        var random = new Random(53_000 + ((int)kind * 10) + set);
        foreach (int size in Sizes)
        {
            byte[] source = Content(random, size);
            byte[] expected = Run(Create(kind, set), kind, source, 7);
            foreach (int fill in (int[])[0x00, 0xFF, -1])
            {
                string name = $"{kind}, options {set}, {size} bytes, into a destination of {fill:X}";
                if (kind == Kind.XzCompressor)
                {
                    var compressor = (XzCompressor)Create(kind, set);
                    byte[] exact = Dirt.Filled(random, expected.Length, fill);
                    Assert.Equal(OperationStatus.Done, compressor.Compress(source, exact, out _, out int written));
                    Assert.Equal(expected.Length, written);
                    AssertSame(expected, exact, name);
                    continue;
                }

                object encoder = Create(kind, set);
                var output = new List<byte>();
                int position = 0;
                OperationStatus status;
                do
                {
                    byte[] piece = Dirt.Filled(random, random.Next(1, 40), fill);
                    status = Compress(encoder, kind, source.AsSpan(position), piece, out int consumed, out int wrote, final: true);
                    position += consumed;
                    output.AddRange(piece.AsSpan(0, wrote));
                }
                while (status == OperationStatus.DestinationTooSmall);

                Assert.Equal(OperationStatus.Done, status);
                AssertSame(Run(Create(kind, set), kind, source, -1), [.. output], name + ", a few bytes at a time");
            }
        }
    }

    /// <summary>
    /// The encoders allocate their window, trees, buffers and prices uninitialized: new ones made on
    /// memory dirtied with one byte, then with another, write the files ones made on clean memory write.
    /// </summary>
    [Theory]
    [MemberData(nameof(Cases))]
    public void A_file_is_the_same_whatever_the_memory_its_encoder_got(Kind kind, int set)
    {
        var random = new Random(54_000 + ((int)kind * 10) + set);
        byte[] source = Content(random, 400_000);
        int seed = random.Next();
        byte[] expected = Run(Create(kind, set), kind, source, seed);
        foreach (byte fill in (byte[])[0x11, 0xEE])
        {
            Dirt.Heap(fill);
            object encoder = Create(kind, set);
            Dirt.Heap(fill);
            AssertSame(expected, Run(encoder, kind, source, seed), $"{kind}, options {set}, memory of {fill:X2}");
        }
    }

    /// <summary>
    /// <see cref="XzStream"/> and <see cref="LzmaStream"/>, whose encoder comes from the pool and whose
    /// buffers come from the shared array pool: a stream after other streams compressed other content,
    /// the probe among it, with the array pool filled with one byte then with another, writes the file of
    /// a stream over a new encoder.
    /// </summary>
    [Theory]
    [InlineData(true, CompressionLevel.Fastest)]
    [InlineData(true, CompressionLevel.Optimal)]
    [InlineData(false, CompressionLevel.Fastest)]
    [InlineData(false, CompressionLevel.Optimal)]
    public void The_streams_compress_alike_whatever_the_pools_held(bool xz, CompressionLevel level)
    {
        var random = new Random(55_000 + (xz ? 1 : 0) + (int)level);
        int preset = level == CompressionLevel.Fastest ? 0 : 6;
        Func<Stream, Stream> pooled = xz ? s => new XzStream(s, level, leaveOpen: true) : s => new LzmaStream(s, level, leaveOpen: true);
        Func<Stream, Stream> fresh = xz ? s => new XzStream(s, new XzEncoder(preset), leaveOpen: true) : s => new LzmaStream(s, new LzmaEncoder(preset), leaveOpen: true);
        foreach (int size in (int[])[0, 700, 300_000])
        {
            byte[] probe = Content(random, size);
            int writes = random.Next();
            byte[] expected = Write(fresh, probe, writes);
            foreach (byte fill in (byte[])[0x11, 0xEE])
            {
                Write(pooled, [.. Content(random, 3000), .. probe], random.Next());
                Write(pooled, Content(random, 200_000), random.Next());
                Dirt.Poison(fill);
                AssertSame(expected, Write(pooled, probe, writes), $"{(xz ? "XzStream" : "LzmaStream")} {level}, {size} bytes, pool filled with {fill:X2}");
            }
        }
    }

    /// <summary>
    /// <see cref="XzCompressor.CompressAsync"/>, its blocks on workers it keeps and in buffers rented from
    /// the shared pool, after calls that failed: a destination too small, which stops the blocks and
    /// throws once those running have ended, and a cancellation. The next call writes a new compressor's
    /// file, whatever the pool holds. And <see cref="XzEncoder"/> on several threads, reset while its
    /// blocks compress: the next stream is a new encoder's.
    /// </summary>
    [Fact]
    public async Task The_parallel_encoders_are_clean_after_a_failed_call()
    {
        var random = new Random(56_000);
        var options = new XzCompressionOptions { Lzma2 = Options(1), BlockSize = 100_000, Check = XzCheck.Crc32 };
        byte[] data = Content(random, 1_300_000);
        byte[] expected = new byte[XzCompressor.GetMaxCompressedLength(data.Length, 100_000)];
        int length = await new XzCompressor(options).CompressAsync(data, expected, 4, TestContext.Current.CancellationToken);
        expected = expected[..length];
        var compressor = new XzCompressor(options);
        foreach (byte fill in (byte[])[0x11, 0xEE])
        {
            await Assert.ThrowsAsync<ArgumentException>(async () => await compressor.CompressAsync(Shapes.Make(random, 1_300_000, 0), new byte[300_000], 4, TestContext.Current.CancellationToken));
            using (var cancel = new CancellationTokenSource())
            {
                Task<int> running = compressor.CompressAsync(data, new byte[expected.Length + 1000], 4, cancel.Token).AsTask();
                cancel.Cancel();
                try
                {
                    await running;
                }
                catch (OperationCanceledException)
                {
                    // Cancelled before its last block started, or not: either way, the next call.
                }
            }

            Dirt.Poison(fill);
            byte[] again = new byte[expected.Length + 1000];
            int written = await compressor.CompressAsync(data, again, 4, TestContext.Current.CancellationToken);
            AssertSame(expected, again[..written], $"CompressAsync after failed calls, pool of {fill:X2}");
        }

        var parallel = new XzCompressionOptions { Lzma2 = Options(1), BlockSize = 60_000, MaxDegreeOfParallelism = 3 };
        byte[] streamed = XzEncoderTests.Encode(new XzEncoder(parallel), data, [400_000], 0, new Random(3));
        var encoder = new XzEncoder(parallel);
        foreach (byte fill in (byte[])[0x11, 0xEE])
        {
            byte[] scratch = new byte[1 << 20];
            encoder.Compress(Content(random, 900_000), scratch, out _, out _, isFinalBlock: false);
            encoder.Reset();
            Dirt.Poison(fill);
            AssertSame(streamed, XzEncoderTests.Encode(encoder, data, [400_000], 0, new Random(3)), $"XzEncoder on 3 threads after a reset, pool of {fill:X2}");
        }
    }

    /// <summary>LZMA options of the set: the four match finders' kinds, both modes, a dictionary of 256 KiB or 1 MiB.</summary>
    private static LzmaOptions Options(int set)
    {
        LzmaOptions options = set switch
        {
            0 => LzmaOptions.FromPreset(0),
            1 => LzmaOptions.FromPreset(1),
            2 => LzmaOptions.FromPreset(6),
            _ => LzmaOptions.FromPreset(3, extreme: true),
        };
        options.DictionarySize = set switch { 0 => 256 << 10, 3 => 512 << 10, _ => 1 << 20 };
        if (set == 3)
        {
            options.MatchFinder = LzmaMatchFinder.Bt3;
        }

        return options;
    }

    /// <summary>A new encoder of the kind, with the set's options; the .xz ones with filters and checks of their own.</summary>
    private static object Create(Kind kind, int set)
    {
        LzmaOptions lzma = Options(set);
        var xz = new XzCompressionOptions { Lzma2 = lzma, Check = (XzCheck)(set switch { 0 => 0, 1 => 1, 2 => 4, _ => 10 }) };
        if (set == 1)
        {
            xz.Filters.Add(XzFilter.Delta(4));
        }
        else if (set == 3)
        {
            xz.Filters.Add(XzFilter.X86());
        }

        if (kind == Kind.XzEncoderInBlocks)
        {
            xz.BlockSize = 50_000 + (set * 10_000);
            xz.MaxDegreeOfParallelism = 1 + (set % 3);
        }

        return kind switch
        {
            Kind.XzCompressor => new XzCompressor(xz),
            Kind.XzEncoder or Kind.XzEncoderInBlocks => new XzEncoder(xz),
            Kind.LzmaEncoder => new LzmaEncoder(lzma),
            Kind.RawLzma1 => new LzmaRawEncoder(LzmaRawFormat.Lzma1, lzma, endMarker: set % 2 == 0),
            _ => new LzmaRawEncoder(LzmaRawFormat.Lzma2, lzma),
        };
    }

    /// <summary>
    /// The whole input through the encoder: in one call for the compressor, otherwise in pieces of the
    /// sizes <paramref name="seed"/> draws (one call for a negative seed) into rooms of random sizes,
    /// with flushes between some for the .xz encoders.
    /// </summary>
    private static byte[] Run(object encoder, Kind kind, byte[] data, int seed)
    {
        var random = new Random(Math.Max(seed, 0));
        int[] steps = seed < 0 ? [] : XzSamples.Steps(random, data.Length);
        switch (kind)
        {
            case Kind.XzCompressor:
            {
                var compressor = (XzCompressor)encoder;
                byte[] destination = new byte[XzCompressor.GetMaxCompressedLength(data.Length)];
                Assert.Equal(OperationStatus.Done, compressor.Compress(data, destination, out _, out int written));
                return destination[..written];
            }

            case Kind.XzEncoder or Kind.XzEncoderInBlocks:
                return XzEncoderTests.Encode((XzEncoder)encoder, data, steps, seed < 0 ? 0 : random.Next(3), random);

            case Kind.LzmaEncoder:
                return LzmaEncoderTests.Encode((LzmaEncoder)encoder, data, steps, random);

            default:
            {
                var raw = (LzmaRawEncoder)encoder;
                raw.Reset();
                var output = new MemoryStream();
                byte[] buffer = new byte[1 << 17];
                int position = 0;
                foreach (int step in steps)
                {
                    int end = position + step;
                    while (position < end)
                    {
                        raw.Compress(data.AsSpan(position, end - position), buffer.AsSpan(0, random.Next(1, buffer.Length)), out int consumed, out int written, isFinalBlock: false);
                        position += consumed;
                        output.Write(buffer, 0, written);
                    }
                }

                OperationStatus status;
                do
                {
                    status = raw.Compress(data.AsSpan(position), buffer.AsSpan(0, random.Next(1, buffer.Length)), out int consumed, out int written, isFinalBlock: true);
                    position += consumed;
                    output.Write(buffer, 0, written);
                }
                while (status != OperationStatus.Done);

                return output.ToArray();
            }
        }
    }

    /// <summary>One call of the encoder: a whole file into the destination for the compressor, which then fails or not.</summary>
    private static OperationStatus Compress(object encoder, Kind kind, ReadOnlySpan<byte> source, Span<byte> destination, out int consumed, out int written, bool final) => encoder switch
    {
        XzEncoder xz => xz.Compress(source, destination, out consumed, out written, final),
        LzmaEncoder lzma => lzma.Compress(source, destination, out consumed, out written, final),
        LzmaRawEncoder raw => raw.Compress(source, destination, out consumed, out written, final),
        _ => ((XzCompressor)encoder).Compress(source, destination, out consumed, out written),
    };

    /// <summary>An input abandoned: half of it given, then a reset; the compressor's refused for a destination too small.</summary>
    private static void Abandon(object encoder, Kind kind, byte[] data)
    {
        byte[] scratch = new byte[300_000];
        switch (encoder)
        {
            case XzCompressor compressor:
                Assert.Equal(OperationStatus.DestinationTooSmall, compressor.Compress(Shapes.Make(new Random(1), 100_000, 0), scratch.AsSpan(0, 1000), out _, out _));
                break;
            case XzEncoder xz:
                xz.Compress(data.AsSpan(0, data.Length / 2), scratch, out _, out _, isFinalBlock: false);
                xz.Reset();
                break;
            case LzmaEncoder lzma:
                lzma.Compress(data.AsSpan(0, data.Length / 2), scratch, out _, out _, isFinalBlock: false);
                lzma.Reset();
                break;
            case LzmaRawEncoder raw:
                raw.Compress(data.AsSpan(0, data.Length / 2), scratch, out _, out _, isFinalBlock: false);
                raw.Reset();
                break;
        }
    }

    /// <summary>
    /// The data in two calls, <paramref name="split"/> bytes then the rest with the end, into a large
    /// destination; between them, <paramref name="between"/> done to the encoder.
    /// </summary>
    private static byte[] Streamed(object encoder, Kind kind, byte[] data, int split, Action<object>? between)
    {
        var output = new MemoryStream();
        byte[] buffer = new byte[1 << 21];
        Assert.Equal(OperationStatus.Done, Compress(encoder, kind, data.AsSpan(0, split), buffer, out int consumed, out int written, final: false));
        Assert.Equal(split, consumed);
        output.Write(buffer, 0, written);
        between?.Invoke(encoder);
        Assert.Equal(OperationStatus.Done, Compress(encoder, kind, data.AsSpan(split), buffer, out consumed, out written, final: true));
        output.Write(buffer, 0, written);
        return output.ToArray();
    }

    /// <summary>The content through a stream <paramref name="open"/> makes, in writes of the sizes <paramref name="seed"/> draws.</summary>
    private static byte[] Write(Func<Stream, Stream> open, byte[] content, int seed)
    {
        var random = new Random(seed);
        using var output = new MemoryStream();
        using (Stream stream = open(output))
        {
            for (int at = 0; at < content.Length;)
            {
                int take = Math.Min(content.Length - at, random.Next(3) == 0 ? random.Next(1, 100) : random.Next(100, 300_000));
                stream.Write(content, at, take);
                at += take;
            }
        }

        return output.ToArray();
    }

    /// <summary>Content of the shapes the decoder tests use.</summary>
    private static byte[] Content(Random random, int size) => Shapes.Make(random, size, random.Next(Shapes.Count));

    private static void AssertSame(byte[] expected, byte[] actual, string name) =>
        Assert.True(expected.AsSpan().SequenceEqual(actual), $"{name}: {actual.Length} bytes, a new encoder's {expected.Length}");

    /// <summary>The match finder of the encoder, through the fields that hold it.</summary>
    private static LzWindow Window(object encoder, Kind kind)
    {
        const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
        object lz = encoder switch
        {
            XzCompressor => Field(encoder, "_encoder"),
            XzEncoder => Field(encoder, "_lzma2"),
            LzmaEncoder => Field(encoder, "_lzma"),
            _ => Field(encoder, kind == Kind.RawLzma1 ? "_lzma1" : "_lzma2"),
        };
        return new LzWindow((Xz.Internal.LzWindow)Field(lz, "_mf"));

        static object Field(object owner, string name) =>
            (owner.GetType().GetField(name, Private) ?? throw new InvalidOperationException($"{name} is gone: update the test")).GetValue(owner)!;
    }

    /// <summary>The match finder's numbering, moved with its entries.</summary>
    private sealed class LzWindow(Xz.Internal.LzWindow window)
    {
        public uint CyclicSize => window.CyclicSize;

        /// <summary>
        /// Moves the position numbering so that the current position becomes <paramref name="position"/>,
        /// every entry of the tables moved by as much, so that the distances stay: what a long life of
        /// inputs would have left. The numbering only moves up.
        /// </summary>
        public void MoveTo(uint position)
        {
            uint current = window.ReadPos + window.Offset;
            Assert.True(position >= current, $"the numbering only moves up: {current} to {position}");
            uint delta = position - current;
            window.Offset += delta;
            foreach (string name in (string[])["_hash", "_heads", "_son"])
            {
                uint[] table = (uint[])(typeof(Xz.Internal.LzWindow).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
                    ?? throw new InvalidOperationException($"{name} is gone: update the test")).GetValue(window)!;
                for (int i = 0; i < table.Length; i++)
                {
                    if (table[i] != 0)
                    {
                        table[i] += delta;
                    }
                }
            }
        }
    }
}
