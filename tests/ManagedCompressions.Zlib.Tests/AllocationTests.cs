using System;
using System.Buffers;
using System.Collections.Generic;
using ManagedCompressions.Zlib.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>
/// A ratchet: a warm codec, one-shot or streaming, allocates nothing per stream, and the bound below only
/// ever goes down.
/// </summary>
public sealed class AllocationTests
{
    /// <summary>Bytes a warm codec may allocate per stream. Never raise it.</summary>
    private const long MaxBytesPerStream = 0;

    public static IEnumerable<TheoryDataRow<ZlibFormat, string, int, int>> Streams()
    {
        yield return new(ZlibFormat.Deflate, "text", 400_000, 6);
        yield return new(ZlibFormat.Zlib, "json", 131_073, 9);
        yield return new(ZlibFormat.Gzip, "repeats", 400_000, 1);
        yield return new(ZlibFormat.Gzip, "mixed", 400_000, 0);
        yield return new(ZlibFormat.Zlib, "urls", 4096, 4);
    }

    [Theory]
    [MemberData(nameof(Streams))]
    public void A_warm_decompressor_allocates_nothing(ZlibFormat format, string kind, int size, int level)
    {
        Assert.SkipWhen(TestBuild.Debug, "allocations are a property of the optimized build");
        byte[] data = DataKinds.Generate(kind, size);
        byte[] stream = NativeZlib.Compress(data, level, format);
        var decompressor = new ZlibDecompressor(format);
        byte[] output = new byte[size];
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(OperationStatus.Done, decompressor.Decompress(stream, output, out _, out _));
        }

        // The least of several rounds: an allocation the decoder makes shows in every round, while
        // the runtime's own (tiering, the test framework on a shared thread) come and go.
        const int Streams = 20;
        long perStream = long.MaxValue;
        for (int round = 0; round < 5; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < Streams; i++)
            {
                decompressor.Decompress(stream, output, out _, out _);
            }

            perStream = Math.Min(perStream, (GC.GetAllocatedBytesForCurrentThread() - before) / Streams);
        }

        Assert.True(perStream <= MaxBytesPerStream, $"{format} {kind} l{level}: {perStream} bytes allocated per stream");
    }


    [Theory]
    [MemberData(nameof(Streams))]
    public void A_warm_stream_decoder_allocates_nothing(ZlibFormat format, string kind, int size, int level)
    {
        Assert.SkipWhen(TestBuild.Debug, "allocations are a property of the optimized build");
        byte[] stream = NativeZlib.Compress(DataKinds.Generate(kind, size), level, format);
        var decoder = new ZlibStreamDecoder(format);
        byte[] output = new byte[5000];

        // In pieces of 3000 bytes into 5000 bytes of room: the window, the careful states and the fast loop.
        void Decode()
        {
            decoder.Reset();
            int at = 0;
            OperationStatus status;
            do
            {
                status = decoder.Decompress(stream.AsSpan(at, Math.Min(3000, stream.Length - at)), output, out int consumed, out _);
                at += consumed;
            }
            while (status is OperationStatus.DestinationTooSmall or OperationStatus.NeedMoreData);

            // Assert.True: xunit's Assert.Equal allocates.
            Assert.True(status == OperationStatus.Done);
        }

        for (int i = 0; i < 3; i++)
        {
            Decode();
        }

        const int Streams = 10;
        long perStream = long.MaxValue;
        for (int round = 0; round < 5; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < Streams; i++)
            {
                Decode();
            }

            perStream = Math.Min(perStream, (GC.GetAllocatedBytesForCurrentThread() - before) / Streams);
        }

        Assert.True(perStream <= MaxBytesPerStream, $"{format} {kind} l{level}: {perStream} bytes allocated per stream");
    }

    [Theory]
    [MemberData(nameof(Streams))]
    public void A_warm_compressor_allocates_nothing(ZlibFormat format, string kind, int size, int level)
    {
        Assert.SkipWhen(TestBuild.Debug, "allocations are a property of the optimized build");
        byte[] data = DataKinds.Generate(kind, size);
        var compressor = new ZlibCompressor(level, format);
        byte[] output = new byte[ZlibCompressor.GetMaxCompressedLength(size, format)];
        byte[] tight = new byte[size / 3];
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(OperationStatus.Done, compressor.Compress(data, output, out _, out _));
            compressor.Compress(data, tight, out _, out _);
        }

        // Into the bound and into too little room, where the compressor stops early.
        const int Streams = 10;
        long perStream = long.MaxValue;
        for (int round = 0; round < 5; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < Streams; i++)
            {
                compressor.Compress(data, output, out _, out _);
                compressor.Compress(data, tight, out _, out _);
            }

            perStream = Math.Min(perStream, (GC.GetAllocatedBytesForCurrentThread() - before) / (2 * Streams));
        }

        Assert.True(perStream <= MaxBytesPerStream, $"{format} {kind} l{level}: {perStream} bytes allocated per stream");
    }

    [Theory]
    [MemberData(nameof(Streams))]
    public void A_warm_stream_encoder_allocates_nothing(ZlibFormat format, string kind, int size, int level)
    {
        Assert.SkipWhen(TestBuild.Debug, "allocations are a property of the optimized build");
        byte[] data = DataKinds.Generate(kind, size);
        var encoder = new ZlibStreamEncoder(level, format);
        byte[] output = new byte[8192];

        // In pieces of 10000 bytes into 8192 bytes of room, a flush halfway, as a stream writes.
        void Encode()
        {
            encoder.Reset();
            for (int at = 0; at < data.Length;)
            {
                OperationStatus status = encoder.Compress(data.AsSpan(at, Math.Min(10_000, data.Length - at)), output, out int consumed, out _, isFinalBlock: false);
                at += consumed;
                if (at >= data.Length / 2 && at - consumed < data.Length / 2)
                {
                    while (encoder.Flush(output, out _) == OperationStatus.DestinationTooSmall)
                    {
                    }
                }
            }

            while (encoder.Compress(default, output, out _, out _, isFinalBlock: true) == OperationStatus.DestinationTooSmall)
            {
            }

            Assert.True(encoder.IsFinished);
        }

        for (int i = 0; i < 3; i++)
        {
            Encode();
        }

        const int Streams = 10;
        long perStream = long.MaxValue;
        for (int round = 0; round < 5; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < Streams; i++)
            {
                Encode();
            }

            perStream = Math.Min(perStream, (GC.GetAllocatedBytesForCurrentThread() - before) / Streams);
        }

        Assert.True(perStream <= MaxBytesPerStream, $"{format} {kind} l{level}: {perStream} bytes allocated per stream");
    }
}
