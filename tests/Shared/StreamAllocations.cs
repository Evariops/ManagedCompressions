using System;
using System.IO;
using Xunit;

namespace ManagedCompressions.Tests;

/// <summary>
/// The tests that measure what a stream allocates beside the pool its codecs come from, which the whole
/// process shares: run alone, after the others, so that no other test takes a codec from it or empties
/// it by causing gen 2 collections meanwhile.
/// </summary>
[CollectionDefinition(nameof(PoolCollection), DisableParallelization = true)]
public sealed class PoolCollection;

/// <summary>
/// What a library's stream allocates once the pool holds its codec and the shared array pool its
/// buffers: the stream object, whatever the content's size. Each library's tests hold the number as a
/// ratchet, for the settings whose codec the pool keeps. Linked into each library's tests.
/// </summary>
internal static class StreamAllocations
{
    /// <summary>
    /// The bytes a stream of <paramref name="compress"/> allocates to compress <paramref name="data"/>,
    /// the pool warm; what it wrote reads back as the data through <paramref name="decompress"/>.
    /// </summary>
    public static long Compressing(Func<Stream, Stream> compress, Func<Stream, Stream> decompress, byte[] data, int streams = 10)
    {
        var compressed = new MemoryStream(data.Length + (data.Length >> 3) + (1 << 16));
        void Compress()
        {
            compressed.SetLength(0);
            using Stream stream = compress(compressed);
            stream.Write(data);
        }

        Compress();
        Compress();
        compressed.Position = 0;
        var content = new MemoryStream(data.Length);
        using (Stream reader = decompress(compressed))
        {
            reader.CopyTo(content);
        }

        Assert.True(data.AsSpan().SequenceEqual(content.GetBuffer().AsSpan(0, (int)content.Length)), "the stream's bytes read back as the data");
        return LeastPerStream(Compress, streams);
    }

    /// <summary>
    /// The bytes a stream of <paramref name="decompress"/> allocates to read <paramref name="compressed"/>,
    /// the pool warm; it reads <paramref name="data"/>.
    /// </summary>
    public static long Decompressing(Func<Stream, Stream> decompress, byte[] compressed, byte[] data, int streams = 20)
    {
        var source = new MemoryStream(compressed, writable: false);
        byte[] output = new byte[data.Length + 1];
        int total = 0;
        void Decompress()
        {
            source.Position = 0;
            using Stream stream = decompress(source);
            total = 0;
            int read;
            while ((read = stream.Read(output, total, output.Length - total)) > 0)
            {
                total += read;
            }
        }

        Decompress();
        Decompress();
        Assert.Equal(data.Length, total);
        Assert.True(data.AsSpan().SequenceEqual(output.AsSpan(0, total)), "the stream reads the data");
        return LeastPerStream(Decompress, streams);
    }

    /// <summary><paramref name="data"/> as a stream of <paramref name="compress"/> writes it.</summary>
    public static byte[] Compress(Func<Stream, Stream> compress, byte[] data)
    {
        var compressed = new MemoryStream();
        using (Stream stream = compress(compressed))
        {
            stream.Write(data);
        }

        return compressed.ToArray();
    }

    /// <summary>
    /// The least, over several rounds, of what <paramref name="stream"/> allocates per call: an allocation
    /// of the stream's shows in every round, while the runtime's own (tiering, the test framework on a
    /// shared thread) come and go.
    /// </summary>
    public static long LeastPerStream(Action stream, int streams)
    {
        long perStream = long.MaxValue;
        for (int round = 0; round < 5; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < streams; i++)
            {
                stream();
            }

            perStream = Math.Min(perStream, (GC.GetAllocatedBytesForCurrentThread() - before) / streams);
        }

        return perStream;
    }

    /// <summary>
    /// Content of <paramref name="size"/> bytes that compresses, without being trivial: copies of what
    /// came before, of a few bytes to a few hundred, between short runs of noise.
    /// </summary>
    public static byte[] Content(int size)
    {
        var random = new Random(size);
        byte[] data = new byte[size];
        int length = 0;
        while (length < size)
        {
            if (length == 0 || random.Next(4) == 0)
            {
                int noise = Math.Min(random.Next(1, 64), size - length);
                random.NextBytes(data.AsSpan(length, noise));
                length += noise;
                continue;
            }

            int copy = Math.Min(random.Next(4, 300), size - length);
            int from = random.Next(0, length);
            for (int i = 0; i < copy; i++)
            {
                data[length + i] = data[from + i];
            }

            length += copy;
        }

        return data;
    }
}
