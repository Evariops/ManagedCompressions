using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using ManagedCompressions.Brotli.Tests.Support;
using Xunit;

namespace ManagedCompressions.Brotli.Tests;

/// <summary>
/// The library is built with <c>SkipLocalsInit</c>: its stack buffers start with whatever the stack held.
/// Each must be written before it is read. Compressions and decompressions run right after the stack
/// below them was filled with one byte, then with another: the same streams, the same content.
/// </summary>
public sealed class DirtyStackTests
{
    [Fact]
    public void Codecs_write_alike_whatever_the_stack_held()
    {
        int seed = 1;
        foreach (int quality in (int[])[0, 1, 2, 4, 5, 7, 9, 10, 11])
        {
            foreach (int window in (int[])[10, 16, 22])
            {
                foreach (string kind in (string[])["text", "json", "mixed"])
                {
                    byte[] source = DataKinds.Generate(kind, quality >= 10 ? 20_000 : 150_000, seed++);
                    byte[] a = Compress(0x11, quality, window, source);
                    byte[] b = Compress(0xEE, quality, window, source);
                    Assert.True(a.AsSpan().SequenceEqual(b), $"quality {quality}, window {window}, {kind}: {a.Length} and {b.Length} bytes");
                    Assert.True(Decompress(0x11, a, source.Length).AsSpan().SequenceEqual(Decompress(0xEE, a, source.Length)), $"quality {quality}, window {window}, {kind}: decoded");
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] Compress(byte fill, int quality, int window, byte[] source)
    {
        DirtyStack(fill);
        var compressor = new BrotliCompressor(quality, window);
        byte[] destination = new byte[BrotliCompressor.GetMaxCompressedLength(source.Length)];
        DirtyStack(fill);
        Assert.Equal(OperationStatus.Done, compressor.Compress(source, destination, out _, out int written));
        return destination.AsSpan(0, written).ToArray();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] Decompress(byte fill, byte[] stream, int size)
    {
        DirtyStack(fill);
        var decompressor = new BrotliDecompressor();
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
