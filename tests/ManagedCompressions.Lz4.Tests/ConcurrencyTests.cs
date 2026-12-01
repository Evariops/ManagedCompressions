using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>
/// What the process shares between streams: <see cref="Lz4Stream"/>'s pool of encoders and decoders.
/// Many threads at once, each its own content, some streams dropped half-way: every frame is the frame
/// one thread alone writes, every content the content it compressed. A codec two streams held at once,
/// or one handed out before it was reset, would mix them.
/// </summary>
public sealed class ConcurrencyTests
{
    private static readonly int Rounds = TestBuild.Debug ? 15 : 40;

    [Fact]
    public void Streams_on_many_threads_never_mix()
    {
        int threads = Math.Max(4, Environment.ProcessorCount * 2);
        CompressionLevel[] levels = [CompressionLevel.Fastest, CompressionLevel.SmallestSize];
        var failures = new ConcurrentQueue<string>();
        Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, thread =>
        {
            var random = new Random(thread);
            for (int round = 0; round < Rounds; round++)
            {
                int size = random.Next(4) == 0 ? random.Next(0, 1000) : random.Next(1000, 300_000);
                byte[] content = random.Next(2) == 0 ? Lz4FrameEncoderTests.Record(random, size) : Lz4BlockTests.Shaped(random, size, random.Next(Lz4BlockTests.Shapes));
                CompressionLevel level = levels[random.Next(levels.Length)];
                int numeric = level == CompressionLevel.SmallestSize ? Lz4Compressor.MaxLevel : 0;

                byte[] expected = Write(output => new Lz4Stream(output, new Lz4FrameEncoder(numeric), leaveOpen: true), content);
                byte[] frame = Write(output => new Lz4Stream(output, level, leaveOpen: true), content);
                if (!frame.AsSpan().SequenceEqual(expected))
                {
                    failures.Enqueue($"thread {thread}, round {round}: the pool's encoder wrote {frame.Length} bytes, a new one {expected.Length}");
                }

                // A stream dropped half-way returns its decoder, mid-frame, to the pool: the next one is reset.
                if (random.Next(3) == 0 && content.Length > 0)
                {
                    using var dropped = new Lz4Stream(new MemoryStream(frame), CompressionMode.Decompress);
                    dropped.ReadExactly(new byte[Math.Min(content.Length, random.Next(1, 1000))]);
                }

                // And a compression stream dropped after some writes ends its frame and returns its encoder.
                if (random.Next(3) == 0)
                {
                    Write(output => new Lz4Stream(output, level, leaveOpen: true), content.AsSpan(0, content.Length / 2).ToArray());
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

    private static byte[] Write(Func<Stream, Lz4Stream> open, byte[] content)
    {
        using var output = new MemoryStream();
        using (Lz4Stream lz4 = open(output))
        {
            for (int at = 0; at < content.Length;)
            {
                int take = Math.Min(50_000, content.Length - at);
                lz4.Write(content, at, take);
                at += take;
            }
        }

        return output.ToArray();
    }

    private static byte[] Read(byte[] frame)
    {
        using var input = new MemoryStream(frame);
        using var lz4 = new Lz4Stream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        lz4.CopyTo(output);
        return output.ToArray();
    }
}
