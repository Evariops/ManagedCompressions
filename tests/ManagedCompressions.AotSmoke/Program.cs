using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using ManagedCompressions.Brotli;
using ManagedCompressions.Lz4;
using ManagedCompressions.Xz;
using ManagedCompressions.Zlib;
using ManagedCompressions.Zstd;

namespace ManagedCompressions.AotSmoke;

/// <summary>
/// Round trips through the libraries, as compiled: CI runs this under Native AOT, on x64 and arm64.
/// Each frame or block must decode back, and must hash to the value below. The compressors write the
/// bytes of libzstd 1.6.0, lz4 1.11.1, liblzma 5.8.4 and zlib-ng 2.2.5, which depend neither on the
/// machine nor on the instruction sets the code uses, so one hash holds everywhere: a difference is a
/// path that computes otherwise.
/// </summary>
/// <remarks>Run with <c>--print</c> to print the hashes instead of checking them.</remarks>
internal static class Program
{
    /// <summary>SHA-256 of each case's output, the first 16 hex digits.</summary>
    private static readonly Dictionary<string, string> Expected = new()
    {
        ["zstd L-5"] = "13927b86c5b71bca",
        ["zstd L1"] = "1231218f02ec70e6",
        ["zstd L3"] = "3035374d845b30d7",
        ["zstd L9"] = "3ab40c895620df2f",
        ["zstd L19"] = "b68707d34e8e9fd7",
        ["zstd L3 dictionary"] = "b69ba8d0047b8e3e",
        ["zstd L1 jobs"] = "cd03fc20b6e2bba7",
        ["lz4 L-1"] = "9ce08d5015193835",
        ["lz4 L1"] = "55ee832ac15a7b84",
        ["lz4 L2"] = "39d01013cdd97e8c",
        ["lz4 L9"] = "14705d8759b5fb3c",
        ["lz4 L12"] = "2c88ac0092c851c3",
        ["lz4 frame L1"] = "040849ab5260215d",
        ["lz4 stream L1"] = "83d1a2095393a4ab",
        ["lz4 frame L9"] = "406f78092d9c407b",
        ["lz4 stream L9"] = "81e0b29f4c710781",
        ["xz p1"] = "7a2a7267c68f05fc",
        ["xz p6"] = "64e909b3ff169578",
        ["xz stream p1"] = "f2150e7e6a8031f8",
        ["xz p1 threads"] = "aa2eab50c1636ab6",
        ["lzma p1"] = "ac4ef4576f778044",
        ["raw Lzma1 p1"] = "2f371e0649efc136",
        ["raw Lzma2 p1"] = "a74a7ea776bc0475",
        ["zlib L0"] = "e5a4298aaea9a238",
        ["zlib L1"] = "8e2c9dd75b3ca577",
        ["zlib L2"] = "8080ca92fe556299",
        ["zlib L4"] = "89ef733b0a3b6a37",
        ["zlib L6"] = "cbae8eaf7147fafd",
        ["zlib L9"] = "425d9b24f10f6b39",
    };

    private static int Main(string[] args)
    {
        bool print = args is ["--print"];
        byte[] text = Text(1 << 20);
        byte[] large = Text(8 << 20);
        var failures = new List<string>();

        void Check(string name, byte[] output)
        {
            string hash = Convert.ToHexStringLower(SHA256.HashData(output))[..16];
            if (print)
            {
                Console.WriteLine($"        [\"{name}\"] = \"{hash}\",");
            }
            else if (!Expected.TryGetValue(name, out string? expected) || expected != hash)
            {
                failures.Add($"{name}: {hash}, expected {expected ?? "nothing"}");
            }
        }

        foreach (int level in (int[])[-5, 1, 3, 9, 19])
        {
            var compressor = new ZstdCompressor(level) { AppendChecksum = level == 3 };
            byte[] frame = Zstd(compressor, text);
            Check($"zstd L{level}", frame);
            Expect(failures, $"zstd L{level}", text, Unzstd(new ZstdDecompressor(), frame, text.Length));
        }

        // A raw-content dictionary: its first 64 KiB.
        byte[] dictionary = text.AsSpan(0, 64 << 10).ToArray();
        byte[] sample = text.AsSpan(512 << 10, 16 << 10).ToArray();
        byte[] dictionaryFrame = Zstd(new ZstdCompressor(3, dictionary), sample);
        Check("zstd L3 dictionary", dictionaryFrame);
        Expect(failures, "zstd L3 dictionary", sample, Unzstd(new ZstdDecompressor(dictionary), dictionaryFrame, sample.Length));

        // Jobs on the thread pool: four of 2 MiB at level 1.
        byte[] jobs = new byte[ZstdCompressor.GetMaxCompressedLength(large.Length)];
        int length = Task.Run(async () => await new ZstdCompressor(1).CompressAsync(large, jobs, 4)).GetAwaiter().GetResult();
        Check("zstd L1 jobs", jobs.AsSpan(0, length).ToArray());
        Expect(failures, "zstd L1 jobs", large, Unzstd(new ZstdDecompressor(), jobs.AsSpan(0, length).ToArray(), large.Length));

        foreach (int level in (int[])[-1, 1, 2, 9, 12])
        {
            byte[] block = new byte[Lz4Compressor.GetMaxCompressedLength(text.Length)];
            int size = new Lz4Compressor(level).Compress(text, block);
            Check($"lz4 L{level}", block.AsSpan(0, size).ToArray());
            byte[] content = new byte[text.Length];
            Lz4Block.Decompress(block.AsSpan(0, size), content);
            Expect(failures, $"lz4 L{level}", text, content);
        }

        // LZ4 frames, one-shot and streamed, linked blocks reaching into each other, read back.
        foreach (int level in (int[])[1, 9])
        {
            var options = new Lz4FrameCompressionOptions { Level = level, ContentChecksum = true, BlockSize = Lz4BlockSize.Max256KB };
            var compressor = new Lz4FrameCompressor(options);
            byte[] frame = new byte[compressor.GetMaxCompressedLength(text.Length)];
            int size = compressor.Compress(text, frame);
            Check($"lz4 frame L{level}", frame.AsSpan(0, size).ToArray());

            using var compressed = new MemoryStream();
            using (var writer = new Lz4Stream(compressed, options, leaveOpen: true))
            {
                writer.Write(text, 0, 300_000);
                writer.Flush();
                writer.Write(text, 300_000, text.Length - 300_000);
            }

            Check($"lz4 stream L{level}", compressed.ToArray());
            using var reader = new Lz4Stream(new MemoryStream(compressed.ToArray()), CompressionMode.Decompress);
            using var content = new MemoryStream();
            reader.CopyTo(content);
            Expect(failures, $"lz4 stream L{level}", text, content.ToArray());
        }

        // Brotli streams that brotli writes, through .NET's System.IO.Compression, decoded back.
        foreach (int quality in (int[])[0, 1, 5, 9, 11])
        {
            byte[] input = quality >= 10 ? text.AsSpan(0, 256 << 10).ToArray() : text;
            byte[] stream = new byte[BrotliEncoder.GetMaxCompressedLength(input.Length)];
            if (!BrotliEncoder.TryCompress(input, stream, out int size, quality, 22))
            {
                throw new InvalidOperationException("brotli compression failed");
            }

            byte[] content = new byte[input.Length];
            OperationStatus status = new BrotliDecompressor().Decompress(stream.AsSpan(0, size), content, out int consumed, out int written);
            bool decoded = status == OperationStatus.Done && consumed == size && written == input.Length;
            Expect(failures, $"brotli q{quality}", input, decoded ? content : []);
        }

        // The Brotli compressor writes the bytes of the brotli .NET ships on this platform, whose logarithms
        // differ from one platform to the next, so the check is against them rather than a hash.
        foreach (int quality in (int[])[0, 1, 2, 4, 5, 9, 10, 11])
        {
            byte[] input = quality >= 10 ? text.AsSpan(0, 256 << 10).ToArray() : text;
            byte[] expected = new byte[BrotliEncoder.GetMaxCompressedLength(input.Length)];
            if (!BrotliEncoder.TryCompress(input, expected, out int expectedSize, quality, 22))
            {
                throw new InvalidOperationException("brotli compression failed");
            }

            byte[] stream = new byte[BrotliCompressor.GetMaxCompressedLength(input.Length)];
            OperationStatus compressed = new BrotliCompressor(quality).Compress(input, stream, out _, out int size);
            if (compressed != OperationStatus.Done || !stream.AsSpan(0, size).SequenceEqual(expected.AsSpan(0, expectedSize)))
            {
                failures.Add($"brotli compression q{quality}: other bytes than brotli's");
            }

            byte[] content = new byte[input.Length];
            OperationStatus status = new BrotliDecompressor().Decompress(stream.AsSpan(0, size), content, out _, out int written);
            Expect(failures, $"brotli compression q{quality}", input, status == OperationStatus.Done && written == input.Length ? content : []);
        }

        // Brotli streams written through BrotliCompressionStream, as BrotliStream writes them, and read back.
        foreach (int quality in (int[])[1, 5, 11])
        {
            byte[] input = quality >= 10 ? text.AsSpan(0, 128 << 10).ToArray() : text;
            var expected = new MemoryStream();
            var actual = new MemoryStream();
            using (var native = new BrotliStream(expected, new BrotliCompressionOptions { Quality = quality }, leaveOpen: true))
            using (var managed = new BrotliCompressionStream(actual, quality, leaveOpen: true))
            {
                for (int at = 0; at < input.Length; at += 70_000)
                {
                    native.Write(input, at, Math.Min(70_000, input.Length - at));
                    managed.Write(input, at, Math.Min(70_000, input.Length - at));
                }
            }

            if (!expected.ToArray().AsSpan().SequenceEqual(actual.ToArray()))
            {
                failures.Add($"brotli stream q{quality}: other bytes than BrotliStream's");
            }

            var content = new MemoryStream();
            using (var reader = new BrotliCompressionStream(new MemoryStream(actual.ToArray()), CompressionMode.Decompress))
            {
                reader.CopyTo(content, 5000);
            }

            Expect(failures, $"brotli stream q{quality}", input, content.ToArray());
        }

        // An .xz file liblzma 5.8.4 wrote: two streams, the first of three blocks without sizes (CRC64),
        // the second of one block with the x86 filter (SHA-256), four bytes of padding between them.
        byte[] xz = Convert.FromBase64String(XzSample);
        byte[] xzContent = new byte[12_192];
        OperationStatus xzStatus = new XzDecompressor().Decompress(xz, xzContent, out int xzConsumed, out int xzWritten);
        if (xzStatus != OperationStatus.Done || xzConsumed != xz.Length || xzWritten != xzContent.Length)
        {
            failures.Add($"xz: {xzStatus}");
        }

        byte[] xzText = Text(8192);
        Expect(failures, "xz", [.. xzText, .. xzText.AsSpan(0, 4000)], xzContent);
        if (!XzDecompressor.TryGetUncompressedLength(xz, out long xzLength) || xzLength != xzContent.Length)
        {
            failures.Add("xz: the length its indexes declare");
        }

        // XZ files the compressor writes: liblzma 5.8.4's bytes, fast and normal modes, read back.
        foreach (int preset in (int[])[1, 6])
        {
            var compressor = new XzCompressor(new XzCompressionOptions { Preset = preset, Check = preset == 1 ? XzCheck.Sha256 : XzCheck.Crc64 });
            byte[] file = new byte[XzCompressor.GetMaxCompressedLength(text.Length)];
            compressor.Compress(text, file, out _, out int fileLength);
            Check($"xz p{preset}", file.AsSpan(0, fileLength).ToArray());
            byte[] back = new byte[text.Length];
            OperationStatus backStatus = new XzDecompressor().Decompress(file.AsSpan(0, fileLength), back, out _, out _);
            Expect(failures, $"xz p{preset}", text, backStatus == OperationStatus.Done ? back : []);
        }

        // An .xz stream written through XzStream, as lzma_stream_encoder writes it, and read back.
        var xzStreamed = new MemoryStream();
        using (var xzWriter = new XzStream(xzStreamed, new XzCompressionOptions { Preset = 1 }, leaveOpen: true))
        {
            xzWriter.Write(text.AsSpan(0, 300_000));
            xzWriter.Flush();
            xzWriter.Write(text.AsSpan(300_000));
        }

        Check("xz stream p1", xzStreamed.ToArray());
        using (var xzReader = new XzStream(new MemoryStream(xzStreamed.ToArray()), CompressionMode.Decompress))
        {
            var xzRead = new MemoryStream();
            xzReader.CopyTo(xzRead);
            Expect(failures, "xz stream p1", text, xzRead.ToArray());
        }

        // An .xz file in blocks, compressed on several threads as lzma_stream_encoder_mt does, and decoded
        // on several threads.
        var xzBlocks = new XzCompressor(new XzCompressionOptions { Preset = 1, BlockSize = 1 << 20 });
        byte[] xzThreaded = new byte[XzCompressor.GetMaxCompressedLength(large.Length, xzBlocks.BlockSize)];
        int xzThreadedLength = Task.Run(async () => await xzBlocks.CompressAsync(large, xzThreaded, 4)).GetAwaiter().GetResult();
        Check("xz p1 threads", xzThreaded.AsSpan(0, xzThreadedLength).ToArray());
        byte[] xzThreadedBack = new byte[large.Length];
        int xzThreadedWritten = Task.Run(async () => await new XzDecompressor().DecompressAsync(xzThreaded.AsMemory(0, xzThreadedLength), xzThreadedBack, 4))
            .GetAwaiter().GetResult();
        Expect(failures, "xz p1 threads", large, xzThreadedWritten == large.Length ? xzThreadedBack : []);

        // A .lzma file written through LzmaStream, as lzma_alone_encoder writes it, and read back whole and
        // in pieces.
        var lzmaWritten = new MemoryStream();
        using (var lzmaWriter = new LzmaStream(lzmaWritten, LzmaOptions.FromPreset(1), leaveOpen: true))
        {
            lzmaWriter.Write(text);
        }

        Check("lzma p1", lzmaWritten.ToArray());
        byte[] lzmaBack = new byte[text.Length];
        OperationStatus lzmaStatus = new LzmaDecompressor().Decompress(lzmaWritten.ToArray(), lzmaBack, out _, out _);
        Expect(failures, "lzma p1", text, lzmaStatus == OperationStatus.Done ? lzmaBack : []);
        using (var lzmaReader = new LzmaStream(new MemoryStream(lzmaWritten.ToArray()), CompressionMode.Decompress))
        {
            var lzmaRead = new MemoryStream();
            lzmaReader.CopyTo(lzmaRead, 1000);
            Expect(failures, "lzma stream p1", text, lzmaRead.ToArray());
        }

        // Raw LZMA1 without its end marker and raw LZMA2, as lzma_raw_encoder writes them, read back.
        foreach (LzmaRawFormat rawFormat in (LzmaRawFormat[])[LzmaRawFormat.Lzma1, LzmaRawFormat.Lzma2])
        {
            var rawEncoder = new LzmaRawEncoder(rawFormat, LzmaOptions.FromPreset(1), endMarker: false);
            byte[] raw = new byte[text.Length + 4096];
            rawEncoder.Compress(text, raw, out _, out int rawLength, isFinalBlock: true);
            Check($"raw {rawFormat} p1", raw.AsSpan(0, rawLength).ToArray());
            var rawDecoder = new LzmaRawDecoder(rawFormat, rawEncoder.Properties, rawFormat == LzmaRawFormat.Lzma1 ? text.Length : -1);
            byte[] rawBack = new byte[text.Length];
            OperationStatus rawStatus = rawDecoder.Decompress(raw.AsSpan(0, rawLength), rawBack, out _, out _);
            Expect(failures, $"raw {rawFormat} p1", text, rawStatus == OperationStatus.Done ? rawBack : []);
        }

        using (var xzStream = new XzStream(new MemoryStream(xz), CompressionMode.Decompress))
        {
            var streamed = new MemoryStream();
            xzStream.CopyTo(streamed, 1000);
            Expect(failures, "xz stream", [.. xzText, .. xzText.AsSpan(0, 4000)], streamed.ToArray());
        }

        // zlib streams the compressor writes, zlib-ng 2.2.5's bytes, at the levels of each of its
        // strategies (stored, quick, fast, medium, slow), read back. The zlib header holds no OS byte,
        // unlike gzip's, so the hash is the same everywhere.
        foreach (int level in (int[])[0, 1, 2, 4, 6, 9])
        {
            byte[] stream = new byte[ZlibCompressor.GetMaxCompressedLength(text.Length)];
            OperationStatus status = new ZlibCompressor(level).Compress(text, stream, out _, out int size);
            Check($"zlib L{level}", stream.AsSpan(0, size).ToArray());
            byte[] back = new byte[text.Length];
            bool decoded = new ZlibDecompressor().TryDecompress(stream.AsSpan(0, size), back, out int written) && written == text.Length;
            Expect(failures, $"zlib L{level}", text, status == OperationStatus.Done && decoded ? back : []);
        }

        // Streams System.IO.Compression writes with the zlib-ng .NET ships, in each format, decoded.
        foreach (ZlibFormat format in (ZlibFormat[])[ZlibFormat.Deflate, ZlibFormat.Zlib, ZlibFormat.Gzip])
        {
            var compressed = new MemoryStream();
            using (Stream writer = format switch
            {
                ZlibFormat.Deflate => new DeflateStream(compressed, CompressionLevel.Fastest, leaveOpen: true),
                ZlibFormat.Zlib => new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true),
                _ => new GZipStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true),
            })
            {
                writer.Write(text);
            }

            byte[] back = new byte[text.Length];
            OperationStatus status = new ZlibDecompressor(format).Decompress(compressed.ToArray(), back, out int consumed, out int written);
            bool decoded = status == OperationStatus.Done && consumed == compressed.Length && written == text.Length;
            Expect(failures, $"zlib {format} from System.IO.Compression", text, decoded ? back : []);
        }

        // zlib streams written through ZlibCompressionStream, as System.IO.Compression's streams write them,
        // and read back through it and, in pieces, through ZlibStreamDecoder.
        foreach (ZlibFormat format in (ZlibFormat[])[ZlibFormat.Deflate, ZlibFormat.Zlib, ZlibFormat.Gzip])
        {
            CompressionLevel level = format switch
            {
                ZlibFormat.Deflate => CompressionLevel.Fastest,
                ZlibFormat.Zlib => CompressionLevel.Optimal,
                _ => CompressionLevel.SmallestSize,
            };
            var expected = new MemoryStream();
            var actual = new MemoryStream();
            using (Stream native = format switch
            {
                ZlibFormat.Deflate => new DeflateStream(expected, level, leaveOpen: true),
                ZlibFormat.Zlib => new ZLibStream(expected, level, leaveOpen: true),
                _ => new GZipStream(expected, level, leaveOpen: true),
            })
            using (var managed = new ZlibCompressionStream(actual, level, format, leaveOpen: true))
            {
                for (int at = 0; at < text.Length; at += 70_000)
                {
                    native.Write(text, at, Math.Min(70_000, text.Length - at));
                    managed.Write(text, at, Math.Min(70_000, text.Length - at));
                    native.Flush();
                    managed.Flush();
                }
            }

            if (!expected.ToArray().AsSpan().SequenceEqual(actual.ToArray()))
            {
                failures.Add($"zlib {format} stream: other bytes than System.IO.Compression's");
            }

            var content = new MemoryStream();
            using (var reader = new ZlibCompressionStream(new MemoryStream(actual.ToArray()), CompressionMode.Decompress, format))
            {
                reader.CopyTo(content, 5000);
            }

            Expect(failures, $"zlib {format} stream", text, content.ToArray());

            // A byte of room to spare, so that no call is given an empty destination.
            byte[] stream = actual.ToArray();
            byte[] pieces = new byte[text.Length + 1];
            var decoder = new ZlibStreamDecoder(format);
            int taken = 0;
            int given = 0;
            OperationStatus status = OperationStatus.NeedMoreData;
            for (int call = 0; call < 100_000 && status is OperationStatus.NeedMoreData or OperationStatus.DestinationTooSmall; call++)
            {
                status = decoder.Decompress(stream.AsSpan(taken, Math.Min(3000, stream.Length - taken)), pieces.AsSpan(given, Math.Min(1000, pieces.Length - given)), out int consumed, out int written);
                taken += consumed;
                given += written;
            }

            bool whole = status == OperationStatus.Done && taken == stream.Length && given == text.Length;
            Expect(failures, $"zlib {format} stream decoder", text, whole ? pieces[..text.Length] : []);
        }

#if NET11_0_OR_GREATER
        // .NET 11's encoders, whose gzip header carries this platform's OS byte: the same bytes.
        foreach (int level in (int[])[1, 6, 9])
        {
            byte[] expected = new byte[GZipEncoder.GetMaxCompressedLength(text.Length)];
            byte[] actual = new byte[ZlibCompressor.GetMaxCompressedLength(text.Length, ZlibFormat.Gzip)];
            bool native = GZipEncoder.TryCompress(text, expected, out int expectedSize, level, 15);
            bool managed = new ZlibCompressor(level, ZlibFormat.Gzip).TryCompress(text, actual, out int size);
            if (!native || !managed || !actual.AsSpan(0, size).SequenceEqual(expected.AsSpan(0, expectedSize)))
            {
                failures.Add($"zlib gzip L{level}: other bytes than GZipEncoder's");
            }
        }
#endif

        string where = $"{RuntimeInformation.ProcessArchitecture}, {RuntimeInformation.FrameworkDescription}";
        if (failures.Count > 0)
        {
            Console.Error.WriteLine($"{where}: {failures.Count} failures");
            failures.ForEach(Console.Error.WriteLine);
            return 1;
        }

        Console.WriteLine($"{where}: {(print ? "hashes printed" : "every frame and block as expected")}");
        return 0;
    }


    /// <summary>The .xz file the XZ case reads, in base 64.</summary>
    private const string XzSample =
        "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";

    private static byte[] Zstd(ZstdCompressor compressor, byte[] content)
    {
        byte[] frame = new byte[ZstdCompressor.GetMaxCompressedLength(content.Length)];
        if (compressor.Compress(content, frame, out _, out int written) != OperationStatus.Done)
        {
            throw new InvalidOperationException("compression failed");
        }

        return frame.AsSpan(0, written).ToArray();
    }

    private static byte[] Unzstd(ZstdDecompressor decompressor, byte[] frame, int size)
    {
        byte[] content = new byte[size];
        OperationStatus status = decompressor.Decompress(frame, content, out int consumed, out int written);
        return status == OperationStatus.Done && consumed == frame.Length && written == size ? content : [];
    }

    private static void Expect(List<string> failures, string name, byte[] expected, byte[] actual)
    {
        if (!expected.AsSpan().SequenceEqual(actual))
        {
            failures.Add(name + ": does not decode back");
        }
    }

    /// <summary>Words drawn by a fixed linear congruential generator: the same bytes everywhere.</summary>
    private static byte[] Text(int size)
    {
        string[] words =
        [
            "the", "frame", "block", "window", "literal", "sequence", "offset", "match", "entropy", "huffman",
            "table", "state", "stream", "content", "dictionary", "checksum", "level", "compress", "of", "and",
        ];

        var text = new StringBuilder(size + 16);
        uint state = 12345;
        while (text.Length < size)
        {
            state = (state * 1103515245) + 12345;
            text.Append(words[(state >> 16) % (uint)words.Length]);
            text.Append((state & 0x300) == 0 ? ".\n" : " ");
        }

        return Encoding.ASCII.GetBytes(text.ToString(0, size));
    }
}
