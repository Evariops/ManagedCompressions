using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ManagedCompressions.Zstd.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zstd.Tests.Streaming;

/// <summary>
/// What the process shares between streams: <see cref="ZstdStream"/>'s pool of encoders and decoders,
/// and a prepared <see cref="ZstdDictionary"/>. Many threads at once, each its own content, some streams
/// dropped half-way: every frame is the frame one thread alone writes, every content the content it
/// compressed. A codec two streams held at once, or one handed out before it was reset, would mix them.
/// </summary>
public sealed class ConcurrencyTests
{
    private static readonly int Rounds = TestBuild.Debug ? 15 : 40;

    [Fact]
    public void Streams_on_many_threads_never_mix()
    {
        int threads = Math.Max(4, Environment.ProcessorCount * 2);
        CompressionLevel[] levels = [CompressionLevel.Fastest, CompressionLevel.Optimal];
        var failures = new ConcurrentQueue<string>();
        Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, thread =>
        {
            var random = new Random(thread);
            for (int round = 0; round < Rounds; round++)
            {
                byte[] content = DataKinds.Generate(DataKinds.All[random.Next(DataKinds.All.Length)], random.Next(1, 300_000), thread * 1000 + round);
                CompressionLevel level = levels[random.Next(levels.Length)];
                int numeric = level == CompressionLevel.Fastest ? 1 : ZstdCompressor.DefaultLevel;

                byte[] expected = Write(output => new ZstdStream(output, new ZstdEncoder(numeric), leaveOpen: true), content);
                byte[] frame = Write(output => new ZstdStream(output, level, leaveOpen: true), content);
                if (!frame.AsSpan().SequenceEqual(expected))
                {
                    failures.Enqueue($"thread {thread}, round {round}: the pool's encoder wrote {frame.Length} bytes, a new one {expected.Length}");
                }

                // A stream dropped half-way returns its decoder, mid-frame, to the pool: the next one is reset.
                if (random.Next(3) == 0)
                {
                    using var input = new MemoryStream(frame);
                    using var dropped = new ZstdStream(input, CompressionMode.Decompress);
                    dropped.ReadExactly(new byte[Math.Min(content.Length, random.Next(1, 1000))]);
                }

                // And a compression stream dropped after some writes ends its frame and returns its encoder.
                if (random.Next(3) == 0)
                {
                    Write(output => new ZstdStream(output, level, leaveOpen: true), content.AsSpan(0, content.Length / 2).ToArray());
                }

                byte[] read = Read(frame);
                if (!read.AsSpan().SequenceEqual(content))
                {
                    failures.Enqueue($"thread {thread}, round {round}: read {read.Length} bytes of {content.Length}, or other bytes");
                }
            }
        });

        Assert.True(failures.IsEmpty, string.Join(Environment.NewLine, failures.Take(5)));
    }

    [Fact]
    public void A_prepared_dictionary_serves_many_threads_at_once()
    {
        (byte[] bytes, _) = Dictionaries.Get("json", "trained");
        ZstdDictionary dictionary = ZstdDictionary.Create(bytes, 3);
        int threads = Math.Max(4, Environment.ProcessorCount * 2);
        byte[][] contents = [.. Enumerable.Range(0, threads).Select(t => DataKinds.Generate("json", 2000 + t * 997, t))];
        byte[][] expected = [.. contents.Select(c => Compress(new ZstdCompressor(new ZstdCompressionOptions { PreparedDictionary = dictionary }), c))];
        var failures = new ConcurrentQueue<string>();
        using var start = new Barrier(threads);
        Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, thread =>
        {
            var compressor = new ZstdCompressor(new ZstdCompressionOptions { PreparedDictionary = dictionary });
            var decompressor = new ZstdDecompressor(dictionary);
            start.SignalAndWait();
            for (int round = 0; round < Rounds * 5; round++)
            {
                byte[] frame = Compress(compressor, contents[thread]);
                if (!frame.AsSpan().SequenceEqual(expected[thread]))
                {
                    failures.Enqueue($"thread {thread}, round {round}: {frame.Length} bytes, one thread's {expected[thread].Length}");
                }

                byte[] content = new byte[contents[thread].Length];
                if (decompressor.Decompress(frame, content, out _, out int written) != System.Buffers.OperationStatus.Done
                    || !content.AsSpan(0, written).SequenceEqual(contents[thread]))
                {
                    failures.Enqueue($"thread {thread}, round {round}: decoded otherwise");
                }
            }
        });

        Assert.True(failures.IsEmpty, string.Join(Environment.NewLine, failures.Take(5)));
    }

    private static byte[] Compress(ZstdCompressor compressor, byte[] source)
    {
        byte[] destination = new byte[ZstdCompressor.GetMaxCompressedLength(source.Length)];
        Assert.Equal(System.Buffers.OperationStatus.Done, compressor.Compress(source, destination, out _, out int written));
        return destination.AsSpan(0, written).ToArray();
    }

    private static byte[] Write(Func<Stream, ZstdStream> open, byte[] content)
    {
        using var output = new MemoryStream();
        using (ZstdStream zstd = open(output))
        {
            for (int at = 0; at < content.Length;)
            {
                int take = Math.Min(50_000, content.Length - at);
                zstd.Write(content, at, take);
                at += take;
            }
        }

        return output.ToArray();
    }

    private static byte[] Read(byte[] frame)
    {
        using var input = new MemoryStream(frame);
        using var zstd = new ZstdStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        zstd.CopyTo(output);
        return output.ToArray();
    }
}
