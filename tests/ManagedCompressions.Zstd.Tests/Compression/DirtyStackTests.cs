using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using ManagedCompressions.Zstd.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zstd.Tests.Compression;

/// <summary>
/// The library is built with <c>SkipLocalsInit</c>: its stack buffers start with whatever the stack held.
/// Each must be written before it is read. Compressions and decompressions run right after the stack
/// below them was filled with one byte, then with another: the same frames, the same content.
/// </summary>
public sealed class DirtyStackTests
{
    [Fact]
    public void Codecs_write_alike_whatever_the_stack_held()
    {
        (byte[] dictionary, _) = Dictionaries.Get("json", "trained");
        int seed = 1;
        foreach (int level in (int[])[ZstdCompressor.MinLevel, -1, 1, 3, 7, 12, 17, 19, 22])
        {
            foreach (string kind in (string[])["text", "json", "mixed", "incompressible"])
            {
                byte[] source = DataKinds.Generate(kind, level >= 16 ? 40_000 : 200_000, seed++);
                byte[] a = Compress(0x11, level, source, null);
                byte[] b = Compress(0xEE, level, source, null);
                Assert.True(a.AsSpan().SequenceEqual(b), $"level {level}, {kind}: {a.Length} and {b.Length} bytes");
                byte[] withDictionary = Compress(0x11, level, source, dictionary);
                Assert.True(withDictionary.AsSpan().SequenceEqual(Compress(0xEE, level, source, dictionary)), $"level {level}, {kind}, dictionary");

                Assert.True(Decompress(0x11, a, source.Length, null).AsSpan().SequenceEqual(Decompress(0xEE, a, source.Length, null)), $"level {level}, {kind}: decoded");
                Assert.True(Decompress(0x11, withDictionary, source.Length, dictionary).AsSpan().SequenceEqual(Decompress(0xEE, withDictionary, source.Length, dictionary)), $"level {level}, {kind}: decoded with the dictionary");
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] Compress(byte fill, int level, byte[] source, byte[]? dictionary)
    {
        DirtyStack(fill);
        var compressor = dictionary is null ? new ZstdCompressor(level) : new ZstdCompressor(new ZstdCompressionOptions { Level = level, Dictionary = dictionary });
        byte[] destination = new byte[ZstdCompressor.GetMaxCompressedLength(source.Length)];
        DirtyStack(fill);
        Assert.Equal(OperationStatus.Done, compressor.Compress(source, destination, out _, out int written));
        return destination.AsSpan(0, written).ToArray();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] Decompress(byte fill, byte[] frame, int size, byte[]? dictionary)
    {
        DirtyStack(fill);
        var decompressor = dictionary is null ? new ZstdDecompressor() : new ZstdDecompressor(dictionary);
        byte[] destination = new byte[size + 64];
        destination.AsSpan().Fill(0xC3);
        DirtyStack(fill);
        OperationStatus status = decompressor.Decompress(frame, destination, out _, out int written);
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
