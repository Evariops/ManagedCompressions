using System;
using System.Collections.Generic;
using System.Linq;
using static ManagedCompressions.Xz.Tests.NativeLzma;

namespace ManagedCompressions.Xz.Tests;

/// <summary><c>.xz</c> files as liblzma writes them, with each of its ways of laying out blocks.</summary>
internal static unsafe class XzSamples
{
    /// <summary>The filters before LZMA2: none, delta, and the eight branch filters.</summary>
    public static readonly ulong[] Filters =
        [0, FilterId.Delta, FilterId.X86, FilterId.PowerPC, FilterId.IA64, FilterId.Arm, FilterId.ArmThumb, FilterId.Sparc, FilterId.Arm64, FilterId.RiscV];

    /// <summary>The checks the format defines.</summary>
    public static readonly Check[] Checks = [Check.None, Check.Crc32, Check.Crc64, Check.Sha256];

    /// <summary>How the blocks are laid out.</summary>
    public enum Layout
    {
        /// <summary><c>lzma_stream_buffer_encode</c>: one block, both sizes in its header.</summary>
        OneShot,

        /// <summary><c>lzma_stream_encoder</c> with <c>LZMA_FULL_FLUSH</c> between pieces: a block a piece, no sizes in the headers.</summary>
        Blocks,

        /// <summary>
        /// <c>lzma_stream_encoder</c> with <c>LZMA_SYNC_FLUSH</c> between pieces: one block, its chunks cut at
        /// each piece; with a branch filter, which refuses that flush, the pieces given in turn.
        /// </summary>
        Flushed,

        /// <summary>
        /// <c>lzma_stream_encoder_mt</c> with two threads: blocks of 8 to 70 KB, both sizes in their
        /// headers, as <c>xz -T</c> writes them.
        /// </summary>
        Threads,
    }

    /// <summary>
    /// A stream: <paramref name="filter"/> (0 for none) with <paramref name="option"/> (a branch filter's
    /// start offset, a delta distance) before LZMA2 at <paramref name="preset"/>.
    /// </summary>
    public static byte[] Encode(byte[] data, int preset, Check check, ulong filter, uint option, Layout layout, Random random)
    {
        OptionsLzma options = Preset((uint)preset);
        options.DictSize = Math.Min(options.DictSize, 8u << 20);
        BcjOptions bcj = new() { StartOffset = option };
        DeltaOptions delta = new() { Type = 0, Dist = option };
        Filter[] before = filter == 0
            ? []
            : [new Filter { Id = filter, Options = filter == FilterId.Delta ? &delta : option == 0 ? null : &bcj }];
        return layout switch
        {
            Layout.OneShot => StreamEncode(data, options, check, before),
            Layout.Blocks => StreamEncodeInSteps(data, options, check, Steps(random, data.Length), NativeLzma.Action.FullFlush, before),
            Layout.Threads => StreamEncodeMt(data, options, check, 2, (ulong)random.Next(8_000, 70_000), before: before),
            // liblzma refuses LZMA_SYNC_FLUSH with a branch filter: their pieces go without a flush.
            _ => StreamEncodeInSteps(data, options, check, Steps(random, data.Length), filter is 0 or FilterId.Delta ? NativeLzma.Action.SyncFlush : NativeLzma.Action.Run, before),
        };
    }

    /// <summary>The option a filter takes: a start offset aligned as it requires, or a delta distance.</summary>
    public static uint Option(ulong filter, Random random) => filter switch
    {
        0 => 0,
        FilterId.Delta => (uint)random.Next(1, 257),
        _ => random.Next(3) == 0 ? 0 : (uint)random.Next() & ~(Alignment(filter) - 1),
    };

    public static uint Alignment(ulong filter) => filter switch
    {
        FilterId.PowerPC or FilterId.Arm or FilterId.Sparc or FilterId.Arm64 => 4,
        FilterId.IA64 => 16,
        FilterId.ArmThumb or FilterId.RiscV => 2,
        _ => 1,
    };

    /// <summary>A few pieces of random lengths, together less than <paramref name="length"/>.</summary>
    public static int[] Steps(Random random, int length)
    {
        var steps = new List<int>();
        int left = length;
        for (int n = random.Next(1, 6); n > 0 && left > 0; n--)
        {
            int step = random.Next(left + 1);
            steps.Add(step);
            left -= step;
        }

        return steps.ToArray();
    }

    /// <summary>Streams one after the other, with zeros between and after them as the format allows (multiples of four).</summary>
    public static byte[] Concatenate(Random random, params byte[][] streams) =>
        streams.SelectMany(s => s.Concat(new byte[4 * random.Next(3)])).ToArray();
}
