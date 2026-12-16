using System;
using System.Buffers;
using System.Collections.Generic;
using ManagedCompressions.Xz;
using ManagedCompressions.Xz.Tests;
using ManagedCompressions.Zstd.Tests.Support;

namespace ManagedCompressions.Fuzz;

/// <summary>
/// ManagedCompressions.Xz against liblzma 5.8.4 (liblzma_ref). The source and the destination lie
/// against inaccessible pages, so one byte read or written past either end faults.
/// </summary>
internal static class XzTargets
{
    private const int MaxContent = 1 << 23;

    private static readonly GuardedBuffer Source = new(1 << 22);
    private static readonly GuardedBuffer Destination = new(MaxContent + 64);
    private static readonly XzDecompressor Decompressor = new() { InlineJobs = true };
    private static readonly XzDecompressor Unchecked = new(new XzDecompressionOptions { IgnoreChecks = true }) { InlineJobs = true };
    private static readonly byte[] AsyncSource = new byte[1 << 22];
    private static readonly byte[] AsyncDestination = new byte[MaxContent + 64];

    /// <summary>
    /// <c>[flags][file]</c>. Flags: bits 0 and 1, the destination: room to spare for the content
    /// liblzma decodes, exactly its size, a byte less, or (bits 3 to 7) a multiple of 997 bytes; bit
    /// 2, the checks not verified (by both).
    /// </summary>
    /// <remarks>
    /// The decompressor must return a status, consume and write nothing unless it decodes the file,
    /// and give the verdict of <c>lzma_stream_decoder</c> with <c>LZMA_CONCATENATED</c>, given the
    /// whole file, with its content; into less room, the verdict of <c>lzma_stream_buffer_decode</c>
    /// given as much. Out of room in a block with a branch filter, liblzma decodes on into the filter's
    /// buffer, up to 32 bytes, and may find the data invalid there, where the decompressor, which stops
    /// at the destination's end, finds no room. At the block's declared size too: see
    /// <see cref="BranchFilterHidesOverrun"/>.
    /// </remarks>
    public static void Decompress(ReadOnlySpan<byte> input)
    {
        if (input.IsEmpty)
        {
            return;
        }

        int flags = input[0];
        ReadOnlySpan<byte> file = input[1..];
        if (file.Length > Source.Capacity)
        {
            return;
        }

        bool ignoreChecks = (flags & 4) != 0;
        uint oracleFlags = NativeLzma.Concatenated | (ignoreChecks ? NativeLzma.IgnoreCheck : 0);
        NativeLzma.Ret oracle = NativeLzma.StreamDecode(file, oracleFlags, out byte[] content, maxContent: MaxContent);
        if (oracle == NativeLzma.Ret.MemError)
        {
            return;
        }

        int room = (flags & 3) switch
        {
            0 => content.Length + 64,
            1 => content.Length,
            2 => Math.Max(0, content.Length - 1),
            _ => (flags >> 3) * 997,
        };

        Span<byte> src = Source.AtEnd(file.Length);
        file.CopyTo(src);
        Span<byte> dst = Destination.AtEnd(room);
        XzDecompressor decompressor = ignoreChecks ? Unchecked : Decompressor;
        OperationStatus status = decompressor.Decompress(src, dst, out int consumed, out int written);
        XzError error = decompressor.LastError;
        if (status == OperationStatus.Done ? consumed != file.Length || written > room : consumed != 0 || written != 0)
        {
            throw new FuzzFailure($"{status} ({error}): consumed {consumed} of {file.Length}, wrote {written} into {room}");
        }

        bool branchFilter = decompressor.LastBlockHasBranchFilter;
        CheckAsync(decompressor, file, room, status, written, dst);

        if (room >= content.Length + 64)
        {
            if (XzVerdict.Kind(error) != oracle
                && !BranchFilterHidesOverrun(oracle, error, file, decompressor.LastBlockStart, decompressor.LastBlockCheck))
            {
                throw new FuzzFailure($"liblzma says {oracle}; the decompressor {status} ({error})");
            }

            if (status == OperationStatus.Done && !dst[..written].SequenceEqual(content))
            {
                throw new FuzzFailure($"the content differs: {written} bytes, liblzma's {content.Length}");
            }

            return;
        }

        NativeLzma.Ret buffer = NativeLzma.StreamBufferDecode(file, new byte[room], oracleFlags, out _, out _);
        if (!XzVerdict.SameAsBuffer(buffer, error)
            && !(error == XzError.DestinationTooSmall && buffer == NativeLzma.Ret.DataError && branchFilter))
        {
            throw new FuzzFailure($"into {room} bytes of room, liblzma says {buffer}; the decompressor {status} ({error})");
        }
    }

    /// <summary>
    /// Whether the decoder's <see cref="XzError.BlockSizeMismatch"/>, where liblzma finds the file cut
    /// short, is the verdict of liblzma's block decoder on the block at <paramref name="blockStart"/>
    /// without its branch filters: <see cref="NativeLzma.Ret.DataError"/>.
    /// </summary>
    /// <remarks>
    /// Once a block's output reaches its declared uncompressed size, liblzma's branch filter decodes
    /// on into its buffer, up to 32 bytes, past that size: there it may take the rest of the input and
    /// hold back the bytes it cannot convert yet, so that the block falls short of its size where the
    /// input ends, cut short to liblzma. The data goes past the declared size: no more input could make
    /// the block valid, and the decoders, which stop LZMA2 at that size with input left, refuse it
    /// (<c>branch-filter-past-the-block-size</c> in <c>regressions/xz-decompress</c> and
    /// <c>regressions/xz-stream-decompress</c>).
    /// </remarks>
    internal static bool BranchFilterHidesOverrun(NativeLzma.Ret oracle, XzError error, ReadOnlySpan<byte> file, long blockStart, int check) =>
        oracle == NativeLzma.Ret.BufError
        && error == XzError.BlockSizeMismatch
        && blockStart < file.Length
        && NativeLzma.BlockDecodeWithoutBranchFilters(file[(int)blockStart..], check) == NativeLzma.Ret.DataError;

    /// <summary>
    /// <see cref="XzDecompressor.DecompressAsync"/>, the blocks it leaves to workers decoded inline:
    /// <see cref="XzDecompressor.Decompress"/>'s verdict, and its content.
    /// </summary>
    private static void CheckAsync(XzDecompressor decompressor, ReadOnlySpan<byte> file, int room, OperationStatus status, int written, ReadOnlySpan<byte> content)
    {
        XzError error = decompressor.LastError;
        file.CopyTo(AsyncSource);
        int result;
        try
        {
            result = decompressor.DecompressAsync(AsyncSource.AsMemory(0, file.Length), AsyncDestination.AsMemory(0, room), 4).AsTask().GetAwaiter().GetResult();
        }
        catch (Exception e) when (e is System.IO.InvalidDataException or ArgumentException)
        {
            result = -1;
        }

        if (decompressor.LastError != error || (result >= 0) != (status == OperationStatus.Done)
            || (result >= 0 && (result != written || !AsyncDestination.AsSpan(0, written).SequenceEqual(content[..written]))))
        {
            throw new FuzzFailure($"DecompressAsync: {result} ({decompressor.LastError}); Decompress: {status} ({error}), {written} bytes");
        }
    }

    public static IEnumerable<byte[]> DecompressSeeds()
    {
        var random = new Random(42);
        for (int f = 0; f < XzSamples.Filters.Length; f++)
        {
            ulong filter = XzSamples.Filters[f];
            for (int layout = 0; layout < 4; layout++)
            {
                byte[] data = Shapes.Make(random, random.Next(30_000), filter == 0 ? random.Next(Shapes.Count) : 8);
                byte[] file = XzSamples.Encode(data, random.Next(4), XzSamples.Checks[random.Next(4)], filter, XzSamples.Option(filter, random), (XzSamples.Layout)layout, random);
                yield return [(byte)random.Next(256), .. file];
            }
        }

        byte[] small = XzSamples.Encode(Shapes.Make(random, 2_000, 2), 6, NativeLzma.Check.Crc64, 0, 0, XzSamples.Layout.OneShot, random);
        yield return [0, .. XzSamples.Concatenate(random, small, small)];
        yield return [0, .. XzSamples.Encode([], 0, NativeLzma.Check.None, 0, 0, XzSamples.Layout.OneShot, random)];
    }
}

/// <summary>ManagedCompressions.Xz's streaming decoder against liblzma 5.8.4's streaming decoder.</summary>
internal static class XzStreamTargets
{
    private const int MaxContent = 1 << 23;

    private static readonly GuardedBuffer Source = new(1 << 22);
    private static readonly GuardedBuffer Destination = new(1 << 17);
    private static readonly XzDecoder Decoder = new();
    private static readonly XzDecoder Unchecked = new(new XzDecompressionOptions { IgnoreChecks = true });
    private static readonly XzDecoder Parallel = new(new XzDecompressionOptions { MaxDegreeOfParallelism = 2, MaxParallelMemory = 1 << 16 }) { InlineJobs = true };
    private static readonly XzDecoder ParallelUnchecked = new(new XzDecompressionOptions { IgnoreChecks = true, MaxDegreeOfParallelism = 2, MaxParallelMemory = 1 << 16 }) { InlineJobs = true };
    private static readonly System.IO.MemoryStream Content = new();

    /// <summary>
    /// <c>[flags][seed][file]</c>. Flags: bit 0, the checks not verified (by both); bit 1, the decoder on
    /// several threads (its blocks decoded in line, in order, so that the coverage stays readable), the
    /// blocks with both sizes left to workers, those over 64 KiB with their content decoded on the calling
    /// thread. The seed draws the pieces the file arrives in, from a byte to all of it, and the
    /// destinations, from nothing to 128 KiB.
    /// </summary>
    /// <remarks>
    /// <see cref="XzDecoder"/>, reused after <see cref="XzDecoder.Reset"/>: every call within its spans,
    /// taking the whole piece when it needs more, filling the destination when it lacks room; at the end of
    /// the input, the verdict and the content of liblzma's <c>lzma_stream_decoder</c> with
    /// <c>LZMA_CONCATENATED</c>, given the whole file with <c>LZMA_FINISH</c>, but for a block whose
    /// branch filter hides how far its data goes (<see cref="XzTargets.BranchFilterHidesOverrun"/>).
    /// </remarks>
    public static void Decompress(ReadOnlySpan<byte> input)
    {
        if (input.Length < 2)
        {
            return;
        }

        bool ignoreChecks = (input[0] & 1) != 0;
        var random = new Random(input[1]);
        ReadOnlySpan<byte> file = input[2..];
        if (file.Length > Source.Capacity)
        {
            return;
        }

        uint flags = NativeLzma.Concatenated | (ignoreChecks ? NativeLzma.IgnoreCheck : 0);
        NativeLzma.Ret oracle = NativeLzma.StreamDecode(file, flags, out byte[] expected, maxContent: MaxContent);
        if (oracle == NativeLzma.Ret.MemError)
        {
            return;
        }

        bool parallel = (input[0] & 2) != 0;
        XzDecoder decoder = parallel ? (ignoreChecks ? ParallelUnchecked : Parallel) : ignoreChecks ? Unchecked : Decoder;
        decoder.Reset();
        Content.SetLength(0);
        int position = 0;
        XzError error;

        // Its own draws, so that the seed's pieces and rooms are those of the inputs kept before.
        var empty = new Random(input[1]);
        while (true)
        {
            int piece = Math.Min(file.Length - position, random.Next(4) switch { 0 => 1, 1 => random.Next(1, 40), 2 => random.Next(1, 70_000), _ => file.Length });
            int room = random.Next(4) switch { 0 => random.Next(0, 2), 1 => random.Next(0, 100), 2 => random.Next(0, 70_000), _ => Destination.Capacity };
            Span<byte> src = Verdicts.OrDefault(Source.AtEnd(piece), empty);
            file.Slice(position, piece).CopyTo(src);
            Span<byte> dst = Verdicts.OrDefault(Destination.AtEnd(room), empty);
            OperationStatus status = decoder.Decompress(src, dst, out int consumed, out int written);
            if (consumed < 0 || consumed > piece || written < 0 || written > room
                || (status == OperationStatus.NeedMoreData && consumed != piece)
                || (status == OperationStatus.DestinationTooSmall && written != room))
            {
                throw new FuzzFailure($"{status}: consumed {consumed} of {piece}, wrote {written} into {room}");
            }

            position += consumed;
            Content.Write(dst[..written]);
            if (Content.Length > MaxContent + (1 << 17))
            {
                throw new FuzzFailure($"more content than liblzma's {expected.Length} bytes");
            }

            if (status == OperationStatus.InvalidData)
            {
                error = decoder.LastError;
                break;
            }

            if (position == file.Length && status is OperationStatus.Done or OperationStatus.NeedMoreData)
            {
                error = decoder.EndOfInput();
                break;
            }
        }

        if (XzVerdict.Kind(error) != oracle
            && !XzTargets.BranchFilterHidesOverrun(oracle, error, file, decoder.LastBlockStart, decoder.LastBlockCheck))
        {
            throw new FuzzFailure($"liblzma says {oracle}; the decoder {error}");
        }

        if (error == XzError.None && !Content.GetBuffer().AsSpan(0, (int)Content.Length).SequenceEqual(expected))
        {
            throw new FuzzFailure($"the content differs: {Content.Length} bytes, liblzma's {expected.Length}");
        }

        // Asked again, the decoder gives the same verdict; once it has refused, it refuses every call.
        if (decoder.EndOfInput() is var again && again != error)
        {
            throw new FuzzFailure($"the end of the input asked again: {again}, then {error}");
        }

        if (error != XzError.None)
        {
            Verdicts.RefusesAgain(decoder.Decompress, file[Math.Min(position, file.Length)..], Destination.AtEnd(empty.Next(0, 300)), "XzDecoder");
        }
    }

    public static IEnumerable<byte[]> DecompressSeeds()
    {
        var random = new Random(43);
        foreach (byte[] seed in XzTargets.DecompressSeeds())
        {
            yield return [(byte)random.Next(4), (byte)random.Next(256), .. seed.AsSpan(1)];
        }
    }
}

/// <summary>ManagedCompressions.Xz's compressor against liblzma 5.8.4's.</summary>
internal static class XzCompressTargets
{
    private static readonly XzCompressor?[] Compressors = new XzCompressor?[20];
    private static readonly NativeLzma.Check[] CompressorChecks = new NativeLzma.Check[20];

    private static XzCompressor Cache(int slot, XzCompressor compressor, NativeLzma.Check check)
    {
        Compressors[slot] = compressor;
        CompressorChecks[slot] = check;
        return compressor;
    }
    private static readonly XzDecompressor Decompressor = new();
    private static readonly byte[] Output = new byte[(int)XzCompressor.GetMaxCompressedLength(1 << 16)];
    private static readonly byte[] Content = new byte[1 << 16];

    /// <summary>
    /// <c>[preset][check][options][content]</c>. Preset: 0 to 9, bit 4 extreme. Check: none, CRC32,
    /// CRC64, SHA-256. Options: 0 for the preset's; otherwise lc, lp and pb, the match finder, the nice
    /// length, the depth and a dictionary of 4 KiB to 1 MiB drawn from the byte.
    /// </summary>
    /// <remarks>
    /// The compressor writes <c>lzma_stream_buffer_encode</c>'s bytes, and they decode back; the preset
    /// compressors are reused from input to input.
    /// </remarks>
    public static void Compress(ReadOnlySpan<byte> input)
    {
        if (input.Length < 3)
        {
            return;
        }

        int preset = input[0] & 0x0F;
        if (preset > 9)
        {
            return;
        }

        bool extreme = (input[0] & 0x10) != 0;
        var check = (NativeLzma.Check)XzSamples.Checks[input[1] & 3];
        int choice = input[2];
        ReadOnlySpan<byte> content = input[3..];
        if (content.Length > Content.Length)
        {
            return;
        }

        NativeLzma.OptionsLzma native = NativeLzma.Preset((uint)preset | (extreme ? NativeLzma.PresetExtreme : 0));
        XzCompressor compressor;
        if (choice == 0)
        {
            int key = (preset * 2) + (extreme ? 1 : 0);
            compressor = Compressors[key] is { } cached && CompressorChecks[key] == check
                ? cached
                : Cache(key, new XzCompressor(new XzCompressionOptions { Preset = preset, Extreme = extreme, Check = (XzCheck)check }), check);
        }
        else
        {
            var random = new Random(choice);
            var options = LzmaOptions.FromPreset(preset, extreme);
            int lc = random.Next(5);
            options.LiteralContextBits = lc;
            options.LiteralPositionBits = random.Next(5 - lc);
            options.PositionBits = random.Next(5);
            options.MatchFinder = (LzmaMatchFinder)new[] { 0x03, 0x04, 0x12, 0x13, 0x14 }[random.Next(5)];
            options.NiceLength = random.Next(2, 274);
            options.Depth = random.Next(3) == 0 ? 0 : random.Next(1, 200);
            options.DictionarySize = 1 << random.Next(12, 21);
            native.Lc = (uint)options.LiteralContextBits;
            native.Lp = (uint)options.LiteralPositionBits;
            native.Pb = (uint)options.PositionBits;
            native.MatchFinder = (int)options.MatchFinder;
            native.NiceLen = (uint)options.NiceLength;
            native.Depth = (uint)options.Depth;
            native.DictSize = (uint)options.DictionarySize;
            compressor = new XzCompressor(new XzCompressionOptions { Lzma2 = options, Check = (XzCheck)check });
        }

        byte[] expected = NativeLzma.StreamEncode(content, native, check);
        if (compressor.Compress(content, Output, out int consumed, out int written) != OperationStatus.Done || consumed != content.Length)
        {
            throw new FuzzFailure("the compressor did not finish");
        }

        if (!Output.AsSpan(0, written).SequenceEqual(expected))
        {
            int first = Output.AsSpan(0, Math.Min(written, expected.Length)).CommonPrefixLength(expected);
            throw new FuzzFailure($"{written} bytes, liblzma's {expected.Length}; first difference at {first}");
        }

        if (Decompressor.Decompress(Output.AsSpan(0, written), Content, out _, out int decoded) != OperationStatus.Done
            || !Content.AsSpan(0, decoded).SequenceEqual(content))
        {
            throw new FuzzFailure($"it does not decode back: {Decompressor.LastError}");
        }
    }

    public static IEnumerable<byte[]> CompressSeeds()
    {
        var random = new Random(44);
        for (int i = 0; i < 24; i++)
        {
            byte[] content = Shapes.Make(random, random.Next(1, 20_000), random.Next(Shapes.Count));
            yield return [(byte)(random.Next(10) | (random.Next(4) == 0 ? 0x10 : 0)), (byte)random.Next(4), (byte)(random.Next(2) == 0 ? 0 : random.Next(256)), .. content];
        }
    }
}

/// <summary>ManagedCompressions.Xz's streaming encoder against liblzma 5.8.4's.</summary>
internal static class XzStreamCompressTargets
{
    private static readonly XzDecompressor Decompressor = new();
    private static readonly byte[] Content = new byte[1 << 16];
    private static readonly byte[] Buffer = new byte[1 << 17];

    /// <summary>
    /// <c>[preset][check and action][seed][content]</c>. Preset: 0 to 9. Check: bits 0 and 1; the action
    /// between pieces, bits 2 and 3: none, a sync flush, a block flush. The seed draws the pieces and the
    /// destinations, from a byte to 128 KiB.
    /// </summary>
    /// <remarks>
    /// <see cref="XzEncoder"/> given the pieces, each followed by the action, then the end, writes the bytes
    /// of <c>lzma_stream_encoder</c> given the same; they decode back.
    /// </remarks>
    public static unsafe void Compress(ReadOnlySpan<byte> input)
    {
        if (input.Length < 3 || (input[0] & 0x0F) > 9 || ((input[1] >> 2) & 3) == 3)
        {
            return;
        }

        int preset = input[0] & 0x0F;
        var check = XzSamples.Checks[input[1] & 3];
        int between = (input[1] >> 2) & 3;
        var random = new Random(input[2]);
        byte[] content = input[3..].ToArray();
        if (content.Length > Content.Length)
        {
            return;
        }

        int[] steps = XzSamples.Steps(random, content.Length);
        NativeLzma.OptionsLzma native = NativeLzma.Preset((uint)preset);
        native.DictSize = Math.Min(native.DictSize, 1u << 20);
        byte[] expected = NativeLzma.StreamEncodeInSteps(content, native, check, steps, (NativeLzma.Action)between);

        var options = new XzCompressionOptions { Check = (XzCheck)check, Lzma2 = LzmaOptions.FromPreset(preset) };
        options.Lzma2.DictionarySize = (int)native.DictSize;
        var encoder = new XzEncoder(options);
        var output = new System.IO.MemoryStream();
        int pos = 0;
        foreach (int step in steps)
        {
            int end = pos + step;
            while (pos < end)
            {
                int room = Room(random);
                encoder.Compress(content.AsSpan(pos, end - pos), Buffer.AsSpan(0, room), out int consumed, out int written, isFinalBlock: false);
                pos += consumed;
                output.Write(Buffer, 0, written);
            }

            if (between != 0)
            {
                OperationStatus status;
                do
                {
                    int room = Room(random);
                    status = between == 1 ? encoder.Flush(Buffer.AsSpan(0, room), out int written) : encoder.FlushBlock(Buffer.AsSpan(0, room), out written);
                    output.Write(Buffer, 0, written);
                }
                while (status == OperationStatus.DestinationTooSmall);
            }
        }

        while (true)
        {
            int room = Room(random);
            OperationStatus status = encoder.Compress(content.AsSpan(pos), Buffer.AsSpan(0, room), out int consumed, out int written, isFinalBlock: true);
            pos += consumed;
            output.Write(Buffer, 0, written);
            if (status == OperationStatus.Done)
            {
                break;
            }
        }

        byte[] actual = output.ToArray();
        if (!actual.AsSpan().SequenceEqual(expected))
        {
            int first = actual.AsSpan(0, Math.Min(actual.Length, expected.Length)).CommonPrefixLength(expected);
            throw new FuzzFailure($"{actual.Length} bytes, liblzma's {expected.Length}; first difference at {first}");
        }

        if (Decompressor.Decompress(actual, Content, out _, out int decoded) != OperationStatus.Done || !Content.AsSpan(0, decoded).SequenceEqual(content))
        {
            throw new FuzzFailure($"it does not decode back: {Decompressor.LastError}");
        }
    }

    private static int Room(Random random) => random.Next(4) switch { 0 => 1, 1 => random.Next(1, 100), 2 => random.Next(1, 70_000), _ => Buffer.Length };

    public static IEnumerable<byte[]> CompressSeeds()
    {
        var random = new Random(45);
        for (int i = 0; i < 24; i++)
        {
            byte[] content = Shapes.Make(random, random.Next(1, 30_000), random.Next(Shapes.Count));
            yield return [(byte)random.Next(10), (byte)(random.Next(4) | (random.Next(3) << 2)), (byte)random.Next(256), .. content];
        }
    }
}

/// <summary>ManagedCompressions.Xz's files in blocks against liblzma 5.8.4's multithreaded encoder.</summary>
internal static class XzBlocksCompressTargets
{
    private static readonly XzDecompressor Decompressor = new() { InlineJobs = true };
    private static readonly byte[] Content = new byte[1 << 16];
    private static readonly byte[] Buffer = new byte[1 << 17];
    private static readonly byte[] Output = new byte[1 << 18];

    /// <summary>
    /// <c>[preset][check and action][block][seed][content]</c>. Preset: 0 to 9, the dictionary at most
    /// 256 KiB. Check: bits 0 and 1; the action between pieces, bits 2 and 3: none, a flush, a block
    /// flush. Block: the block size, its square (32 blocks at most), or liblzma's when 0. The seed draws
    /// the pieces and the destinations, from a byte to 128 KiB.
    /// </summary>
    /// <remarks>
    /// <see cref="XzCompressor.CompressAsync"/>, on the calling thread, writes the bytes of
    /// <c>lzma_stream_encoder_mt</c> given the content at once; <see cref="XzEncoder"/> with the block
    /// size, given the pieces, each followed by the action (a flush ends the block, as a block flush:
    /// that encoder has no sync flush), then the end, the bytes of <c>lzma_stream_encoder_mt</c> given
    /// the same. They decode back, in parallel as in order.
    /// </remarks>
    public static void Compress(ReadOnlySpan<byte> input)
    {
        if (input.Length < 4 || (input[0] & 0x0F) > 9 || ((input[1] >> 2) & 3) == 3)
        {
            return;
        }

        int preset = input[0] & 0x0F;
        var check = XzSamples.Checks[input[1] & 3];
        int between = (input[1] >> 2) & 3;
        int block = input[2];
        var random = new Random(input[3]);
        byte[] content = input[4..].ToArray();
        if (content.Length > Content.Length)
        {
            return;
        }

        // A block's start clears the encoder's hash tables: 32 blocks at most.
        long blockSize = block == 0 ? 0 : Math.Max(block * block, (content.Length + 31) / 32);
        NativeLzma.OptionsLzma native = NativeLzma.Preset((uint)preset);
        native.DictSize = Math.Min(native.DictSize, 1u << 18);
        var options = new XzCompressionOptions { Check = (XzCheck)check, Lzma2 = LzmaOptions.FromPreset(preset) };
        options.Lzma2.DictionarySize = (int)native.DictSize;
        options.BlockSize = blockSize == 0 ? null : blockSize;

        // At once, on the calling thread.
        byte[] whole = NativeLzma.StreamEncodeMt(content, native, check, 2, (ulong)blockSize);
        var compressor = new XzCompressor(options);
        int written = compressor.CompressAsync(content, Output, 1).AsTask().GetAwaiter().GetResult();
        Compare(Output.AsSpan(0, written), whole, "CompressAsync");
        Decode(Output.AsSpan(0, written), content);

        // In pieces, as they come.
        int[] steps = XzSamples.Steps(random, content.Length);
        byte[] expected = between == 0
            ? whole
            : NativeLzma.StreamEncodeMt(content, native, check, 2, (ulong)blockSize, steps, NativeLzma.Action.FullFlush);
        options.BlockSize = compressor.BlockSize;
        var encoder = new XzEncoder(options);
        var output = new System.IO.MemoryStream();
        int pos = 0;
        foreach (int step in steps)
        {
            int end = pos + step;
            while (pos < end)
            {
                encoder.Compress(content.AsSpan(pos, end - pos), Buffer.AsSpan(0, Room(random)), out int consumed, out int piece, isFinalBlock: false);
                pos += consumed;
                output.Write(Buffer, 0, piece);
            }

            if (between != 0)
            {
                OperationStatus status;
                do
                {
                    status = between == 1 ? encoder.Flush(Buffer.AsSpan(0, Room(random)), out int piece) : encoder.FlushBlock(Buffer.AsSpan(0, Room(random)), out piece);
                    output.Write(Buffer, 0, piece);
                }
                while (status == OperationStatus.DestinationTooSmall);
            }
        }

        while (true)
        {
            OperationStatus status = encoder.Compress(content.AsSpan(pos), Buffer.AsSpan(0, Room(random)), out int consumed, out int piece, isFinalBlock: true);
            pos += consumed;
            output.Write(Buffer, 0, piece);
            if (status == OperationStatus.Done)
            {
                break;
            }
        }

        Compare(output.ToArray(), expected, "XzEncoder");
        Decode(output.ToArray(), content);
    }

    private static void Compare(ReadOnlySpan<byte> actual, byte[] expected, string what)
    {
        if (!actual.SequenceEqual(expected))
        {
            int first = actual[..Math.Min(actual.Length, expected.Length)].CommonPrefixLength(expected);
            throw new FuzzFailure($"{what}: {actual.Length} bytes, liblzma's {expected.Length}; first difference at {first}");
        }
    }

    private static void Decode(ReadOnlySpan<byte> file, byte[] content)
    {
        if (Decompressor.Decompress(file, Content, out _, out int decoded) != OperationStatus.Done || !Content.AsSpan(0, decoded).SequenceEqual(content))
        {
            throw new FuzzFailure($"it does not decode back: {Decompressor.LastError}");
        }

        byte[] source = file.ToArray();
        if (Decompressor.DecompressAsync(source, Content, 4).AsTask().GetAwaiter().GetResult() != content.Length || !Content.AsSpan(0, content.Length).SequenceEqual(content))
        {
            throw new FuzzFailure("it does not decode back in parallel");
        }
    }

    private static int Room(Random random) => random.Next(4) switch { 0 => 1, 1 => random.Next(1, 100), 2 => random.Next(1, 70_000), _ => Buffer.Length };

    public static IEnumerable<byte[]> CompressSeeds()
    {
        var random = new Random(46);
        for (int i = 0; i < 24; i++)
        {
            byte[] content = Shapes.Make(random, random.Next(1, 40_000), random.Next(Shapes.Count));
            yield return [(byte)random.Next(10), (byte)(random.Next(4) | (random.Next(3) << 2)), (byte)random.Next(256), (byte)random.Next(256), .. content];
        }
    }
}
