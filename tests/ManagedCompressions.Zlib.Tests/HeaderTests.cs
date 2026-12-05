using System;
using System.Buffers;
using System.Collections.Generic;
using ManagedCompressions.Zlib.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>
/// The headers zlib-ng does not write: gzip's optional fields (FEXTRA, FNAME, FCOMMENT, FHCRC), whole,
/// cut anywhere and damaged; and zlib's preset dictionary flag. The same verdict and error as zlib-ng.
/// </summary>
public sealed class HeaderTests
{
    /// <summary>A gzip member with the optional fields <paramref name="flags"/> names, around a deflate stream.</summary>
    private static byte[] GzipMember(byte[] deflate, byte[] content, int flags, byte[] extra, string name, string comment, bool goodHeaderCrc = true)
    {
        var bytes = new List<byte> { 0x1F, 0x8B, 8, (byte)flags, 1, 2, 3, 4, 0, 3 };
        if ((flags & 0x04) != 0)
        {
            bytes.Add((byte)extra.Length);
            bytes.Add((byte)(extra.Length >> 8));
            bytes.AddRange(extra);
        }

        if ((flags & 0x08) != 0)
        {
            bytes.AddRange(System.Text.Encoding.ASCII.GetBytes(name));
            bytes.Add(0);
        }

        if ((flags & 0x10) != 0)
        {
            bytes.AddRange(System.Text.Encoding.ASCII.GetBytes(comment));
            bytes.Add(0);
        }

        if ((flags & 0x02) != 0)
        {
            uint crc = NativeZlib.Crc32(bytes.ToArray()) ^ (goodHeaderCrc ? 0u : 1u);
            bytes.Add((byte)crc);
            bytes.Add((byte)(crc >> 8));
        }

        bytes.AddRange(deflate);
        uint check = NativeZlib.Crc32(content);
        bytes.AddRange(BitConverter.GetBytes(check));
        bytes.AddRange(BitConverter.GetBytes(content.Length));
        return bytes.ToArray();
    }

    public static TheoryData<int> GzipFlags()
    {
        TheoryData<int> flags = [];
        for (int f = 0; f < 32; f++)
        {
            flags.Add(f);
        }

        // The reserved bits, which zlib-ng refuses.
        flags.Add(0x20);
        flags.Add(0x48);
        flags.Add(0x80);
        return flags;
    }

    [Theory]
    [MemberData(nameof(GzipFlags))]
    public void GzipsOptionalFieldsGetZlibNgsVerdict(int flags)
    {
        byte[] content = DataKinds.Generate("text", 3000);
        byte[] deflate = NativeZlib.Compress(content, 6, ZlibFormat.Deflate);
        var decompressor = new ZlibDecompressor(ZlibFormat.Gzip);
        foreach (int extraLength in new[] { 0, 1, 300 })
        {
            byte[] extra = DataKinds.Generate("incompressible", extraLength, extraLength);
            foreach (bool goodCrc in new[] { true, false })
            {
                byte[] member = GzipMember(deflate, content, flags, extra, "file.txt", "a comment", goodCrc);
                for (int cut = 0; cut <= member.Length; cut += cut < 400 || member.Length - cut < 20 ? 1 : 101)
                {
                    foreach (int capacity in new[] { content.Length, content.Length - 1, 0 })
                    {
                        Check(decompressor, member.AsSpan(0, cut), capacity, ZlibFormat.Gzip, $"flags {flags:X2} extra {extraLength} crc {goodCrc} cut {cut} cap {capacity}");
                    }
                }
            }
        }
    }

    [Fact]
    public void GzipsTrailerIsCheckedAsZlibNgChecksIt()
    {
        byte[] content = DataKinds.Generate("json", 2000);
        byte[] member = NativeZlib.Compress(content, 6, ZlibFormat.Gzip);
        var decompressor = new ZlibDecompressor(ZlibFormat.Gzip);
        for (int at = member.Length - 8; at < member.Length; at++)
        {
            for (int bit = 0; bit < 8; bit++)
            {
                byte[] damaged = (byte[])member.Clone();
                damaged[at] ^= (byte)(1 << bit);
                Check(decompressor, damaged, content.Length, ZlibFormat.Gzip, $"byte {at} bit {bit}");
            }
        }
    }

    [Fact]
    public void ZlibsHeaderAndTrailerAreCheckedAsZlibNgChecksThem()
    {
        byte[] content = DataKinds.Generate("text", 2000);
        byte[] stream = NativeZlib.Compress(content, 6, ZlibFormat.Zlib);
        var decompressor = new ZlibDecompressor(ZlibFormat.Zlib);

        // Every first two bytes: the method, the window, the check, the preset dictionary flag.
        for (int cmf = 0; cmf < 256; cmf++)
        {
            for (int flg = 0; flg < 256; flg++)
            {
                byte[] variant = (byte[])stream.Clone();
                variant[0] = (byte)cmf;
                variant[1] = (byte)flg;
                Check(decompressor, variant, content.Length, ZlibFormat.Zlib, $"header {cmf:X2}{flg:X2}");
                if ((flg & 0x20) != 0 && (cmf * 256 + flg) % 31 == 0)
                {
                    // A preset dictionary's identifier, whole or cut.
                    for (int cut = 2; cut <= 6; cut++)
                    {
                        Check(decompressor, variant.AsSpan(0, cut), content.Length, ZlibFormat.Zlib, $"header {cmf:X2}{flg:X2} cut {cut}");
                    }
                }
            }
        }

        for (int at = stream.Length - 4; at < stream.Length; at++)
        {
            byte[] damaged = (byte[])stream.Clone();
            damaged[at] ^= 0x10;
            Check(decompressor, damaged, content.Length, ZlibFormat.Zlib, $"trailer byte {at}");
        }
    }

    [Fact]
    public void TheWrongFormatGetsZlibNgsVerdict()
    {
        byte[] content = DataKinds.Generate("text", 1000);
        foreach (ZlibFormat written in new[] { ZlibFormat.Deflate, ZlibFormat.Zlib, ZlibFormat.Gzip })
        {
            byte[] stream = NativeZlib.Compress(content, 6, written);
            foreach (ZlibFormat read in new[] { ZlibFormat.Deflate, ZlibFormat.Zlib, ZlibFormat.Gzip })
            {
                Check(new ZlibDecompressor(read), stream, content.Length + 100, read, $"{written} read as {read}");
            }
        }
    }

    internal static void Check(ZlibDecompressor decompressor, ReadOnlySpan<byte> input, int capacity, ZlibFormat format, string what)
    {
        var expected = Oracle.Expected(input, capacity, format);
        byte[] output = new byte[capacity];
        OperationStatus status = decompressor.Decompress(input, output, out int consumed, out int written);
        Assert.True(
            expected.Status == status && expected.Error == decompressor.LastError,
            $"{format} {what}: zlib-ng {expected.Status}/{expected.Error}, managed {status}/{decompressor.LastError}");
        if (status == OperationStatus.Done)
        {
            Assert.Equal(expected.Consumed, consumed);
            Assert.Equal(expected.Content.Length, written);
            Assert.True(expected.Content.AsSpan().SequenceEqual(output.AsSpan(0, written)), $"{format} {what}: content differs");
        }
        else
        {
            Assert.Equal(0, consumed);
            Assert.Equal(0, written);
        }
    }
}
