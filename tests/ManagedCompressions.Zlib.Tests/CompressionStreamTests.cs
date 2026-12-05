using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using ManagedCompressions.Zlib.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>
/// <see cref="ZlibCompressionStream"/> writes the bytes .NET's <see cref="DeflateStream"/>,
/// <see cref="ZLibStream"/> and <see cref="GZipStream"/> write for the same writes and flushes, and reads
/// as they read, read by read and copy by copy: the same counts, bytes and exceptions, the same writes to
/// a copy's destination, and the underlying stream left at the same place. .NET 10's streams write nothing for a stream nothing was written to, and leave the
/// underlying stream where they stopped reading it: this stream does as .NET 11's do, which the tests
/// on .NET 10 leave out.
/// </summary>
public sealed class CompressionStreamTests
{
#if NET11_0_OR_GREATER
    private const bool DotNet11 = true;
#else
    private const bool DotNet11 = false;
#endif

    public static TheoryData<ZlibFormat, CompressionLevel> FormatsAndLevels()
    {
        TheoryData<ZlibFormat, CompressionLevel> cases = [];
        foreach (ZlibFormat format in new[] { ZlibFormat.Deflate, ZlibFormat.Zlib, ZlibFormat.Gzip })
        {
            foreach (CompressionLevel level in Enum.GetValues<CompressionLevel>())
            {
                cases.Add(format, level);
            }
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(FormatsAndLevels))]
    public void WritesWhatDotNetWrites(ZlibFormat format, CompressionLevel level)
    {
        var random = new Random(((int)format * 10) + (int)level);
        for (int trial = DotNet11 ? 0 : 1; trial < 4; trial++)
        {
            var expected = new MemoryStream();
            var actual = new MemoryStream();
            using (Stream dotnet = DotNetWriter(expected, format, level))
            using (var managed = new ZlibCompressionStream(actual, level, format, leaveOpen: true))
            {
                WriteBoth(dotnet, managed, random, trial == 0 ? 0 : random.Next(2) == 0 ? 600_000 : 20_000);
            }

            Assert.True(expected.ToArray().AsSpan().SequenceEqual(actual.ToArray()), $"{format} {level} trial {trial}: other bytes");
        }
    }

    [Theory]
    [InlineData(ZlibFormat.Deflate)]
    [InlineData(ZlibFormat.Zlib)]
    [InlineData(ZlibFormat.Gzip)]
    public void WritesWhatDotNetWritesWithOptions(ZlibFormat format)
    {
        var random = new Random(40 + (int)format);
        for (int level = 0; level <= 9; level++)
        {
            var strategy = (ZlibStrategy)random.Next(5);
            var dotnetOptions = new ZLibCompressionOptions
            {
                CompressionLevel = level,
                CompressionStrategy = (ZLibCompressionStrategy)strategy,
            };
            var options = new ZlibCompressionOptions { Level = level, Strategy = strategy };
#if NET11_0_OR_GREATER
            int windowLog = 8 + random.Next(8);
            dotnetOptions.WindowLog2 = windowLog;
            options.WindowLog = windowLog;
#endif
            var expected = new MemoryStream();
            var actual = new MemoryStream();
            using (Stream dotnet = format switch
            {
                ZlibFormat.Deflate => new DeflateStream(expected, dotnetOptions, leaveOpen: true),
                ZlibFormat.Zlib => new ZLibStream(expected, dotnetOptions, leaveOpen: true),
                _ => new GZipStream(expected, dotnetOptions, leaveOpen: true),
            })
            using (var managed = new ZlibCompressionStream(actual, options, format, leaveOpen: true))
            {
                WriteBoth(dotnet, managed, random, random.Next(300_000));
            }

            Assert.True(expected.ToArray().AsSpan().SequenceEqual(actual.ToArray()), $"{format} level {level} {strategy}: other bytes");
        }
    }

    [Theory]
    [InlineData(ZlibFormat.Deflate)]
    [InlineData(ZlibFormat.Zlib)]
    [InlineData(ZlibFormat.Gzip)]
    public async Task WritesWhatDotNetWritesAsynchronously(ZlibFormat format)
    {
        var random = new Random(70 + (int)format);
        byte[] data = DataKinds.Generate("mixed", 400_000);
        var expected = new MemoryStream();
        var actual = new MemoryStream();
        await using (Stream dotnet = DotNetWriter(expected, format, CompressionLevel.Fastest))
        await using (var managed = new ZlibCompressionStream(actual, CompressionLevel.Fastest, format, leaveOpen: true))
        {
            int position = 0;
            while (position < data.Length)
            {
                int piece = Math.Min(data.Length - position, random.Next(50_000));
                await dotnet.WriteAsync(data.AsMemory(position, piece), TestContext.Current.CancellationToken);
                await managed.WriteAsync(data.AsMemory(position, piece), TestContext.Current.CancellationToken);
                position += piece;
                if (random.Next(5) == 0)
                {
                    await dotnet.FlushAsync(TestContext.Current.CancellationToken);
                    await managed.FlushAsync(TestContext.Current.CancellationToken);
                }
            }
        }

        Assert.Equal(expected.ToArray(), actual.ToArray());
    }

    public static TheoryData<ZlibFormat, int> FormatsAndSeeds()
    {
        TheoryData<ZlibFormat, int> cases = [];
        foreach (ZlibFormat format in new[] { ZlibFormat.Deflate, ZlibFormat.Zlib, ZlibFormat.Gzip })
        {
            for (int seed = 0; seed < 6; seed++)
            {
                cases.Add(format, seed);
            }
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(FormatsAndSeeds))]
    public void ReadsAsDotNetReads(ZlibFormat format, int seed)
    {
        var random = new Random(900 + (seed * 3) + (int)format);
        for (int trial = 0; trial < 25; trial++)
        {
            (byte[] input, string what) = Input(format, random, $"{format} seed {seed} trial {trial}");
            int underlyingSeed = random.Next();
            bool trickle = random.Next(2) == 0;
            bool seekable = random.Next(3) != 0;
            var expectedBase = new Underlying(input, underlyingSeed, trickle, seekable);
            var actualBase = new Underlying(input, underlyingSeed, trickle, seekable);
            using Stream dotnet = DotNetReader(expectedBase, format);
            using var managed = new ZlibCompressionStream(actualBase, CompressionMode.Decompress, format);
            what += trickle ? ", trickled" : string.Empty;
            for (int call = 0; ; call++)
            {
                Assert.True(call < 1_000_000, $"{what}: no end");
                int size = random.Next(6) switch
                {
                    0 => 0,
                    1 => 1,
                    2 => 1 + random.Next(16),
                    3 => 1 + random.Next(1000),
                    _ => 1 + random.Next(100_000),
                };
                byte[] expected = new byte[size];
                byte[] actual = new byte[size];
                (int Read, string? Error) want = Try(() => dotnet.Read(expected));
                (int Read, string? Error) got = Try(() => managed.Read(actual));
                string where = $"{what}: read {call} of {size}";
                Assert.True(want == got, $"{where}: .NET {want}, managed {got}");
                Assert.True(expected.AsSpan(0, want.Read).SequenceEqual(actual.AsSpan(0, got.Read)), $"{where}: other bytes");
                bool ended = want.Read == 0 && size > 0;
                Assert.True(expectedBase.Position == actualBase.Position || (!DotNet11 && want.Read == 0), $"{where}: underlying stream at {expectedBase.Position} and {actualBase.Position}");
                if (want.Error is not null)
                {
                    // Refused again.
                    Assert.Equal(want.Error, Try(() => managed.Read(new byte[100])).Error);
                    break;
                }

                if (ended)
                {
                    break;
                }
            }
        }
    }

    [Theory]
    [InlineData(ZlibFormat.Deflate)]
    [InlineData(ZlibFormat.Zlib)]
    [InlineData(ZlibFormat.Gzip)]
    public async Task ReadsAsDotNetReadsAsynchronously(ZlibFormat format)
    {
        var random = new Random(300 + (int)format);
        for (int trial = 0; trial < 20; trial++)
        {
            (byte[] input, string what) = Input(format, random, $"{format} trial {trial}");
            int underlyingSeed = random.Next();
            var expectedBase = new Underlying(input, underlyingSeed, trickle: true, seekable: true);
            var actualBase = new Underlying(input, underlyingSeed, trickle: true, seekable: true);
            await using Stream dotnet = DotNetReader(expectedBase, format);
            await using var managed = new ZlibCompressionStream(actualBase, CompressionMode.Decompress, format);
            for (int call = 0; ; call++)
            {
                int size = 1 + random.Next(20_000);
                byte[] expected = new byte[size];
                byte[] actual = new byte[size];
                (int Read, string? Error) want = await TryAsync(() => dotnet.ReadAsync(expected, TestContext.Current.CancellationToken).AsTask());
                (int Read, string? Error) got = await TryAsync(() => managed.ReadAsync(actual, TestContext.Current.CancellationToken).AsTask());
                string where = $"{what}: read {call} of {size}";
                Assert.True(want == got, $"{where}: .NET {want}, managed {got}");
                Assert.True(expected.AsSpan(0, want.Read).SequenceEqual(actual.AsSpan(0, got.Read)), $"{where}: other bytes");
                Assert.True(expectedBase.Position == actualBase.Position || (!DotNet11 && want.Read == 0), $"{where}: underlying stream at {expectedBase.Position} and {actualBase.Position}");
                if (want.Error is not null || want.Read == 0)
                {
                    break;
                }
            }
        }
    }

    /// <summary>
    /// <see cref="Stream.CopyTo(Stream, int)"/>, after a few reads or none: the same writes to the
    /// destination, call by call, the same exception, and the underlying stream left at the same place, as
    /// .NET's streams; then the same read after.
    /// </summary>
    [Theory]
    [MemberData(nameof(FormatsAndSeeds))]
    public void CopiesAsDotNetCopies(ZlibFormat format, int seed)
    {
        var random = new Random(1700 + (seed * 3) + (int)format);
        for (int trial = 0; trial < 25; trial++)
        {
            (byte[] input, string what) = Input(format, random, $"{format} seed {seed} trial {trial}");
            int underlyingSeed = random.Next();
            bool trickle = random.Next(2) == 0;
            bool seekable = random.Next(3) != 0;
            var expectedBase = new Underlying(input, underlyingSeed, trickle, seekable);
            var actualBase = new Underlying(input, underlyingSeed, trickle, seekable);
            using Stream dotnet = DotNetReader(expectedBase, format);
            using var managed = new ZlibCompressionStream(actualBase, CompressionMode.Decompress, format);
            what += trickle ? ", trickled" : string.Empty;
            if (!ReadBoth(dotnet, managed, random, ref what))
            {
                continue;
            }

            int bufferSize = random.Next(3) switch
            {
                0 => 1 + random.Next(100),
                1 => 1 + random.Next(100_000),
                _ => 81920,
            };
            what += $", copied through {bufferSize}";
            var expected = new Recorder();
            var actual = new Recorder();
            string? want = Try(() => { dotnet.CopyTo(expected, bufferSize); return 0; }).Error;
            string? got = Try(() => { managed.CopyTo(actual, bufferSize); return 0; }).Error;
            Compare(what, (want, expected, expectedBase), (got, actual, actualBase));
            (int Read, string? Error) after = Try(() => dotnet.Read(new byte[100]));
            Assert.Equal(after, Try(() => managed.Read(new byte[100])));
            Assert.True(expectedBase.Position == actualBase.Position || !DotNet11, $"{what}: after, underlying stream at {expectedBase.Position} and {actualBase.Position}");
        }
    }

    [Theory]
    [InlineData(ZlibFormat.Deflate)]
    [InlineData(ZlibFormat.Zlib)]
    [InlineData(ZlibFormat.Gzip)]
    public async Task CopiesAsDotNetCopiesAsynchronously(ZlibFormat format)
    {
        var random = new Random(2300 + (int)format);
        for (int trial = 0; trial < 30; trial++)
        {
            (byte[] input, string what) = Input(format, random, $"{format} trial {trial}");
            int underlyingSeed = random.Next();
            bool seekable = random.Next(3) != 0;
            var expectedBase = new Underlying(input, underlyingSeed, trickle: true, seekable);
            var actualBase = new Underlying(input, underlyingSeed, trickle: true, seekable);
            await using Stream dotnet = DotNetReader(expectedBase, format);
            await using var managed = new ZlibCompressionStream(actualBase, CompressionMode.Decompress, format);
            if (!ReadBoth(dotnet, managed, random, ref what))
            {
                continue;
            }

            int bufferSize = 1 + random.Next(100_000);
            var expected = new Recorder();
            var actual = new Recorder();
            string? want = (await TryAsync(async () => { await dotnet.CopyToAsync(expected, bufferSize, TestContext.Current.CancellationToken); return 0; })).Error;
            string? got = (await TryAsync(async () => { await managed.CopyToAsync(actual, bufferSize, TestContext.Current.CancellationToken); return 0; })).Error;
            Compare($"{what}, copied through {bufferSize}", (want, expected, expectedBase), (got, actual, actualBase));
        }
    }

    /// <summary>A zlib stream that needs a preset dictionary fails as .NET's does, with an <see cref="IOException"/> that is not an <see cref="InvalidDataException"/>, read after read.</summary>
    [Fact]
    public void ADictionaryStreamFailsAsDotNetsDoes()
    {
        byte[] input = [0x78, 0x20, 0x12, 0x34, 0x56, 0x78, 0x4B, 0x04, 0x00];
        using var dotnet = new ZLibStream(new MemoryStream(input), CompressionMode.Decompress);
        using var managed = new ZlibCompressionStream(new MemoryStream(input), CompressionMode.Decompress);
        for (int call = 0; call < 2; call++)
        {
            (int Read, string? Error) want = Try(() => dotnet.Read(new byte[100]));
            Assert.Equal(nameof(IOException), want.Error);
            Assert.Equal(want, Try(() => managed.Read(new byte[100])));
        }

        Assert.Equal(nameof(IOException), Try(() => { managed.CopyTo(Stream.Null); return 0; }).Error);
    }

    /// <summary>A few reads on both sides, or none: false, with the reason, when they fail.</summary>
    private static bool ReadBoth(Stream dotnet, ZlibCompressionStream managed, Random random, ref string what)
    {
        int reads = random.Next(3) == 0 ? 1 + random.Next(4) : 0;
        for (int call = 0; call < reads; call++)
        {
            int size = random.Next(3) == 0 ? random.Next(10) : random.Next(30_000);
            byte[] expected = new byte[size];
            byte[] actual = new byte[size];
            (int Read, string? Error) want = Try(() => dotnet.Read(expected));
            (int Read, string? Error) got = Try(() => managed.Read(actual));
            Assert.True(want == got, $"{what}: read {call} of {size}: .NET {want}, managed {got}");
            Assert.True(expected.AsSpan(0, want.Read).SequenceEqual(actual.AsSpan(0, got.Read)), $"{what}: read {call} of {size}: other bytes");
            if (want.Error is not null)
            {
                return false;
            }
        }

        what += $", {reads} reads first";
        return true;
    }

    private static void Compare(string what, (string? Error, Recorder Copy, Underlying Base) want, (string? Error, Recorder Copy, Underlying Base) got)
    {
        Assert.True(want.Error == got.Error, $"{what}: .NET {want.Error ?? "copies"}, managed {got.Error ?? "copies"}");
        Assert.True(System.Linq.Enumerable.SequenceEqual(want.Copy.Writes, got.Copy.Writes), $"{what}: .NET writes {string.Join(' ', want.Copy.Writes)}, managed {string.Join(' ', got.Copy.Writes)}");
        Assert.True(want.Copy.ToArray().AsSpan().SequenceEqual(got.Copy.ToArray().AsSpan()), $"{what}: other bytes");
        Assert.True(want.Base.Position == got.Base.Position || !DotNet11, $"{what}: underlying stream at {want.Base.Position} and {got.Base.Position}");
    }

    /// <summary>
    /// An underlying stream that holds nothing reads as empty, and one cut short ends where it ends, as
    /// .NET's streams read them without its strict switch.
    /// </summary>
    [Fact]
    public async Task EmptyAndTruncatedStreamsEndWithoutAnException()
    {
        using var reader = new ZlibCompressionStream(new MemoryStream(), CompressionMode.Decompress);
        Assert.Equal(0, reader.Read(new byte[16]));
        Assert.Equal(-1, reader.ReadByte());
        await using var asyncReader = new ZlibCompressionStream(new MemoryStream(), CompressionMode.Decompress, ZlibFormat.Gzip);
        Assert.Equal(0, await asyncReader.ReadAsync(new byte[16], TestContext.Current.CancellationToken));

        byte[] data = DataKinds.Generate("text", 100_000);
        byte[] stream = NativeZlib.Compress(data, 6, ZlibFormat.Gzip);
        using var cut = new ZlibCompressionStream(new MemoryStream(stream[..^1000]), CompressionMode.Decompress, ZlibFormat.Gzip);
        var content = new MemoryStream();
        cut.CopyTo(content);
        Assert.True(content.Length > 0 && content.Length < data.Length);
        Assert.True(data.AsSpan(0, (int)content.Length).SequenceEqual(content.ToArray()));
    }

    [Fact]
    public void RefusesTheWrongDirection()
    {
        using var writer = new ZlibCompressionStream(new MemoryStream(), CompressionMode.Compress);
        Assert.False(writer.CanRead);
        Assert.Throws<InvalidOperationException>(() => writer.Read(new byte[1], 0, 1));
        using var reader = new ZlibCompressionStream(new MemoryStream([0x78, 0x9C]), CompressionMode.Decompress);
        Assert.False(reader.CanWrite);
        Assert.Throws<InvalidOperationException>(() => reader.Write([1], 0, 1));
        Assert.Equal(-1, reader.ReadByte());
        Assert.Throws<ArgumentException>(() => new ZlibCompressionStream(new MemoryStream([1], writable: false), CompressionMode.Compress));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ZlibCompressionStream(new MemoryStream(), (CompressionLevel)9));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ZlibCompressionStream(new MemoryStream(), CompressionMode.Compress, (ZlibFormat)3));
    }

    /// <summary>
    /// A stream disposed of while a read waits on the underlying stream: the read then fails as disposed.
    /// A second operation meanwhile is refused.
    /// </summary>
    [Fact]
    public async Task DisposingDuringAPendingReadFailsTheRead()
    {
        var pending = new Pending();
        var stream = new ZlibCompressionStream(pending, CompressionMode.Decompress);
        ValueTask<int> read = stream.ReadAsync(new byte[100], TestContext.Current.CancellationToken);
        Memory<byte> held = await pending.ReadStarted;
        Assert.Throws<InvalidOperationException>(() => stream.Read(new byte[100]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => stream.ReadAsync(new byte[100], TestContext.Current.CancellationToken).AsTask());

        stream.Dispose();
        byte[] compressed = NativeZlib.Compress(DataKinds.Generate("text", 1000), 6, ZlibFormat.Zlib);
        compressed.CopyTo(held.Span);
        pending.Complete(compressed.Length);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => read.AsTask());
    }

    /// <summary>A stream disposed of while a write waits on the underlying stream does not end the stream through the buffer that write still sends.</summary>
    [Fact]
    public async Task DisposingDuringAPendingWriteLeavesTheWriteItsBuffer()
    {
        var pending = new Pending();
        var stream = new ZlibCompressionStream(pending, CompressionLevel.Fastest);
        ValueTask write = stream.WriteAsync(DataKinds.Generate("incompressible", 400_000), TestContext.Current.CancellationToken);
        await pending.WriteStarted;
        await Assert.ThrowsAsync<InvalidOperationException>(() => stream.FlushAsync(TestContext.Current.CancellationToken));

        stream.Dispose();
        Assert.Equal(0, pending.SynchronousWrites);
        pending.Complete(0);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => write.AsTask());
    }

    /// <summary>The same writes, flushes and single bytes on both sides, in pieces of every size.</summary>
    private static void WriteBoth(Stream dotnet, ZlibCompressionStream managed, Random random, int size)
    {
        string kind = DataKinds.All[random.Next(DataKinds.All.Length)];
        byte[] data = DataKinds.Generate(kind, size, seed: random.Next(100));
        int position = 0;
        while (position < data.Length)
        {
            int piece = Math.Min(data.Length - position, random.Next(4) == 0 ? random.Next(200_000) : random.Next(3000));
            if (random.Next(10) == 0)
            {
                dotnet.WriteByte(data[position]);
                managed.WriteByte(data[position]);
                position++;
                continue;
            }

            dotnet.Write(data, position, piece);
            managed.Write(data, position, piece);
            position += piece;
            if (random.Next(15) == 0)
            {
                dotnet.Flush();
                managed.Flush();
            }
        }

        if (random.Next(3) == 0)
        {
            dotnet.Flush();
            managed.Flush();
        }
    }

    private static Stream DotNetWriter(Stream stream, ZlibFormat format, CompressionLevel level) => format switch
    {
        ZlibFormat.Deflate => new DeflateStream(stream, level, leaveOpen: true),
        ZlibFormat.Zlib => new ZLibStream(stream, level, leaveOpen: true),
        _ => new GZipStream(stream, level, leaveOpen: true),
    };

    private static Stream DotNetReader(Stream stream, ZlibFormat format) => format switch
    {
        ZlibFormat.Deflate => new DeflateStream(stream, CompressionMode.Decompress),
        ZlibFormat.Zlib => new ZLibStream(stream, CompressionMode.Decompress),
        _ => new GZipStream(stream, CompressionMode.Decompress),
    };

    /// <summary>
    /// A stream to read: one to three streams of zlib-ng's one after the other, sometimes damaged, cut
    /// short, or followed by other bytes, some of which start as a gzip member does.
    /// </summary>
    private static (byte[] Input, string What) Input(ZlibFormat format, Random random, string what)
    {
        var input = new List<byte>();
        int streams = random.Next(3) == 0 ? 1 + random.Next(3) : 1;
        for (int stream = 0; stream < streams; stream++)
        {
            int level = random.Next(10);
            string kind = DataKinds.All[random.Next(DataKinds.All.Length)];
            int size = random.Next(3) == 0 ? random.Next(300_000) : random.Next(20_000);
            byte[] compressed = NativeZlib.Compress(DataKinds.Generate(kind, size, seed: random.Next(100)), level, format, windowLog: 9 + random.Next(7), memLevel: 8, strategy: random.Next(5));
            what += $", stream {stream}: {kind} {size} l{level}";
            switch (random.Next(8))
            {
                case 0:
                    int at = random.Next(compressed.Length);
                    compressed[at] ^= (byte)(1 << random.Next(8));
                    what += $" flipped at {at}";
                    break;
                case 1:
                    int cut = random.Next(compressed.Length);
                    compressed = compressed[..cut];
                    what += $" cut at {cut}";
                    break;
            }

            input.AddRange(compressed);
        }

        switch (random.Next(5))
        {
            case 0:
                byte[] after = new byte[1 + random.Next(30)];
                random.NextBytes(after);
                input.AddRange(after);
                what += $", {after.Length} bytes after";
                break;
            case 1:
                input.Add(0x1F);
                what += ", 1F after";
                break;
            case 2:
                input.AddRange(new byte[] { 0x1F, 0x8B, 8, 0 });
                what += ", a gzip member's start after";
                break;
        }

        return (input.ToArray(), what);
    }

    private static (int Read, string? Error) Try(Func<int> read)
    {
        try
        {
            return (read(), null);
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            return (0, e is InvalidDataException ? nameof(InvalidDataException) : nameof(IOException));
        }
    }

    private static async Task<(int Read, string? Error)> TryAsync(Func<Task<int>> read)
    {
        try
        {
            return (await read(), null);
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            return (0, e is InvalidDataException ? nameof(InvalidDataException) : nameof(IOException));
        }
    }

    /// <summary>
    /// A stream over bytes that gives, when it trickles, a random number of them at each read, the same
    /// for the same seed; seekable or not.
    /// </summary>
    private sealed class Underlying(byte[] data, int seed, bool trickle, bool seekable) : Stream
    {
        private readonly Random _random = new(seed);
        private int _position;

        public override bool CanRead => true;

        public override bool CanWrite => false;

        public override bool CanSeek => seekable;

        public override long Length => data.Length;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int count = Math.Min(buffer.Length, data.Length - _position);
            if (trickle && count > 0)
            {
                count = Math.Min(count, _random.Next(3) == 0 ? 1 + _random.Next(10) : 1 + _random.Next(5000));
            }

            data.AsSpan(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromResult(Read(buffer.AsSpan(offset, count)));

        public override long Seek(long offset, SeekOrigin origin)
        {
            if (!seekable)
            {
                throw new NotSupportedException();
            }

            _position = origin switch
            {
                SeekOrigin.Begin => (int)offset,
                SeekOrigin.Current => _position + (int)offset,
                _ => data.Length + (int)offset,
            };
            return _position;
        }

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A destination that keeps what is written to it and the size of each write.</summary>
    private sealed class Recorder : MemoryStream
    {
        public List<int> Writes { get; } = [];

        public override void Write(byte[] buffer, int offset, int count)
        {
            Writes.Add(count);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Writes.Add(buffer.Length);
            base.Write(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// A stream whose first asynchronous read or write waits until <see cref="Complete"/>, and tells
    /// which buffer it was handed; a second one meanwhile fails with an <see cref="IOException"/>.
    /// </summary>
    private sealed class Pending : Stream
    {
        private readonly TaskCompletionSource<Memory<byte>> _readStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<Memory<byte>> _writeStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<int> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<Memory<byte>> ReadStarted => _readStarted.Task;

        public Task<Memory<byte>> WriteStarted => _writeStarted.Task;

        public int SynchronousWrites { get; private set; }

        public override bool CanRead => true;

        public override bool CanWrite => true;

        public override bool CanSeek => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public void Complete(int read) => _done.SetResult(read);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_readStarted.TrySetResult(buffer) && !_done.Task.IsCompleted)
            {
                throw new IOException("a second read reached the underlying stream while the first one ran");
            }

            return await _done.Task;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_writeStarted.TrySetResult(System.Runtime.InteropServices.MemoryMarshal.AsMemory(buffer)) && !_done.Task.IsCompleted)
            {
                throw new IOException("a second write reached the underlying stream while the first one ran");
            }

            await _done.Task;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => SynchronousWrites++;

        public override void Write(ReadOnlySpan<byte> buffer) => SynchronousWrites++;

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
