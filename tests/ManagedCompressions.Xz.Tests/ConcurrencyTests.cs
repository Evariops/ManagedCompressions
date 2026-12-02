using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// What the process shares between streams: the pools of encoders and decoders of <see cref="XzStream"/>
/// and <see cref="LzmaStream"/>. Many threads at once, each its own content, some streams dropped
/// half-way: every file is the file one thread alone writes, every content the content it compressed.
/// A codec two streams held at once, or one handed out before it was reset, would mix them.
/// </summary>
public sealed class ConcurrencyTests
{
    private static readonly int Rounds = TestBuild.Debug ? 6 : 16;

    [Fact]
    public void Streams_on_many_threads_never_mix()
    {
        int threads = Math.Max(4, Environment.ProcessorCount * 2);
        var failures = new ConcurrentQueue<string>();
        Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, thread =>
        {
            var random = new Random(thread);
            for (int round = 0; round < Rounds; round++)
            {
                bool xz = random.Next(2) == 0;
                byte[] content = Shapes.Make(random, random.Next(4) == 0 ? random.Next(0, 1000) : random.Next(1000, 200_000), random.Next(Shapes.Count));
                Func<Stream, Stream> fresh = xz ? s => new XzStream(s, new XzEncoder(0), leaveOpen: true) : s => new LzmaStream(s, new LzmaEncoder(0), leaveOpen: true);
                Func<Stream, Stream> pooled = xz ? s => new XzStream(s, CompressionLevel.Fastest, leaveOpen: true) : s => new LzmaStream(s, CompressionLevel.Fastest, leaveOpen: true);
                Func<Stream, Stream> reader = xz ? s => new XzStream(s, CompressionMode.Decompress) : s => new LzmaStream(s, CompressionMode.Decompress);

                byte[] expected = Write(fresh, content);
                byte[] file = Write(pooled, content);
                if (!file.AsSpan().SequenceEqual(expected))
                {
                    failures.Enqueue($"thread {thread}, round {round}: the pool's {(xz ? "XzEncoder" : "LzmaEncoder")} wrote {file.Length} bytes, a new one {expected.Length}");
                }

                // A stream dropped half-way returns its decoder, mid-file, to the pool: the next one is reset.
                if (random.Next(3) == 0 && content.Length > 0)
                {
                    using Stream dropped = reader(new MemoryStream(file));
                    dropped.ReadExactly(new byte[Math.Min(content.Length, random.Next(1, 1000))]);
                }

                // And a compression stream dropped after some writes ends its file and returns its encoder.
                if (random.Next(3) == 0)
                {
                    Write(pooled, content.AsSpan(0, content.Length / 2).ToArray());
                }

                using Stream input = reader(new MemoryStream(file));
                using var output = new MemoryStream();
                input.CopyTo(output);
                if (!output.ToArray().AsSpan().SequenceEqual(content))
                {
                    failures.Enqueue($"thread {thread}, round {round}: read {output.Length} bytes of {content.Length}, or other bytes");
                }
            }
        });

        Assert.True(failures.IsEmpty, string.Join(Environment.NewLine, failures.Take(5)));
    }

    private static byte[] Write(Func<Stream, Stream> open, byte[] content)
    {
        using var output = new MemoryStream();
        using (Stream stream = open(output))
        {
            for (int at = 0; at < content.Length;)
            {
                int take = Math.Min(50_000, content.Length - at);
                stream.Write(content, at, take);
                at += take;
            }
        }

        return output.ToArray();
    }
}
