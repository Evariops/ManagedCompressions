using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using ManagedCompressions.Tests;
using ManagedCompressions.Xz.Internal;
using Xunit;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// Codecs one of whose allocations failed, used again once there is memory. After a <c>Reset</c> they
/// write and read what new ones do; without one, they refuse, rather than go on without what the call
/// that threw had taken or given out.
/// </summary>
public sealed class AfterOutOfMemoryTests
{
    /// <summary>
    /// On several threads, the block a call has just handed to a worker keeps its buffer for itself,
    /// whatever fails after that: the next stream's blocks never share it.
    /// </summary>
    [Fact]
    public Task An_encoder_on_several_threads_writes_the_next_streams_whole() =>
        LimitedHeap.Run(80, () =>
        {
            const int BlockSize = 512 << 10;
            byte[] text = Shapes.Make(new Random(1), 6 * BlockSize, 2);
            byte[] output = new byte[3 << 20];
            byte[] decoded = new byte[5 * BlockSize];
            var decompressor = new XzDecompressor();
            int failures = 0;
            for (int kibibytes = 768; kibibytes < 4096; kibibytes += 256)
            {
                var encoder = new XzEncoder(new XzCompressionOptions { Preset = 0, BlockSize = BlockSize, MaxDegreeOfParallelism = 3 });
                if (!FailsShortOfMemory(kibibytes, () => encoder.Compress(text.AsSpan(0, 5 * BlockSize), output, out _, out _, isFinalBlock: true)))
                {
                    continue;
                }

                failures++;
                encoder.Reset();
                for (int file = 0; file < 2; file++)
                {
                    ReadOnlySpan<byte> content = text.AsSpan(file * (BlockSize / 2), 5 * BlockSize);
                    Assert.Equal(OperationStatus.Done, encoder.Compress(content, output, out _, out int written, isFinalBlock: true));
                    Assert.Equal(OperationStatus.Done, decompressor.Decompress(output.AsSpan(0, written), decoded, out _, out int size));
                    Assert.True(content.SequenceEqual(decoded.AsSpan(0, size)), $"{kibibytes} KiB left, file {file}: another content");
                }
            }

            Assert.True(failures > 5, $"{failures} failures");
        });

    /// <summary>A decoder of each kind, on one thread and on several, and the data it reads.</summary>
    public enum Reader
    {
        Lzma,
        RawLzma1,
        RawLzma2,
        Xz,
        XzOnSeveralThreads,
    }

    /// <summary>
    /// The content a call had decoded when it threw is lost: the calls after it throw too, rather than give
    /// out the rest, and the end, as if nothing lacked.
    /// </summary>
    [Theory]
    [InlineData(Reader.Lzma)]
    [InlineData(Reader.RawLzma1)]
    [InlineData(Reader.RawLzma2)]
    [InlineData(Reader.Xz)]
    [InlineData(Reader.XzOnSeveralThreads)]
    public Task A_decoder_goes_no_further_until_a_reset(Reader reader) =>
        LimitedHeap.Run(128, () =>
        {
            byte[] content = Shapes.Make(new Random(2), 5 << 20, 2);
            byte[] file = Compress(reader, content);
            byte[] decoded = new byte[content.Length];
            int failures = 0;
            for (int kibibytes = 256; kibibytes < 8192; kibibytes += 512)
            {
                (Decoding decompress, Action reset) = Open(reader);
                if (!FailsShortOfMemory(kibibytes, () => Decode(decompress, file, decoded)))
                {
                    continue;
                }

                failures++;
                for (int call = 0; call < 3; call++)
                {
                    Assert.Throws<InvalidOperationException>(() => decompress(file, decoded, out _, out _));
                    Assert.Throws<InvalidOperationException>(() => decompress([], decoded, out _, out _));
                }

                decoded.AsSpan().Clear();
                reset();
                Assert.Equal(content.Length, Decode(decompress, file, decoded));
                Assert.True(content.AsSpan().SequenceEqual(decoded), $"{kibibytes} KiB left: another content");
            }

            Assert.True(failures > 0, "the memory was never short");
        });

    private delegate OperationStatus Decoding(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten);

    private static (Decoding Decompress, Action Reset) Open(Reader reader)
    {
        switch (reader)
        {
            case Reader.Lzma:
                var lzma = new LzmaDecoder();
                return (lzma.Decompress, lzma.Reset);
            case Reader.RawLzma1 or Reader.RawLzma2:
                LzmaRawFormat format = reader == Reader.RawLzma1 ? LzmaRawFormat.Lzma1 : LzmaRawFormat.Lzma2;
                var raw = new LzmaRawDecoder(format, new LzmaRawEncoder(format, Options).Properties);
                return (raw.Decompress, raw.Reset);
            default:
                var xz = new XzDecoder(new XzDecompressionOptions { MaxDegreeOfParallelism = reader == Reader.Xz ? 1 : 3 });
                return (xz.Decompress, xz.Reset);
        }
    }

    /// <summary>A quick encoder, with a dictionary over the content: the decoders' windows grow with it.</summary>
    private static LzmaOptions Options
    {
        get
        {
            var options = LzmaOptions.FromPreset(0);
            options.DictionarySize = 8 << 20;
            return options;
        }
    }

    private static byte[] Compress(Reader reader, byte[] content)
    {
        byte[] output = new byte[content.Length];
        OperationStatus status;
        int written;
        switch (reader)
        {
            case Reader.Lzma:
                status = new LzmaEncoder(Options).Compress(content, output, out _, out written, isFinalBlock: true);
                break;
            case Reader.RawLzma1 or Reader.RawLzma2:
                status = new LzmaRawEncoder(reader == Reader.RawLzma1 ? LzmaRawFormat.Lzma1 : LzmaRawFormat.Lzma2, Options).Compress(content, output, out _, out written, isFinalBlock: true);
                break;
            default:
                var options = new XzCompressionOptions { Lzma2 = Options, BlockSize = reader == Reader.Xz ? null : 1 << 20 };
                status = new XzEncoder(options).Compress(content, output, out _, out written, isFinalBlock: true);
                break;
        }

        Assert.Equal(OperationStatus.Done, status);
        return output[..written];
    }

    /// <summary>
    /// <paramref name="file"/> in pieces, into <paramref name="decoded"/>: the size of its content. Allocates
    /// nothing of its own, not even to check a status: what throws is the decoder.
    /// </summary>
    private static int Decode(Decoding decompress, byte[] file, byte[] decoded)
    {
        int position = 0;
        int size = 0;
        while (true)
        {
            OperationStatus status = decompress(
                file.AsSpan(position, Math.Min(file.Length - position, 100_000)), decoded.AsSpan(size, Math.Min(decoded.Length - size, 100_000)), out int consumed, out int written);
            position += consumed;
            size += written;
            Assert.True(status != OperationStatus.InvalidData);
            if (status == OperationStatus.Done && position == file.Length)
            {
                return size;
            }
        }
    }

    /// <summary>An encoder of each kind, on one thread.</summary>
    public enum Writer
    {
        Lzma,
        RawLzma1,
        RawLzma2,
        Xz,
    }

    /// <summary>
    /// What an encoder had taken and written when a call threw, its caller never knew: the calls after it
    /// throw too, rather than write that content twice, or a stream no decoder reads.
    /// </summary>
    [Theory]
    [InlineData(Writer.Lzma)]
    [InlineData(Writer.RawLzma1)]
    [InlineData(Writer.RawLzma2)]
    [InlineData(Writer.Xz)]
    public Task An_encoder_goes_no_further_until_a_reset(Writer writer) =>
        LimitedHeap.Run(128, () =>
        {
            byte[] content = Shapes.Make(new Random(3), 3 << 20, 2);
            byte[] output = new byte[content.Length];
            byte[] expected = Encode(Create(writer, Options).Compress, content, output).ToArray();
            int failures = 0;
            for (int kibibytes = 256; kibibytes < 8192; kibibytes += 512)
            {
                (Encoding compress, Action reset) = Create(writer, Options);
                if (!FailsShortOfMemory(kibibytes, () => Encode(compress, content, output)))
                {
                    continue;
                }

                failures++;
                for (int call = 0; call < 3; call++)
                {
                    Assert.Throws<InvalidOperationException>(() => compress(content, output, out _, out _, isFinalBlock: false));
                    Assert.Throws<InvalidOperationException>(() => compress([], output, out _, out _, isFinalBlock: true));
                }

                reset();
                Assert.True(Encode(compress, content, output).SequenceEqual(expected), $"{kibibytes} KiB left: another file");
            }

            Assert.True(failures > 5, $"{failures} failures");
        });

    /// <summary>
    /// The normal mode's plan is two arrays. An encoder that had memory for the first alone is left as this
    /// one is made to be: its next stream has both, and is whole.
    /// </summary>
    [Fact]
    public void An_encoder_left_with_half_of_its_plan_takes_the_other_half()
    {
        byte[] content = Shapes.Make(new Random(4), 100_000, 2);
        LzmaEncoderOptions options = LzmaOptions.PresetOptions(6);
        byte[] expected = Encode(new Lzma2Encoder());
        var encoder = new Lzma2Encoder();
        Assert.Equal(expected, Encode(encoder));
        PlanPrices(Symbols(encoder)) = [];
        Assert.Equal(expected, Encode(encoder));

        byte[] Encode(Lzma2Encoder encoder)
        {
            byte[] output = new byte[2 * content.Length];
            int inPos = 0;
            int outPos = 0;
            Assert.True(encoder.Start(options, uint.MaxValue));
            Assert.True(encoder.Code(content, ref inPos, output, ref outPos, LzWindow.ActionFinish));
            return output[..outPos];
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_lzma")]
    private static extern ref LzmaSymbolEncoder Symbols(Lzma2Encoder encoder);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_optPrices")]
    private static extern ref uint[] PlanPrices(LzmaSymbolEncoder encoder);

    private delegate OperationStatus Encoding(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten, bool isFinalBlock);

    private static (Encoding Compress, Action Reset) Create(Writer writer, LzmaOptions options)
    {
        switch (writer)
        {
            case Writer.Lzma:
                var lzma = new LzmaEncoder(options);
                return (lzma.Compress, lzma.Reset);
            case Writer.RawLzma1 or Writer.RawLzma2:
                var raw = new LzmaRawEncoder(writer == Writer.RawLzma1 ? LzmaRawFormat.Lzma1 : LzmaRawFormat.Lzma2, options);
                return (raw.Compress, raw.Reset);
            default:
                var xz = new XzEncoder(new XzCompressionOptions { Lzma2 = options });
                return (xz.Compress, xz.Reset);
        }
    }

    /// <summary>
    /// <paramref name="content"/> in pieces, into <paramref name="output"/>: the file. Allocates nothing of its
    /// own, as <see cref="Decode"/>.
    /// </summary>
    private static ReadOnlySpan<byte> Encode(Encoding compress, byte[] content, byte[] output)
    {
        int size = 0;
        for (int position = 0; position < content.Length; position += 100_000)
        {
            ReadOnlySpan<byte> piece = content.AsSpan(position, Math.Min(content.Length - position, 100_000));
            Assert.True(compress(piece, output.AsSpan(size), out _, out int written, isFinalBlock: position + piece.Length == content.Length) == OperationStatus.Done);
            size += written;
        }

        return output.AsSpan(0, size);
    }

    /// <summary>Whether <paramref name="call"/> runs out of memory with some <paramref name="kibibytes"/> of it left; all of it is free again after.</summary>
    private static bool FailsShortOfMemory(int kibibytes, Action call)
    {
        List<byte[]> ballast = LimitedHeap.LeaveOnly(kibibytes);
        try
        {
            call();
            return false;
        }
        catch (OutOfMemoryException)
        {
            return true;
        }
        finally
        {
            // Emptied, not only forgotten: in a debug build the variable lives until the method ends.
            ballast.Clear();
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }
    }
}
