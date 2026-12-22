using System;
using System.Buffers;
using Xunit;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// A <c>.lzma</c> file that declares its size and ends with the end of payload marker all the same,
/// which liblzma accepts: cut anywhere between two calls, or given a byte at a time, it decodes, as it
/// does with liblzma. liblzma up to 5.8.4 refused it when the cut fell inside the marker's symbol: its
/// decoder forgot, from one call to the next, that the marker had begun (fixed in 5.8.5 by commit
/// 9b4841c6). This decoder keeps what it decodes across calls, and never refused it.
/// </summary>
public sealed class LzmaEndMarkerTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(100)]
    [InlineData(5000)]
    [InlineData(70_000)]
    public void A_size_and_an_end_marker_cut_anywhere_decode(int size)
    {
        byte[] data = Shapes.Make(new Random(size), size, 2);
        byte[] file = LzmaDecompressorTests.Encode(data, 1, LzmaDecompressorTests.Ending.SizeAndMarker);

        // Every cut in the last 40 bytes, where the marker lies, and some before them.
        var random = new Random(size + 1);
        var cuts = new System.Collections.Generic.SortedSet<int>();
        for (int cut = Math.Max(1, file.Length - 40); cut < file.Length; cut++)
        {
            cuts.Add(cut);
        }

        for (int k = 0; k < 40 && file.Length > 41; k++)
        {
            cuts.Add(random.Next(1, file.Length - 40));
        }

        foreach (int cut in cuts)
        {
            var decoder = new LzmaDecoder();
            byte[] output = new byte[size + 16];
            Assert.Equal(OperationStatus.NeedMoreData, decoder.Decompress(file.AsSpan(0, cut), output, out int consumed, out int written));
            Assert.Equal(cut, consumed);
            Assert.True(decoder.Decompress(file.AsSpan(cut), output.AsSpan(written), out _, out int rest) == OperationStatus.Done, $"cut at {cut} of {file.Length}: {decoder.LastError}");
            Assert.True(data.AsSpan().SequenceEqual(output.AsSpan(0, written + rest)), $"cut at {cut}");

            NativeLzma.Ret native = NativeLzma.AloneDecode(file, out byte[] content, out int leftover, cut: cut);
            Assert.True(native == NativeLzma.Ret.StreamEnd && leftover == 0 && data.AsSpan().SequenceEqual(content), $"cut at {cut} of {file.Length}: liblzma says {native}");
        }

        var bytewise = new LzmaDecoder();
        byte[] room = new byte[size + 16];
        int total = 0;
        OperationStatus status = OperationStatus.NeedMoreData;
        for (int i = 0; i < file.Length; i++)
        {
            status = bytewise.Decompress(file.AsSpan(i, 1), room.AsSpan(total), out _, out int wrote);
            total += wrote;
        }

        Assert.Equal(OperationStatus.Done, status);
        Assert.True(data.AsSpan().SequenceEqual(room.AsSpan(0, total)));
    }
}
