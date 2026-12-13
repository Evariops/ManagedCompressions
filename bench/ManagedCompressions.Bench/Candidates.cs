using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NativeCompressions.Interop;
using ManagedCompressions.Brotli;
using ManagedCompressions.Lz4;
using ManagedCompressions.Xz;
using ManagedCompressions.Zlib;
using ManagedCompressions.Zlib.Tests.Support;
using ManagedCompressions.Zstd;

namespace ManagedCompressions.Bench;

/// <summary>A codec over one record: the bytes it wrote, or a negative number when it failed.</summary>
internal delegate int SpanCodec(ReadOnlySpan<byte> source, Span<byte> destination);

/// <summary>
/// One implementation at one level. <see cref="Compress"/> is null where the implementation has no
/// such level. <see cref="Native"/> marks the reference, against which every speedup is taken.
/// </summary>
internal sealed record Candidate(string Name, string Label, bool Native, SpanCodec? Compress, SpanCodec Decompress);

/// <summary>The native and the managed implementations of each codec, at a level, sharing nothing but the data.</summary>
internal static unsafe class Candidates
{
    /// <summary>
    /// The suffix of an A/A arm's name (<c>--aa 1</c>): a second, separate instance of the managed
    /// codec, timed in the same rounds. Its speedup over the managed candidate should be 1 within the
    /// noise; a run where it is not measured noise, whatever its other figures say.
    /// </summary>
    public const string AaSuffix = "-aa";

    /// <summary>
    /// Whether the managed compressor writes the native library's bytes, which the harness then checks:
    /// all but zlib, whose compressor is an implementation of its own, checked by decoding its streams with
    /// zlib-ng.
    /// </summary>
    public static bool SameBytes(string codec) => codec != "zlib";

    /// <summary>
    /// <c>--checksum 1</c>: both Zstandard implementations write the content checksum (XXH64), which
    /// their decoders then verify; without it neither does, libzstd's default. The same for LZ4 frames
    /// (<c>lz4f</c>), with XXH32.
    /// </summary>
    public static bool Checksum { get; set; }

    /// <summary>
    /// <c>--block 64K|256K|1M|4M</c> and <c>--independent 1</c>: the block size and mode of the
    /// <c>lz4f</c> codec's frames; lz4frame's defaults otherwise, 64 KiB linked. The <c>lz4</c> program
    /// writes 4 MiB independent blocks with the content checksum: <c>--block 4M --independent 1 --checksum 1</c>.
    /// </summary>
    public static Lz4BlockSize FrameBlockSize { get; set; } = Lz4BlockSize.Max64KB;

    /// <inheritdoc cref="FrameBlockSize"/>
    public static bool FrameIndependent { get; set; }

    private static string Runtime => RuntimeFeature.IsDynamicCodeSupported ? "JIT" : "Native AOT";

    public static int Bound(string codec, int length) => codec switch
    {
        "zstd" => Math.Max(ZstdCompressor.GetMaxCompressedLength(length), (int)ZstandardNativeMethods.ZSTD_compressBound((nuint)length)),
        "brotli" => System.IO.Compression.BrotliEncoder.GetMaxCompressedLength(length),
        "xz" => (int)Math.Min(XzCompressor.GetMaxCompressedLength(length), int.MaxValue),
        "zlib" => (int)Math.Max(ZlibCompressor.GetMaxCompressedLength(length, ZlibFormat.Zlib), NativeZlib.Bound(length, ZlibFormat.Zlib)),
        "lz4f" => FrameBound(length),
        _ => Math.Max(Lz4Block.MaxCompressedLength(length), LZ4NativeMethods.LZ4_compressBound(length)),
    };

    /// <summary>
    /// The native reference first, then the managed codec, then with <paramref name="aa"/> a second
    /// managed instance, the A/A arm (<see cref="AaSuffix"/>).
    /// </summary>
    public static List<Candidate> For(string codec, DataSet set, int level, List<Action> release, bool aa = false)
    {
        List<Candidate> candidates = codec switch
        {
            "zstd" => Zstd(set, level, release),
            "lz4" => Lz4(level, release),
            "lz4f" => Lz4Frames(level, release),
            "brotli" => Brotli(level),
            "xz" => Xz(level),
            "zlib" => Zlib(level),
            _ => throw new ArgumentException("unknown codec " + codec + " (zstd, lz4, lz4f, brotli, xz, zlib)", nameof(codec)),
        };
        if (aa)
        {
            // A fresh managed instance: its tables in other pages, as the A/B arms of another build are.
            Candidate twin = (codec switch { "zstd" => Zstd(set, level, release), "brotli" => Brotli(level), "xz" => Xz(level), "zlib" => Zlib(level), "lz4f" => Lz4Frames(level, release), _ => Lz4(level, release) }).Single(c => !c.Native);
            candidates.Add(twin with { Name = twin.Name + AaSuffix, Label = twin.Label + " (A/A)" });
        }

        return candidates;
    }

    /// <summary>
    /// libzstd 1.6.0 as NativeCompressions ships it, on its fastest path: one compression and one
    /// decompression context reused for every record, the dictionary prepared once at the level
    /// (<c>ZSTD_createCDict</c>, <c>ZSTD_CCtx_refCDict</c>), as ManagedCompressions.Zstd prepares it.
    /// </summary>
    private static List<Candidate> Zstd(DataSet set, int level, List<Action> release)
    {
        ZSTD_CCtx_s* cctx = ZstandardNativeMethods.ZSTD_createCCtx();
        ZSTD_DCtx_s* dctx = ZstandardNativeMethods.ZSTD_createDCtx();
        ZSTD_CDict_s* cdict = null;
        ZSTD_DDict_s* ddict = null;
        byte[]? dictionary = set.Dictionary;
        if (dictionary is not null)
        {
            fixed (byte* d = dictionary)
            {
                cdict = ZstandardNativeMethods.ZSTD_createCDict(d, (nuint)dictionary.Length, level);
                ddict = ZstandardNativeMethods.ZSTD_createDDict(d, (nuint)dictionary.Length);
            }

            Check(ZstandardNativeMethods.ZSTD_CCtx_refCDict(cctx, cdict));
        }
        else
        {
            Check(ZstandardNativeMethods.ZSTD_CCtx_setParameter(cctx, ZSTD_cParameter.ZSTD_c_compressionLevel, level));
        }

        Check(ZstandardNativeMethods.ZSTD_CCtx_setParameter(cctx, ZSTD_cParameter.ZSTD_c_checksumFlag, Checksum ? 1 : 0));
        release.Add(() =>
        {
            ZstandardNativeMethods.ZSTD_freeCCtx(cctx);
            ZstandardNativeMethods.ZSTD_freeDCtx(dctx);
            if (cdict is not null)
            {
                ZstandardNativeMethods.ZSTD_freeCDict(cdict);
                ZstandardNativeMethods.ZSTD_freeDDict(ddict);
            }
        });

        var compressor = dictionary is null ? new ZstdCompressor(level) : new ZstdCompressor(level, dictionary);
        compressor.AppendChecksum = Checksum;
        var decompressor = dictionary is null ? new ZstdDecompressor() : new ZstdDecompressor(dictionary);
        return
        [
            new("native", $"zstd {Ansi(ZstandardNativeMethods.ZSTD_versionString())} (NativeCompressions)", true,
                (s, d) =>
                {
                    fixed (byte* src = s)
                    fixed (byte* dst = d)
                    {
                        // With --checksum 1 the flag is a parameter of the context, which
                        // ZSTD_compress2 applies and ZSTD_compressCCtx would reset; without it, the
                        // call the published results were measured with.
                        nuint r = cdict is null && !Checksum
                            ? ZstandardNativeMethods.ZSTD_compressCCtx(cctx, dst, (nuint)d.Length, src, (nuint)s.Length, level)
                            : ZstandardNativeMethods.ZSTD_compress2(cctx, dst, (nuint)d.Length, src, (nuint)s.Length);
                        return ZstandardNativeMethods.ZSTD_isError(r) != 0 ? -1 : (int)r;
                    }
                },
                (s, d) =>
                {
                    fixed (byte* src = s)
                    fixed (byte* dst = d)
                    {
                        nuint r = ddict is null
                            ? ZstandardNativeMethods.ZSTD_decompressDCtx(dctx, dst, (nuint)d.Length, src, (nuint)s.Length)
                            : ZstandardNativeMethods.ZSTD_decompress_usingDDict(dctx, dst, (nuint)d.Length, src, (nuint)s.Length, ddict);
                        return ZstandardNativeMethods.ZSTD_isError(r) != 0 ? -1 : (int)r;
                    }
                }),
            new("managed", $"ManagedCompressions.Zstd ({Runtime})", false,
                (s, d) => compressor.Compress(s, d, out _, out int w) == System.Buffers.OperationStatus.Done ? w : -1,
                (s, d) => decompressor.Decompress(s, d, out _, out int w) == System.Buffers.OperationStatus.Done ? w : -1),
        ];
    }

    /// <summary>
    /// lz4 1.11.1 as NativeCompressions ships it, the block format, its state allocated once: level 1
    /// is <c>LZ4_compress_fast_extState</c> at acceleration 1 (<c>LZ4_compress_default</c>), a level
    /// below 1 at acceleration 1 - level (lz4frame's convention); levels 2 to 12
    /// <c>LZ4_resetStreamHC_fast</c> then <c>LZ4_compress_HC_continue</c> on that state.
    /// </summary>
    /// <remarks>
    /// <c>LZ4_compress_HC</c> and <c>LZ4_compress_HC_extStateHC</c> clear 256 KiB of tables before
    /// every block. On a state kept from block to block, <c>LZ4_resetStreamHC_fast</c> then
    /// <c>LZ4_compress_HC_continue</c> is what <c>LZ4_compress_HC_extStateHC_fastReset</c> does, which
    /// NativeCompressions' library does not export: the same bytes, the earlier positions left out of
    /// reach instead of cleared, as the managed compressor does; one more call into the library per
    /// block. The fast levels keep the call that clears 16 KiB: lz4's
    /// <c>LZ4_compress_fast_extState_fastReset</c> is not the same compressor, since on small blocks it
    /// refuses the entries a cleared table would read as the block's start, and writes other bytes.
    /// </remarks>
    private static List<Candidate> Lz4(int level, List<Action> release)
    {
        bool fast = level <= 1;
        int acceleration = level < 1 ? 1 - level : 1;
        var compressor = new Lz4Compressor(level);
        int stateSize = fast ? LZ4NativeMethods.LZ4_sizeofState() : LZ4NativeMethods.LZ4_sizeofStateHC();
        void* state = NativeMemory.AlignedAlloc((nuint)stateSize, 64);
        release.Add(() => NativeMemory.AlignedFree(state));
        if (!fast)
        {
            LZ4NativeMethods.LZ4_initStreamHC(state, (nuint)stateSize);
        }

        return
        [
            new("native", $"lz4 {Ansi(LZ4NativeMethods.LZ4_versionString())} (NativeCompressions)", true,
                (s, d) =>
                {
                    fixed (byte* src = s)
                    fixed (byte* dst = d)
                    {
                        int r;
                        if (fast)
                        {
                            r = LZ4NativeMethods.LZ4_compress_fast_extState(state, src, dst, s.Length, d.Length, acceleration);
                        }
                        else
                        {
                            LZ4NativeMethods.LZ4_resetStreamHC_fast((LZ4_streamHC_u*)state, level);
                            r = LZ4NativeMethods.LZ4_compress_HC_continue((LZ4_streamHC_u*)state, src, dst, s.Length, d.Length);
                        }

                        return r <= 0 && s.Length > 0 ? -1 : r;
                    }
                },
                (s, d) =>
                {
                    fixed (byte* src = s)
                    fixed (byte* dst = d)
                    {
                        return LZ4NativeMethods.LZ4_decompress_safe(src, dst, s.Length, d.Length);
                    }
                }),
            new("managed", $"ManagedCompressions.Lz4 ({Runtime})", false,
                (s, d) => compressor.TryCompress(s, d, out int w) ? w : -1,
                (s, d) =>
                {
                    Lz4Block.Decompress(s, d);
                    return d.Length;
                }),
        ];
    }

    private static Lz4FrameCompressionOptions FrameOptions(int level) => new()
    {
        Level = level,
        BlockSize = FrameBlockSize,
        IndependentBlocks = FrameIndependent,
        ContentChecksum = Checksum,
    };

    private static LZ4F_preferences_t FramePreferences(int level)
    {
        LZ4F_preferences_t preferences = default;
        preferences.frameInfo.blockSizeID = (LZ4F_blockSizeID_t)(int)FrameBlockSize;
        preferences.frameInfo.blockMode = FrameIndependent ? LZ4F_blockMode_t.LZ4F_blockIndependent : LZ4F_blockMode_t.LZ4F_blockLinked;
        preferences.frameInfo.contentChecksumFlag = Checksum ? LZ4F_contentChecksum_t.LZ4F_contentChecksumEnabled : LZ4F_contentChecksum_t.LZ4F_noContentChecksum;
        preferences.compressionLevel = level;
        return preferences;
    }

    /// <summary>The larger of both bounds, which depend on the frames' settings, not on the level.</summary>
    private static int FrameBound(int length)
    {
        LZ4F_preferences_t preferences = FramePreferences(1);
        long bound = Math.Max(Lz4Frame.GetMaxCompressedLength(length, FrameOptions(1)), (long)LZ4NativeMethods.LZ4F_compressFrameBound((nuint)length, &preferences));
        return (int)Math.Min(bound, int.MaxValue);
    }

    /// <summary>
    /// lz4 1.11.1's frame format as NativeCompressions ships it, its contexts kept from record to record:
    /// <c>LZ4F_compressFrame_usingCDict</c> with no dictionary on one compression context (what
    /// <c>LZ4F_compressFrame</c> does on a context it creates and frees for each frame), and
    /// <c>LZ4F_decompress</c> on one decompression context; against an <see cref="Lz4FrameCompressor"/>
    /// and an <see cref="Lz4FrameDecoder"/> kept the same way. Each record is one frame.
    /// </summary>
    private static List<Candidate> Lz4Frames(int level, List<Action> release)
    {
        LZ4F_cctx_s* newCctx;
        LZ4F_dctx_s* newDctx;
        CheckFrame(LZ4NativeMethods.LZ4F_createCompressionContext(&newCctx, FrameVersion));
        CheckFrame(LZ4NativeMethods.LZ4F_createDecompressionContext(&newDctx, FrameVersion));
        LZ4F_cctx_s* cctx = newCctx;
        LZ4F_dctx_s* dctx = newDctx;
        release.Add(() =>
        {
            LZ4NativeMethods.LZ4F_freeCompressionContext(cctx);
            LZ4NativeMethods.LZ4F_freeDecompressionContext(dctx);
        });

        LZ4F_preferences_t preferences = FramePreferences(level);
        var compressor = new Lz4FrameCompressor(FrameOptions(level));
        var decoder = new Lz4FrameDecoder();
        return
        [
            new("native", $"lz4frame {Ansi(LZ4NativeMethods.LZ4_versionString())} (NativeCompressions)", true,
                (s, d) =>
                {
                    fixed (byte* src = s)
                    fixed (byte* dst = d)
                    {
                        LZ4F_preferences_t p = preferences;
                        nuint r = LZ4NativeMethods.LZ4F_compressFrame_usingCDict(cctx, dst, (nuint)d.Length, src, (nuint)s.Length, null, &p);
                        return LZ4NativeMethods.LZ4F_isError(r) != 0 ? -1 : (int)r;
                    }
                },
                (s, d) =>
                {
                    fixed (byte* src = s)
                    fixed (byte* dst = d)
                    {
                        nuint read = (nuint)s.Length;
                        nuint written = (nuint)d.Length;
                        nuint r = LZ4NativeMethods.LZ4F_decompress(dctx, dst, &written, src, &read, null);
                        if (r != 0)
                        {
                            // An error, or a frame not ended: the context starts afresh for the next one.
                            LZ4NativeMethods.LZ4F_resetDecompressionContext(dctx);
                            return -1;
                        }

                        return (int)written;
                    }
                }),
            new("managed", $"ManagedCompressions.Lz4 frames ({Runtime})", false,
                (s, d) => compressor.TryCompress(s, d, out int w) ? w : -1,
                (s, d) =>
                {
                    if (decoder.Decompress(s, d, out _, out int w) == System.Buffers.OperationStatus.Done)
                    {
                        return w;
                    }

                    decoder.Reset();
                    return -1;
                }),
        ];
    }

    /// <summary><c>LZ4F_VERSION</c>.</summary>
    private const uint FrameVersion = 100;

    private static void CheckFrame(nuint result)
    {
        if (LZ4NativeMethods.LZ4F_isError(result) != 0)
        {
            throw new InvalidOperationException("lz4frame failed: " + Ansi(LZ4NativeMethods.LZ4F_getErrorName(result)));
        }
    }

    /// <summary>The highest quality ManagedCompressions.Brotli compresses at, so far.</summary>
    private const int BrotliCompressorQualities = 11;

    /// <summary>
    /// brotli 1.1.1 as .NET ships it in System.IO.Compression, through the calls applications make:
    /// <c>BrotliEncoder.TryCompress</c> (<c>BrotliEncoderCompress</c>) at the quality and .NET's default
    /// window, 22, and <c>BrotliDecoder.TryDecompress</c> (<c>BrotliDecoderDecompress</c>). Each creates
    /// and frees brotli's state, as these calls always do.
    /// </summary>
    private static List<Candidate> Brotli(int quality)
    {
        var decompressor = new BrotliDecompressor();
        BrotliCompressor? compressor = quality <= BrotliCompressorQualities ? new BrotliCompressor(quality) : null;
        return
        [
            new("native", "brotli 1.1.1 (System.IO.Compression)", true,
                (s, d) => System.IO.Compression.BrotliEncoder.TryCompress(s, d, out int w, quality, 22) ? w : -1,
                (s, d) => System.IO.Compression.BrotliDecoder.TryDecompress(s, d, out int w) ? w : -1),
            new("managed", $"ManagedCompressions.Brotli ({Runtime})", false,
                compressor is null ? null : (s, d) => compressor.Compress(s, d, out _, out int w) == System.Buffers.OperationStatus.Done ? w : -1,
                (s, d) => decompressor.Decompress(s, d, out _, out int w) == System.Buffers.OperationStatus.Done ? w : -1),
        ];
    }


    /// <summary>
    /// liblzma 5.8.4 built from xz-utils' sources (<see cref="XzNative"/>), through the buffer calls
    /// applications make, <c>lzma_easy_buffer_encode</c> at the preset with a CRC64 check and
    /// <c>lzma_stream_buffer_decode</c>, each building and freeing its coder; against an
    /// <see cref="XzCompressor"/> and an <see cref="XzDecompressor"/> kept from record to record.
    /// </summary>
    /// <summary>
    /// zlib-ng, the zlib .NET ships in System.IO.Compression.Native, each stream initialized and ended in
    /// the call as .NET 11's <c>TryCompress</c> and <c>TryDecompress</c> do, against a <see cref="ZlibCompressor"/>
    /// and a <see cref="ZlibDecompressor"/> kept from record to record, in the zlib format. The managed
    /// compressor writes its own bytes: its streams are checked by decoding them with zlib-ng.
    /// </summary>
    private static List<Candidate> Zlib(int level)
    {
        var compressor = new ZlibCompressor(level, ZlibFormat.Zlib);
        var decompressor = new ZlibDecompressor(ZlibFormat.Zlib);
        return
        [
            new("native", "zlib-ng (System.IO.Compression.Native)", true,
                (s, d) => NativeZlib.CompressInto(s, d, level, ZlibFormat.Zlib),
                (s, d) => NativeZlib.Inflate(s, d, ZlibFormat.Zlib) is { Result: NativeZlib.StreamEnd } v ? v.Written : -1),
            new("managed", $"ManagedCompressions.Zlib ({Runtime})", false,
                (s, d) => compressor.TryCompress(s, d, out int w) ? w : -1,
                (s, d) => decompressor.TryDecompress(s, d, out int w) ? w : -1),
        ];
    }

    private static List<Candidate> Xz(int preset)
    {
        var compressor = new XzCompressor(preset);
        var decompressor = new XzDecompressor();
        return
        [
            new("native", $"liblzma {XzNative.Version} (buffer calls)", true,
                (s, d) => XzNative.Compress(s, d, preset),
                XzNative.Decompress),
            new("managed", $"ManagedCompressions.Xz ({Runtime})", false,
                (s, d) => compressor.Compress(s, d, out _, out int w) == System.Buffers.OperationStatus.Done ? w : -1,
                (s, d) => decompressor.Decompress(s, d, out _, out int w) == System.Buffers.OperationStatus.Done ? w : -1),
        ];
    }

    private static string Ansi(byte* text) => Marshal.PtrToStringAnsi((nint)text) ?? "?";

    private static void Check(nuint result)
    {
        if (ZstandardNativeMethods.ZSTD_isError(result) != 0)
        {
            throw new InvalidOperationException("libzstd failed: " + Ansi(ZstandardNativeMethods.ZSTD_getErrorName(result)));
        }
    }
}
