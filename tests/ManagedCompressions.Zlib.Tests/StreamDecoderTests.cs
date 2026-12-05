using System;
using System.Buffers;
using System.Collections.Generic;
using ManagedCompressions.Zlib.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>
/// <see cref="ZlibStreamDecoder"/> against zlib-ng 2.2.5's <c>inflate</c>, driven as .NET 11's
/// <c>DeflateDecoder</c>, <c>ZLibDecoder</c> and <c>GZipDecoder</c> drive it, and on .NET 11 against
/// those decoders themselves: streams valid and damaged, fed in random pieces into random room, must
/// give the same statuses, counts, bytes and errors, call by call.
/// </summary>
public sealed class StreamDecoderTests
{
    public static TheoryData<ZlibFormat, int> FormatsAndSeeds()
    {
        TheoryData<ZlibFormat, int> cases = [];
        foreach (ZlibFormat format in new[] { ZlibFormat.Deflate, ZlibFormat.Zlib, ZlibFormat.Gzip })
        {
            for (int seed = 0; seed < 8; seed++)
            {
                cases.Add(format, seed);
            }
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(FormatsAndSeeds))]
    public void CallsGetZlibNgsStatusesBytesAndErrors(ZlibFormat format, int seed)
    {
        var random = new Random(5000 + (seed * 3) + (int)format);
        var managed = new ZlibStreamDecoder(format);
        using var native = new NativeZlibStreamDecoder(format);
        for (int trial = 0; trial < 40; trial++)
        {
            if (trial > 0)
            {
                managed.Reset();
                native.Reset();
            }

            (byte[] input, string what) = Input(format, random, $"{format} seed {seed} trial {trial}");
            Run(managed, native, input, random, what, compareErrors: true);
        }
    }

    [Theory]
    [InlineData(ZlibFormat.Deflate)]
    [InlineData(ZlibFormat.Zlib)]
    [InlineData(ZlibFormat.Gzip)]
    public void ByteByByteGetsZlibNgsStatusesBytesAndErrors(ZlibFormat format)
    {
        // One byte of input, or of room, at a time: every state is left and resumed.
        var random = new Random(31 + (int)format);
        var managed = new ZlibStreamDecoder(format);
        using var native = new NativeZlibStreamDecoder(format);
        for (int trial = 0; trial < 30; trial++)
        {
            managed.Reset();
            native.Reset();
            (byte[] input, string what) = Input(format, random, $"{format} trial {trial}", maxSize: 3000);
            Run(managed, native, input, random, what, compareErrors: true, tiny: true);
        }
    }

    [Fact]
    public void ADictionaryIsAskedForAtEveryCall()
    {
        // A zlib header with FDICT, and the dictionary's id.
        byte[] input = [0x78, 0x20, 0x12, 0x34, 0x56, 0x78, 0x4B, 0x04, 0x00];
        var managed = new ZlibStreamDecoder(ZlibFormat.Zlib);
        using var native = new NativeZlibStreamDecoder(ZlibFormat.Zlib);
        Run(managed, native, input, new Random(3), "FDICT", compareErrors: true);
        Assert.Equal(ZlibError.NeedDictionary, managed.LastError);
    }

#if NET11_0_OR_GREATER
    [Theory]
    [InlineData(ZlibFormat.Deflate)]
    [InlineData(ZlibFormat.Zlib)]
    [InlineData(ZlibFormat.Gzip)]
    public void CallsGetDotNetsStatusesAndBytes(ZlibFormat format)
    {
        var random = new Random(91 + (int)format);
        var managed = new ZlibStreamDecoder(format);
        using var dotnet = new DotNetDecoder(format);
        for (int trial = 0; trial < 60; trial++)
        {
            if (trial > 0)
            {
                managed.Reset();
                dotnet.Reset();
            }

            (byte[] input, string what) = Input(format, random, $"{format} trial {trial}");
            Run(managed, dotnet, input, random, what, compareErrors: false);
        }
    }
#endif

    /// <summary>
    /// A stream to decode: one or two streams of zlib-ng's, at a random level, strategy and window,
    /// for gzip sometimes with a header's optional fields, sometimes damaged, sometimes followed by
    /// other bytes.
    /// </summary>
    private static (byte[] Input, string What) Input(ZlibFormat format, Random random, string what, int maxSize = 200_000)
    {
        var input = new List<byte>();
        int streams = random.Next(4) == 0 ? 2 : 1;
        for (int stream = 0; stream < streams; stream++)
        {
            int level = random.Next(10);
            int strategy = random.Next(5);
            int windowLog = random.Next(3) == 0 ? 15 : 9 + random.Next(7);
            string kind = DataKinds.All[random.Next(DataKinds.All.Length)];
            int size = random.Next(4) == 0 ? random.Next(maxSize) : random.Next(Math.Min(maxSize, 6000));
            byte[] content = DataKinds.Generate(kind, size, seed: random.Next(1000));
            byte[] compressed = NativeZlib.Compress(content, level, format, windowLog, memLevel: 8, strategy);
            what += $", stream {stream}: {kind} {size} l{level} s{strategy} w{windowLog}";
            if (format == ZlibFormat.Gzip && random.Next(2) == 0)
            {
                compressed = WithHeaderFields(compressed, random);
                what += " with fields";
            }

            int damage = random.Next(5);
            if (damage < 3)
            {
                compressed = Damage(compressed, random, out string how);
                what += ", " + how;
            }

            input.AddRange(compressed);
        }

        if (random.Next(4) == 0)
        {
            byte[] after = new byte[1 + random.Next(40)];
            random.NextBytes(after);
            input.AddRange(after);
            what += $", {after.Length} bytes after";
        }

        return (input.ToArray(), what);
    }

    /// <summary>A gzip stream of zlib-ng's, its header given random FTEXT, FEXTRA, FNAME, FCOMMENT and FHCRC fields.</summary>
    private static byte[] WithHeaderFields(byte[] gzip, Random random)
    {
        int flags = random.Next(32);
        var header = new List<byte> { 0x1F, 0x8B, 8, (byte)flags };
        header.AddRange(gzip.AsSpan(4, 6).ToArray());
        if ((flags & 4) != 0)
        {
            int length = random.Next(3) switch
            {
                0 => 0,
                1 => random.Next(20),
                _ => random.Next(70_000),
            };
            length = Math.Min(length, 65_535);
            header.Add((byte)length);
            header.Add((byte)(length >> 8));
            byte[] extra = new byte[length];
            random.NextBytes(extra);
            header.AddRange(extra);
        }

        foreach (int flag in new[] { 8, 16 })
        {
            if ((flags & flag) != 0)
            {
                int length = random.Next(3) == 0 ? 0 : random.Next(400);
                for (int i = 0; i < length; i++)
                {
                    header.Add((byte)(1 + random.Next(255)));
                }

                header.Add(0);
            }
        }

        if ((flags & 2) != 0)
        {
            uint crc = NativeZlib.Crc32(header.ToArray());
            header.Add((byte)crc);
            header.Add((byte)(crc >> 8));
        }

        header.AddRange(gzip.AsSpan(10).ToArray());
        return header.ToArray();
    }

    /// <summary>A stream damaged: a bit flipped, in its header, its content or its trailer, a run of bytes overwritten, or its end cut off.</summary>
    private static byte[] Damage(byte[] stream, Random random, out string how)
    {
        byte[] damaged = (byte[])stream.Clone();
        int at;
        switch (random.Next(5))
        {
            case 0:
                at = random.Next(Math.Min(damaged.Length, 24));
                damaged[at] ^= (byte)(1 << random.Next(8));
                how = $"bit flipped at {at}";
                return damaged;
            case 1:
                at = Math.Max(0, damaged.Length - 1 - random.Next(Math.Min(damaged.Length, 9)));
                damaged[at] ^= (byte)(1 << random.Next(8));
                how = $"bit flipped at {at}";
                return damaged;
            case 2:
                at = random.Next(damaged.Length);
                damaged[at] ^= (byte)(1 << random.Next(8));
                how = $"bit flipped at {at}";
                return damaged;
            case 3:
                at = random.Next(damaged.Length);
                int length = Math.Min(damaged.Length - at, 1 + random.Next(16));
                random.NextBytes(damaged.AsSpan(at, length));
                how = $"{length} bytes overwritten at {at}";
                return damaged;
            default:
                at = random.Next(damaged.Length);
                how = $"cut at {at}";
                return damaged.AsSpan(0, at).ToArray();
        }
    }

    /// <summary>
    /// The input decoded by both sides, call by call, in random pieces into random room, until it is
    /// refused or used up; after the end of a stream, sometimes a reset and the next stream.
    /// </summary>
    private static void Run(ZlibStreamDecoder managed, IStreamDecoder reference, byte[] input, Random random, string what, bool compareErrors, bool tiny = false)
    {
        int at = 0;
        int idle = 0;
        for (int call = 0; ; call++)
        {
            Assert.True(call < 4_000_000, $"{what}: no end");
            int piece = Math.Min(input.Length - at, Size(random, tiny));
            int room = Size(random, tiny);
            byte[] expected = new byte[room];
            byte[] actual = new byte[room];
            ReadOnlySpan<byte> source = input.AsSpan(at, piece);
            OperationStatus want = reference.Decompress(source, expected, out int wantConsumed, out int wantWritten);
            OperationStatus got = managed.Decompress(source, actual, out int gotConsumed, out int gotWritten);
            string where = $"{what}: call {call}, {piece} bytes at {at} into {room}";
            Assert.True(
                (want, wantConsumed, wantWritten) == (got, gotConsumed, gotWritten),
                $"{where}: reference {(want, wantConsumed, wantWritten)}, managed {(got, gotConsumed, gotWritten)}, managed error {managed.LastError}");
            Assert.True(expected.AsSpan(0, wantWritten).SequenceEqual(actual.AsSpan(0, gotWritten)), $"{where}: other bytes");
            if (compareErrors)
            {
                Assert.True(reference.LastError == managed.LastError, $"{where}: reference {reference.LastError}, managed {managed.LastError}");
            }

            Assert.Equal(want == OperationStatus.Done, managed.IsFinished);
            at += wantConsumed;
            switch (want)
            {
                case OperationStatus.InvalidData:
                    // Refused again at the next call, whatever it is given.
                    if (random.Next(2) == 0)
                    {
                        continue;
                    }

                    return;
                case OperationStatus.Done when at < input.Length && random.Next(2) == 0:
                    managed.Reset();
                    reference.Reset();
                    continue;
                case OperationStatus.Done:
                    return;
            }

            idle = wantConsumed == 0 && wantWritten == 0 ? idle + 1 : 0;
            if (at == input.Length && want == OperationStatus.NeedMoreData && idle > 2)
            {
                return;
            }
        }
    }

    private static int Size(Random random, bool tiny) => tiny
        ? random.Next(8) switch { 0 => 0, 1 => 2, 2 => 3, _ => 1 }
        : random.Next(6) switch
        {
            0 => 0,
            1 => 1 + random.Next(8),
            2 => 1 + random.Next(300),
            3 => 1 + random.Next(5000),
            _ => 1 + random.Next(80_000),
        };

#if NET11_0_OR_GREATER
    /// <summary>.NET 11's own decoder of the format.</summary>
    private sealed class DotNetDecoder(ZlibFormat format) : IStreamDecoder
    {
        private readonly System.IO.Compression.DeflateDecoder? _deflate = format == ZlibFormat.Deflate ? new() : null;
        private readonly System.IO.Compression.ZLibDecoder? _zlib = format == ZlibFormat.Zlib ? new() : null;
        private readonly System.IO.Compression.GZipDecoder? _gzip = format == ZlibFormat.Gzip ? new() : null;

        public ZlibError LastError => ZlibError.None;

        public OperationStatus Decompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten) =>
            _deflate is not null ? _deflate.Decompress(source, destination, out bytesConsumed, out bytesWritten)
            : _zlib is not null ? _zlib.Decompress(source, destination, out bytesConsumed, out bytesWritten)
            : _gzip!.Decompress(source, destination, out bytesConsumed, out bytesWritten);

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
