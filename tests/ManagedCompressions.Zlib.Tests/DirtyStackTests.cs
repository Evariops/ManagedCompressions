using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using ManagedCompressions.Zlib.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>
/// The library is built with <c>SkipLocalsInit</c>: its stack buffers start with whatever the stack held.
/// Each must be written before it is read. Compressions and decompressions run right after the stack below
/// them was filled with one byte, then with another: the same verdict, the same bytes.
/// </summary>
public sealed class DirtyStackTests
{
    [Fact]
    public void Codecs_write_alike_whatever_the_stack_held()
    {
        int seed = 1;
        foreach (ZlibFormat format in new[] { ZlibFormat.Deflate, ZlibFormat.Zlib, ZlibFormat.Gzip })
        {
            foreach (int level in (int[])[0, 1, 2, 4, 6, 9])
            {
                foreach (string kind in (string[])["text", "json", "mixed"])
                {
                    byte[] source = DataKinds.Generate(kind, 150_000, seed++);
                    byte[] stream = NativeZlib.Compress(source, level, format);
                    Assert.True(Decompress(0x11, format, stream, source.Length).AsSpan().SequenceEqual(Decompress(0xEE, format, stream, source.Length)), $"{format} level {level}, {kind}: decoded");
                    Assert.True(Compress(0x11, format, level, source).AsSpan().SequenceEqual(Compress(0xEE, format, level, source)), $"{format} level {level}, {kind}: compressed");
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] Compress(byte fill, ZlibFormat format, int level, byte[] source)
    {
        DirtyStack(fill);
        var compressor = new ZlibCompressor(level, format);
        byte[] destination = new byte[ZlibCompressor.GetMaxCompressedLength(source.Length, format)];
        destination.AsSpan().Fill(0xC3);
        DirtyStack(fill);
        OperationStatus status = compressor.Compress(source, destination, out _, out int written);
        return [(byte)status, .. BitConverter.GetBytes(written), .. destination];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] Decompress(byte fill, ZlibFormat format, byte[] stream, int size)
    {
        DirtyStack(fill);
        var decompressor = new ZlibDecompressor(format);
        byte[] destination = new byte[size + 64];
        destination.AsSpan().Fill(0xC3);
        DirtyStack(fill);
        OperationStatus status = decompressor.Decompress(stream, destination, out _, out int written);
        return [(byte)status, .. BitConverter.GetBytes(written), .. destination];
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
