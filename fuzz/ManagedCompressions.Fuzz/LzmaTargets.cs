using System;
using System.Buffers;
using System.Collections.Generic;
using ManagedCompressions.Xz;
using ManagedCompressions.Xz.Tests;
using ManagedCompressions.Zstd.Tests.Support;

namespace ManagedCompressions.Fuzz;

/// <summary>ManagedCompressions.Xz's <c>.lzma</c> coders against liblzma 5.8.4's <c>lzma_alone_decoder</c> and <c>lzma_alone_encoder</c>.</summary>
internal static class LzmaTargets
{
    private const int MaxContent = 1 << 23;

    /// <summary>The oracle's memory limit and the streaming decoder's dictionary limit.</summary>
    private const int MaxDictionary = 1 << 28;

    private static readonly GuardedBuffer Source = new(1 << 22);
    private static readonly GuardedBuffer Destination = new(MaxContent + 64);
    private static readonly LzmaDecompressor Decompressor = new();
    private static readonly LzmaDecoder Decoder = new(new XzDecompressionOptions { MaxDictionarySize = MaxDictionary });
    private static readonly byte[] Buffer = new byte[1 << 17];

    /// <summary>
    /// <c>[flags][seed][file]</c>. Flags: bits 0 and 1, the one-shot destination: room to spare for the
    /// content liblzma decodes, exactly its size, a byte less, or (bits 3 to 7) a multiple of 997 bytes.
    /// The seed draws the streaming decoder's pieces and destinations.
    /// </summary>
    /// <remarks>
    /// <see cref="LzmaDecompressor"/> returns a status, consumes and writes nothing unless it decodes the
    /// file, and gives the verdict and content of <c>lzma_alone_decoder</c> given the whole file, data
    /// after its end refused as the <c>xz</c> program refuses it; into less room than the content, a
    /// refusal for want of room. <see cref="LzmaDecoder"/>, reused after <see cref="LzmaDecoder.Reset"/>,
    /// handed the file in pieces of a byte to all of it into destinations of a byte to 128 KiB, every call
    /// within its spans: the same verdict and content once the input ends.
    /// </remarks>
    public static void Decompress(ReadOnlySpan<byte> input)
    {
        if (input.Length < 2)
        {
            return;
        }

        int flags = input[0];
        var random = new Random(input[1]);
        byte[] file = input[2..].ToArray();
        if (file.Length > Source.Capacity)
        {
            return;
        }

        NativeLzma.Ret ret = NativeLzma.AloneDecode(file, out byte[] content, out int leftover, MaxDictionary, MaxContent + 1);
        if (content.Length > MaxContent)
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
        OperationStatus status = Decompressor.Decompress(src, dst, out int consumed, out int written);
        XzError error = Decompressor.LastError;
        if (status == OperationStatus.Done ? consumed != file.Length || written > room : consumed != 0 || written != 0)
        {
            throw new FuzzFailure($"{status} ({error}): consumed {consumed} of {file.Length}, wrote {written} into {room}");
        }

        // Out of memory for the dictionary the header declares, liblzma gives nothing to compare with.
        XzError? expected = XzVerdict.Alone(ret, leftover, content, room);
        if (expected is null)
        {
            return;
        }

        if (expected != error)
        {
            throw new FuzzFailure($"into {room} bytes of room, liblzma says {ret} ({leftover} left, {content.Length} bytes); the decompressor {status} ({error})");
        }

        if (status == OperationStatus.Done && !dst[..written].SequenceEqual(content))
        {
            throw new FuzzFailure($"the content differs: {written} bytes, liblzma's {content.Length}");
        }

        XzError streamed = Stream(file, random, out byte[] output);
        expected = XzVerdict.Alone(ret, leftover, content, int.MaxValue);
        if (expected is null)
        {
            return;
        }

        if (expected != streamed)
        {
            throw new FuzzFailure($"streaming, liblzma says {ret} ({leftover} left); the decoder {streamed}");
        }

        if (streamed == XzError.None && !output.AsSpan().SequenceEqual(content))
        {
            throw new FuzzFailure($"streaming, the content differs: {output.Length} bytes, liblzma's {content.Length}");
        }
    }

    /// <summary>The file in the pieces the seed draws, into destinations it draws: the verdict once the input ends, and the content.</summary>
    private static XzError Stream(byte[] file, Random random, out byte[] content)
    {
        Decoder.Reset();
        var output = new System.IO.MemoryStream();
        int pos = 0;
        while (true)
        {
            int piece = Math.Min(file.Length - pos, random.Next(4) switch { 0 => 1, 1 => random.Next(1, 30), 2 => random.Next(1, 70_000), _ => file.Length });
            int space = random.Next(4) switch { 0 => 1, 1 => random.Next(1, 300), 2 => random.Next(1, 70_000), _ => Buffer.Length };
            OperationStatus step = Decoder.Decompress(file.AsSpan(pos, piece), Buffer.AsSpan(0, space), out int taken, out int given);
            if (taken > piece || given > space)
            {
                throw new FuzzFailure($"a call went past its spans: {taken} of {piece}, {given} into {space}");
            }

            pos += taken;
            output.Write(Buffer, 0, given);
            if (output.Length > MaxContent)
            {
                throw new FuzzFailure("the decoder wrote past liblzma's content");
            }

            // Done with bytes left: they go in too, which the decoder must refuse, as the xz program does.
            if ((step == OperationStatus.Done && pos == file.Length) || step == OperationStatus.InvalidData || (step == OperationStatus.NeedMoreData && pos == file.Length))
            {
                content = output.ToArray();
                XzError verdict = step switch
                {
                    OperationStatus.Done => XzError.None,
                    OperationStatus.InvalidData => Decoder.LastError,
                    _ => Decoder.EndOfInput(),
                };

                // Once it has refused, the decoder holds to it: the same verdict asked again, every call refused.
                if (verdict != XzError.None)
                {
                    if (Decoder.EndOfInput() is var again && again != verdict)
                    {
                        throw new FuzzFailure($"the end of the input asked again: {again}, then {verdict}");
                    }

                    Verdicts.RefusesAgain(Decoder.Decompress, file.AsSpan(pos), Buffer.AsSpan(0, random.Next(0, 300)), "LzmaDecoder");
                }

                return verdict;
            }
        }
    }

    public static IEnumerable<byte[]> DecompressSeeds()
    {
        var random = new Random(47);
        for (int i = 0; i < 24; i++)
        {
            byte[] data = Shapes.Make(random, random.Next(30_000), random.Next(Shapes.Count));
            NativeLzma.OptionsLzma options = NativeLzma.Preset((uint)random.Next(7));
            options.DictSize = 1u << random.Next(12, 21);
            int ending = random.Next(3);
            byte[] file = ending == 0
                ? NativeLzma.AloneEncode(data, options)
                : [.. NativeLzma.AloneHeader(options, options.DictSize, (ulong)data.Length), .. NativeLzma.RawLzma1Encode(data, options, ending == 1)];
            yield return [(byte)random.Next(256), (byte)random.Next(256), .. file];
        }
    }

    /// <summary>
    /// <c>[preset][options][seed][content]</c>. Preset: 0 to 9, bit 4 extreme, the dictionary at most
    /// 1 MiB. Options: 0 for the preset's; otherwise lc, lp and pb, the match finder, the nice length,
    /// the depth and a dictionary of 4 KiB to 1 MiB drawn from the byte. The seed draws the pieces and
    /// the destinations.
    /// </summary>
    /// <remarks>
    /// <see cref="LzmaEncoder"/> given the pieces, then the end, into destinations of a byte to 128 KiB,
    /// writes the bytes of <c>lzma_alone_encoder</c> given the same; they decode back.
    /// </remarks>
    public static void Compress(ReadOnlySpan<byte> input)
    {
        if (input.Length < 3 || (input[0] & 0x0F) > 9)
        {
            return;
        }

        int preset = input[0] & 0x0F;
        bool extreme = (input[0] & 0x10) != 0;
        int choice = input[1];
        var random = new Random(input[2]);
        byte[] content = input[3..].ToArray();
        if (content.Length > 1 << 16)
        {
            return;
        }

        NativeLzma.OptionsLzma native = NativeLzma.Preset((uint)preset | (extreme ? NativeLzma.PresetExtreme : 0));
        var options = LzmaOptions.FromPreset(preset, extreme);
        options.DictionarySize = (int)Math.Min(native.DictSize, 1u << 20);
        if (choice != 0)
        {
            var draw = new Random(choice);
            int lc = draw.Next(5);
            options.LiteralContextBits = lc;
            options.LiteralPositionBits = draw.Next(5 - lc);
            options.PositionBits = draw.Next(5);
            options.MatchFinder = (LzmaMatchFinder)new[] { 0x03, 0x04, 0x12, 0x13, 0x14 }[draw.Next(5)];
            options.NiceLength = draw.Next(2, 274);
            options.Depth = draw.Next(3) == 0 ? 0 : draw.Next(1, 200);
            options.DictionarySize = draw.Next(4096, 1 << 20);
        }

        native.Lc = (uint)options.LiteralContextBits;
        native.Lp = (uint)options.LiteralPositionBits;
        native.Pb = (uint)options.PositionBits;
        native.MatchFinder = (int)options.MatchFinder;
        native.NiceLen = (uint)options.NiceLength;
        native.Depth = (uint)options.Depth;
        native.DictSize = (uint)options.DictionarySize;
        int[] steps = XzSamples.Steps(random, content.Length);
        byte[] expected = NativeLzma.AloneEncode(content, native, steps);

        var encoder = new LzmaEncoder(options);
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

        byte[] actual = output.ToArray();
        if (!actual.AsSpan().SequenceEqual(expected))
        {
            int first = actual.AsSpan(0, Math.Min(actual.Length, expected.Length)).CommonPrefixLength(expected);
            throw new FuzzFailure($"{actual.Length} bytes, liblzma's {expected.Length}; first difference at {first}");
        }

        byte[] back = new byte[content.Length];
        if (Decompressor.Decompress(actual, back, out _, out int decoded) != OperationStatus.Done || !back.AsSpan(0, decoded).SequenceEqual(content))
        {
            throw new FuzzFailure($"it does not decode back: {Decompressor.LastError}");
        }
    }

    public static IEnumerable<byte[]> CompressSeeds()
    {
        var random = new Random(48);
        for (int i = 0; i < 24; i++)
        {
            byte[] content = Shapes.Make(random, random.Next(1, 30_000), random.Next(Shapes.Count));
            yield return [(byte)(random.Next(10) | (random.Next(4) == 0 ? 0x10 : 0)), (byte)(random.Next(2) == 0 ? 0 : random.Next(256)), (byte)random.Next(256), .. content];
        }
    }

    private static int Room(Random random) => random.Next(4) switch { 0 => 1, 1 => random.Next(1, 100), 2 => random.Next(1, 70_000), _ => Buffer.Length };
}
