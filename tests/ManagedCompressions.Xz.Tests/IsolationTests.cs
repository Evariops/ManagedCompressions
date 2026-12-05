using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using Xunit;
using static ManagedCompressions.Xz.Tests.NativeLzma;
using Stream = System.IO.Stream;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// What a decoder decoded before, and what the memory it was given held, have no bearing on what it
/// decodes next. <see cref="XzDecompressor"/> keeps LZMA's probabilities, allocated uninitialized, and
/// uses the caller's destination as its dictionary; <see cref="XzDecoder"/> and <see cref="LzmaDecoder"/>
/// keep a window, uninitialized too, and the parallel decoder rents its blocks' buffers from the shared
/// array pool; <see cref="XzStream"/> and <see cref="LzmaStream"/> take their decoder from a pool every
/// stream of the process shares. A file read after any history reads as a new decoder reads it, the
/// same verdict, error and content, and leaves the same bytes in its destination, past the content too.
/// </summary>
public sealed class IsolationTests
{
    private static readonly int Trials = TestBuild.Debug ? 80 : 240;

    /// <summary>
    /// Files liblzma writes, valid or broken, decoded whole into one destination: by a new decompressor
    /// made on memory dirtied with one byte, by one made on memory dirtied with another, and by one that
    /// decoded other files and refused one before: the same status, error, bytes taken and written, and
    /// the same whole destination.
    /// </summary>
    [Fact]
    public void XzDecompressor_decodes_alike_whatever_it_decoded_before()
    {
        var random = new Random(41_000);
        List<byte[]> files = XzFiles(random);
        var reused = new XzDecompressor();
        int differ = 0;
        string? first = null;
        for (int i = 0; i < Trials; i++)
        {
            byte[] file = random.Next(3) == 0 ? files[random.Next(files.Count)] : Mutate(random, files[random.Next(files.Count)]);
            int capacity = random.Next(4) == 0 ? random.Next(0, 70_000) : 1_000_000;
            var outcomes = new (string Label, byte[] Bytes)[3][];
            for (int run = 0; run < 3; run++)
            {
                XzDecompressor decompressor;
                if (run < 2)
                {
                    Dirt.Heap(run == 0 ? (byte)0x11 : (byte)0xEE);
                    decompressor = new XzDecompressor();
                }
                else
                {
                    decompressor = reused;
                    decompressor.Decompress(files[random.Next(files.Count)], new byte[1_000_000], out _, out _);
                    decompressor.Decompress(Mutate(random, files[random.Next(files.Count)]), new byte[1_000_000], out _, out _);
                }

                byte[] destination = Dirt.Filled(capacity);
                OperationStatus status = decompressor.Decompress(file, destination, out int consumed, out int written);
                outcomes[run] = [($"{status} {decompressor.LastError}, {consumed} in, {written} out", destination)];
            }

            Count(outcomes, ref differ, ref first, $"file {i}, into {capacity} bytes");
        }

        Assert.True(differ == 0, $"of {Trials} files, {differ} decoded otherwise; first: {first}");
    }

    /// <summary>
    /// The same files through <see cref="XzDecoder"/>, in pieces into destinations of random sizes, on
    /// one thread and on four: new on dirtied memory, and kept after a file decoded to its end, one
    /// abandoned half-way (its blocks still decoding, on four threads) and one refused, with the array
    /// pool filled with one byte then another. Then, on one thread, whole into one destination. On four,
    /// what a call gives out depends on which blocks the pool has decoded by then, as the remarks say, and
    /// so does the content before a refusal at the end of the input (a block whose sizes, corrupted,
    /// outrun the input among them): the same verdict, the same content for a file that decodes, and
    /// otherwise contents that are the start of one another.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void XzDecoder_decodes_alike_whatever_it_decoded_before(int degree)
    {
        var random = new Random(42_000 + degree);
        List<byte[]> files = XzFiles(random);
        var options = new XzDecompressionOptions { MaxDegreeOfParallelism = degree };
        var reused = new XzDecoder(options);
        int differ = 0;
        string? first = null;
        for (int i = 0; i < Trials; i++)
        {
            byte[] file = random.Next(3) == 0 ? files[random.Next(files.Count)] : Mutate(random, files[random.Next(files.Count)]);
            int seed = random.Next();
            int capacity = random.Next(4) == 0 ? random.Next(0, 70_000) : 1_000_000;
            var outcomes = new (string Label, byte[] Bytes)[3][];
            for (int run = 0; run < 3; run++)
            {
                XzDecoder decoder;
                if (run < 2)
                {
                    Dirt.Heap(run == 0 ? (byte)0x11 : (byte)0xEE);
                    decoder = new XzDecoder(options);
                }
                else
                {
                    decoder = reused;
                    Before(decoder, files, random);
                    Dirt.Poison(0x5A);
                }

                (string verdict, byte[] content) = Read(decoder, file, seed);
                decoder.Reset();
                if (degree > 1)
                {
                    // The error alone: how much input a call takes before it depends on the blocks in flight.
                    outcomes[run] = [($"in pieces: {verdict[..verdict.IndexOf(" at ", StringComparison.Ordinal)]}", content)];
                    continue;
                }

                byte[] destination = Dirt.Filled(capacity);
                OperationStatus status = decoder.Decompress(file, destination, out int consumed, out int written);
                outcomes[run] = [($"in pieces: {verdict}", content), ($"whole: {status} {decoder.LastError}, {consumed} in, {written} out", destination)];
                decoder.Reset();
            }

            Count(outcomes, ref differ, ref first, $"file {i}", startsAlike: degree > 1 && outcomes[0][0].Label != $"in pieces: {XzError.None}");
        }

        Assert.True(differ == 0, $"of {Trials} files, {differ} decoded otherwise; first: {first}");
    }

    /// <summary>
    /// <c>.lzma</c> files and raw LZMA1 and LZMA2, valid or broken, through <see cref="LzmaDecompressor"/>,
    /// <see cref="LzmaDecoder"/> and <see cref="LzmaRawDecoder"/>: new on dirtied memory, and kept after
    /// other files, one refused for a dictionary over its limit among them (liblzma reused a decoder
    /// after a failed allocation, GHSA-5qpq-xqfv-j9pg): the same verdicts and whole destinations.
    /// </summary>
    [Fact]
    public void Lzma_decoders_decode_alike_whatever_they_decoded_before()
    {
        var random = new Random(43_000);
        var limited = new XzDecompressionOptions { MaxDictionarySize = 1 << 20 };
        List<byte[]> files = LzmaFiles(random);
        byte[] tooLarge = LzmaDecompressorTests.Encode(Shapes.Make(random, 5000, 2), 6, LzmaDecompressorTests.Ending.Marker, 8u << 20);
        var reusedOneShot = new LzmaDecompressor();
        var reusedStream = new LzmaDecoder(limited);
        OptionsLzma raw = Preset(3);
        raw.DictSize = 1 << 20;
        byte[] lzma2Properties = [Xz.Internal.Lzma2Encoder.PropertiesByte(raw.DictSize)];
        var reusedRaw = new LzmaRawDecoder(LzmaRawFormat.Lzma2, lzma2Properties);
        int differ = 0;
        string? first = null;
        for (int i = 0; i < Trials; i++)
        {
            byte[] file = random.Next(3) == 0 ? files[random.Next(files.Count)] : Mutate(random, files[random.Next(files.Count)]);
            byte[] rawFile = Mutate(random, RawEncode(Shapes.Make(random, random.Next(0, 200_000), random.Next(Shapes.Count)), raw));
            int seed = random.Next();
            int capacity = random.Next(4) == 0 ? random.Next(0, 70_000) : 1_000_000;
            var outcomes = new (string Label, byte[] Bytes)[3][];
            for (int run = 0; run < 3; run++)
            {
                LzmaDecompressor oneShot;
                LzmaDecoder stream;
                LzmaRawDecoder rawDecoder;
                if (run < 2)
                {
                    Dirt.Heap(run == 0 ? (byte)0x11 : (byte)0xEE);
                    oneShot = new LzmaDecompressor();
                    stream = new LzmaDecoder(limited);
                    rawDecoder = new LzmaRawDecoder(LzmaRawFormat.Lzma2, lzma2Properties);
                }
                else
                {
                    oneShot = reusedOneShot;
                    stream = reusedStream;
                    rawDecoder = reusedRaw;
                    byte[] other = files[random.Next(files.Count)];
                    oneShot.Decompress(other, new byte[1_000_000], out _, out _);
                    stream.Reset();
                    LzmaDecoderTests.Decode(stream, other, random);
                    stream.Reset();
                    Assert.Equal(OperationStatus.InvalidData, stream.Decompress(tooLarge, new byte[100_000], out _, out _));
                    Assert.Equal(XzError.DictionaryTooLarge, stream.LastError);
                    rawDecoder.Reset();
                    rawDecoder.Decompress(RawEncode(Shapes.Make(random, 300_000, 3), raw), new byte[300_000], out _, out _);
                }

                byte[] whole = Dirt.Filled(capacity);
                OperationStatus status = oneShot.Decompress(file, whole, out int consumed, out int written);
                stream.Reset();
                (string verdict, byte[] content) = ReadLzma(stream, file, seed);
                rawDecoder.Reset();
                byte[] rawDestination = Dirt.Filled(capacity);
                OperationStatus rawStatus = rawDecoder.Decompress(rawFile, rawDestination, out int rawConsumed, out int rawWritten);
                outcomes[run] = [($"LzmaDecompressor: {status} {oneShot.LastError}, {consumed} in, {written} out", whole), ($"LzmaDecoder: {verdict}", content), ($"LzmaRawDecoder: {rawStatus} {rawDecoder.LastError}, {rawConsumed} in, {rawWritten} out", rawDestination)];
            }

            Count(outcomes, ref differ, ref first, $"file {i}");
        }

        Assert.True(differ == 0, $"of {Trials} files, {differ} decoded otherwise; first: {first}");
    }

    /// <summary>
    /// <c>.lzma</c> files, valid or broken, whole into a destination smaller than their content, through
    /// a new <see cref="LzmaDecoder"/> on dirtied memory and one whose window grew past a new one's on a
    /// megabyte of content before: the same status, bytes taken and written, verdict at the input's end,
    /// and whole destination. A call decodes
    /// into its window ahead of the destination, as far as a stretch that ends where a new window's
    /// would, whatever room the window has (libFuzzer's
    /// <c>regressions/isolation-decompress/lzma-stretch-past-the-destination</c>).
    /// </summary>
    [Fact]
    public void LzmaDecoder_takes_alike_into_a_destination_too_small()
    {
        var random = new Random(43_500);
        byte[] large = LzmaDecompressorTests.Encode(Shapes.Make(random, 1 << 20, 0), 3, LzmaDecompressorTests.Ending.Marker);
        var files = new List<byte[]>();
        foreach (LzmaDecompressorTests.Ending ending in Enum.GetValues<LzmaDecompressorTests.Ending>())
        {
            files.Add(LzmaDecompressorTests.Encode(Shapes.Make(random, 400_000, 2), random.Next(0, 7), ending));
            files.Add(LzmaDecompressorTests.Encode(Shapes.Make(random, 150_000, random.Next(Shapes.Count)), random.Next(0, 7), ending));
        }

        var reused = new LzmaDecoder();
        int differ = 0;
        string? first = null;
        for (int i = 0; i < Trials / 4; i++)
        {
            byte[] file = random.Next(3) == 0 ? files[random.Next(files.Count)] : Mutate(random, files[random.Next(files.Count)]);
            int capacity = random.Next(1, 300_000);
            var outcomes = new (string Label, byte[] Bytes)[3][];
            for (int run = 0; run < 3; run++)
            {
                LzmaDecoder decoder;
                if (run < 2)
                {
                    Dirt.Heap(run == 0 ? (byte)0x11 : (byte)0xEE);
                    decoder = new LzmaDecoder();
                }
                else
                {
                    decoder = reused;
                    decoder.Reset();
                    Assert.Equal(OperationStatus.Done, decoder.Decompress(large, new byte[(1 << 20) + 1], out _, out _));
                }

                decoder.Reset();
                byte[] destination = Dirt.Filled(capacity);
                OperationStatus status = decoder.Decompress(file, destination, out int consumed, out int written);
                outcomes[run] = [($"{status} {decoder.LastError} {decoder.EndOfInput()}, {consumed} in, {written} out", destination)];
            }

            Count(outcomes, ref differ, ref first, $"file {i}, into {capacity} bytes");
        }

        Assert.True(differ == 0, $"of {Trials / 4} files, {differ} decoded otherwise; first: {first}");
    }

    /// <summary>
    /// A block whose first LZMA2 chunk does not reset the dictionary: it would reach into whatever the
    /// window or the destination holds before it, another block's content, another file's, or the
    /// caller's bytes. liblzma refuses it; so do the decoders, new or after other files, whatever the
    /// chunk's kind, first block or second, one-shot, streamed, and raw.
    /// </summary>
    [Fact]
    public void A_block_that_keeps_the_dictionary_of_nothing_is_refused()
    {
        var random = new Random(44_000);
        byte[] earlier = XzSamples.Encode(Shapes.Make(random, 300_000, 2), 3, Check.None, 0, 0, XzSamples.Layout.OneShot, random);
        var oneShot = new XzDecompressor();
        var stream = new XzDecoder();
        int cases = 0;
        foreach (int shape in (int[])[0, 2, 3])
        {
            byte[] data = Shapes.Make(random, 150_000, shape);
            byte[] file = StreamEncodeInSteps(data, Preset(3), Check.None, [70_000, 40_000], NativeLzma.Action.FullFlush);
            foreach (int block in (int[])[0, 1])
            {
                int at = BlockData(file, block);
                foreach (byte control in Controls(file[at]))
                {
                    byte[] broken = (byte[])file.Clone();
                    broken[at] = control;
                    Ret oracle = StreamBufferDecode(broken, new byte[200_000], 0, out _, out _);
                    Assert.NotEqual(Ret.Ok, oracle);
                    oneShot.Decompress(earlier, new byte[300_000], out _, out _);
                    Assert.Equal(OperationStatus.InvalidData, new XzDecompressor().Decompress(broken, new byte[200_000], out _, out _));
                    Assert.Equal(OperationStatus.InvalidData, oneShot.Decompress(broken, new byte[200_000], out _, out _));
                    Assert.Equal(XzError.CorruptData, oneShot.LastError);
                    stream.Reset();
                    stream.Decompress(earlier, new byte[300_000], out _, out _);
                    stream.Reset();
                    Assert.Equal(OperationStatus.InvalidData, stream.Decompress(broken, new byte[200_000], out _, out _));
                    Assert.Equal(XzError.CorruptData, stream.LastError);
                    cases++;
                }
            }
        }

        Assert.True(cases >= 6);
    }

    /// <summary>
    /// Files, valid or broken, read in pieces of random sizes through an <see cref="XzStream"/> and an
    /// <see cref="LzmaStream"/> over the pool's decoder, after another stream read other content and one
    /// was dropped half-way, with the array pool filled with one byte then another: what a stream over a
    /// new decoder reads, and the same failure.
    /// </summary>
    [Fact]
    public void XzStream_and_LzmaStream_decompress_alike_whatever_the_pools_held()
    {
        var random = new Random(45_000);
        List<byte[]> xz = XzFiles(random);
        List<byte[]> lzma = LzmaFiles(random);
        byte[] earlierXz = XzSamples.Encode(Shapes.Make(random, 400_000, 2), 1, Check.Crc64, 0, 0, XzSamples.Layout.OneShot, random);
        byte[] earlierLzma = LzmaDecompressorTests.Encode(Shapes.Make(random, 400_000, 2), 1, LzmaDecompressorTests.Ending.Marker);
        int differ = 0;
        string? first = null;
        int trials = Trials / 2;
        for (int i = 0; i < trials; i++)
        {
            bool isXz = (i & 1) == 0;
            List<byte[]> files = isXz ? xz : lzma;
            byte[] file = random.Next(3) == 0 ? files[random.Next(files.Count)] : Mutate(random, files[random.Next(files.Count)]);
            int seed = random.Next();
            Func<Stream, Stream> pooled = isXz ? s => new XzStream(s, CompressionMode.Decompress) : s => new LzmaStream(s, CompressionMode.Decompress);
            (string Verdict, byte[] Content) expected = ReadStream(isXz ? s => new XzStream(s, new XzDecoder()) : s => new LzmaStream(s, new LzmaDecoder()), file, seed);
            foreach (byte fill in (byte[])[0x11, 0xEE])
            {
                byte[] earlier = isXz ? earlierXz : earlierLzma;
                ReadStream(pooled, earlier, seed);
                using (Stream dropped = pooled(new MemoryStream(earlier)))
                {
                    dropped.ReadExactly(new byte[random.Next(1, 300_000)]);
                }

                Dirt.Poison(fill);
                (string Verdict, byte[] Content) actual = ReadStream(pooled, file, seed);
                if (actual.Verdict != expected.Verdict || !actual.Content.AsSpan().SequenceEqual(expected.Content))
                {
                    differ++;
                    first ??= $"{(isXz ? "xz" : "lzma")} file {i}, pool filled with {fill:X2}: {actual.Verdict}, {actual.Content.Length} bytes; a new decoder: {expected.Verdict}, {expected.Content.Length} bytes";
                }
            }
        }

        Assert.True(differ == 0, $"of {trials} files, {differ} read otherwise; first: {first}");
    }

    /// <summary>
    /// <see cref="XzDecompressor.DecompressAsync"/> on files of many blocks, its workers kept: after other
    /// files, after one refused and one into a destination too small, with the array pool filled with one
    /// byte then another, the content and the whole destination a new decompressor writes.
    /// </summary>
    [Fact]
    public async Task DecompressAsync_decodes_alike_whatever_its_workers_decoded_before()
    {
        var random = new Random(46_000);
        var reused = new XzDecompressor();
        foreach (int shape in (int[])[0, 2, 3])
        {
            byte[] content = Shapes.Make(random, 1_300_000, shape);
            byte[] file = StreamEncodeMt(content, Preset(1), Check.Crc32, 2, 100_000);
            byte[] expected = Dirt.Filled(content.Length + 100);
            Assert.Equal(content.Length, await new XzDecompressor().DecompressAsync(file, expected, 4, TestContext.Current.CancellationToken));
            foreach (byte fill in (byte[])[0x11, 0xEE])
            {
                byte[] other = StreamEncodeMt(Shapes.Make(random, 1_300_000, 2), Preset(1), Check.Crc64, 2, 80_000);
                await reused.DecompressAsync(other, new byte[1_400_000], 4, TestContext.Current.CancellationToken);
                byte[] broken = (byte[])other.Clone();
                broken[other.Length / 2] ^= 0x10;
                await Assert.ThrowsAsync<InvalidDataException>(async () => await reused.DecompressAsync(broken, new byte[1_400_000], 4, TestContext.Current.CancellationToken));
                await Assert.ThrowsAsync<ArgumentException>(async () => await reused.DecompressAsync(other, new byte[500_000], 4, TestContext.Current.CancellationToken));
                Dirt.Poison(fill);
                byte[] actual = Dirt.Filled(content.Length + 100);
                Assert.Equal(content.Length, await reused.DecompressAsync(file, actual, 4, TestContext.Current.CancellationToken));
                Assert.True(expected.AsSpan().SequenceEqual(actual), $"shape {shape}, pool filled with {fill:X2}: the destinations differ");
            }
        }
    }

    /// <summary>liblzma's <c>.xz</c> files: every layout, filters and checks, several presets and sizes, concatenated streams.</summary>
    internal static List<byte[]> XzFiles(Random random)
    {
        var files = new List<byte[]>();
        foreach (int size in (int[])[0, 1, 1000, 70_000, 300_000])
        {
            foreach (XzSamples.Layout layout in Enum.GetValues<XzSamples.Layout>())
            {
                ulong filter = random.Next(3) == 0 ? XzSamples.Filters[random.Next(XzSamples.Filters.Length)] : 0;
                byte[] data = Shapes.Make(random, size, random.Next(Shapes.Count));
                files.Add(XzSamples.Encode(data, random.Next(0, 7), XzSamples.Checks[random.Next(XzSamples.Checks.Length)], filter, XzSamples.Option(filter, random), layout, random));
            }
        }

        files.Add(XzSamples.Concatenate(random, files[3], files[7], files[12]));
        return files;
    }

    /// <summary>liblzma's <c>.lzma</c> files, ended each way, several presets and sizes.</summary>
    internal static List<byte[]> LzmaFiles(Random random)
    {
        var files = new List<byte[]>();
        foreach (int size in (int[])[0, 1, 1000, 70_000, 300_000])
        {
            foreach (LzmaDecompressorTests.Ending ending in Enum.GetValues<LzmaDecompressorTests.Ending>())
            {
                files.Add(LzmaDecompressorTests.Encode(Shapes.Make(random, size, random.Next(Shapes.Count)), random.Next(0, 7), ending));
            }
        }

        return files;
    }

    /// <summary>The file as it is, or with bits flipped, mostly near its start and end, its end cut, or a range repeated.</summary>
    internal static byte[] Mutate(Random random, byte[] file)
    {
        byte[] mutated = (byte[])file.Clone();
        switch (random.Next(4))
        {
            case 0:
                Array.Resize(ref mutated, random.Next(mutated.Length + 1));
                break;
            case 1 when mutated.Length > 8:
                int at = random.Next(mutated.Length - 4);
                int length = random.Next(1, Math.Min(64, mutated.Length - at));
                mutated = [.. mutated.AsSpan(0, at + length), .. mutated.AsSpan(at)];
                break;
            default:
                for (int m = random.Next(1, 4); m > 0 && mutated.Length > 0; m--)
                {
                    int bit = random.Next(3) switch
                    {
                        0 => random.Next(Math.Min(mutated.Length, 32)),
                        1 => Math.Max(0, mutated.Length - 1 - random.Next(Math.Min(mutated.Length, 64))),
                        _ => random.Next(mutated.Length),
                    };
                    mutated[bit] ^= (byte)(1 << random.Next(8));
                }

                break;
        }

        return mutated;
    }

    /// <summary>
    /// The offset of the first byte of block <paramref name="index"/>'s data, past its header, in a file
    /// of one stream: the blocks' unpadded sizes read from the index, which the footer locates.
    /// </summary>
    private static int BlockData(byte[] file, int index)
    {
        int indexStart = file.Length - 12 - (int)((BitConverter.ToUInt32(file, file.Length - 8) + 1) * 4);
        int at = indexStart + 1;
        ulong records = Varint(file, ref at);
        Assert.InRange((ulong)index, 0UL, records - 1);
        int block = 12;
        for (int i = 0; i < index; i++)
        {
            ulong unpadded = Varint(file, ref at);
            Varint(file, ref at);
            block += (int)((unpadded + 3) & ~3UL);
        }

        return block + ((file[block] + 1) * 4);

        static ulong Varint(byte[] bytes, ref int at)
        {
            ulong value = 0;
            for (int shift = 0; ; shift += 7)
            {
                byte b = bytes[at++];
                value |= (ulong)(b & 0x7F) << shift;
                if (b < 0x80)
                {
                    return value;
                }
            }
        }
    }

    /// <summary>Controls of a first chunk that keep the dictionary: an LZMA chunk with each lesser reset, an uncompressed chunk without one.</summary>
    private static byte[] Controls(byte control) => control >= 0x80
        ? [(byte)((control & 0x9F) | 0x00), (byte)((control & 0x9F) | 0x20), (byte)((control & 0x9F) | 0x40)]
        : [0x02];

    /// <summary>
    /// Each run's outcome, part by part, against the first run's: a new decoder's on memory dirtied with
    /// one byte. <paramref name="startsAlike"/>: the bytes need only be the start of one another.
    /// </summary>
    private static void Count((string Label, byte[] Bytes)[][] outcomes, ref int differ, ref string? first, string name, bool startsAlike = false)
    {
        for (int run = 1; run < 3; run++)
        {
            for (int part = 0; part < outcomes[0].Length; part++)
            {
                (string label, byte[] bytes) = outcomes[run][part];
                (string expectedLabel, byte[] expected) = outcomes[0][part];
                int common = bytes.AsSpan().CommonPrefixLength(expected);
                bool alike = startsAlike ? common == Math.Min(bytes.Length, expected.Length) : bytes.AsSpan().SequenceEqual(expected);
                if (label != expectedLabel || !alike)
                {
                    differ++;
                    int at = bytes.AsSpan().CommonPrefixLength(expected);
                    first ??= $"{name}, {(run == 1 ? "another dirtied memory" : "a reused decoder")}: \"{label}\", {bytes.Length} bytes; a new decoder: \"{expectedLabel}\", {expected.Length} bytes; first difference at {at}";
                    break;
                }
            }
        }
    }

    /// <summary>What a decoder kept from caller to caller may have done before: a file read to its end, one abandoned half-way, one refused.</summary>
    private static void Before(XzDecoder decoder, List<byte[]> files, Random random)
    {
        byte[] scratch = new byte[1_000_000];
        decoder.Reset();
        decoder.Decompress(files[random.Next(files.Count)], scratch, out _, out _);
        decoder.Reset();
        byte[] half = files[^2];
        decoder.Decompress(half.AsSpan(0, random.Next(half.Length)), scratch.AsSpan(0, random.Next(1, 100_000)), out _, out _);
        decoder.Reset();
        decoder.Decompress(Mutate(random, files[random.Next(files.Count)]), scratch, out _, out _);
        decoder.Reset();
    }

    /// <summary>The file through <paramref name="decoder"/>, in pieces and into destinations of the sizes <paramref name="seed"/> draws: how it ended, and what it read.</summary>
    private static (string Verdict, byte[] Content) Read(XzDecoder decoder, byte[] file, int seed)
    {
        var random = new Random(seed);
        var content = new List<byte>();
        int position = 0;
        while (content.Count < 4 << 20)
        {
            int take = Math.Min(file.Length - position, random.Next(4) == 0 ? random.Next(1, 16) : random.Next(16, 300_000));
            byte[] room = Dirt.Filled(random.Next(4) == 0 ? random.Next(1, 16) : random.Next(16, 300_000));
            OperationStatus status = decoder.Decompress(file.AsSpan(position, take), room, out int consumed, out int written);
            position += consumed;
            content.AddRange(room.AsSpan(0, written));
            if (status == OperationStatus.InvalidData)
            {
                return ($"{decoder.LastError} at {position}", [.. content]);
            }

            if (position == file.Length && status is OperationStatus.Done or OperationStatus.NeedMoreData)
            {
                return ($"{decoder.EndOfInput()} at {position}", [.. content]);
            }
        }

        return ("capped", [.. content]);
    }

    /// <summary>The <c>.lzma</c> file through <paramref name="decoder"/>, in pieces and into destinations of the sizes <paramref name="seed"/> draws.</summary>
    private static (string Verdict, byte[] Content) ReadLzma(LzmaDecoder decoder, byte[] file, int seed)
    {
        var random = new Random(seed);
        var content = new List<byte>();
        int position = 0;
        int idle = 0;
        while (content.Count < 4 << 20 && idle < 3)
        {
            int take = Math.Min(file.Length - position, random.Next(4) == 0 ? random.Next(1, 16) : random.Next(16, 300_000));
            byte[] room = Dirt.Filled(random.Next(4) == 0 ? random.Next(1, 16) : random.Next(16, 300_000));
            OperationStatus status = decoder.Decompress(file.AsSpan(position, take), room, out int consumed, out int written);
            position += consumed;
            content.AddRange(room.AsSpan(0, written));
            idle = consumed == 0 && written == 0 ? idle + 1 : 0;
            if (status == OperationStatus.InvalidData || (position == file.Length && status is OperationStatus.Done or OperationStatus.NeedMoreData))
            {
                return ($"{status} {decoder.LastError} {decoder.EndOfInput()} at {position}", [.. content]);
            }
        }

        return ("capped", [.. content]);
    }

    /// <summary>The file through a stream <paramref name="open"/> makes, read in pieces of the sizes <paramref name="seed"/> draws.</summary>
    private static (string Verdict, byte[] Content) ReadStream(Func<Stream, Stream> open, byte[] file, int seed)
    {
        var random = new Random(seed);
        var content = new ArrayBufferWriter<byte>();
        using Stream stream = open(new MemoryStream(file));
        try
        {
            while (content.WrittenCount < 4 << 20)
            {
                int room = random.Next(4) == 0 ? random.Next(1, 16) : random.Next(16, 70_000);
                int read = stream.Read(content.GetSpan(room)[..room]);
                if (read == 0)
                {
                    return ("end", content.WrittenSpan.ToArray());
                }

                content.Advance(read);
            }

            return ("capped", content.WrittenSpan.ToArray());
        }
        catch (InvalidDataException e)
        {
            return (e.Message, content.WrittenSpan.ToArray());
        }
    }
}
