using System;
using System.Linq;
using Xunit;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// The oracle itself. It must be liblzma 5.8.4, whose streams the encoder will write and whose verdicts
/// the decoder gives: another version fails here, rather than in every differential test at once.
/// </summary>
public sealed class OracleTests
{
    [Fact]
    public void TheOracleIsLiblzma5_8_4() => Assert.Equal(50080042u, NativeLzma.VersionNumber);

    [Fact]
    public void TheOracleReadsWhatItWrites()
    {
        byte[] data = Enumerable.Range(0, 100_000).Select(i => (byte)(i * 7 / 1000)).ToArray();
        byte[] xz = NativeLzma.EasyEncode(data, 6);
        byte[] output = new byte[data.Length];
        Assert.Equal(NativeLzma.Ret.Ok, NativeLzma.StreamBufferDecode(xz, output, NativeLzma.Concatenated, out int consumed, out int written));
        Assert.Equal(xz.Length, consumed);
        Assert.Equal(data.Length, written);
        Assert.True(data.AsSpan().SequenceEqual(output));

        byte[] raw = NativeLzma.RawEncode(data, NativeLzma.Preset(1));
        Assert.Equal(NativeLzma.Ret.Ok, NativeLzma.RawDecode(raw, 1 << 20, output, out consumed, out written));
        Assert.Equal(raw.Length, consumed);
        Assert.True(data.AsSpan().SequenceEqual(output.AsSpan(0, written)));
    }

    /// <summary>xz-utils' test files are there: with CI=true, a run without them fails.</summary>
    [Fact]
    public void TheTestFilesAreThere()
    {
        TestData.Require("README");
        Assert.Contains("good-1-lzma2-1.xz", TestData.Files("*.xz"));
    }
}
