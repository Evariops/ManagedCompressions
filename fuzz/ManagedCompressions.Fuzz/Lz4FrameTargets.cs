using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using ManagedCompressions.Lz4;
using ManagedCompressions.Lz4.Tests;
using ManagedCompressions.Zstd.Tests.Support;

namespace ManagedCompressions.Fuzz;

/// <summary>
/// ManagedCompressions.Lz4's frames against lz4 1.12.0's lz4frame (liblz4_ref). The source and the
/// destination lie against inaccessible pages, so one byte read or written past either end faults.
/// </summary>
internal static class Lz4FrameTargets
{
    private const int MaxContent = 1 << 23;

    private static readonly GuardedBuffer Source = new(1 << 22);
    private static readonly GuardedBuffer Destination = new(MaxContent);
    private static readonly Lz4FrameDecoder Decoder = new();
    private static readonly Lz4FrameDecoder Unchecked = new(new Lz4FrameDecompressionOptions { VerifyBlockChecksums = false, VerifyContentChecksum = false });
    private static readonly Lz4FrameDecoder Legacy = new(new Lz4FrameDecompressionOptions { LegacyFrames = true });
    private static readonly Lz4FrameDecoder Threads = new(new Lz4FrameDecompressionOptions { MaxDegreeOfParallelism = 3 });
    private static readonly Lz4FrameDecoder UncheckedThreads = new(new Lz4FrameDecompressionOptions { VerifyBlockChecksums = false, VerifyContentChecksum = false, MaxDegreeOfParallelism = 3 });
    private static readonly List<byte> Content = [];

    /// <summary>
    /// <c>[flags][stream]</c>. Flags: bits 0 and 1, the stream fed whole, a byte, 7 bytes or 4099 bytes
    /// at a time; bits 2 and 3, the destination: 8 MiB, a byte, 1000 bytes or 70 000 bytes, given again
    /// once full; bit 4, the checksums not verified (by both); bit 5, legacy frames read (checksums
    /// verified); bit 6, every frame of the stream decoded, one after the other, by the same decoder
    /// (not with legacy frames); bit 7, the destination against the lower guard page rather than the
    /// upper one, so that a read before it faults.
    /// </summary>
    /// <remarks>
    /// The decoder must return a status, never consume or write past what it is given, and read each
    /// frame it reads as lz4's <c>LZ4F_decompress</c> does, given the rest of the stream: the same
    /// content, or the same refusal with the same error; or, where they differ by design, refuse a match
    /// at offset zero, or decode a block lz4 refuses for its end-of-block rules (see
    /// <see cref="Lz4FrameDecoder"/>). Frame after frame, a decoder that kept anything of the frame
    /// before (its history, its count of content given out) reads the next one otherwise. A stream given
    /// whole, into 8 MiB, is decoded on three threads too, to the same status, content and error.
    /// </remarks>
    public static void Decompress(ReadOnlySpan<byte> input)
    {
        if (input.IsEmpty)
        {
            return;
        }

        int flags = input[0];
        ReadOnlySpan<byte> stream = input[1..];
        if (stream.Length > Source.Capacity)
        {
            return;
        }

        int chunk = (flags & 3) switch { 0 => int.MaxValue, 1 => 1, 2 => 7, _ => 4099 };
        int room = ((flags >> 2) & 3) switch { 0 => MaxContent, 1 => 1, 2 => 1000, _ => 70_000 };
        bool legacy = (flags & 0x20) != 0;
        bool skipChecksums = (flags & 0x10) != 0 && !legacy;
        bool everyFrame = (flags & 0x40) != 0 && !legacy;
        Lz4FrameDecoder decoder = legacy ? Legacy : skipChecksums ? Unchecked : Decoder;

        Span<byte> src = Source.AtEnd(stream.Length);
        stream.CopyTo(src);
        Span<byte> dst = (flags & 0x80) != 0 ? Destination.AtStart(room) : Destination.AtEnd(room);

        decoder.Reset();
        int position = 0;
        for (int frame = 0; frame < 32; frame++)
        {
            int start = position;
            if (!DecodeFrame(src, dst, chunk, decoder, ref position, out OperationStatus status))
            {
                return;
            }

            if (legacy && stream.Length >= 4 && BitConverter.ToUInt32(stream) == 0x184C2102)
            {
                // lz4frame does not read legacy frames: nothing to compare with.
                return;
            }

            if (status == OperationStatus.InvalidData)
            {
                Verdicts.RefusesAgain(decoder.Decompress, src[position..], dst, "Lz4FrameDecoder");
            }

            NativeLz4.FrameResult expected = Compare(stream[start..], status, decoder, skipChecksums);
            if (chunk == int.MaxValue && room == MaxContent && !legacy)
            {
                SameOnThreads(src[start..], dst, status, position - start, decoder.LastError, skipChecksums ? UncheckedThreads : Threads);
            }

            if (!everyFrame || status != OperationStatus.Done || position == src.Length)
            {
                return;
            }

            if (expected.Error == 0 && expected.Ended && expected.Consumed != position - start)
            {
                throw new FuzzFailure($"frame {frame} ends after {position - start} bytes, where lz4 ends it after {expected.Consumed}");
            }
        }
    }

    /// <summary>
    /// One frame from <paramref name="position"/>, fed <paramref name="chunk"/> bytes at a time, its
    /// content gathered into <see cref="Content"/>; false when it grows past what the target keeps.
    /// </summary>
    private static bool DecodeFrame(Span<byte> src, Span<byte> dst, int chunk, Lz4FrameDecoder decoder, ref int position, out OperationStatus status)
    {
        Content.Clear();
        while (true)
        {
            int take = Math.Min(chunk, src.Length - position);
            status = decoder.Decompress(src.Slice(position, take), dst, out int consumed, out int written);
            if (consumed < 0 || consumed > take || written < 0 || written > dst.Length)
            {
                throw new FuzzFailure($"consumed {consumed} of {take}, wrote {written} into {dst.Length}");
            }

            position += consumed;
            Content.AddRange(dst[..written]);
            if (Content.Count > MaxContent)
            {
                return false;
            }

            if (status == OperationStatus.NeedMoreData)
            {
                if (consumed != take)
                {
                    throw new FuzzFailure($"needs more data, yet took {consumed} of {take}");
                }

                if (position == src.Length)
                {
                    return true;
                }
            }
            else if (status == OperationStatus.DestinationTooSmall)
            {
                if (written != dst.Length)
                {
                    throw new FuzzFailure($"destination too small, yet {written} of {dst.Length} written");
                }
            }
            else
            {
                return true;
            }
        }
    }

    /// <summary>The first frame of <paramref name="src"/>, <see cref="Content"/> on one thread, decoded by <paramref name="threads"/>.</summary>
    private static void SameOnThreads(ReadOnlySpan<byte> src, Span<byte> dst, OperationStatus status, int length, Lz4Error error, Lz4FrameDecoder threads)
    {
        threads.Reset();
        OperationStatus threaded = threads.Decompress(src, dst, out int consumed, out int written);
        if (threaded != status || consumed != length || written != Content.Count || threads.LastError != error)
        {
            throw new FuzzFailure($"on threads: {threaded} {threads.LastError}, {consumed} bytes read, {written} written; on one: {status} {error}, {length}, {Content.Count}");
        }

        if (!dst[..written].SequenceEqual(CollectionsMarshal.AsSpan(Content)))
        {
            throw new FuzzFailure($"on threads: {written} other bytes");
        }
    }

    /// <summary>The frame <see cref="Content"/> holds against lz4's reading of <paramref name="stream"/>'s first frame; lz4's reading.</summary>
    private static NativeLz4.FrameResult Compare(ReadOnlySpan<byte> stream, OperationStatus status, Lz4FrameDecoder decoder, bool skipChecksums)
    {
        NativeLz4.FrameResult expected = NativeLz4.DecompressFrame(stream, skipChecksums: skipChecksums);
        Lz4Error error = decoder.LastError;
        if (status == OperationStatus.InvalidData && error == Lz4Error.DecompressionFailed && Lz4Scan.FrameHasZeroOffset(stream))
        {
            return expected;
        }

        if (expected.Error != 0)
        {
            Lz4Error lz4 = Lz4Scan.FromLz4(expected.Error);
            if (lz4 == Lz4Error.DecompressionFailed && (status != OperationStatus.InvalidData || error != Lz4Error.DecompressionFailed))
            {
                if (Content.Count < expected.Content.Length)
                {
                    throw new FuzzFailure($"lz4 refuses a block after {expected.Content.Length} bytes; the decoder, which may decode it, stopped at {Content.Count}");
                }

                return expected;
            }

            if (status != OperationStatus.InvalidData || error != lz4)
            {
                throw new FuzzFailure($"lz4 refuses the frame ({lz4}); the decoder: {status} {error}");
            }

            return expected;
        }

        if (expected.Ended)
        {
            if (status != OperationStatus.Done)
            {
                throw new FuzzFailure($"lz4 decodes the frame; the decoder: {status} {error}");
            }

            if (!expected.Content.AsSpan().SequenceEqual(Content.ToArray()))
            {
                throw new FuzzFailure($"decoded {Content.Count} bytes, where lz4 gives {expected.Content.Length}, or other ones");
            }

            return expected;
        }

        if (status != OperationStatus.NeedMoreData)
        {
            throw new FuzzFailure($"lz4 needs more of the frame; the decoder: {status} {error}");
        }

        return expected;
    }

    private static readonly Dictionary<int, Lz4FrameCompressor> Compressors = [];
    private static readonly Lz4FrameDecoder RoundTrip = new();
    private static readonly byte[] Dictionary = DataKinds.Generate(DataKinds.All[0], 70_000, 11);

    /// <summary>
    /// <c>[level][flags][seed][content]</c>. Level: -8 to 12 (the byte modulo 21, minus 8). Flags: bits 0
    /// and 1, the block size; bit 2, independent blocks; bit 3, a content checksum; bit 4, block
    /// checksums; bit 5, the content size; bit 6, autoFlush; bit 7, favorDecSpeed. Seed: bit 7 a
    /// dictionary; the rest draws the calls, updates of 1 byte to 300 KB and flushes; bits 4 to 6 all set,
    /// a longer content on several threads as well, in independent blocks of 64 or 256 KB.
    /// </summary>
    /// <remarks>
    /// <see cref="Lz4FrameCompressor"/> writes <c>LZ4F_compressFrame</c>'s frame, and a new
    /// <see cref="Lz4FrameEncoder"/> those of <c>LZ4F_compressBegin</c>, <c>Update</c>, <c>Flush</c> and
    /// <c>End</c> given the same calls, into destinations the seed sizes; both decode back. On several
    /// threads, <see cref="Lz4FrameCompressor"/> writes the frame it writes on one.
    /// </remarks>
    public static void Compress(ReadOnlySpan<byte> input)
    {
        if (input.Length < 3)
        {
            return;
        }

        int level = (input[0] % 21) - 8;
        int flags = input[1];
        int seed = input[2];
        ReadOnlySpan<byte> content = input[3..];
        byte[]? dictionary = (seed & 0x80) != 0 ? Dictionary : null;
        var prefs = new NativeLz4.Preferences
        {
            FrameInfo = new NativeLz4.FrameInfo
            {
                BlockSizeId = 4 + (flags & 3),
                BlockMode = (flags >> 2) & 1,
                ContentChecksumFlag = (flags >> 3) & 1,
                BlockChecksumFlag = (flags >> 4) & 1,
                ContentSize = (flags & 0x20) != 0 ? 1UL : 0,
                DictId = dictionary is null ? 0u : 7u,
            },
            CompressionLevel = level,
            AutoFlush = (uint)((flags >> 6) & 1),
            FavorDecSpeed = (uint)((flags >> 7) & 1),
        };
        var options = new Lz4FrameCompressionOptions
        {
            Level = level,
            BlockSize = (Lz4BlockSize)(4 + (flags & 3)),
            IndependentBlocks = (flags & 4) != 0,
            ContentChecksum = (flags & 8) != 0,
            BlockChecksum = (flags & 0x10) != 0,
            WriteContentSize = (flags & 0x20) != 0,
            AutoFlush = (flags & 0x40) != 0,
            FavorDecompressionSpeed = (flags & 0x80) != 0,
            DictionaryId = dictionary is null ? 0u : 7u,
            Dictionary = dictionary,
        };

        // One-shot, without a dictionary (LZ4F_compressFrame takes none).
        if (dictionary is null)
        {
            int key = (level << 8) | flags;
            if (!Compressors.TryGetValue(key, out Lz4FrameCompressor? compressor))
            {
                Compressors[key] = compressor = new Lz4FrameCompressor(options);
            }

            byte[] expected = NativeLz4.CompressFrame(content, prefs);
            Span<byte> frame = Destination.AtEnd((int)compressor.GetMaxCompressedLength(content.Length));
            int written = compressor.Compress(content, frame);
            if (!frame[..written].SequenceEqual(expected))
            {
                throw new FuzzFailure($"LZ4F_compressFrame writes {expected.Length} bytes, the compressor {written} or other ones");
            }

            Check(frame[..written], content, null);
        }

        if ((seed & 0x70) == 0x70 && options.IndependentBlocks && options.BlockSize <= Lz4BlockSize.Max256KB)
        {
            OnThreads(content, options, prefs, dictionary);
        }

        // Streamed: the seed draws the calls.
        {
            Random random = new(seed & 0x7F);
            var steps = new List<(NativeLz4.FrameStep, int)>();
            for (int done = 0; done < content.Length;)
            {
                int take = Math.Min(content.Length - done, random.Next(3) switch { 0 => random.Next(1, 64), 1 => random.Next(64, 70_000), _ => random.Next(70_000, 300_000) });
                steps.Add((NativeLz4.FrameStep.Update, take));
                done += take;
                if (random.Next(4) == 0)
                {
                    steps.Add((NativeLz4.FrameStep.Flush, 0));
                }
            }

            byte[] expected = NativeLz4.CompressStream(content, prefs, [.. steps], dictionary);
            var encoder = new Lz4FrameEncoder(options);
            if ((flags & 0x20) != 0)
            {
                encoder.SetSourceLength(content.Length);
            }

            int room = random.Next(3) switch { 0 => 1, 1 => random.Next(2, 3000), _ => 1 << 22 };
            Span<byte> output = Destination.AtEnd(room);
            var frame = new List<byte>();
            int position = 0;
            foreach ((NativeLz4.FrameStep step, int length) in steps)
            {
                if (step == NativeLz4.FrameStep.Flush)
                {
                    OperationStatus flushed;
                    do
                    {
                        flushed = encoder.Flush(output, out int w);
                        frame.AddRange(output[..w]);
                    }
                    while (flushed == OperationStatus.DestinationTooSmall);
                    continue;
                }

                ReadOnlySpan<byte> piece = content.Slice(position, length);
                OperationStatus status = encoder.Compress(piece, output, out int consumed, out int written, isFinalBlock: false);
                frame.AddRange(output[..written]);
                while (status == OperationStatus.DestinationTooSmall || consumed < piece.Length)
                {
                    status = encoder.Compress(piece[consumed..], output, out int more, out written, isFinalBlock: false);
                    consumed += more;
                    frame.AddRange(output[..written]);
                }

                position += length;
            }

            OperationStatus end;
            do
            {
                end = encoder.Compress(default, output, out _, out int w, isFinalBlock: true);
                frame.AddRange(output[..w]);
            }
            while (end == OperationStatus.DestinationTooSmall);

            if (end != OperationStatus.Done || !frame.ToArray().AsSpan().SequenceEqual(expected))
            {
                throw new FuzzFailure($"lz4frame writes {expected.Length} bytes for the calls, the encoder {frame.Count} or other ones ({end})");
            }

            Check([.. frame], content, dictionary);
        }
    }

    /// <summary>
    /// The content stretched to 1.2 MiB, over the least whose blocks are shared out, compressed on this
    /// thread, whose coverage libFuzzer follows, then on three: the same frame, <c>LZ4F_compressFrame</c>'s
    /// without a dictionary, which it does not take.
    /// </summary>
    private static void OnThreads(ReadOnlySpan<byte> content, Lz4FrameCompressionOptions options, NativeLz4.Preferences prefs, byte[]? dictionary)
    {
        byte[] whole = Stretched.Create(content, 1_200 << 10);
        byte[] frame = new byte[Lz4Frame.GetMaxCompressedLength(whole.Length, options)];
        byte[] shared = new byte[frame.Length];
        options.MaxDegreeOfParallelism = 1;
        int written = new Lz4FrameCompressor(options).Compress(whole, frame);
        options.MaxDegreeOfParallelism = 3;
        int size = new Lz4FrameCompressor(options).Compress(whole, shared);
        if (!frame.AsSpan(0, written).SequenceEqual(shared.AsSpan(0, size)))
        {
            throw new FuzzFailure($"on three threads: {size} bytes, on one {written}, or other ones");
        }

        if (dictionary is null && !frame.AsSpan(0, written).SequenceEqual(NativeLz4.CompressFrame(whole, prefs)))
        {
            throw new FuzzFailure($"{whole.Length} bytes: not LZ4F_compressFrame's frame");
        }

        Check(frame.AsSpan(0, written), whole, dictionary);
    }

    private static void Check(ReadOnlySpan<byte> frame, ReadOnlySpan<byte> content, byte[]? dictionary)
    {
        Lz4FrameDecoder decoder = dictionary is null ? RoundTrip : new Lz4FrameDecoder(new Lz4FrameDecompressionOptions { Dictionary = dictionary });
        decoder.Reset();
        byte[] decoded = new byte[content.Length];
        OperationStatus status = decoder.Decompress(frame, decoded, out int consumed, out int written);
        if (status != OperationStatus.Done || consumed != frame.Length || written != content.Length || !content.SequenceEqual(decoded))
        {
            throw new FuzzFailure($"the frame decodes as {status}, {written} bytes");
        }
    }

    /// <summary>Contents of each kind, at levels and flags of each kind, with and without a dictionary.</summary>
    public static IEnumerable<byte[]> CompressSeeds()
    {
        int index = 0;
        foreach (string kind in DataKinds.All)
        {
            byte[] data = DataKinds.Generate(kind, 30_000 + (index * 7000), index);
            yield return [(byte)(8 + (index % 13)), (byte)(index * 37), (byte)(index * 53), .. data];

            // On several threads too, without a dictionary and with one.
            yield return [(byte)(8 + (index % 13)), (byte)(4 | (index & 1) | ((index * 8) & 0x38)), (byte)(0x70 | ((index & 2) << 6)), .. data.AsSpan(0, 5000)];
            index++;
        }
    }

    /// <summary>Frames of each kind lz4 writes, a skippable frame, and a legacy one, under several flags.</summary>
    public static IEnumerable<byte[]> DecompressSeeds()
    {
        Random random = new(42);
        foreach (string kind in DataKinds.All)
        {
            byte[] data = DataKinds.Generate(kind, 50_000, 7);
            for (int variant = 0; variant < 4; variant++)
            {
                NativeLz4.Preferences prefs = new()
                {
                    FrameInfo = new NativeLz4.FrameInfo
                    {
                        BlockSizeId = 4 + variant,
                        BlockMode = variant & 1,
                        ContentChecksumFlag = (variant >> 1) & 1,
                        BlockChecksumFlag = variant == 3 ? 1 : 0,
                        ContentSize = variant == 2 ? 1UL : 0,
                    },
                    CompressionLevel = variant * 3,
                };
                byte[] frame = NativeLz4.CompressFrame(data.AsSpan(0, random.Next(data.Length)), prefs);
                yield return [(byte)random.Next(64), .. frame];
            }
        }

        // Frames of linked blocks one after the other, for one decoder, into destinations smaller than a
        // block placed against the lower guard page: each frame's history must be its own.
        for (int variant = 0; variant < 4; variant++)
        {
            var frames = new List<byte>();
            for (int f = 0; f < 3; f++)
            {
                byte[] data = DataKinds.Generate(DataKinds.All[(variant + f) % DataKinds.All.Length], 40_000 + (f * 50_000), 20 + f);
                frames.AddRange(NativeLz4.CompressFrame(data, new NativeLz4.Preferences
                {
                    FrameInfo = new NativeLz4.FrameInfo { BlockSizeId = 4, ContentChecksumFlag = f & 1 },
                    CompressionLevel = variant * 3,
                }));
            }

            yield return [(byte)(0xC0 | ((2 + (variant & 1)) << 2) | ((variant >> 1) * 3)), .. frames];
        }

        // Independent blocks enough for several threads, in a frame small enough to be damaged often;
        // whole, then flushed after four blocks and a half.
        for (int variant = 0; variant < 6; variant++)
        {
            byte[] data = new byte[(5 + variant) * 70_000];
            byte[] piece = DataKinds.Generate(DataKinds.All[variant % DataKinds.All.Length], 1500, 60 + variant);
            for (int at = 0; at < data.Length; at += piece.Length)
            {
                piece.AsSpan(0, Math.Min(piece.Length, data.Length - at)).CopyTo(data.AsSpan(at));
            }

            NativeLz4.Preferences prefs = new()
            {
                FrameInfo = new NativeLz4.FrameInfo { BlockSizeId = 4, BlockMode = 1, ContentChecksumFlag = variant & 1, BlockChecksumFlag = (variant >> 1) & 1, ContentSize = variant < 3 ? 1UL : 0 },
            };
            yield return [0, .. NativeLz4.CompressFrame(data, prefs)];
            yield return [0, .. NativeLz4.CompressStream(data, prefs, [(NativeLz4.FrameStep.Update, 290_000), (NativeLz4.FrameStep.Flush, 0), (NativeLz4.FrameStep.Update, data.Length - 290_000)])];
        }

        yield return [0, 0x50, 0x2A, 0x4D, 0x18, 3, 0, 0, 0, 1, 2, 3];
        byte[] block = NativeLz4.Compress(DataKinds.Generate(DataKinds.All[0], 10_000, 3), 1);
        yield return [0x20, 0x02, 0x21, 0x4C, 0x18, .. BitConverter.GetBytes(block.Length), .. block];
    }
}
