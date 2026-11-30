using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using ManagedCompressions.Zstd.Tests.Fuzz;
using ManagedCompressions.Zstd.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zstd.Tests.Differential;

/// <summary>
/// The one-shot decoder against zstd's educational decoder, which follows RFC 8878 rather than libzstd:
/// libzstd's frames, valid and mutated, decoded by both. Where both decode, the same content; and the
/// decoder accepts no frame the educational decoder refuses: it shares none of libzstd's leniencies
/// that the format's rules forbid. The other way, it is the stricter one, where the educational decoder
/// skips a rule (the checksum, the declared content size, the block size limit, the dictionary named,
/// the window limit, reserved values), or where libzstd refuses too.
/// </summary>
/// <remarks>
/// One leniency the educational decoder cannot tell: Huffman codes of 12 bits, which RFC 8878 caps at 11,
/// and which libzstd and the decoder accept (<c>A_twelve_bit_tree_is_accepted_like_libzstd</c>); the
/// educational decoder takes up to 16.
/// </remarks>
public sealed class EducationalDecoderTests
{
    private static readonly int Mutations = TestBuild.Debug ? 1500 : 6000;

    [Fact]
    public void The_decoder_parts_from_the_format_only_where_it_says_so()
    {
        Assert.SkipWhen(EducationalDecoder.Instance is null && Environment.GetEnvironmentVariable("CI") != "true", "the educational decoder is not built: tools/native-ref/build.sh edu");
        EducationalDecoder oracle = EducationalDecoder.Instance ?? throw new InvalidOperationException("the educational decoder is not built: tools/native-ref/build.sh edu");
        var random = new Random(20261128);
        var frames = new List<byte[]>();
        foreach (string kind in DataKinds.All)
        {
            foreach (int size in (int[])[1, 2000, 40_000])
            {
                var options = new NativeZstdOptions { Quality = random.Next(-3, 20), AppendChecksum = random.Next(2) == 0 };
                frames.Add(NativeZstd.Compress(DataKinds.Generate(kind, size, frames.Count), options, noContentSize: random.Next(2) == 0));
            }
        }

        var mutator = new FrameMutator(random, frames);
        var oursOnly = new Dictionary<string, int>();
        var theirsOnly = new Dictionary<ZstdError, int>();
        var differ = new List<string>();
        byte[] ours = new byte[1 << 20];
        byte[] theirs = new byte[1 << 20];
        for (int i = 0; i < frames.Count + Mutations; i++)
        {
            byte[] frame = i < frames.Count ? frames[i] : mutator.Mutate(frames[random.Next(frames.Count)]);
            // Frame after frame, as the educational decoder reads them: a mutation may splice another in.
            var decoder = new ZstdDecompressor();
            int consumed = 0;
            int written = 0;
            OperationStatus status;
            do
            {
                status = decoder.Decompress(frame.AsSpan(consumed), ours.AsSpan(written), out int taken, out int wrote);
                consumed += taken;
                written += wrote;
            }
            while (status == OperationStatus.Done && consumed < frame.Length);

            bool decoded = status == OperationStatus.Done;
            long size = oracle.Decompress(frame, theirs, default);
            if (decoded && size >= 0)
            {
                if (size != written || !ours.AsSpan(0, written).SequenceEqual(theirs.AsSpan(0, (int)size)))
                {
                    differ.Add($"frame {i}: {written} bytes, the educational decoder's {size}");
                }
            }
            else if (decoded)
            {
                string key = "decoded";
                oursOnly[key] = oursOnly.GetValueOrDefault(key) + 1;
            }
            else if (size >= 0)
            {
                theirsOnly[decoder.LastError] = theirsOnly.GetValueOrDefault(decoder.LastError) + 1;
            }
        }

        Console.WriteLine($"decoded by the decoder alone: {oursOnly.GetValueOrDefault("decoded")}; by the educational decoder alone: {string.Join(", ", theirsOnly.Select(p => $"{p.Key} x{p.Value}"))}");
        Assert.True(differ.Count == 0, string.Join(Environment.NewLine, differ.Take(5)));
        Assert.True(oursOnly.Count == 0, $"the decoder accepted {oursOnly.GetValueOrDefault("decoded")} frames the educational decoder refuses");
    }
}
