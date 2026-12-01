using System;
using System.Buffers;
using System.Collections.Generic;
using Xunit;
using static ManagedCompressions.Xz.Tests.NativeLzma;

namespace ManagedCompressions.Xz.Tests;

/// <summary>Files with filters before LZMA2, against liblzma's <c>lzma_stream_buffer_encode</c>, byte for byte.</summary>
public sealed unsafe class XzCompressorFilterTests
{
    public static TheoryData<int, int> Chains()
    {
        var rows = new TheoryData<int, int>();
        for (int i = 1; i < XzSamples.Filters.Length; i++)
        {
            rows.Add(i, 0);
            rows.Add(i, 1);
        }

        rows.Add(1, 2);
        rows.Add(2, 3);
        return rows;
    }

    /// <summary>
    /// Each filter, with and without a start offset (or two distances for delta); then chains: delta
    /// before x86, and three filters.
    /// </summary>
    [Theory]
    [MemberData(nameof(Chains))]
    public void FiltersWriteLiblzmasBytes(int filterIndex, int variant)
    {
        var random = new Random((filterIndex * 10) + variant);
        byte[] data = Shapes.Make(random, 200_000, 8);
        var managed = new List<XzFilter>();
        var native = new List<(ulong Id, uint Value)>();
        if (variant < 2)
        {
            ulong id = XzSamples.Filters[filterIndex];
            uint value = id == FilterId.Delta ? (variant == 0 ? 1u : 200u) : variant == 0 ? 0u : 0x1000u * XzSamples.Alignment(id);
            native.Add((id, value));
        }
        else if (variant == 2)
        {
            native.Add((FilterId.Delta, 4));
            native.Add((FilterId.X86, 0));
        }
        else
        {
            native.Add((FilterId.Arm64, 64));
            native.Add((FilterId.Delta, 2));
            native.Add((FilterId.RiscV, 2));
        }

        foreach ((ulong id, uint value) in native)
        {
            managed.Add(id switch
            {
                FilterId.Delta => XzFilter.Delta((int)value),
                FilterId.X86 => XzFilter.X86(value),
                FilterId.PowerPC => XzFilter.PowerPC(value),
                FilterId.IA64 => XzFilter.IA64(value),
                FilterId.Arm => XzFilter.Arm(value),
                FilterId.ArmThumb => XzFilter.ArmThumb(value),
                FilterId.Sparc => XzFilter.Sparc(value),
                FilterId.Arm64 => XzFilter.Arm64(value),
                _ => XzFilter.RiscV(value),
            });
        }

        byte[] expected = NativeEncode(data, native);
        var options = new XzCompressionOptions { Preset = 3 };
        foreach (XzFilter filter in managed)
        {
            options.Filters.Add(filter);
        }

        var compressor = new XzCompressor(options);
        byte[] output = new byte[XzCompressor.GetMaxCompressedLength(data.Length)];
        Assert.Equal(OperationStatus.Done, compressor.Compress(data, output, out _, out int written));
        Lzma2EncoderTests.AssertSame(expected, output.AsSpan(0, written).ToArray(), $"filters {string.Join(",", native)}");

        byte[] back = new byte[data.Length];
        Assert.Equal(OperationStatus.Done, new XzDecompressor().Decompress(output.AsSpan(0, written), back, out _, out _));
        Assert.True(data.AsSpan().SequenceEqual(back));
    }

    [Fact]
    public void InvalidFiltersAreRefused()
    {
        Assert.Throws<ArgumentException>(() => XzFilter.Arm(2));
        Assert.Throws<ArgumentException>(() => XzFilter.IA64(8));
        Assert.Throws<ArgumentOutOfRangeException>(() => XzFilter.Delta(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => XzFilter.Delta(257));
        var options = new XzCompressionOptions();
        for (int i = 0; i < 4; i++)
        {
            options.Filters.Add(XzFilter.X86());
        }

        Assert.Throws<ArgumentException>(() => new XzCompressor(options));
    }

    private static byte[] NativeEncode(byte[] data, List<(ulong Id, uint Value)> filters)
    {
        BcjOptions* bcj = stackalloc BcjOptions[3];
        DeltaOptions* delta = stackalloc DeltaOptions[3];
        Filter[] chain = new Filter[filters.Count];
        for (int i = 0; i < filters.Count; i++)
        {
            (ulong id, uint value) = filters[i];
            bcj[i] = new BcjOptions { StartOffset = value };
            delta[i] = new DeltaOptions { Type = 0, Dist = value };
            chain[i] = new Filter { Id = id, Options = id == FilterId.Delta ? delta + i : value == 0 ? null : bcj + i };
        }

        return StreamEncode(data, Preset(3), Check.Crc64, chain);
    }
}
