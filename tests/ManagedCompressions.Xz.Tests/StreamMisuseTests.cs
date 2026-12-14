using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using Xunit;
using static ManagedCompressions.Xz.Tests.NativeLzma;
using Stream = System.IO.Stream;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// What the XZ codecs do with the inputs other implementations of the formats were found to mishandle,
/// and what <see cref="XzStream"/> and <see cref="LzmaStream"/> do with input that ends early, input past
/// their files, arguments out of range, and calls after they are disposed of:
/// <list type="bullet">
/// <item>liblzma's threaded decoder freed a block's input while a worker could still read it, on invalid
/// input (CVE-2025-31115): here, the parallel decoder given up half-way leaves nothing of its blocks'
/// buffers to the pool before their workers are done;</item>
/// <item>liblzma's index of no records left a state that a later append overflowed (CVE-2026-34743), and
/// a file of many concatenated streams took quadratic time to list (5.8.4): streams of empty indexes by
/// the hundred thousand decode, in linear time;</item>
/// <item>a Go decoder looped on a multibyte integer that never ended (ulikunitz/xz, CVE-2021-29482):
/// integers of ten bytes and more, and those not written in their fewest bytes, are refused as liblzma
/// refuses them;</item>
/// <item>a Go decoder allocated the dictionary an <c>.lzma</c> header declared (ulikunitz/xz,
/// CVE-2025-58058), as liblzma does: here, the window grows with the content.</item>
/// </list>
/// </summary>
public sealed class StreamMisuseTests
{
    private static readonly byte[] Content = MakeContent();
    private static readonly byte[] XzFile = CompressXz(Content);
    private static readonly byte[] LzmaFile = LzmaDecompressorTests.Encode(Content, 1, LzmaDecompressorTests.Ending.Marker);

    [Fact]
    public void A_stream_that_ends_inside_a_file_is_refused()
    {
        foreach ((byte[] file, Func<Stream, Stream> open) in Readers())
        {
            foreach (int length in new[] { 1, 6, 12, 13, file.Length / 2, file.Length - 12, file.Length - 1 })
            {
                using Stream stream = open(new MemoryStream(file[..length]));
                Assert.Throws<InvalidDataException>(() => stream.CopyTo(Stream.Null));
            }
        }
    }

    /// <summary>
    /// A file cut inside an LZMA chunk, or with a byte changed, read again after its refusal, as a retry
    /// policy around a read loop does: the same refusal each time, nothing more given out (see
    /// <see cref="ManagedCompressions.Tests.ReadsAfterARefusal"/>). Read again, <see cref="XzStream"/>
    /// decoded the cut chunk once more from where its verdict had left it: kilobytes of content that
    /// were never there, then writes past its window. On one thread and on several, the blocks of the
    /// second file on workers.
    /// </summary>
    [Fact]
    public async System.Threading.Tasks.Task A_file_read_again_after_its_refusal_is_refused_again_with_nothing_more_given_out()
    {
        byte[] content = Shapes.Make(new Random(11), 1_500_000, 2);
        byte[] inBlocks = new byte[XzCompressor.GetMaxCompressedLength(content.Length)];
        inBlocks = inBlocks[..await new XzCompressor(new XzCompressionOptions { Preset = 0, BlockSize = 200_000 })
            .CompressAsync(content, inBlocks, 4, TestContext.Current.CancellationToken)];
        await ManagedCompressions.Tests.ReadsAfterARefusal.CheckAsync(s => new XzStream(s, CompressionMode.Decompress), content, CompressXz(content));
        await ManagedCompressions.Tests.ReadsAfterARefusal.CheckAsync(
            s => new XzStream(s, new XzDecompressionOptions { MaxDegreeOfParallelism = 4 }), content, inBlocks);
        await ManagedCompressions.Tests.ReadsAfterARefusal.CheckAsync(
            s => new LzmaStream(s, CompressionMode.Decompress), content, LzmaDecompressorTests.Encode(content, 1, LzmaDecompressorTests.Ending.Marker));
    }

    /// <summary>
    /// An underlying stream that holds nothing at all reads as empty, through every read, as .NET's
    /// streams read it; the first byte of a file alone is still refused (see
    /// <see cref="ManagedCompressions.Tests.EmptyUnderlyingStreams"/>).
    /// </summary>
    [Fact]
    public async System.Threading.Tasks.Task An_empty_underlying_stream_reads_as_empty()
    {
        byte[] content = new byte[1000];
        await ManagedCompressions.Tests.EmptyUnderlyingStreams.CheckAsync(s => new XzStream(s, CompressionMode.Decompress), CompressXz(content));
        await ManagedCompressions.Tests.EmptyUnderlyingStreams.CheckAsync(
            s => new XzStream(s, new XzDecompressionOptions { MaxDegreeOfParallelism = 4 }), CompressXz(content));
        await ManagedCompressions.Tests.EmptyUnderlyingStreams.CheckAsync(
            s => new LzmaStream(s, CompressionMode.Decompress), LzmaDecompressorTests.Encode(content, 1, LzmaDecompressorTests.Ending.Marker));
    }

    /// <summary>
    /// A stream used in the direction it was not opened for throws what .NET's streams throw, member by
    /// member: an invalid operation for a read or a write, not supported for a copy (see
    /// <see cref="ManagedCompressions.Tests.WrongDirection"/>).
    /// </summary>
    [Fact]
    public async System.Threading.Tasks.Task The_wrong_direction_throws_as_with_dotnets_streams()
    {
        await ManagedCompressions.Tests.WrongDirection.CheckAsync(s => new XzStream(s, CompressionMode.Compress), s => new XzStream(s, CompressionMode.Decompress));
        await ManagedCompressions.Tests.WrongDirection.CheckAsync(s => new LzmaStream(s, CompressionMode.Compress), s => new LzmaStream(s, CompressionMode.Decompress));
    }

    [Fact]
    public void Bytes_past_the_files_are_refused_rather_than_read_again()
    {
        foreach ((byte[] file, Func<Stream, Stream> open) in Readers())
        {
            foreach (byte[] tail in new[] { new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 }, new byte[3], [0xFD, 0x37, 0x7A] })
            {
                using Stream stream = open(new MemoryStream([.. file, .. tail]));
                Assert.Throws<InvalidDataException>(() => stream.CopyTo(Stream.Null));
            }
        }
    }

    /// <summary>
    /// A hundred thousand streams whose index has no record, with padding between some, then a stream
    /// of content: read through <see cref="XzStream"/>, <see cref="XzDecoder"/> and
    /// <see cref="XzDecompressor"/>, as liblzma reads them, in time that grows with the input, not faster.
    /// </summary>
    [Fact]
    public void Empty_streams_by_the_hundred_thousand_decode_in_linear_time()
    {
        byte[] empty = CompressXz([]);
        Assert.Equal(32, empty.Length);
        var file = new MemoryStream();
        for (int i = 0; i < 100_000; i++)
        {
            file.Write(empty);
            if (i % 7 == 0)
            {
                file.Write(new byte[4 * (1 + (i % 3))]);
            }
        }

        file.Write(XzFile);
        byte[] whole = file.ToArray();
        Assert.Equal(Ret.StreamEnd, StreamDecode(whole, Concatenated, out byte[] oracle));
        Assert.True(Content.AsSpan().SequenceEqual(oracle));

        var watch = Stopwatch.StartNew();
        using (var xz = new XzStream(new MemoryStream(whole), CompressionMode.Decompress))
        {
            var read = new MemoryStream();
            xz.CopyTo(read);
            Assert.True(Content.AsSpan().SequenceEqual(read.ToArray()));
        }

        byte[] destination = new byte[Content.Length];
        Assert.Equal(OperationStatus.Done, new XzDecompressor().Decompress(whole, destination, out _, out int written));
        Assert.Equal(Content.Length, written);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(TestBuild.Debug ? 60 : 10), $"{watch.Elapsed} for 100,000 empty streams");
    }

    /// <summary>
    /// Multibyte integers the format caps at nine bytes, each one in its fewest: an index's count of
    /// records over ten bytes and more, and written with bytes it does not need; a count that claims
    /// billions of records with none behind it. Each refused at once, as liblzma refuses it.
    /// </summary>
    [Fact]
    public void Multibyte_integers_too_long_or_padded_are_refused_as_liblzma_refuses_them()
    {
        var cases = new List<(string Name, byte[] Count)>
        {
            ("ten bytes", [0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x00]),
            ("nine bytes then more", [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x01]),
            ("a thousand continuation bytes", [.. Enumerable.Repeat((byte)0x80, 1000), 0x01]),
            ("zero in two bytes", [0x80, 0x00]),
            ("one in three bytes", [0x81, 0x80, 0x00]),
            ("2^63 - 1 records, none there", [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x7F]),
        };
        foreach ((string name, byte[] count) in cases)
        {
            byte[] file = EmptyStream(count);
            Assert.NotEqual(XzError.None, XzDecompressorTests.AssertAsOracle(file, name));
            long before = GC.GetAllocatedBytesForCurrentThread();
            var decoder = new XzDecoder();
            Assert.Equal(OperationStatus.InvalidData, decoder.Decompress(file, new byte[16], out _, out _));
            Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 1 << 20, name);
            using var xz = new XzStream(new MemoryStream(file), CompressionMode.Decompress);
            Assert.Throws<InvalidDataException>(() => xz.CopyTo(Stream.Null));
        }

        // The minimal count of zero, for the record: the same stream reads.
        Assert.Equal(XzError.None, XzDecompressorTests.AssertAsOracle(EmptyStream([0x00]), "zero in one byte"));
    }

    /// <summary>
    /// Files that declare large dictionaries, 64 MiB at xz's preset 9, with a few bytes of content: the
    /// streaming decoders hold what the content needs, not what the header declares.
    /// </summary>
    [Fact]
    public void A_declared_dictionary_claims_no_memory_before_its_content_needs_it()
    {
        byte[] small = Shapes.Make(new Random(3), 100, 2);
        OptionsLzma options = Preset(9);
        Assert.Equal(64u << 20, options.DictSize);
        byte[] lzma = AloneEncode(small, options);
        byte[] xz = StreamEncodeInSteps(small, options, Check.Crc64, []);
        Assert.Equal(options.DictSize, BinaryPrimitives.ReadUInt32LittleEndian(lzma.AsSpan(1)));

        byte[] output = new byte[1000];
        long before = GC.GetAllocatedBytesForCurrentThread();
        var lzmaDecoder = new LzmaDecoder();
        Assert.Equal(OperationStatus.Done, lzmaDecoder.Decompress(lzma, output, out _, out int written));
        Assert.Equal(small.Length, written);
        long lzmaHeld = GC.GetAllocatedBytesForCurrentThread() - before;

        before = GC.GetAllocatedBytesForCurrentThread();
        var xzDecoder = new XzDecoder();
        Assert.Equal(OperationStatus.Done, xzDecoder.Decompress(xz, output, out _, out written));
        Assert.Equal(small.Length, written);
        long xzHeld = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(lzmaHeld < 1 << 20 && xzHeld < 1 << 20, $"{lzmaHeld} and {xzHeld} bytes held for 100 bytes declaring a dictionary of 64 MiB");
    }

    /// <summary>
    /// <see cref="XzDecoder"/> on four threads, given up half-way, its blocks still decoding, by a
    /// reset, by a refusal, and by disposing of the stream over it: the arrays its blocks rented go back
    /// to the shared pool once their workers are done with them, and once each. Arrays rented right
    /// after hold what their renter writes, and are all different.
    /// </summary>
    [Fact]
    public void A_parallel_decoder_given_up_returns_its_buffers_once_its_workers_are_done()
    {
        var random = new Random(71_000);
        byte[] data = Shapes.Make(random, 3_000_000, 2);
        byte[] file = StreamEncodeMt(data, Preset(1), Check.Crc64, 4, 120_000);
        byte[] corrupt = (byte[])file.Clone();
        corrupt[file.Length / 2] ^= 0x04;
        var options = new XzDecompressionOptions { MaxDegreeOfParallelism = 4 };
        var decoder = new XzDecoder(options);
        for (int round = 0; round < (TestBuild.Debug ? 20 : 60); round++)
        {
            byte[] input = round % 3 == 2 ? corrupt : file;
            int take = random.Next(200_000, input.Length);
            switch (round % 3)
            {
                case 0:
                    decoder.Reset();
                    decoder.Decompress(input.AsSpan(0, take), new byte[random.Next(1, 50_000)], out _, out _);
                    decoder.Reset();
                    break;
                case 1:
                    using (var xz = new XzStream(new MemoryStream(input), options))
                    {
                        xz.ReadExactly(new byte[random.Next(1, 100_000)]);
                    }

                    break;
                default:
                    decoder.Reset();
                    while (decoder.Decompress(input, new byte[1 << 20], out _, out _) == OperationStatus.DestinationTooSmall)
                    {
                    }

                    decoder.Reset();
                    break;
            }

            // What the pool hands out now is no worker's.
            var rented = new List<byte[]>();
            foreach (int size in (int[])[120_000, 130_000, 250_000, 65_536, 1 << 20])
            {
                for (int k = 0; k < 4; k++)
                {
                    byte[] array = ArrayPool<byte>.Shared.Rent(size);
                    array.AsSpan().Fill(0xA5);
                    rented.Add(array);
                }
            }

            Thread.Sleep(5);
            Assert.Equal(rented.Count, rented.Distinct(ReferenceEqualityComparer.Instance).Count());
            Assert.All(rented, array => Assert.True(array.AsSpan().IndexOfAnyExcept((byte)0xA5) < 0, $"round {round}: a rented array was written by another"));
            foreach (byte[] array in rented)
            {
                ArrayPool<byte>.Shared.Return(array);
            }
        }

        // And the decoder decodes on as a new one.
        decoder.Reset();
        byte[] content = new byte[data.Length];
        int position = 0;
        int written = 0;
        OperationStatus status;
        int calls = 0;
        do
        {
            // A call may return before its blocks are decoded: the next ones give their content out.
            status = decoder.Decompress(file.AsSpan(position), content.AsSpan(written), out int consumed, out int wrote);
            position += consumed;
            written += wrote;
        }
        while (status == OperationStatus.NeedMoreData && ++calls < 10_000);

        Assert.Equal(OperationStatus.Done, status);
        Assert.True(data.AsSpan().SequenceEqual(content));
    }

    [Fact]
    public void Arguments_out_of_range_are_refused()
    {
        foreach ((byte[] file, Func<Stream, Stream> open) in Readers())
        {
            using Stream reader = open(new MemoryStream(file));
            byte[] buffer = new byte[16];
            Assert.ThrowsAny<ArgumentException>(() => reader.Read(buffer, 0, -1));
            Assert.ThrowsAny<ArgumentException>(() => reader.Read(buffer, -1, 4));
            Assert.ThrowsAny<ArgumentException>(() => reader.Read(buffer, 8, 9));
            Assert.ThrowsAny<ArgumentException>(() => reader.Read(null!, 0, 1));
        }

        foreach (Stream writer in new Stream[] { new XzStream(Stream.Null, CompressionMode.Compress), new LzmaStream(Stream.Null, CompressionMode.Compress) })
        {
            using (writer)
            {
                byte[] buffer = new byte[16];
                Assert.ThrowsAny<ArgumentException>(() => writer.Write(buffer, 0, -1));
                Assert.ThrowsAny<ArgumentException>(() => writer.Write(buffer, 12, 5));
            }
        }
    }

    [Fact]
    public void A_stream_disposed_of_reaches_its_codec_no_more_while_another_stream_holds_it()
    {
        foreach ((byte[] file, Func<Stream, Stream> open) in Readers())
        {
            // Two decompressions in turn on a thread: the second takes from the pool the codec the first returned.
            Stream first = open(new MemoryStream(file));
            first.CopyTo(Stream.Null);
            first.Dispose();
            using Stream second = open(new MemoryStream(file));
            byte[] half = new byte[Content.Length / 2];
            second.ReadExactly(half);

            byte[] buffer = new byte[64];
            Assert.Throws<ObjectDisposedException>(() => first.Read(buffer));
            Assert.Throws<ObjectDisposedException>(() => first.Read(buffer, 0, buffer.Length));
            Assert.Throws<ObjectDisposedException>(() => first.ReadByte());
            Assert.Throws<ObjectDisposedException>(() => first.CopyTo(Stream.Null));
            Assert.Throws<ObjectDisposedException>(() => first.ReadAsync(buffer, TestContext.Current.CancellationToken).AsTask().GetAwaiter().GetResult());
            Assert.False(first.CanRead);
            first.Dispose();

            byte[] rest = new byte[Content.Length - half.Length];
            second.ReadExactly(rest);
            Assert.Equal(0, second.Read(buffer));
            Assert.True(Content.AsSpan(0, half.Length).SequenceEqual(half));
            Assert.True(Content.AsSpan(half.Length).SequenceEqual(rest));
        }

        foreach (bool xz in (bool[])[true, false])
        {
            Func<Stream, Stream> open = xz ? s => new XzStream(s, CompressionLevel.Fastest, leaveOpen: true) : s => new LzmaStream(s, CompressionLevel.Fastest, leaveOpen: true);
            var firstOut = new MemoryStream();
            Stream compress = open(firstOut);
            compress.Write(Content);
            compress.Dispose();
            var secondOut = new MemoryStream();
            using (Stream other = open(secondOut))
            {
                other.Write(Content.AsSpan(0, 1000));
                Assert.Throws<ObjectDisposedException>(() => compress.Write(Content));
                Assert.Throws<ObjectDisposedException>(() => compress.WriteByte(1));
                Assert.Throws<ObjectDisposedException>(() => compress.Flush());
                Assert.Throws<ObjectDisposedException>(() => compress.WriteAsync(Content, TestContext.Current.CancellationToken).AsTask().GetAwaiter().GetResult());
                other.Write(Content.AsSpan(1000));
            }

            Assert.True(firstOut.ToArray().AsSpan().SequenceEqual(secondOut.ToArray()));
        }
    }

    /// <summary>
    /// Disposed of on one thread while a read or a write runs on another, blocked in the underlying
    /// stream: the call keeps its codec and buffers, another call is refused, and the streams opened next
    /// get neither (see <see cref="ManagedCompressions.Tests.DisposalDuringACall"/>).
    /// </summary>
    [Fact]
    public void A_stream_disposed_of_during_a_call_on_another_thread_leaves_the_call_its_codec()
    {
        byte[] content = Shapes.Make(new Random(77), 3_000_000, 2);
        byte[] noise = new byte[3_000_000];
        new Random(78).NextBytes(noise);
        ManagedCompressions.Tests.DisposalDuringACall.Read(s => new XzStream(s, CompressionMode.Decompress), "_decoder", content, CompressXz(content));
        ManagedCompressions.Tests.DisposalDuringACall.Write(s => new XzStream(s, CompressionLevel.Fastest), "_encoder", noise, file => ReadAll(new XzStream(new MemoryStream(file), CompressionMode.Decompress)));
        ManagedCompressions.Tests.DisposalDuringACall.Flush(s => new XzStream(s, CompressionLevel.Fastest), "_encoder", noise, file => ReadAll(new XzStream(new MemoryStream(file), CompressionMode.Decompress)));
        ManagedCompressions.Tests.DisposalDuringACall.Flush(s => new XzStream(s, CompressionLevel.Fastest, leaveOpen: true), "_encoder", noise, file => ReadAll(new XzStream(new MemoryStream(file), CompressionMode.Decompress)));
        ManagedCompressions.Tests.DisposalDuringACall.Read(s => new LzmaStream(s, CompressionMode.Decompress), "_decoder", content, LzmaDecompressorTests.Encode(content, 0, LzmaDecompressorTests.Ending.Marker));
        ManagedCompressions.Tests.DisposalDuringACall.Write(s => new LzmaStream(s, CompressionLevel.Fastest), "_encoder", noise, file => ReadAll(new LzmaStream(new MemoryStream(file), CompressionMode.Decompress)));
        ManagedCompressions.Tests.DisposalDuringACall.Flush(s => new LzmaStream(s, CompressionLevel.Fastest), "_encoder", noise, file => ReadAll(new LzmaStream(new MemoryStream(file), CompressionMode.Decompress)));
        ManagedCompressions.Tests.DisposalDuringACall.Flush(s => new LzmaStream(s, CompressionLevel.Fastest, leaveOpen: true), "_encoder", noise, file => ReadAll(new LzmaStream(new MemoryStream(file), CompressionMode.Decompress)));

        static byte[] ReadAll(Stream stream)
        {
            using (stream)
            {
                var content = new MemoryStream();
                stream.CopyTo(content);
                return content.ToArray();
            }
        }
    }

    /// <summary>
    /// A stream refused for its underlying stream, null or that cannot be read, takes no codec from the
    /// pool: the decoder the stream before it put back is there for the stream after. The settings are
    /// this test's own, so that no other test takes that decoder meanwhile.
    /// </summary>
    [Fact]
    public void A_refused_stream_takes_no_codec_from_the_pool()
    {
        var xzOptions = new XzDecompressionOptions { MaxParallelMemory = 123_456_789 };
        var lzmaOptions = new XzDecompressionOptions { MaxDictionarySize = 123_456_789 };
        Check(s => new XzStream(s, xzOptions), XzFile);
        Check(s => new LzmaStream(s, lzmaOptions), LzmaFile);

        static void Check(Func<Stream, Stream> open, byte[] file)
        {
            object kept;
            using (Stream first = open(new MemoryStream(file)))
            {
                first.CopyTo(Stream.Null);
                kept = Decoder(first);
            }

            var unreadable = new MemoryStream(file);
            unreadable.Dispose();
            Assert.Throws<ArgumentException>(() => open(unreadable));
            Assert.Throws<ArgumentNullException>(() => open(null!));
            using Stream next = open(new MemoryStream(file));
            Assert.Same(kept, Decoder(next));
        }

        static object Decoder(Stream stream) =>
            stream.GetType().GetField("_decoder", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(stream)!;
    }

    private static IEnumerable<(byte[] File, Func<Stream, Stream> Open)> Readers() =>
    [
        (XzFile, s => new XzStream(s, CompressionMode.Decompress)),
        (LzmaFile, s => new LzmaStream(s, CompressionMode.Decompress)),
    ];

    /// <summary>
    /// A stream of no block, whose index's count of records is <paramref name="count"/> as given: its
    /// header, then the index (indicator, count, padding to four bytes, CRC32), then the footer.
    /// </summary>
    private static byte[] EmptyStream(byte[] count)
    {
        byte[] header = [0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00, 0x00, 0x04, 0, 0, 0, 0];
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), Crc32(header.AsSpan(6, 2)));
        var index = new List<byte> { 0x00 };
        index.AddRange(count);
        while (index.Count % 4 != 0)
        {
            index.Add(0);
        }

        uint crc = Crc32(index.ToArray());
        index.AddRange(BitConverter.GetBytes(crc));
        byte[] footer = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(footer.AsSpan(4), (uint)(index.Count / 4) - 1);
        footer[8] = 0x00;
        footer[9] = 0x04;
        BinaryPrimitives.WriteUInt32LittleEndian(footer, Crc32(footer.AsSpan(4, 6)));
        footer[10] = 0x59;
        footer[11] = 0x5A;
        return [.. header, .. index, .. footer];
    }

    private static byte[] MakeContent()
    {
        byte[] content = new byte[300_000];
        new Random(5).NextBytes(content.AsSpan(0, 100_000));
        return content;
    }

    private static byte[] CompressXz(byte[] content)
    {
        var compressor = new XzCompressor(0);
        byte[] file = new byte[XzCompressor.GetMaxCompressedLength(content.Length)];
        Assert.Equal(OperationStatus.Done, compressor.Compress(content, file, out _, out int written));
        return file[..written];
    }
}
