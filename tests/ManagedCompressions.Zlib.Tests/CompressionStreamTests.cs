using System;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using ManagedCompressions.Zlib.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>
/// <see cref="ZlibCompressionStream"/> both ways, against .NET's <c>DeflateStream</c>, <c>ZLibStream</c>
/// and <c>GZipStream</c>: what it writes they read, what they write it reads, in writes, reads and flushes
/// of every size, synchronously and asynchronously; the codecs it takes from the pool write and read as new
/// ones; invalid and truncated data is refused; one operation at a time.
/// </summary>
public sealed class CompressionStreamTests
{
    private static readonly ZlibFormat[] Formats = [ZlibFormat.Deflate, ZlibFormat.Zlib, ZlibFormat.Gzip];

    public static TheoryData<ZlibFormat, int> FormatsAndSeeds()
    {
        TheoryData<ZlibFormat, int> cases = [];
        foreach (ZlibFormat format in Formats)
        {
            for (int seed = 1; seed <= 3; seed++)
            {
                cases.Add(format, seed);
            }
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(FormatsAndSeeds))]
    public void What_it_writes_dotnet_reads_and_it_reads_back(ZlibFormat format, int seed)
    {
        var random = new Random(seed * 101 + (int)format);
        foreach (CompressionLevel level in Enum.GetValues<CompressionLevel>())
        {
            byte[] data = DataKinds.Generate(DataKinds.All[random.Next(DataKinds.All.Length)], random.Next(4) == 0 ? random.Next(100) : random.Next(300_000), random.Next());
            var compressed = new MemoryStream();
            using (var writer = new ZlibCompressionStream(compressed, level, format, leaveOpen: true))
            {
                for (int at = 0; at < data.Length;)
                {
                    int piece = Math.Min(data.Length - at, random.Next(4) == 0 ? random.Next(5) : random.Next(70_000));
                    writer.Write(data, at, piece);
                    at += piece;
                    if (random.Next(6) == 0)
                    {
                        writer.Flush();
                    }
                }
            }

            string what = $"{format} {level}, {data.Length} bytes";
            Assert.True(data.AsSpan().SequenceEqual(ReadWithDotNet(compressed.ToArray(), format)), $"{what}: .NET reads otherwise");
            Assert.True(data.AsSpan().SequenceEqual(Read(compressed.ToArray(), format, random)), $"{what}: the stream reads otherwise");
        }
    }

    [Theory]
    [MemberData(nameof(FormatsAndSeeds))]
    public async Task What_dotnet_writes_it_reads_in_reads_of_every_size(ZlibFormat format, int seed)
    {
        var random = new Random(seed * 7 + (int)format);
        foreach (CompressionLevel level in Enum.GetValues<CompressionLevel>())
        {
            byte[] data = DataKinds.Generate(DataKinds.All[random.Next(DataKinds.All.Length)], random.Next(300_000), random.Next());
            byte[] compressed = WriteWithDotNet(data, format, level);
            Assert.True(data.AsSpan().SequenceEqual(Read(compressed, format, random)), $"{format} {level}: read otherwise");

            var copied = new MemoryStream();
            await using (var reader = new ZlibCompressionStream(new MemoryStream(compressed), CompressionMode.Decompress, format))
            {
                await reader.CopyToAsync(copied, TestContext.Current.CancellationToken);
            }

            Assert.True(data.AsSpan().SequenceEqual(copied.ToArray()), $"{format} {level}: copied otherwise");

            var async = new MemoryStream();
            await using (var reader = new ZlibCompressionStream(new MemoryStream(compressed), CompressionMode.Decompress, format))
            {
                byte[] room = new byte[1 + random.Next(10_000)];
                int read;
                while ((read = await reader.ReadAsync(room, TestContext.Current.CancellationToken)) > 0)
                {
                    async.Write(room, 0, read);
                }
            }

            Assert.True(data.AsSpan().SequenceEqual(async.ToArray()), $"{format} {level}: read asynchronously otherwise");
        }
    }

    [Fact]
    public void Gzip_members_read_as_one_content()
    {
        byte[] first = DataKinds.Generate("text", 50_000, 1);
        byte[] second = DataKinds.Generate("json", 70_000, 2);
        byte[] members = [.. WriteWithDotNet(first, ZlibFormat.Gzip, CompressionLevel.Optimal), .. WriteWithDotNet(second, ZlibFormat.Gzip, CompressionLevel.Fastest)];
        Assert.True(((byte[])[.. first, .. second]).AsSpan().SequenceEqual(Read(members, ZlibFormat.Gzip, new Random(3))));
    }

    [Fact]
    public void The_underlying_stream_is_left_just_after_the_end()
    {
        foreach (ZlibFormat format in new[] { ZlibFormat.Deflate, ZlibFormat.Zlib })
        {
            byte[] data = DataKinds.Generate("text", 30_000, 4);
            byte[] compressed = WriteWithDotNet(data, format, CompressionLevel.Optimal);
            var underlying = new MemoryStream([.. compressed, 1, 2, 3]);
            using (var reader = new ZlibCompressionStream(underlying, CompressionMode.Decompress, format, leaveOpen: true))
            {
                var content = new MemoryStream();
                reader.CopyTo(content);
                Assert.True(data.AsSpan().SequenceEqual(content.ToArray()));
            }

            Assert.Equal(compressed.Length, underlying.Position);
        }
    }

    [Fact]
    public void Invalid_and_truncated_data_is_refused()
    {
        foreach (ZlibFormat format in Formats)
        {
            byte[] compressed = WriteWithDotNet(DataKinds.Generate("text", 20_000, 5), format, CompressionLevel.Optimal);
            Assert.Throws<InvalidDataException>(() => Read(compressed.AsSpan(0, compressed.Length - 3).ToArray(), format, new Random(1)));
            byte[] damaged = (byte[])compressed.Clone();
            damaged[damaged.Length / 2] ^= 0x55;
            damaged[damaged.Length / 2 + 1] ^= 0xAA;
            if (format != ZlibFormat.Deflate)
            {
                Assert.Throws<InvalidDataException>(() => Read(damaged, format, new Random(1)));
            }

            Assert.Throws<InvalidDataException>(() => Read(compressed[..1], format, new Random(1)));

            // Nothing at all reads as empty, as .NET's streams read it.
            Assert.Empty(Read([], format, new Random(1)));
        }

        // A preset dictionary: FDICT, then the dictionary's Adler-32.
        Assert.Throws<InvalidDataException>(() => Read([0x78, 0xBB, 0, 0, 0, 1, 3, 0], ZlibFormat.Zlib, new Random(1)));
    }

    [Fact]
    public void An_empty_stream_is_written_on_disposal()
    {
        foreach (ZlibFormat format in Formats)
        {
            var compressed = new MemoryStream();
            new ZlibCompressionStream(compressed, CompressionMode.Compress, format, leaveOpen: true).Dispose();
            Assert.True(compressed.Length > 0);
            Assert.Empty(ReadWithDotNet(compressed.ToArray(), format));
        }
    }

    [Fact]
    public void Pooled_codecs_write_and_read_as_new_ones()
    {
        var random = new Random(9);
        foreach (ZlibFormat format in Formats)
        {
            byte[] data = DataKinds.Generate("mixed", 200_000, 6);
            byte[] fresh = WriteWith(new ZlibCompressionOptions { Level = 6 }, data, format);
            for (int i = 0; i < 4; i++)
            {
                // Other content first, then the same content through a stream that takes the pooled encoder.
                WriteWith(CompressionLevel.Optimal, DataKinds.Generate("text", random.Next(100_000), random.Next()), format);
                Assert.True(fresh.AsSpan().SequenceEqual(WriteWith(CompressionLevel.Optimal, data, format)), $"{format}: a pooled encoder writes otherwise");
                Assert.True(data.AsSpan().SequenceEqual(Read(fresh, format, random)), $"{format}: a pooled decoder reads otherwise");
            }
        }
    }

    /// <summary>
    /// A stream of each format cut short, or with a byte changed, read again after its refusal, as a retry policy
    /// around a read loop does: the same refusal each time, nothing more given out (see
    /// <see cref="ManagedCompressions.Tests.ReadsAfterARefusal"/>).
    /// </summary>
    [Fact]
    public async System.Threading.Tasks.Task A_stream_read_again_after_its_refusal_is_refused_again_with_nothing_more_given_out()
    {
        byte[] content = DataKinds.Generate("text", 1_500_000, 9);
        foreach (ZlibFormat format in new[] { ZlibFormat.Deflate, ZlibFormat.Zlib, ZlibFormat.Gzip })
        {
            await ManagedCompressions.Tests.ReadsAfterARefusal.CheckAsync(
                s => new ZlibCompressionStream(s, CompressionMode.Decompress, format), content, WriteWith(CompressionLevel.Optimal, content, format));
        }
    }

    /// <summary>
    /// An underlying stream that holds nothing at all reads as empty, through every read, as .NET's
    /// streams read it; the first byte of a stream alone is still refused (see
    /// <see cref="ManagedCompressions.Tests.EmptyUnderlyingStreams"/>).
    /// </summary>
    [Fact]
    public async System.Threading.Tasks.Task An_empty_underlying_stream_reads_as_empty()
    {
        foreach (ZlibFormat format in new[] { ZlibFormat.Deflate, ZlibFormat.Zlib, ZlibFormat.Gzip })
        {
            await ManagedCompressions.Tests.EmptyUnderlyingStreams.CheckAsync(
                s => new ZlibCompressionStream(s, CompressionMode.Decompress, format), WriteWith(CompressionLevel.Optimal, new byte[1000], format));
        }
    }

    /// <summary>
    /// A stream used in the direction it was not opened for throws what .NET's streams throw, member by
    /// member: an invalid operation for a read or a write, not supported for a copy (see
    /// <see cref="ManagedCompressions.Tests.WrongDirection"/>).
    /// </summary>
    [Fact]
    public async System.Threading.Tasks.Task The_wrong_direction_throws_as_with_dotnets_streams()
    {
        foreach (ZlibFormat format in Formats)
        {
            await ManagedCompressions.Tests.WrongDirection.CheckAsync(
                s => new ZlibCompressionStream(s, CompressionMode.Compress, format), s => new ZlibCompressionStream(s, CompressionMode.Decompress, format));
        }
    }

    [Fact]
    public void A_stream_disposed_of_during_a_call_on_another_thread_leaves_the_call_its_codec()
    {
        byte[] content = DataKinds.Generate("text", 400_000, 7);
        byte[] noise = DataKinds.Generate("incompressible", 1 << 20, 8);
        ManagedCompressions.Tests.DisposalDuringACall.Read(s => new ZlibCompressionStream(s, CompressionMode.Decompress, ZlibFormat.Gzip), "_decoder", content, WriteWithDotNet(content, ZlibFormat.Gzip, CompressionLevel.Optimal));
        ManagedCompressions.Tests.DisposalDuringACall.Write(s => new ZlibCompressionStream(s, CompressionLevel.Fastest, ZlibFormat.Gzip), "_encoder", noise, stream => ReadWithDotNet(stream, ZlibFormat.Gzip));
    }

    [Fact]
    public void Arguments_and_modes_are_checked()
    {
        Assert.Throws<ArgumentNullException>(() => new ZlibCompressionStream(null!, CompressionMode.Compress));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ZlibCompressionStream(new MemoryStream(), (CompressionMode)7));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ZlibCompressionStream(new MemoryStream(), CompressionMode.Compress, (ZlibFormat)3));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ZlibCompressionStream(new MemoryStream(), (CompressionLevel)9));
        Assert.Throws<ArgumentException>(() => new ZlibCompressionStream(new MemoryStream([], writable: false), CompressionMode.Compress));
        using var reader = new ZlibCompressionStream(new MemoryStream(), CompressionMode.Decompress);
        Assert.Throws<InvalidOperationException>(() => reader.Write([1]));
        Assert.False(reader.CanWrite);
        Assert.True(reader.CanRead);
        using var writer = new ZlibCompressionStream(new MemoryStream(), CompressionMode.Compress);
        Assert.Throws<InvalidOperationException>(() => writer.Read(new byte[1]));
        Assert.Throws<NotSupportedException>(() => writer.Seek(0, SeekOrigin.Begin));
        writer.Dispose();
        Assert.Throws<ObjectDisposedException>(() => writer.Write([1]));
    }

    private static byte[] WriteWith(CompressionLevel level, byte[] data, ZlibFormat format)
    {
        var compressed = new MemoryStream();
        using (var writer = new ZlibCompressionStream(compressed, level, format, leaveOpen: true))
        {
            writer.Write(data);
        }

        return compressed.ToArray();
    }

    private static byte[] WriteWith(ZlibCompressionOptions options, byte[] data, ZlibFormat format)
    {
        var compressed = new MemoryStream();
        using (var writer = new ZlibCompressionStream(compressed, options, format, leaveOpen: true))
        {
            writer.Write(data);
        }

        return compressed.ToArray();
    }

    /// <summary>The stream read in reads of random sizes.</summary>
    internal static byte[] Read(byte[] compressed, ZlibFormat format, Random random)
    {
        using var reader = new ZlibCompressionStream(new MemoryStream(compressed), CompressionMode.Decompress, format);
        var content = new MemoryStream();
        byte[] room = new byte[70_000];
        int read;
        while ((read = reader.Read(room, 0, random.Next(3) == 0 ? 1 + random.Next(16) : 1 + random.Next(room.Length))) > 0)
        {
            content.Write(room, 0, read);
        }

        return content.ToArray();
    }

    internal static byte[] ReadWithDotNet(byte[] compressed, ZlibFormat format)
    {
        using Stream reader = format switch
        {
            ZlibFormat.Deflate => new DeflateStream(new MemoryStream(compressed), CompressionMode.Decompress),
            ZlibFormat.Zlib => new ZLibStream(new MemoryStream(compressed), CompressionMode.Decompress),
            _ => new GZipStream(new MemoryStream(compressed), CompressionMode.Decompress),
        };
        var content = new MemoryStream();
        reader.CopyTo(content);
        return content.ToArray();
    }

    internal static byte[] WriteWithDotNet(byte[] data, ZlibFormat format, CompressionLevel level)
    {
        var compressed = new MemoryStream();
        using (Stream writer = format switch
        {
            ZlibFormat.Deflate => new DeflateStream(compressed, level, leaveOpen: true),
            ZlibFormat.Zlib => new ZLibStream(compressed, level, leaveOpen: true),
            _ => new GZipStream(compressed, level, leaveOpen: true),
        })
        {
            writer.Write(data);
        }

        return compressed.ToArray();
    }
}
