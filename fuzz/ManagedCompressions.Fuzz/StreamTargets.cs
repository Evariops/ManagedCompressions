using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using ManagedCompressions.Brotli;
using ManagedCompressions.Lz4;
using ManagedCompressions.Xz;
using ManagedCompressions.Zlib;
using ManagedCompressions.Zstd;

namespace ManagedCompressions.Fuzz;

/// <summary>
/// The decompressing streams of the five libraries, read as applications read them: the same input
/// read whole, then a piece at a time through every kind of read, gives the same content and the same
/// verdict; and once a stream has refused its input or reached its end, it holds to it.
/// </summary>
internal static class StreamTargets
{
    /// <summary>The most content a read takes before it stops: a small input may hold gigabytes.</summary>
    private const int MaxContent = 1 << 23;

    private const int Codecs = 8;

    /// <summary>
    /// <c>[codec and flags][seed][data]</c>. Codec, bits 0 to 2: <see cref="ZstdStream"/>,
    /// <see cref="Lz4Stream"/>, <see cref="BrotliCompressionStream"/>, <see cref="XzStream"/>,
    /// <see cref="LzmaStream"/>, then <see cref="ZlibCompressionStream"/> for raw DEFLATE, zlib and gzip.
    /// Bit 3, the <c>.xz</c> stream on two threads. The seed draws the reads of the second pass: their
    /// kind (<c>Read</c> into an array or a span, <c>ReadByte</c>, <c>ReadAsync</c> into an array or a
    /// memory, <c>CopyTo</c>, <c>CopyToAsync</c>), their sizes, and how much the underlying stream hands
    /// out at a time, from a byte to all it is asked for.
    /// </summary>
    /// <remarks>
    /// The two passes give the same verdict: the content to its end, or the same
    /// <see cref="InvalidDataException"/>, with content before it that is a prefix of the other's (a
    /// stream may give out less, or more, of what it decoded before the refusal, as its reads let it).
    /// After the refusal, every read refuses again with the same message and gives nothing more; after
    /// the end, every read gives nothing. Both passes stop at <see cref="MaxContent"/>, where only the
    /// content is compared.
    /// </remarks>
    public static void Decompress(ReadOnlySpan<byte> input)
    {
        if (input.Length < 2)
        {
            return;
        }

        int codec = input[0] & 7;
        bool parallel = (input[0] & 8) != 0;
        byte[] data = input[2..].ToArray();
        Outcome whole = Read(codec, parallel, data, random: null);
        Outcome pieces = Read(codec, parallel, data, new Random(input[1]));
        string what = $"{Name(codec)}{(parallel && codec == 3 ? " on two threads" : "")}";

        int common = Math.Min(whole.Content.Length, pieces.Content.Length);
        if (!whole.Content.AsSpan(0, common).SequenceEqual(pieces.Content.AsSpan(0, common)))
        {
            throw new FuzzFailure($"{what}: the contents differ within their first {common} bytes");
        }

        if (whole.Capped || pieces.Capped)
        {
            return;
        }

        if (whole.Refusal != pieces.Refusal)
        {
            throw new FuzzFailure($"{what}: read whole, {whole.Refusal ?? "the end"}; in pieces, {pieces.Refusal ?? "the end"}");
        }

        if (whole.Refusal is null && whole.Content.Length != pieces.Content.Length)
        {
            throw new FuzzFailure($"{what}: {whole.Content.Length} bytes read whole, {pieces.Content.Length} in pieces");
        }
    }

    public static IEnumerable<byte[]> DecompressSeeds()
    {
        var random = new Random(47);
        foreach (int length in new[] { 0, 1, 300, 70_000, 300_000 })
        {
            byte[] content = new byte[length];
            for (int i = 0; i < length; i++)
            {
                content[i] = random.Next(5) == 0 ? (byte)random.Next(256) : (byte)"the stream reads what it is given "[i % 34];
            }

            for (int codec = 0; codec < Codecs; codec++)
            {
                byte[] data = Compress(codec, content);
                byte flags = (byte)(codec | (codec == 3 && length > 1000 ? 8 : 0));
                yield return [flags, (byte)random.Next(256), .. data];
                if (data.Length > 4)
                {
                    // Cut short, and a byte changed: the refusals.
                    yield return [flags, (byte)random.Next(256), .. data.AsSpan(0, data.Length / 2)];
                    byte[] changed = data.AsSpan().ToArray();
                    changed[random.Next(changed.Length)] ^= (byte)(1 << random.Next(8));
                    yield return [flags, (byte)random.Next(256), .. changed];
                }
            }
        }
    }

    private static string Name(int codec) => codec switch
    {
        0 => "ZstdStream",
        1 => "Lz4Stream",
        2 => "BrotliCompressionStream",
        3 => "XzStream",
        4 => "LzmaStream",
        5 => "ZlibCompressionStream (raw DEFLATE)",
        6 => "ZlibCompressionStream (zlib)",
        _ => "ZlibCompressionStream (gzip)",
    };

    private static Stream Open(int codec, bool parallel, Stream source) => codec switch
    {
        0 => new ZstdStream(source, CompressionMode.Decompress),
        1 => new Lz4Stream(source, CompressionMode.Decompress),
        2 => new BrotliCompressionStream(source, CompressionMode.Decompress),
        3 => parallel ? new XzStream(source, new XzDecompressionOptions { MaxDegreeOfParallelism = 2 }) : new XzStream(source, CompressionMode.Decompress),
        4 => new LzmaStream(source, CompressionMode.Decompress),
        5 => new ZlibCompressionStream(source, CompressionMode.Decompress, ZlibFormat.Deflate),
        6 => new ZlibCompressionStream(source, CompressionMode.Decompress, ZlibFormat.Zlib),
        _ => new ZlibCompressionStream(source, CompressionMode.Decompress, ZlibFormat.Gzip),
    };

    private static byte[] Compress(int codec, byte[] content)
    {
        var file = new MemoryStream();
        using (Stream stream = codec switch
        {
            0 => new ZstdStream(file, CompressionLevel.Fastest, leaveOpen: true),
            1 => new Lz4Stream(file, CompressionLevel.Fastest, leaveOpen: true),
            2 => new BrotliCompressionStream(file, CompressionLevel.Fastest, leaveOpen: true),
            3 => new XzStream(file, new XzEncoder(new XzCompressionOptions { Preset = 0, BlockSize = 50_000 }), leaveOpen: true),
            4 => new LzmaStream(file, CompressionLevel.Fastest, leaveOpen: true),
            5 => new ZlibCompressionStream(file, CompressionLevel.Fastest, ZlibFormat.Deflate, leaveOpen: true),
            6 => new ZlibCompressionStream(file, CompressionLevel.Fastest, ZlibFormat.Zlib, leaveOpen: true),
            _ => new ZlibCompressionStream(file, CompressionLevel.Fastest, ZlibFormat.Gzip, leaveOpen: true),
        })
        {
            stream.Write(content);
        }

        return file.ToArray();
    }

    /// <summary>What a pass read: its content, the message of its refusal, whether it stopped at <see cref="MaxContent"/>.</summary>
    private sealed record Outcome(byte[] Content, string? Refusal, bool Capped);

    /// <summary>
    /// <paramref name="data"/> through the stream of <paramref name="codec"/>: with no
    /// <paramref name="random"/>, read whole, in reads of 128 KiB from an underlying stream that hands
    /// out all it is asked for; otherwise in the reads <paramref name="random"/> draws. Then the reads
    /// after the verdict, which must hold to it.
    /// </summary>
    private static Outcome Read(int codec, bool parallel, byte[] data, Random? random)
    {
        var content = new Sink();
        string? refusal = null;
        bool capped = false;
        using Stream stream = Open(codec, parallel, new Trickle(data, random));
        byte[] buffer = new byte[1 << 17];
        try
        {
            while (true)
            {
                int read = random is null ? stream.Read(buffer) : ReadOnce(stream, buffer, content, random);
                if (read < 0)
                {
                    // A copy, which reads to the end.
                    break;
                }

                if (read == 0)
                {
                    break;
                }

                content.Write(buffer, 0, read);
            }
        }
        catch (InvalidDataException e)
        {
            refusal = e.Message;
        }
        catch (Sink.Full)
        {
            capped = true;
        }

        if (!capped)
        {
            // The verdict holds: a refusal again, with the same message and nothing more; or nothing.
            var again = random ?? new Random(data.Length);
            for (int i = 0; i < 3; i++)
            {
                int read;
                try
                {
                    read = (again.Next(3)) switch
                    {
                        0 => stream.Read(buffer, 0, again.Next(1, buffer.Length)),
                        1 => stream.ReadAsync(buffer.AsMemory(0, again.Next(1, buffer.Length))).AsTask().GetAwaiter().GetResult(),
                        _ => stream.ReadByte() < 0 ? 0 : 1,
                    };
                }
                catch (InvalidDataException e)
                {
                    if (e.Message != refusal)
                    {
                        throw new FuzzFailure($"{Name(codec)}: read again, {e.Message}; at first, {refusal ?? "the end"}");
                    }

                    continue;
                }

                if (refusal is not null)
                {
                    throw new FuzzFailure($"{Name(codec)}: read again after {refusal}, {read} bytes and no refusal");
                }

                if (read != 0)
                {
                    throw new FuzzFailure($"{Name(codec)}: read again after the end, {read} bytes");
                }
            }
        }

        return new Outcome(content.ToArray(), refusal, capped);
    }

    /// <summary>One read of the kind <paramref name="random"/> draws: its count, or -1 for a copy to the end into <paramref name="content"/>.</summary>
    private static int ReadOnce(Stream stream, byte[] buffer, Sink content, Random random)
    {
        int size = random.Next(4) switch { 0 => 1, 1 => random.Next(1, 100), 2 => random.Next(1, 70_000), _ => buffer.Length };
        int offset = random.Next(buffer.Length - size + 1);
        switch (random.Next(20))
        {
            case < 5:
                return stream.Read(buffer, offset, size) is var read && read > 0 ? Move(buffer, offset, read) : 0;
            case < 10:
                return stream.Read(buffer.AsSpan(0, size));
            case < 12:
                int one = stream.ReadByte();
                if (one < 0)
                {
                    return 0;
                }

                buffer[0] = (byte)one;
                return 1;
            case < 15:
                return stream.ReadAsync(buffer, offset, size, CancellationToken.None).GetAwaiter().GetResult() is var got && got > 0 ? Move(buffer, offset, got) : 0;
            case < 19:
                return stream.ReadAsync(buffer.AsMemory(0, size)).AsTask().GetAwaiter().GetResult();
            default:
                if (random.Next(2) == 0)
                {
                    stream.CopyTo(content, random.Next(1, 1 << 17));
                }
                else
                {
                    stream.CopyToAsync(content, random.Next(1, 1 << 17)).GetAwaiter().GetResult();
                }

                return -1;
        }
    }

    /// <summary>The bytes read at <paramref name="offset"/>, moved to the start of the buffer: their count.</summary>
    private static int Move(byte[] buffer, int offset, int count)
    {
        Buffer.BlockCopy(buffer, offset, buffer, 0, count);
        return count;
    }

    /// <summary>The content read, up to <see cref="MaxContent"/>: past it, <see cref="Full"/>.</summary>
    private sealed class Sink : MemoryStream
    {
        public sealed class Full() : Exception("The content read reached its limit.");

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Length + count > MaxContent)
            {
                base.Write(buffer, offset, (int)(MaxContent - Length));
                throw new Full();
            }

            base.Write(buffer, offset, count);
        }

        // MemoryStream's own span overload goes through the array one in a derived class.
        public override void Write(ReadOnlySpan<byte> buffer) => Write(buffer.ToArray(), 0, buffer.Length);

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
    /// The input, handed out in the sizes <paramref name="random"/> draws (a byte, a few, many, or all
    /// asked for), or all asked for without it; never nothing while some is left.
    /// </summary>
    private sealed class Trickle(byte[] data, Random? random) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int size = random is null ? int.MaxValue : random.Next(4) switch { 0 => 1, 1 => random.Next(1, 64), 2 => random.Next(1, 70_000), _ => int.MaxValue };
            int count = Math.Min(Math.Min(buffer.Length, data.Length - _position), size);
            data.AsSpan(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromResult(Read(buffer.AsSpan(offset, count)));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
