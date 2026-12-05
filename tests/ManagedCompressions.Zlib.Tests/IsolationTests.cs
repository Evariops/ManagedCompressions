using System;
using System.Buffers;
using System.Collections.Generic;
using ManagedCompressions.Zlib.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>
/// What a zlib codec did before, and what the memory it allocates without clearing held, have no bearing
/// on what it does next. The compressors and encoders keep their window, hash chains and buffers from
/// stream to stream; the decoders keep their tables, allocated uninitialized, and the stream decoder its
/// window, whose copies read past a match. A stream compressed after any history, or by a codec made on
/// memory another array left dirty, must be the bytes a new codec writes on clean memory, so the same
/// size; a stream decoded so must give the same statuses, counts and reasons, and leave the same bytes in
/// the whole destination, past the content too.
/// </summary>
public sealed class IsolationTests
{
    private static readonly ZlibFormat[] Formats = [ZlibFormat.Deflate, ZlibFormat.Zlib, ZlibFormat.Gzip];

    private static readonly string[] Kinds = ["text", "json", "mixed", "incompressible", "repeats", "zeros"];

    public static TheoryData<int> Levels() => [0, 1, 2, 3, 4, 5, 6, 7, 8, 9];

    /// <summary>
    /// <see cref="ZlibCompressor"/> kept from stream to stream: the probe after other content, and after
    /// content that holds it twice, then the probe from a new compressor made on memory dirtied with one
    /// byte, then with another.
    /// </summary>
    [Theory]
    [MemberData(nameof(Levels))]
    public void A_stream_is_the_same_whatever_the_compressor_compressed_before(int level)
    {
        foreach (ZlibFormat format in Formats)
        {
            var reused = new ZlibCompressor(level, format);
            int seed = (level * 10) + (int)format;
            foreach (int size in (int[])[1, 100, 5000, 70_000])
            {
                foreach (string kind in Kinds)
                {
                    byte[] probe = DataKinds.Generate(kind, size, seed++);
                    byte[] expected = Compress(new ZlibCompressor(level, format), probe, format);
                    string name = $"{format} l{level}, {kind} of {size} bytes";

                    Compress(reused, DataKinds.Generate(Kinds[seed % Kinds.Length], 100_000, seed++), format);
                    AssertSame(expected, Compress(reused, probe, format), name + ", after other content");

                    Compress(reused, [.. probe, .. DataKinds.Generate("text", 3000, seed++), .. probe], format);
                    AssertSame(expected, Compress(reused, probe, format), name + ", after content that holds it twice");
                }
            }

            byte[] mixed = DataKinds.Generate("mixed", 300_000, seed);
            byte[] clean = Compress(new ZlibCompressor(level, format), mixed, format);
            foreach (byte fill in (byte[])[0x11, 0xEE])
            {
                DirtyPinnedHeap(fill);
                AssertSame(clean, Compress(new ZlibCompressor(level, format), mixed, format), $"{format} l{level}, a new compressor on memory dirtied with {fill:X2}");
            }
        }
    }

    /// <summary>
    /// <see cref="ZlibStreamEncoder"/> after <see cref="ZlibStreamEncoder.Reset"/>, the stream before
    /// ended or given up half-way, in pieces with flushes between some: the stream a new encoder writes
    /// from the same pieces. zlib-ng 2.2.5's <c>deflateReset</c> fails this (see
    /// <see cref="ZlibNgs_reset_is_not_isolated"/>).
    /// </summary>
    [Theory]
    [MemberData(nameof(Levels))]
    public void A_streamed_stream_is_the_same_whatever_the_encoder_encoded_before(int level)
    {
        foreach (ZlibFormat format in Formats)
        {
            foreach (int windowLog in (int[])[15, 10])
            {
                var strategy = (ZlibStrategy)((level + windowLog) % 5);
                var options = new ZlibCompressionOptions { Level = level, WindowLog = windowLog, Strategy = strategy };
                var reused = new ManagedEncoder(new ZlibStreamEncoder(options, format));
                int seed = (level * 100) + (windowLog * 3) + (int)format;
                foreach (int size in (int[])[1, 5000, 70_000, 200_000])
                {
                    foreach (string kind in Kinds)
                    {
                        byte[] probe = DataKinds.Generate(kind, size, seed++);
                        int pieces = seed;
                        string name = $"{format} l{level} w{windowLog} {strategy}, {kind} of {size} bytes";
                        byte[] expected = Stream(new ManagedEncoder(new ZlibStreamEncoder(options, format)), probe, pieces);

                        reused.Reset();
                        Stream(reused, [.. probe, .. DataKinds.Generate("json", 3000, seed++), .. probe], seed);
                        reused.Reset();
                        AssertSame(expected, Stream(reused, probe, pieces), name + ", after a stream");

                        reused.Reset();
                        Stream(reused, DataKinds.Generate(Kinds[seed % Kinds.Length], 80_000, seed++), seed, giveUpAt: 1 + (seed % 60_000));
                        reused.Reset();
                        AssertSame(expected, Stream(reused, probe, pieces), name + ", after a stream given up half-way");
                    }
                }

                byte[] mixed = DataKinds.Generate("mixed", 300_000, seed);
                byte[] clean = Stream(new ManagedEncoder(new ZlibStreamEncoder(options, format)), mixed, seed);
                foreach (byte fill in (byte[])[0x11, 0xEE])
                {
                    DirtyPinnedHeap(fill);
                    AssertSame(clean, Stream(new ManagedEncoder(new ZlibStreamEncoder(options, format)), mixed, seed), $"{format} l{level} w{windowLog}, a new encoder on memory dirtied with {fill:X2}");
                }
            }
        }
    }

    /// <summary>
    /// Why <see cref="ZlibStreamEncoder.Reset"/> departs from zlib-ng 2.2.5's <c>deflateReset</c>, which
    /// .NET 11's encoders call: after some streams, zlib-ng's next stream is not the one a new stream
    /// gives, so its size tells something of the stream before. The encoder writes the new stream's bytes.
    /// </summary>
    [Fact]
    public void ZlibNgs_reset_is_not_isolated()
    {
        if (!NativeZlib.HasDeflateReset)
        {
            return;
        }

        int differ = 0;
        foreach (int level in (int[])[1, 6])
        {
            byte[] probe = DataKinds.Generate("text", 20_000, level);
            using var fresh = new NativeZlibStreamEncoder(new NativeZlib.Deflater(level, ZlibFormat.Zlib, 15, 8, 0));
            byte[] expected = Stream(fresh, probe, level);
            using var reused = new NativeZlibStreamEncoder(new NativeZlib.Deflater(level, ZlibFormat.Zlib, 15, 8, 0));
            var managed = new ManagedEncoder(new ZlibStreamEncoder(level, ZlibFormat.Zlib));
            for (int before = 0; before < 40; before++)
            {
                byte[] earlier = DataKinds.Generate(Kinds[before % Kinds.Length], 50_000, before);
                int giveUpAt = before % 2 == 0 ? int.MaxValue : 1 + (before * 997 % 40_000);
                reused.Reset();
                Stream(reused, earlier, before, giveUpAt);
                reused.Reset();
                differ += Stream(reused, probe, level).AsSpan().SequenceEqual(expected) ? 0 : 1;

                managed.Reset();
                Stream(managed, earlier, before, giveUpAt);
                managed.Reset();
                AssertSame(expected, Stream(managed, probe, level), $"l{level}, after stream {before}");
            }
        }

        Assert.True(differ > 0, "zlib-ng's deflateReset gave a new stream's bytes every time: the test no longer shows why Reset departs from it");
    }

    /// <summary>
    /// The stream a compressor or an encoder writes into a destination that held zeros, ones or random
    /// bytes, as a rented buffer may: the same bytes.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(6)]
    [InlineData(9)]
    public void A_stream_is_the_same_whatever_its_destination_held(int level)
    {
        int seed = level;
        foreach (ZlibFormat format in Formats)
        {
            foreach (int size in (int[])[1, 100, 5000, 70_000])
            {
                foreach (string kind in Kinds)
                {
                    byte[] source = DataKinds.Generate(kind, size, seed++);
                    byte[]? first = null;
                    byte[]? firstStream = null;
                    foreach (int fill in (int[])[0x00, 0xFF, -1])
                    {
                        byte[] destination = Dirty(ZlibCompressor.GetMaxCompressedLength(source.Length, format), fill, seed);
                        Assert.True(new ZlibCompressor(level, format).TryCompress(source, destination, out int written));
                        byte[] stream = destination.AsSpan(0, written).ToArray();
                        first ??= stream;
                        AssertSame(first, stream, $"{format} l{level}, {kind} of {size} bytes, into a destination of {fill:X}");

                        byte[] streamed = StreamInto(new ZlibStreamEncoder(level, format), source, fill, seed);
                        firstStream ??= streamed;
                        AssertSame(firstStream, streamed, $"{format} l{level}, {kind} of {size} bytes, streamed into destinations of {fill:X}");
                    }
                }
            }
        }
    }

    /// <summary>
    /// <see cref="ZlibStreamDecoder"/>: each stream, valid or broken, handed over in pieces into rooms of
    /// random sizes, through a new decoder on memory dirtied with one byte, then with another, and through
    /// a decoder that decoded another stream before, to its end or half-way: call by call, the same status,
    /// counts and reason, and the same bytes in the whole destination, past the content too. The window's
    /// copies read past a match: a byte they read that the stream did not write would show there.
    /// </summary>
    [Fact]
    public void A_stream_decodes_alike_whatever_the_stream_decoder_decoded_before()
    {
        int trials = TestBuild.Debug ? 300 : 1500;
        var random = new Random(20261205);
        int differ = 0;
        string? first = null;
        foreach (ZlibFormat format in Formats)
        {
            byte[] earlier = NativeZlib.Compress(DataKinds.Generate("text", 100_000, 7), 6, format);
            var reused = new ZlibStreamDecoder(format);
            for (int i = 0; i < trials; i++)
            {
                byte[] stream = Probe(random, format);
                int seed = random.Next();
                if (i % 50 == 0)
                {
                    DirtyPinnedHeap((byte)(i / 50 % 2 == 0 ? 0x11 : 0xEE));
                }

                List<string> fresh = Feed(new ZlibStreamDecoder(format), stream, seed);
                reused.Reset();
                Feed(reused, earlier, seed ^ 1, giveUpAt: i % 2 == 0 ? int.MaxValue : 1 + random.Next(earlier.Length));
                reused.Reset();
                List<string> again = Feed(reused, stream, seed);
                if (!System.Linq.Enumerable.SequenceEqual(fresh, again))
                {
                    differ++;
                    int at = 0;
                    while (at < fresh.Count && at < again.Count && fresh[at] == again[at])
                    {
                        at++;
                    }

                    first ??= $"{format} stream {i}, call {at}: new {(at < fresh.Count ? fresh[at] : "none")}, reused {(at < again.Count ? again[at] : "none")}";
                }
            }
        }

        Assert.True(differ == 0, $"{differ} streams decode otherwise; first: {first}");
    }

    /// <summary>
    /// The stream decoder's window copies, aimed at: a match just before the call's destination copies
    /// the window 32 bytes at a time, past the bytes the stream wrote into it, and the stream then ends on
    /// empty stored blocks, which write nothing over what the copy left past the content. Those bytes are
    /// the window's zeros, as a new decoder's on clean memory: never the stream before's, nor what the
    /// memory held.
    /// </summary>
    [Fact]
    public void The_windows_copies_leave_nothing_of_another_stream_past_the_content()
    {
        byte[] content = DataKinds.Generate("text", 1000, 3);
        var bits = new Bits();

        // A stored block of the 1000 bytes, which the first call decodes into exactly that much room.
        bits.Put(0, 3);
        bits.Bytes([0xE8, 0x03, 0x17, 0xFC, .. content]);
        int first = bits.Length;

        // A fixed block: a match of 10 bytes from 20 back (code 264; distance code 8 and 3), the block's
        // end, then ten empty stored blocks, the last one final.
        bits.Put(0b010, 3);
        bits.Code(0b0001000, 7);
        bits.Code(0b01000, 5);
        bits.Put(3, 3);
        bits.Code(0, 7);
        for (int block = 0; block < 10; block++)
        {
            bits.Put(block == 9 ? 1 : 0, 3);
            bits.Bytes([0, 0, 0xFF, 0xFF]);
        }

        byte[] stream = bits.ToArray();
        byte[] decoded = new byte[2000];
        Assert.True(new ZlibDecompressor(ZlibFormat.Deflate).TryDecompress(stream, decoded, out int length));
        Assert.True(decoded.AsSpan(0, length).SequenceEqual([.. content, .. content.AsSpan(980, 10)]));

        byte[] expected = Decode(new ZlibStreamDecoder(ZlibFormat.Deflate), stream, first);
        Assert.True(expected.AsSpan(1000 + 20, 12).IndexOfAnyExcept((byte)0) < 0, "the bytes the copy read past the window's content are not zeros");

        var reused = new ZlibStreamDecoder(ZlibFormat.Deflate);
        byte[] other = new byte[40_000];
        other.AsSpan().Fill(0x5A);
        Assert.Equal(OperationStatus.Done, reused.Decompress(NativeZlib.Compress(other, 0, ZlibFormat.Deflate), new byte[50_000], out _, out _));
        reused.Reset();
        AssertSame(expected, Decode(reused, stream, first), "after another stream");

        foreach (byte fill in (byte[])[0x11, 0xEE])
        {
            DirtyPinnedHeap(fill);
            AssertSame(expected, Decode(new ZlibStreamDecoder(ZlibFormat.Deflate), stream, first), $"a new decoder on memory dirtied with {fill:X2}");
        }
    }

    /// <summary>
    /// <see cref="ZlibDecompressor"/>, kept from stream to stream, against a new one made on memory
    /// dirtied with one byte, then another: each stream, valid or broken, decodes to the same verdict,
    /// reason and counts, and leaves the same bytes in the whole destination, past the content too.
    /// </summary>
    [Fact]
    public void A_stream_decodes_alike_in_one_shot_whatever_the_decompressor_decoded_before()
    {
        const int Room = 1 << 18;
        int trials = TestBuild.Debug ? 300 : 1500;
        var random = new Random(20261206);
        byte[] freshOutput = new byte[Room];
        byte[] reusedOutput = new byte[Room];
        byte[] scratch = new byte[Room];
        foreach (ZlibFormat format in Formats)
        {
            byte[] earlier = NativeZlib.Compress(DataKinds.Generate("json", 100_000, 8), 9, format);
            var reused = new ZlibDecompressor(format);
            for (int i = 0; i < trials; i++)
            {
                byte[] stream = Probe(random, format);
                int capacity = random.Next(3) == 0 ? random.Next(Room) : Room;
                freshOutput.AsSpan(0, capacity).Fill(0xC3);
                reusedOutput.AsSpan(0, capacity).Fill(0xC3);
                if (i % 50 == 0)
                {
                    DirtyPinnedHeap((byte)(i / 50 % 2 == 0 ? 0x11 : 0xEE));
                }

                var fresh = new ZlibDecompressor(format);
                OperationStatus want = fresh.Decompress(stream, freshOutput.AsSpan(0, capacity), out int wantConsumed, out int wantWritten);
                reused.Decompress(i % 2 == 0 ? earlier : earlier.AsSpan(0, random.Next(earlier.Length)), scratch, out _, out _);
                OperationStatus got = reused.Decompress(stream, reusedOutput.AsSpan(0, capacity), out int consumed, out int written);
                string name = $"{format} stream {i} of {stream.Length} bytes into {capacity}";
                Assert.True((want, wantConsumed, wantWritten, fresh.LastError) == (got, consumed, written, reused.LastError), $"{name}: new {(want, wantConsumed, wantWritten, fresh.LastError)}, reused {(got, consumed, written, reused.LastError)}");
                Assert.True(freshOutput.AsSpan(0, capacity).SequenceEqual(reusedOutput.AsSpan(0, capacity)), $"{name}: other bytes in the destination, from {freshOutput.AsSpan(0, capacity).CommonPrefixLength(reusedOutput.AsSpan(0, capacity))}");
            }
        }
    }

    /// <summary>A stream of zlib-ng's, of any level, window and strategy, sometimes damaged or cut short.</summary>
    private static byte[] Probe(Random random, ZlibFormat format)
    {
        string kind = DataKinds.All[random.Next(DataKinds.All.Length)];
        int size = random.Next(4) == 0 ? random.Next(150_000) : random.Next(10_000);
        byte[] stream = NativeZlib.Compress(DataKinds.Generate(kind, size, random.Next(1000)), random.Next(10), format, windowLog: 9 + random.Next(7), memLevel: 1 + random.Next(9), strategy: random.Next(5));
        switch (random.Next(6))
        {
            case 0:
                stream[random.Next(stream.Length)] ^= (byte)(1 << random.Next(8));
                break;
            case 1:
                stream = stream[..random.Next(stream.Length)];
                break;
        }

        return stream;
    }

    /// <summary>
    /// The stream through the decoder, in the pieces and rooms <paramref name="seed"/> draws, each room
    /// filled with the same byte first: each call's status, counts, reason and whole destination.
    /// </summary>
    private static List<string> Feed(ZlibStreamDecoder decoder, byte[] stream, int seed, int giveUpAt = int.MaxValue)
    {
        var random = new Random(seed);
        var calls = new List<string>();
        int at = 0;
        for (int call = 0; call < 100_000 && at < giveUpAt; call++)
        {
            int piece = Math.Min(stream.Length - at, random.Next(3) == 0 ? random.Next(64) : random.Next(6000));
            byte[] room = new byte[random.Next(3) == 0 ? random.Next(400) : random.Next(20_000)];
            room.AsSpan().Fill(0xC3);
            OperationStatus status = decoder.Decompress(stream.AsSpan(at, piece), room, out int consumed, out int written);
            var hash = new HashCode();
            hash.AddBytes(room);
            calls.Add($"{status} {consumed} {written} {decoder.LastError} {room.Length} {hash.ToHashCode():X8}");
            at += consumed;
            if (status is OperationStatus.Done or OperationStatus.InvalidData || (status == OperationStatus.NeedMoreData && at == stream.Length && written == 0))
            {
                break;
            }
        }

        return calls;
    }

    /// <summary>The source in pieces of the sizes <paramref name="seed"/> draws, a flush after some, the last one final: given up before <paramref name="giveUpAt"/> bytes, unended.</summary>
    private static byte[] Stream(IStreamEncoder encoder, byte[] source, int seed, int giveUpAt = int.MaxValue)
    {
        var random = new Random(seed);
        var output = new ArrayBufferWriter<byte>();
        int at = 0;
        while (true)
        {
            int take = Math.Min(random.Next(4) == 0 ? random.Next(1, 64) : random.Next(1000, 100_000), source.Length - at);
            bool last = at + take == source.Length;
            if (at + take >= giveUpAt)
            {
                return output.WrittenSpan.ToArray();
            }

            ReadOnlySpan<byte> piece = source.AsSpan(at, take);
            OperationStatus status;
            do
            {
                status = encoder.Compress(piece, output.GetSpan(1 << 17), out int consumed, out int written, last);
                output.Advance(written);
                piece = piece[consumed..];
            }
            while (status == OperationStatus.DestinationTooSmall || !piece.IsEmpty);

            at += take;
            if (last)
            {
                return output.WrittenSpan.ToArray();
            }

            if (random.Next(3) == 0)
            {
                OperationStatus flush;
                do
                {
                    flush = encoder.Flush(output.GetSpan(1 << 17), out int flushed);
                    output.Advance(flushed);
                }
                while (flush == OperationStatus.DestinationTooSmall);
            }
        }
    }

    /// <summary>The source through the encoder in pieces, each call's output written into a dirty buffer first.</summary>
    private static byte[] StreamInto(ZlibStreamEncoder encoder, byte[] source, int fill, int seed)
    {
        var random = new Random(seed);
        var output = new List<byte>();
        int at = 0;
        while (true)
        {
            int take = Math.Min(random.Next(1, 30_000), source.Length - at);
            bool last = at + take == source.Length;
            ReadOnlySpan<byte> piece = source.AsSpan(at, take);
            OperationStatus status;
            do
            {
                byte[] destination = Dirty(random.Next(1, 1 << 16), fill, random.Next());
                status = encoder.Compress(piece, destination, out int consumed, out int written, last);
                output.AddRange(destination.AsSpan(0, written));
                piece = piece[consumed..];
            }
            while (status == OperationStatus.DestinationTooSmall || !piece.IsEmpty);

            at += take;
            if (last)
            {
                return [.. output];
            }
        }
    }

    private static byte[] Compress(ZlibCompressor compressor, byte[] source, ZlibFormat format)
    {
        byte[] destination = new byte[ZlibCompressor.GetMaxCompressedLength(source.Length, format)];
        Assert.True(compressor.TryCompress(source, destination, out int written));
        return destination.AsSpan(0, written).ToArray();
    }

    /// <summary>A destination of <paramref name="length"/> bytes holding <paramref name="fill"/>, or random bytes for -1.</summary>
    private static byte[] Dirty(int length, int fill, int seed)
    {
        byte[] destination = new byte[length];
        if (fill < 0)
        {
            new Random(seed).NextBytes(destination);
        }
        else
        {
            destination.AsSpan().Fill((byte)fill);
        }

        return destination;
    }

    /// <summary>
    /// Pinned arrays of the sizes the codecs allocate, filled with <paramref name="fill"/>, then let go
    /// and collected: the pinned heap's next allocations that skip clearing may land on that memory.
    /// </summary>
    private static void DirtyPinnedHeap(byte fill)
    {
        var arrays = new List<byte[]>();
        for (int size = 256; size <= 1 << 20; size <<= 1)
        {
            for (int i = 0; i < 2; i++)
            {
                byte[] array = GC.AllocateUninitializedArray<byte>(size, pinned: true);
                array.AsSpan().Fill(fill);
                arrays.Add(array);
            }
        }

        arrays.Clear();
        GC.Collect();
        GC.WaitForPendingFinalizers();
    }

    private static void AssertSame(byte[] expected, byte[] actual, string name) =>
        Assert.True(expected.AsSpan().SequenceEqual(actual), $"{name}: {actual.Length} bytes, a new codec's {expected.Length}");

    /// <summary>
    /// The stream in two calls: its first <paramref name="first"/> bytes into 1000 bytes of room, then the
    /// rest into 4 KiB; both rooms, whole, after their calls.
    /// </summary>
    private static byte[] Decode(ZlibStreamDecoder decoder, byte[] stream, int first)
    {
        byte[] one = new byte[1000];
        byte[] two = new byte[4096];
        one.AsSpan().Fill(0xC3);
        two.AsSpan().Fill(0xC3);
        decoder.Decompress(stream.AsSpan(0, first), one, out int consumed, out int written);
        Assert.Equal((first, 1000), (consumed, written));
        Assert.Equal(OperationStatus.Done, decoder.Decompress(stream.AsSpan(consumed), two, out _, out written));
        Assert.Equal(10, written);
        return [.. one, .. two];
    }

    /// <summary>DEFLATE's bits, as a stream holds them: values from their low bit, codes from their high one.</summary>
    private sealed class Bits
    {
        private readonly List<byte> _bytes = [];
        private int _used;

        public int Length => _bytes.Count;

        public void Put(int value, int count)
        {
            for (int i = 0; i < count; i++)
            {
                if (_used == 0)
                {
                    _bytes.Add(0);
                }

                _bytes[^1] |= (byte)(((value >> i) & 1) << _used);
                _used = (_used + 1) & 7;
            }
        }

        public void Code(int code, int length)
        {
            for (int i = length - 1; i >= 0; i--)
            {
                Put((code >> i) & 1, 1);
            }
        }

        /// <summary>Bytes from the next byte boundary on, as a stored block's.</summary>
        public void Bytes(ReadOnlySpan<byte> bytes)
        {
            _used = 0;
            _bytes.AddRange(bytes);
        }

        public byte[] ToArray() => [.. _bytes];
    }

    /// <summary>The encoder behind the tests' encoder interface.</summary>
    private sealed class ManagedEncoder(ZlibStreamEncoder encoder) : IStreamEncoder
    {
        public OperationStatus Compress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten, bool isFinalBlock) =>
            encoder.Compress(source, destination, out bytesConsumed, out bytesWritten, isFinalBlock);

        public OperationStatus Flush(Span<byte> destination, out int bytesWritten) => encoder.Flush(destination, out bytesWritten);

        public void Reset() => encoder.Reset();

        public void Dispose()
        {
        }
    }
}
