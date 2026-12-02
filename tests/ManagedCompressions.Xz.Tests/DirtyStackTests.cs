using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using Xunit;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// The library is built with <c>SkipLocalsInit</c>: its stack buffers start with whatever the stack held
/// (the check's digest, the index's records, the filters' last bytes, the optimum parser's distances).
/// Each must be written before it is read. Compressions and decompressions run right after the stack
/// below them was filled with one byte, then with another: the same files, the same content.
/// </summary>
public sealed class DirtyStackTests
{
    [Fact]
    public void Codecs_write_alike_whatever_the_stack_held()
    {
        int seed = 1;
        foreach (int preset in (int[])[0, 1, 3, 6])
        {
            foreach (XzCheck check in (XzCheck[])[XzCheck.None, XzCheck.Crc32, XzCheck.Crc64, XzCheck.Sha256])
            {
                foreach (int filter in (int[])[0, 1, 2])
                {
                    var random = new Random(seed++);
                    byte[] source = Shapes.Make(random, 150_000, random.Next(Shapes.Count));
                    byte[] a = Compress(0x11, preset, check, filter, source);
                    byte[] b = Compress(0xEE, preset, check, filter, source);
                    string name = $"preset {preset}, check {check}, filter {filter}";
                    Assert.True(a.AsSpan().SequenceEqual(b), $"{name}: {a.Length} and {b.Length} bytes");
                    Assert.True(Decompress(0x11, a, source.Length).AsSpan().SequenceEqual(Decompress(0xEE, a, source.Length)), $"{name}: decoded");
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] Compress(byte fill, int preset, XzCheck check, int filter, byte[] source)
    {
        var lzma = LzmaOptions.FromPreset(preset);
        lzma.DictionarySize = Math.Min(lzma.DictionarySize, 1 << 20);
        var options = new XzCompressionOptions { Lzma2 = lzma, Check = check };
        if (filter == 1)
        {
            options.Filters.Add(XzFilter.Delta(2));
        }
        else if (filter == 2)
        {
            options.Filters.Add(XzFilter.Arm64());
        }

        DirtyStack(fill);
        var compressor = new XzCompressor(options);
        byte[] destination = new byte[XzCompressor.GetMaxCompressedLength(source.Length)];
        DirtyStack(fill);
        Assert.Equal(OperationStatus.Done, compressor.Compress(source, destination, out _, out int written));
        return destination.AsSpan(0, written).ToArray();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] Decompress(byte fill, byte[] file, int size)
    {
        DirtyStack(fill);
        var decompressor = new XzDecompressor();
        byte[] whole = new byte[size + 64];
        whole.AsSpan().Fill(0xC3);
        DirtyStack(fill);
        OperationStatus status = decompressor.Decompress(file, whole, out _, out int written);

        DirtyStack(fill);
        var decoder = new XzDecoder();
        byte[] streamed = new byte[size + 64];
        streamed.AsSpan().Fill(0xC3);
        DirtyStack(fill);
        OperationStatus streamedStatus = decoder.Decompress(file, streamed, out _, out int streamedWritten);
        return [(byte)status, .. BitConverter.GetBytes(written), .. whole, (byte)streamedStatus, .. BitConverter.GetBytes(streamedWritten), .. streamed];
    }

    /// <summary>128 KiB of the stack below the caller filled with <paramref name="fill"/>, left as it is on return.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DirtyStack(byte fill)
    {
        Span<byte> stack = stackalloc byte[128 << 10];
        stack.Fill(fill);
        s_sink += stack[fill];
    }

    /// <summary>What <see cref="DirtyStack"/> reads back, so that its stores are not elided.</summary>
    private static int s_sink;
}
