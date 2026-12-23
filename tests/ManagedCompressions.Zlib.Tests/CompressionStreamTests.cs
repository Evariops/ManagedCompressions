using System;
using System.Buffers;
using System.Collections.Generic;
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

    public static TheoryData<string, byte[]> WhatFollowsGzip() => new()
    {
        { "other data", "JUNK-AFTER-END!!"u8.ToArray() },
        { "one zero", [0] },
        { "a tar block of zeros", new byte[512] },
        { "the first byte of a member alone", [0x1F] },
        { "the first byte of a member, then another byte", [0x1F, 0x00, 0x8B, 0x08] },
        { "the second byte of a member first", [0x8B, 0x1F, 0x8B, 0x08] },
    };

    /// <summary>
    /// What follows the last gzip member and does not begin another, zeros that pad a block of tape or
    /// the data of another format, ends the stream: the content is that of the members, as gzip reads
    /// it, which ignores trailing zeros and warns of other "trailing garbage", and as <c>GZipStream</c>
    /// does. A seekable underlying stream is left just after the last member. Read every way, from an
    /// underlying stream that gives all it has and from one that gives a byte at a time, where the
    /// first byte of a member comes alone.
    /// </summary>
    [Theory]
    [MemberData(nameof(WhatFollowsGzip))]
    public async System.Threading.Tasks.Task What_follows_the_last_gzip_member_ends_the_stream(string name, byte[] tail)
    {
        byte[] first = DataKinds.Generate("text", 20_000, 1);
        byte[] second = DataKinds.Generate("json", 30_000, 2);
        byte[] one = WriteWithDotNet(first, ZlibFormat.Gzip, CompressionLevel.Optimal);
        byte[] two = [.. one, .. WriteWith(CompressionLevel.Fastest, second, ZlibFormat.Gzip)];
        var random = new Random(11);
        foreach ((byte[] members, byte[] content) in new[] { (one, first), (two, (byte[])[.. first, .. second]) })
        {
            byte[] data = [.. members, .. tail];
            Assert.True(content.AsSpan().SequenceEqual(ReadWithDotNet(data, ZlibFormat.Gzip)), $"{name}: GZipStream reads otherwise");
            foreach ((int most, bool seekable) in new[] { (int.MaxValue, true), (1, true), (int.MaxValue, false), (1, false) })
            {
                for (int way = 0; way < 5; way++)
                {
                    string label = $"{name}, {members.Length} bytes of members, {(most == 1 ? "a byte at a time" : "all at once")}, {(seekable ? "seekable" : "not seekable")}, way {way}";
                    var underlying = new Pieces(data, most, seekable);
                    var read = new MemoryStream();
                    using (var reader = new ZlibCompressionStream(underlying, CompressionMode.Decompress, ZlibFormat.Gzip, leaveOpen: true))
                    {
                        byte[] room = new byte[40_000];
                        int count;
                        switch (way)
                        {
                            case 0:
                                while ((count = reader.Read(room, 0, 1 + random.Next(room.Length))) > 0)
                                {
                                    read.Write(room, 0, count);
                                }

                                break;
                            case 1:
                                while ((count = await reader.ReadAsync(room.AsMemory(0, 1 + random.Next(room.Length)), TestContext.Current.CancellationToken)) > 0)
                                {
                                    read.Write(room, 0, count);
                                }

                                break;
                            case 2:
                                reader.CopyTo(read);
                                break;
                            case 3:
                                await reader.CopyToAsync(read, TestContext.Current.CancellationToken);
                                break;
                            default:
                                while ((count = reader.ReadByte()) >= 0)
                                {
                                    read.WriteByte((byte)count);
                                }

                                break;
                        }

                        // The stream has ended, and stays so.
                        Assert.Equal(0, reader.Read(room, 0, room.Length));
                        Assert.Equal(-1, reader.ReadByte());
                    }

                    Assert.True(content.AsSpan().SequenceEqual(read.ToArray()), label);
                    if (seekable)
                    {
                        Assert.True(members.Length == underlying.Position, $"{label}: the underlying stream is left at {underlying.Position}, the members end at {members.Length}");
                    }
                }
            }
        }
    }

    /// <summary>
    /// What follows a gzip member and begins as one, with gzip's two bytes, is read as a member: one that
    /// is not valid, or that the underlying stream ends inside, is refused.
    /// </summary>
    [Fact]
    public void What_begins_as_a_gzip_member_is_read_as_one()
    {
        byte[] member = WriteWithDotNet(DataKinds.Generate("text", 20_000, 1), ZlibFormat.Gzip, CompressionLevel.Optimal);
        foreach (byte[] tail in new byte[][] { [0x1F, 0x8B], [0x1F, 0x8B, 0xFF, 0xFF, 0xFF, 0xFF], member[..(member.Length / 2)] })
        {
            foreach (int most in new[] { int.MaxValue, 1 })
            {
                using var reader = new ZlibCompressionStream(new Pieces([.. member, .. tail], most, seekable: true), CompressionMode.Decompress, ZlibFormat.Gzip);
                Assert.Throws<InvalidDataException>(() => reader.CopyTo(Stream.Null));
            }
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
            byte[] fresh = WriteWithNewEncoder(new ZlibCompressionOptions { Level = 6 }, data, format);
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
    /// Reads of every size and kind in turn, then a copy of the rest: the small ones take the content
    /// decoded ahead, the large ones what is left of it, then the decoder's. The data comes whole or in
    /// pieces, in one member or two, and other data after a gzip stream is left there.
    /// </summary>
    [Fact]
    public async System.Threading.Tasks.Task Reads_of_all_sizes_and_kinds_in_turn_read_the_content()
    {
        var random = new Random(12);
        byte[] first = DataKinds.Generate("mixed", 400_000, 12);
        byte[] second = DataKinds.Generate("text", 90_000, 13);
        for (int trial = 0; trial < 240; trial++)
        {
            ZlibFormat format = Formats[trial % 3];
            bool members = format == ZlibFormat.Gzip && random.Next(2) == 0;
            byte[] content = members ? [.. first, .. second] : first;
            byte[] compressed = WriteWith(CompressionLevel.Optimal, first, format);
            if (members)
            {
                compressed = [.. compressed, .. WriteWith(CompressionLevel.Optimal, second, format)];
            }

            var source = new Pieces([.. compressed, 0, 1, 2], random.Next(3) switch { 0 => 1 + random.Next(100), 1 => 5000, _ => int.MaxValue }, seekable: true);
            using var reader = new ZlibCompressionStream(source, CompressionMode.Decompress, format, leaveOpen: true);
            var read = new MemoryStream();
            byte[] room = new byte[100_000];
            int copyAt = random.Next(3) == 0 ? random.Next(content.Length) : int.MaxValue;
            while (read.Length < copyAt)
            {
                int size = random.Next(4) switch { 0 => 1 + random.Next(20), 1 => 1 + random.Next(5000), 2 => (64 * 1024) - 1 + random.Next(2), _ => 1 + random.Next(room.Length) };
                int n;
                if (random.Next(8) == 0)
                {
                    int one = reader.ReadByte();
                    room[0] = (byte)one;
                    n = one < 0 ? 0 : 1;
                }
                else
                {
                    n = random.Next(2) == 0 ? reader.Read(room, 0, size) : await reader.ReadAsync(room.AsMemory(0, size), TestContext.Current.CancellationToken);
                }

                if (n == 0)
                {
                    break;
                }

                read.Write(room, 0, n);
            }

            if (copyAt != int.MaxValue)
            {
                if (random.Next(2) == 0)
                {
                    reader.CopyTo(read);
                }
                else
                {
                    await reader.CopyToAsync(read, TestContext.Current.CancellationToken);
                }
            }

            Assert.True(content.AsSpan().SequenceEqual(read.ToArray()), $"trial {trial}: {format}");
            Assert.Equal(0, reader.Read(room, 0, 1));
            Assert.Equal(compressed.Length, source.Position);
        }
    }

    /// <summary>
    /// A stream refused at its checksum, read a little at a time: what was decoded ahead of the refusal is
    /// given out whole before it, then the refusal, as often as the stream is read again.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4096)]
    public void Small_reads_get_all_the_content_that_comes_before_a_refusal(int size)
    {
        byte[] content = DataKinds.Generate("text", 150_000, 14);
        foreach (ZlibFormat format in new[] { ZlibFormat.Zlib, ZlibFormat.Gzip })
        {
            byte[] compressed = WriteWith(CompressionLevel.Optimal, content, format);
            compressed[^(format == ZlibFormat.Gzip ? 8 : 4)] ^= 1;
            foreach (int most in new[] { 3000, int.MaxValue })
            {
                using var reader = new ZlibCompressionStream(new Pieces(compressed, most, seekable: false), CompressionMode.Decompress, format);
                byte[] read = new byte[content.Length + size];
                int total = 0;
                while (total < content.Length)
                {
                    int n = reader.Read(read, total, size);
                    Assert.NotEqual(0, n);
                    total += n;
                }

                Assert.True(content.AsSpan().SequenceEqual(read.AsSpan(0, total)));
                for (int retry = 0; retry < 3; retry++)
                {
                    Assert.Contains("IncorrectDataCheck", Assert.Throws<InvalidDataException>(() => reader.Read(read, 0, size)).Message, StringComparison.Ordinal);
                }
            }
        }
    }

    /// <summary>
    /// Streams of settings one apart from each other, in turn: each takes from the pool an encoder of its
    /// own settings, whatever the streams before it returned, and writes what a new one does.
    /// </summary>
    [Fact]
    public void A_stream_with_options_takes_an_encoder_of_its_settings_from_the_pool()
    {
        ZlibCompressionOptions[] settings =
        [
            new(),
            new() { Level = 0 },
            new() { Level = 5 },
            new() { Level = 9 },
            new() { WindowLog = 9 },
            new() { MemoryLevel = 1 },
            new() { MemoryLevel = 9 },
            new() { Strategy = ZlibStrategy.Filtered },
            new() { Strategy = ZlibStrategy.HuffmanOnly },
            new() { Strategy = ZlibStrategy.RunLengthEncoding },
            new() { Strategy = ZlibStrategy.Fixed },
        ];
        byte[] data = DataKinds.Generate("mixed", 150_000, 8);
        var expected = new Dictionary<(int, ZlibFormat), byte[]>();
        for (int i = 0; i < settings.Length; i++)
        {
            foreach (ZlibFormat format in Formats)
            {
                expected[(i, format)] = WriteWithNewEncoder(settings[i], data, format);
            }
        }

        var random = new Random(8);
        for (int round = 0; round < 400; round++)
        {
            int i = random.Next(settings.Length);
            ZlibFormat format = Formats[random.Next(Formats.Length)];
            Assert.True(expected[(i, format)].AsSpan().SequenceEqual(WriteWith(settings[i], data, format)), $"round {round}: settings {i}, {format}");
        }

        Assert.Equal("format", Assert.Throws<ArgumentOutOfRangeException>(() => new ZlibCompressionStream(new MemoryStream(), settings[0], (ZlibFormat)3)).ParamName);

        // The options are read as the stream is created: changing them after changes no stream, and no key.
        var options = new ZlibCompressionOptions { Level = 5 };
        var compressed = new MemoryStream();
        using (var writer = new ZlibCompressionStream(compressed, options, leaveOpen: true))
        {
            options.Level = 9;
            writer.Write(data);
        }

        Assert.True(expected[(2, ZlibFormat.Zlib)].AsSpan().SequenceEqual(compressed.ToArray()));
        Assert.True(expected[(3, ZlibFormat.Zlib)].AsSpan().SequenceEqual(WriteWith(options, data, ZlibFormat.Zlib)));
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
        ManagedCompressions.Tests.DisposalDuringACall.Flush(s => new ZlibCompressionStream(s, CompressionLevel.Fastest, ZlibFormat.Gzip), "_encoder", noise, stream => ReadWithDotNet(stream, ZlibFormat.Gzip));
        ManagedCompressions.Tests.DisposalDuringACall.Flush(s => new ZlibCompressionStream(s, CompressionLevel.Fastest, ZlibFormat.Gzip, leaveOpen: true), "_encoder", noise, stream => ReadWithDotNet(stream, ZlibFormat.Gzip));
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

    /// <summary>What a stream writes, from a new encoder rather than the pool's.</summary>
    private static byte[] WriteWithNewEncoder(ZlibCompressionOptions options, byte[] data, ZlibFormat format)
    {
        var encoder = new ZlibStreamEncoder(options, format);
        byte[] compressed = new byte[(2 * data.Length) + 1000];
        Assert.Equal(OperationStatus.Done, encoder.Compress(data, compressed, out int consumed, out int written, isFinalBlock: false));
        Assert.Equal(data.Length, consumed);
        Assert.Equal(OperationStatus.Done, encoder.Compress([], compressed.AsSpan(written), out _, out int last, isFinalBlock: true));
        return compressed.AsSpan(0, written + last).ToArray();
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

    /// <summary>A stream over bytes that gives at most so many of them a read, and seeks or does not.</summary>
    private sealed class Pieces : Stream
    {
        private readonly MemoryStream _data;
        private readonly int _most;
        private readonly bool _seekable;

        public Pieces(byte[] data, int most, bool seekable)
        {
            _data = new MemoryStream(data);
            _most = most;
            _seekable = seekable;
        }

        public override bool CanRead => true;

        public override bool CanSeek => _seekable;

        public override bool CanWrite => false;

        public override long Length => _seekable ? _data.Length : throw new NotSupportedException();

        public override long Position
        {
            get => _seekable ? _data.Position : throw new NotSupportedException();
            set => Seek(value, SeekOrigin.Begin);
        }

        public override int Read(byte[] buffer, int offset, int count) => _data.Read(buffer, offset, Math.Min(count, _most));

        public override int Read(Span<byte> buffer) => _data.Read(buffer[..Math.Min(buffer.Length, _most)]);

        public override System.Threading.Tasks.ValueTask<int> ReadAsync(Memory<byte> buffer, System.Threading.CancellationToken cancellationToken = default) =>
            new(Read(buffer.Span));

        public override long Seek(long offset, SeekOrigin origin) => _seekable ? _data.Seek(offset, origin) : throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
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
