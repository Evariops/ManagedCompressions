using System;
using System.Buffers;
using System.Collections.Generic;
using ManagedCompressions.Xz;
using ManagedCompressions.Xz.Tests;

namespace ManagedCompressions.Fuzz;

/// <summary>ManagedCompressions.Xz's raw LZMA1 and LZMA2 coders against liblzma 5.8.4's <c>lzma_raw_decoder</c> and <c>lzma_raw_encoder</c>.</summary>
internal static class LzmaRawTargets
{
    private static readonly byte[] Buffer = new byte[1 << 17];

    /// <summary>
    /// <c>[flags][seed][lc lp pb][dictionary][data]</c>. Flags: bit 0, LZMA2; bit 1, LZMA1 of a known
    /// size, liblzma's content length (with the marker) plus bits 2 to 4 less 4, or bits 2 to 7 times 997
    /// (without). The properties: LZMA1's byte, skipped when invalid, and a dictionary of 4 KiB to 64 MiB;
    /// LZMA2's dictionary, 4 KiB to 96 MiB. The seed draws the pieces and the destinations.
    /// </summary>
    /// <remarks>
    /// <see cref="LzmaRawDecoder"/>, handed the data in pieces of a byte to all of it into destinations of
    /// a byte to 128 KiB, every call within its spans, gives the verdict and content of
    /// <c>lzma_raw_decoder</c> given the whole data, and takes nothing past its end.
    /// </remarks>
    public static void Decompress(ReadOnlySpan<byte> input)
    {
        if (input.Length < 4)
        {
            return;
        }

        int flags = input[0];
        var random = new Random(input[1]);
        bool lzma2 = (flags & 1) != 0;
        byte[] data = input[4..].ToArray();
        NativeLzma.OptionsLzma native = NativeLzma.Preset(6);
        byte[] properties;
        if (lzma2)
        {
            byte dictionary = (byte)(input[3] % 30);
            native.DictSize = Xz.Internal.XzFormat.Lzma2DictionarySize(dictionary);
            properties = [dictionary];
        }
        else
        {
            int byte0 = input[2];
            int pb = byte0 / 45;
            int lp = (byte0 - (pb * 45)) / 9;
            int lc = byte0 - (pb * 45) - (lp * 9);
            if (byte0 > 224 || lc + lp > 4)
            {
                return;
            }

            (native.Lc, native.Lp, native.Pb) = ((uint)lc, (uint)lp, (uint)pb);
            native.DictSize = 1u << (12 + (input[3] % 15));
            properties = [(byte)byte0, .. BitConverter.GetBytes(native.DictSize)];
        }

        long size = -1;
        if (!lzma2 && (flags & 2) != 0)
        {
            NativeLzma.Ret unknown = NativeLzma.RawDecodeWhole(data, native, false, ulong.MaxValue, out byte[] whole, out _, 1 << 23);
            size = unknown == NativeLzma.Ret.StreamEnd ? Math.Max(0, whole.Length + ((flags >> 2) & 7) - 4) : (flags >> 2) * 997;
        }

        NativeLzma.Ret ret = NativeLzma.RawDecodeWhole(data, native, lzma2, size < 0 ? ulong.MaxValue : (ulong)size, out byte[] content, out int leftover, (1 << 23) + 1);
        if (content.Length > 1 << 23)
        {
            return;
        }

        var decoder = new LzmaRawDecoder(lzma2 ? LzmaRawFormat.Lzma2 : LzmaRawFormat.Lzma1, properties, size);
        var output = new System.IO.MemoryStream();
        int pos = 0;
        XzError error;
        while (true)
        {
            int piece = Math.Min(data.Length - pos, random.Next(4) switch { 0 => 1, 1 => random.Next(1, 30), 2 => random.Next(1, 70_000), _ => data.Length });
            int space = random.Next(4) switch { 0 => 1, 1 => random.Next(1, 300), 2 => random.Next(1, 70_000), _ => Buffer.Length };
            OperationStatus status = decoder.Decompress(data.AsSpan(pos, piece), Buffer.AsSpan(0, space), out int taken, out int given);
            if (taken > piece || given > space)
            {
                throw new FuzzFailure($"a call went past its spans: {taken} of {piece}, {given} into {space}");
            }

            pos += taken;
            output.Write(Buffer, 0, given);
            if (output.Length > content.Length + (1 << 20))
            {
                throw new FuzzFailure("the decoder wrote far past liblzma's content");
            }

            if (status is OperationStatus.Done or OperationStatus.InvalidData || (status == OperationStatus.NeedMoreData && pos == data.Length))
            {
                error = status switch
                {
                    OperationStatus.Done => XzError.None,
                    OperationStatus.InvalidData => decoder.LastError,
                    _ => decoder.EndOfInput(),
                };
                break;
            }
        }

        // Once it has refused, the decoder holds to it: the same verdict asked again, every call refused.
        if (error != XzError.None)
        {
            if (decoder.EndOfInput() is var again && again != error)
            {
                throw new FuzzFailure($"the end of the input asked again: {again}, then {error}");
            }

            Verdicts.RefusesAgain(decoder.Decompress, data.AsSpan(pos), Buffer.AsSpan(0, random.Next(0, 300)), "LzmaRawDecoder");
        }

        bool same = ret switch
        {
            NativeLzma.Ret.StreamEnd => error == XzError.None && pos == data.Length - leftover,
            NativeLzma.Ret.BufError => error == XzError.Truncated,
            NativeLzma.Ret.MemError or NativeLzma.Ret.MemlimitError => true,
            _ => XzVerdict.Kind(error) == ret,
        };
        if (!same)
        {
            throw new FuzzFailure($"liblzma says {ret} ({leftover} left); the decoder {error}, {pos} of {data.Length} taken");
        }

        if (error == XzError.None && !output.ToArray().AsSpan().SequenceEqual(content))
        {
            throw new FuzzFailure($"the content differs: {output.Length} bytes, liblzma's {content.Length}");
        }
    }

    public static IEnumerable<byte[]> DecompressSeeds()
    {
        var random = new Random(49);
        for (int i = 0; i < 24; i++)
        {
            byte[] content = Shapes.Make(random, random.Next(30_000), random.Next(Shapes.Count));
            bool lzma2 = i % 2 == 1;
            int dictionaryByte = random.Next(4, 9);
            NativeLzma.OptionsLzma native = NativeLzma.Preset((uint)random.Next(7));
            native.DictSize = lzma2 ? Xz.Internal.XzFormat.Lzma2DictionarySize((byte)(dictionaryByte * 2)) : 1u << (12 + dictionaryByte);
            bool known = !lzma2 && random.Next(2) == 0;
            byte[] data = NativeLzma.RawEncodeInSteps(content, native, lzma2, !known || random.Next(2) == 0, []);
            int flags = (lzma2 ? 1 : 0) | (known ? 2 | (4 << 2) : 0);
            yield return [(byte)flags, (byte)random.Next(256), (byte)((((native.Pb * 5) + native.Lp) * 9) + native.Lc), (byte)(lzma2 ? dictionaryByte * 2 : dictionaryByte), .. data];
        }
    }

    /// <summary>
    /// <c>[format and preset][end and action][seed][content]</c>. Bits 0 to 3, the preset (0 to 9), its
    /// dictionary at most 1 MiB; bit 4, LZMA2. Bit 0 of the second byte: LZMA1's end of payload marker;
    /// bit 1: LZMA2's sync flush between pieces. The seed draws the pieces and the destinations.
    /// </summary>
    /// <remarks>
    /// <see cref="LzmaRawEncoder"/> given the pieces, each followed by the action, then the end, into
    /// destinations of a byte to 128 KiB, writes the bytes of <c>lzma_raw_encoder</c> given the same;
    /// they decode back.
    /// </remarks>
    public static void Compress(ReadOnlySpan<byte> input)
    {
        if (input.Length < 3 || (input[0] & 0x0F) > 9)
        {
            return;
        }

        int preset = input[0] & 0x0F;
        bool lzma2 = (input[0] & 0x10) != 0;
        bool endMarker = lzma2 || (input[1] & 1) != 0;
        bool flush = lzma2 && (input[1] & 2) != 0;
        var random = new Random(input[2]);
        byte[] content = input[3..].ToArray();
        if (content.Length > 1 << 16)
        {
            return;
        }

        NativeLzma.OptionsLzma native = NativeLzma.Preset((uint)preset);
        native.DictSize = Math.Min(native.DictSize, 1u << 20);
        var options = LzmaOptions.FromPreset(preset);
        options.DictionarySize = (int)native.DictSize;
        int[] steps = XzSamples.Steps(random, content.Length);
        byte[] expected = NativeLzma.RawEncodeInSteps(content, native, lzma2, endMarker, steps, flush ? NativeLzma.Action.SyncFlush : NativeLzma.Action.Run);

        var encoder = new LzmaRawEncoder(lzma2 ? LzmaRawFormat.Lzma2 : LzmaRawFormat.Lzma1, options, endMarker);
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

            if (flush)
            {
                OperationStatus status;
                do
                {
                    status = encoder.Flush(Buffer.AsSpan(0, Room(random)), out int piece);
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

        byte[] actual = output.ToArray();
        if (!actual.AsSpan().SequenceEqual(expected))
        {
            int first = actual.AsSpan(0, Math.Min(actual.Length, expected.Length)).CommonPrefixLength(expected);
            throw new FuzzFailure($"{actual.Length} bytes, liblzma's {expected.Length}; first difference at {first}");
        }

        var decoder = new LzmaRawDecoder(lzma2 ? LzmaRawFormat.Lzma2 : LzmaRawFormat.Lzma1, encoder.Properties, endMarker ? -1 : content.Length);
        byte[] back = new byte[content.Length + 1];
        if (decoder.Decompress(actual, back, out int read, out int decoded) != OperationStatus.Done || read != actual.Length || !back.AsSpan(0, decoded).SequenceEqual(content))
        {
            throw new FuzzFailure($"it does not decode back: {decoder.LastError}");
        }
    }

    public static IEnumerable<byte[]> CompressSeeds()
    {
        var random = new Random(50);
        for (int i = 0; i < 24; i++)
        {
            byte[] content = Shapes.Make(random, random.Next(1, 30_000), random.Next(Shapes.Count));
            yield return [(byte)(random.Next(10) | (i % 2 == 0 ? 0x10 : 0)), (byte)random.Next(4), (byte)random.Next(256), .. content];
        }
    }

    private static int Room(Random random) => random.Next(4) switch { 0 => 1, 1 => random.Next(1, 100), 2 => random.Next(1, 70_000), _ => Buffer.Length };
}
