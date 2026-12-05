using System;
using System.Buffers;
using ManagedCompressions.Zlib.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>
/// <see cref="ZlibStreamEncoder"/> against zlib-ng 2.2.5's <c>deflate</c>, driven as .NET 11's
/// <c>DeflateEncoder</c>, <c>ZLibEncoder</c> and <c>GZipEncoder</c> drive it, and on .NET 11 against
/// those encoders themselves: random sequences of <c>Compress</c> and <c>Flush</c>, with random pieces
/// of input and of room, must give the same statuses, counts and bytes, call by call, and throw where
/// they throw. After <c>Reset</c>, the encoder writes what a new zlib-ng stream, or a new .NET encoder,
/// writes.
/// </summary>
public sealed class StreamEncoderTests
{
    public static TheoryData<ZlibFormat, int> FormatsAndLevels()
    {
        TheoryData<ZlibFormat, int> cases = [];
        foreach (ZlibFormat format in new[] { ZlibFormat.Deflate, ZlibFormat.Zlib, ZlibFormat.Gzip })
        {
            for (int level = 0; level <= 9; level++)
            {
                cases.Add(format, level);
            }
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(FormatsAndLevels))]
    public void CallsGetZlibNgsStatusesAndBytes(ZlibFormat format, int level)
    {
        var random = new Random(1000 + (level * 3) + (int)format);
        for (int trial = 0; trial < 10; trial++)
        {
            var strategy = (ZlibStrategy)(trial % 5);
            int windowLog = trial % 3 == 0 ? 15 : 8 + random.Next(8);
            int memoryLevel = trial % 4 == 0 ? (level == 0 ? 7 : 8) : 1 + random.Next(9);
            var options = new ZlibCompressionOptions { Level = level, WindowLog = windowLog, MemoryLevel = memoryLevel, Strategy = strategy };
            var managed = new ZlibStreamEncoder(options, format);

            // The encoder reused after Reset, which writes a new encoder's bytes: against a new deflater each time.
            int streams = 1 + random.Next(3);
            for (int stream = 0; stream < streams; stream++)
            {
                if (stream > 0)
                {
                    managed.Reset();
                }

                using var native = new NativeZlibStreamEncoder(new NativeZlib.Deflater(level, format, windowLog, memoryLevel, (int)strategy));
                string kind = DataKinds.All[random.Next(DataKinds.All.Length)];
                byte[] content = DataKinds.Generate(kind, random.Next(4) == 0 ? random.Next(200_000) : random.Next(5000), seed: trial);
                Run(managed, native, content, random, $"{format} l{level} {strategy} w{windowLog} m{memoryLevel} trial {trial} stream {stream} {kind} {content.Length}");
            }
        }
    }

#if NET11_0_OR_GREATER
    [Theory]
    [InlineData(ZlibFormat.Deflate)]
    [InlineData(ZlibFormat.Zlib)]
    [InlineData(ZlibFormat.Gzip)]
    public void CallsGetDotNetsStatusesAndBytes(ZlibFormat format)
    {
        var random = new Random(77 + (int)format);
        foreach (int level in new[] { 0, 1, 2, 3, 6, 9 })
        {
            var strategy = (ZlibStrategy)random.Next(5);
            int windowLog = 8 + random.Next(8);
            var managed = new ZlibStreamEncoder(level, format, windowLog, strategy);
            var dotnetOptions = new System.IO.Compression.ZLibCompressionOptions
            {
                CompressionLevel = level,
                WindowLog2 = windowLog,
                CompressionStrategy = (System.IO.Compression.ZLibCompressionStrategy)strategy,
            };
            for (int stream = 0; stream < 3; stream++)
            {
                if (stream > 0)
                {
                    managed.Reset();
                }

                using var dotnet = new DotNetEncoder(format, dotnetOptions);
                string kind = DataKinds.All[random.Next(DataKinds.All.Length)];
                byte[] content = DataKinds.Generate(kind, random.Next(3) == 0 ? random.Next(150_000) : random.Next(3000), seed: level);
                Run(managed, dotnet, content, random, $"{format} l{level} {strategy} w{windowLog} stream {stream} {kind} {content.Length}");
            }
        }
    }
#endif

    /// <summary>
    /// A stream compressed by both sides, call by call: pieces of the content, sometimes a flush, then
    /// final calls until the stream is ended; sometimes a flush or a call without <c>isFinalBlock</c>
    /// while it is being ended, which both refuse.
    /// </summary>
    private static void Run(ZlibStreamEncoder managed, IStreamEncoder reference, byte[] content, Random random, string what)
    {
        int at = 0;
        bool ending = false;
        for (int call = 0; ; call++)
        {
            Assert.True(call < 2_000_000, $"{what}: no end");
            int room = random.Next(5) switch
            {
                0 => 0,
                1 => 1 + random.Next(8),
                2 => 1 + random.Next(300),
                3 => 1 + random.Next(5000),
                _ => 1 + random.Next(80_000),
            };
            byte[] expected = new byte[room];
            byte[] actual = new byte[room];
            int action = random.Next(12);
            if (action == 0 || (ending && action == 1))
            {
                Same(
                    () => (reference.Flush(expected, out int written), 0, written),
                    () => (managed.Flush(actual, out int written), 0, written),
                    expected,
                    actual,
                    $"{what}: call {call}, flush into {room}");
                continue;
            }

            if (ending && action == 2 && at < content.Length)
            {
                ReadOnlyMemory<byte> rest = content.AsMemory(at);
                Same(
                    () => (reference.Compress(rest.Span, expected, out int consumed, out int written, false), consumed, written),
                    () => (managed.Compress(rest.Span, actual, out int consumed, out int written, false), consumed, written),
                    expected,
                    actual,
                    $"{what}: call {call}, more input while ending");
                continue;
            }

            int piece = ending ? content.Length - at : random.Next(3) switch
            {
                0 => 0,
                1 => Math.Min(content.Length - at, random.Next(100)),
                _ => Math.Min(content.Length - at, random.Next(60_000)),
            };
            bool isFinalBlock = ending || (at + piece == content.Length && random.Next(3) == 0);
            ReadOnlyMemory<byte> source = content.AsMemory(at, piece);
            (OperationStatus status, int taken, _) = Same(
                () => (reference.Compress(source.Span, expected, out int consumed, out int written, isFinalBlock), consumed, written),
                () => (managed.Compress(source.Span, actual, out int consumed, out int written, isFinalBlock), consumed, written),
                expected,
                actual,
                $"{what}: call {call}, {piece} bytes at {at} into {room}, final {isFinalBlock}");
            at += taken;
            ending |= isFinalBlock;
            if (isFinalBlock && status == OperationStatus.Done)
            {
                Assert.Equal(content.Length, at);
                Assert.True(managed.IsFinished, $"{what}: not finished");
                return;
            }
        }
    }

    /// <summary>The same call on both sides: the same status, counts and bytes, or both throw.</summary>
    private static (OperationStatus Status, int Consumed, int Written) Same(
        Func<(OperationStatus, int, int)> reference,
        Func<(OperationStatus, int, int)> managed,
        byte[] expected,
        byte[] actual,
        string what)
    {
        (OperationStatus, int, int)? want = null;
        (OperationStatus, int, int)? got = null;
        try
        {
            want = reference();
        }
        catch (Exception e) when (e is InvalidOperationException or System.IO.IOException)
        {
        }

        try
        {
            got = managed();
        }
        catch (InvalidOperationException)
        {
        }

        Assert.True(want == got, $"{what}: reference {want?.ToString() ?? "threw"}, managed {got?.ToString() ?? "threw"}");
        if (got is not { } result)
        {
            return (OperationStatus.InvalidData, 0, 0);
        }

        Assert.True(expected.AsSpan(0, result.Item3).SequenceEqual(actual.AsSpan(0, result.Item3)), $"{what}: other bytes");
        return result;
    }

#if NET11_0_OR_GREATER
    /// <summary>.NET 11's own encoder of the format.</summary>
    private sealed class DotNetEncoder(ZlibFormat format, System.IO.Compression.ZLibCompressionOptions options) : IStreamEncoder
    {
        private readonly System.IO.Compression.DeflateEncoder? _deflate = format == ZlibFormat.Deflate ? new(options) : null;
        private readonly System.IO.Compression.ZLibEncoder? _zlib = format == ZlibFormat.Zlib ? new(options) : null;
        private readonly System.IO.Compression.GZipEncoder? _gzip = format == ZlibFormat.Gzip ? new(options) : null;

        public OperationStatus Compress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten, bool isFinalBlock) =>
            _deflate is not null ? _deflate.Compress(source, destination, out bytesConsumed, out bytesWritten, isFinalBlock)
            : _zlib is not null ? _zlib.Compress(source, destination, out bytesConsumed, out bytesWritten, isFinalBlock)
            : _gzip!.Compress(source, destination, out bytesConsumed, out bytesWritten, isFinalBlock);

        public OperationStatus Flush(Span<byte> destination, out int bytesWritten) =>
            _deflate is not null ? _deflate.Flush(destination, out bytesWritten)
            : _zlib is not null ? _zlib.Flush(destination, out bytesWritten)
            : _gzip!.Flush(destination, out bytesWritten);

        public void Reset()
        {
            _deflate?.Reset();
            _zlib?.Reset();
            _gzip?.Reset();
        }

        public void Dispose()
        {
            _deflate?.Dispose();
            _zlib?.Dispose();
            _gzip?.Dispose();
        }
    }
#endif
}
