using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>
/// lz4, the oracle: <c>tools/native-ref/out/liblz4_ref</c>, built from lz4's sources by
/// <c>tools/native-ref/build-lz4.sh</c>, or the library <c>LZ4_REF</c> names. Built with the functions
/// lz4 keeps for static linking, which a packaged binding does not export. The tests require it.
/// </summary>
internal static unsafe class NativeLz4
{
    /// <summary>The library loaded.</summary>
    public static readonly string Name;

    private static readonly nint Library = Load(out Name);

    private static readonly delegate* unmanaged<int> VersionNumberFn = (delegate* unmanaged<int>)Export("LZ4_versionNumber");
    private static readonly delegate* unmanaged<int, int> CompressBoundFn = (delegate* unmanaged<int, int>)Export("LZ4_compressBound");
    private static readonly delegate* unmanaged<int> SizeofStateFn = (delegate* unmanaged<int>)Export("LZ4_sizeofState");
    private static readonly delegate* unmanaged<int> SizeofStateHCFn = (delegate* unmanaged<int>)Export("LZ4_sizeofStateHC");
    private static readonly delegate* unmanaged<void*, byte*, byte*, int, int, int, int> CompressFastExtStateFn =
        (delegate* unmanaged<void*, byte*, byte*, int, int, int, int>)Export("LZ4_compress_fast_extState");
    private static readonly delegate* unmanaged<void*, byte*, byte*, int, int, int, int> CompressHCExtStateHCFn =
        (delegate* unmanaged<void*, byte*, byte*, int, int, int, int>)Export("LZ4_compress_HC_extStateHC");
    private static readonly delegate* unmanaged<byte*, byte*, int, int, int> DecompressSafeFn =
        (delegate* unmanaged<byte*, byte*, int, int, int>)Export("LZ4_decompress_safe");
    private static readonly delegate* unmanaged<byte*, byte*, int, int, int, int> DecompressSafePartialFn =
        (delegate* unmanaged<byte*, byte*, int, int, int, int>)Export("LZ4_decompress_safe_partial");

    /// <summary><c>LZ4_versionNumber</c>: major * 10000 + minor * 100 + release.</summary>
    public static int VersionNumber => VersionNumberFn();

    /// <summary><c>LZ4_compressBound</c>.</summary>
    public static int CompressBound(int length) => CompressBoundFn(length);

    /// <summary>
    /// What lz4 writes at a level, through the entry points the benchmark measures: level 1 and below
    /// <c>LZ4_compress_fast_extState</c> at acceleration 1 - level, 2 to 12 <c>LZ4_compress_HC_extStateHC</c>.
    /// Empty when the block does not fit in <paramref name="capacity"/>.
    /// </summary>
    public static byte[] Compress(ReadOnlySpan<byte> data, int level, int capacity = -1)
    {
        byte[] compressed = new byte[capacity < 0 ? CompressBound(data.Length) : capacity];
        byte[] source = data.ToArray();
        int size;
        bool fast = level <= 1;

        // One state of each kind per thread, never freed: both entry points reset the state they are given.
        void* state = fast
            ? (s_state != null ? s_state : s_state = NativeMemory.AlignedAlloc((nuint)SizeofStateFn(), 64))
            : (s_stateHC != null ? s_stateHC : s_stateHC = NativeMemory.AlignedAlloc((nuint)SizeofStateHCFn(), 64));

        // Never a null source, even when empty: lz4's optimal parser reads through it.
        fixed (byte* src = &MemoryMarshal.GetArrayDataReference(source))
        fixed (byte* dst = &MemoryMarshal.GetArrayDataReference(compressed))
        {
            size = fast
                ? CompressFastExtStateFn(state, src, dst, source.Length, compressed.Length, level < 1 ? 1 - level : 1)
                : CompressHCExtStateHCFn(state, src, dst, source.Length, compressed.Length, level);
        }

        return compressed.AsSpan(0, size).ToArray();
    }

    [ThreadStatic]
    private static void* s_state;

    [ThreadStatic]
    private static void* s_stateHC;

    /// <summary><c>LZ4_decompress_safe</c>: the content size, or a negative value when lz4 refuses the block.</summary>
    public static int Decompress(ReadOnlySpan<byte> block, Span<byte> destination)
    {
        // Never null pointers, even for empty spans: lz4 dereferences them before checking the sizes.
        byte dummy = 0;
        fixed (byte* src = block)
        fixed (byte* dst = destination)
        {
            return DecompressSafeFn(src == null ? &dummy : src, dst == null ? &dummy : dst, block.Length, destination.Length);
        }
    }

    /// <summary>
    /// <c>LZ4_decompress_safe_partial</c>, its target and its capacity both <paramref name="destination"/>'s
    /// length: the bytes decoded, or a negative value when lz4 refuses what it read.
    /// </summary>
    public static int DecompressPartial(ReadOnlySpan<byte> block, Span<byte> destination)
    {
        byte dummy = 0;
        fixed (byte* src = block)
        fixed (byte* dst = destination)
        {
            return DecompressSafePartialFn(src == null ? &dummy : src, dst == null ? &dummy : dst, block.Length, destination.Length, destination.Length);
        }
    }

    /// <summary><c>LZ4F_frameInfo_t</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct FrameInfo
    {
        public int BlockSizeId;
        public int BlockMode;
        public int ContentChecksumFlag;
        public int FrameType;
        public ulong ContentSize;
        public uint DictId;
        public int BlockChecksumFlag;
    }

    /// <summary><c>LZ4F_preferences_t</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Preferences
    {
        public FrameInfo FrameInfo;
        public int CompressionLevel;
        public uint AutoFlush;
        public uint FavorDecSpeed;
        public uint NbWorkers;
        public uint Reserved1;
        public uint Reserved0;
    }

    /// <summary><c>LZ4F_compressOptions_t</c>, <c>LZ4F_decompressOptions_t</c>: four words.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Options
    {
        public uint Stable;
        public uint Second;
        public uint Reserved1;
        public uint Reserved0;
    }

    /// <summary><c>LZ4F_VERSION</c>.</summary>
    private const uint FrameVersion = 100;

    private static readonly delegate* unmanaged<nuint, uint> IsErrorFn = (delegate* unmanaged<nuint, uint>)Export("LZ4F_isError");
    private static readonly delegate* unmanaged<nuint, int> GetErrorCodeFn = (delegate* unmanaged<nuint, int>)Export("LZ4F_getErrorCode");
    private static readonly delegate* unmanaged<nuint, Preferences*, nuint> CompressFrameBoundFn = (delegate* unmanaged<nuint, Preferences*, nuint>)Export("LZ4F_compressFrameBound");
    private static readonly delegate* unmanaged<byte*, nuint, byte*, nuint, Preferences*, nuint> CompressFrameFn =
        (delegate* unmanaged<byte*, nuint, byte*, nuint, Preferences*, nuint>)Export("LZ4F_compressFrame");
    private static readonly delegate* unmanaged<nint*, uint, nuint> CreateCompressionContextFn = (delegate* unmanaged<nint*, uint, nuint>)Export("LZ4F_createCompressionContext");
    private static readonly delegate* unmanaged<nint, nuint> FreeCompressionContextFn = (delegate* unmanaged<nint, nuint>)Export("LZ4F_freeCompressionContext");
    private static readonly delegate* unmanaged<nint, byte*, nuint, Preferences*, nuint> CompressBeginFn =
        (delegate* unmanaged<nint, byte*, nuint, Preferences*, nuint>)Export("LZ4F_compressBegin");
    private static readonly delegate* unmanaged<nint, byte*, nuint, byte*, nuint, Preferences*, nuint> CompressBeginUsingDictFn =
        (delegate* unmanaged<nint, byte*, nuint, byte*, nuint, Preferences*, nuint>)Export("LZ4F_compressBegin_usingDict");
    private static readonly delegate* unmanaged<nuint, Preferences*, nuint> CompressBoundFn2 = (delegate* unmanaged<nuint, Preferences*, nuint>)Export("LZ4F_compressBound");
    private static readonly delegate* unmanaged<nint, byte*, nuint, byte*, nuint, Options*, nuint> CompressUpdateFn =
        (delegate* unmanaged<nint, byte*, nuint, byte*, nuint, Options*, nuint>)Export("LZ4F_compressUpdate");
    private static readonly delegate* unmanaged<nint, byte*, nuint, Options*, nuint> FlushFn =
        (delegate* unmanaged<nint, byte*, nuint, Options*, nuint>)Export("LZ4F_flush");
    private static readonly delegate* unmanaged<nint, byte*, nuint, Options*, nuint> CompressEndFn =
        (delegate* unmanaged<nint, byte*, nuint, Options*, nuint>)Export("LZ4F_compressEnd");
    private static readonly delegate* unmanaged<nint*, uint, nuint> CreateDecompressionContextFn = (delegate* unmanaged<nint*, uint, nuint>)Export("LZ4F_createDecompressionContext");
    private static readonly delegate* unmanaged<nint, nuint> FreeDecompressionContextFn = (delegate* unmanaged<nint, nuint>)Export("LZ4F_freeDecompressionContext");
    private static readonly delegate* unmanaged<nint, byte*, nuint*, byte*, nuint*, byte*, nuint, Options*, nuint> DecompressUsingDictFn =
        (delegate* unmanaged<nint, byte*, nuint*, byte*, nuint*, byte*, nuint, Options*, nuint>)Export("LZ4F_decompress_usingDict");

    /// <summary>The <c>LZ4F_errorCodes</c> of a result, or 0 when it is not an error.</summary>
    public static int FrameError(nuint result) => IsErrorFn(result) != 0 ? GetErrorCodeFn(result) : 0;

    /// <summary><c>LZ4F_compressFrameBound</c>.</summary>
    public static long CompressFrameBound(long length, Preferences preferences) => (long)CompressFrameBoundFn((nuint)length, &preferences);

    /// <summary><c>LZ4F_compressBound</c>.</summary>
    public static long FrameCompressBound(long length, Preferences preferences) => (long)CompressBoundFn2((nuint)length, &preferences);

    /// <summary><c>LZ4F_compressFrame</c>: the frame, or an exception when lz4 refuses.</summary>
    public static byte[] CompressFrame(ReadOnlySpan<byte> data, Preferences preferences)
    {
        byte[] frame = new byte[CompressFrameBound(data.Length, preferences)];
        byte[] source = data.ToArray();
        nuint size;
        fixed (byte* src = &MemoryMarshal.GetArrayDataReference(source))
        fixed (byte* dst = frame)
        {
            size = CompressFrameFn(dst, (nuint)frame.Length, src, (nuint)source.Length, &preferences);
        }

        return FrameError(size) != 0
            ? throw new InvalidOperationException($"LZ4F_compressFrame: error {FrameError(size)}")
            : frame.AsSpan(0, (int)size).ToArray();
    }

    /// <summary>What a frame encoder is asked, call after call.</summary>
    public enum FrameStep
    {
        Update,
        Flush,
    }

    /// <summary>
    /// <c>LZ4F_compressBegin</c> (or <c>_usingDict</c>), then for each step an
    /// <c>LZ4F_compressUpdate</c> of that many bytes or an <c>LZ4F_flush</c>, then <c>LZ4F_compressEnd</c>:
    /// the frame, each call given the room its bound asks for.
    /// </summary>
    public static byte[] CompressStream(ReadOnlySpan<byte> data, Preferences preferences, (FrameStep Step, int Length)[] steps, byte[]? dictionary = null)
    {
        nint context = CreateCompressionContext();
        try
        {
            return CompressStream(context, data, preferences, steps, dictionary);
        }
        finally
        {
            FreeCompressionContextFn(context);
        }
    }

    /// <summary>An lz4frame compression context, to compress several frames with: free it with <see cref="FreeCompressionContext"/>.</summary>
    public static nint CreateCompressionContext()
    {
        nint context;
        return FrameError(CreateCompressionContextFn(&context, FrameVersion)) != 0
            ? throw new InvalidOperationException("LZ4F_createCompressionContext")
            : context;
    }

    public static void FreeCompressionContext(nint context) => FreeCompressionContextFn(context);

    /// <summary><c>LZ4F_compressBegin</c>: the header's length in <paramref name="destination"/>.</summary>
    public static int CompressBegin(nint context, Preferences preferences, Span<byte> destination)
    {
        fixed (byte* dst = destination)
        {
            return Written(CompressBeginFn(context, dst, (nuint)destination.Length, &preferences), "LZ4F_compressBegin");
        }
    }

    /// <summary><c>LZ4F_compressUpdate</c>, its source not stable: the bytes written to <paramref name="destination"/>.</summary>
    public static int CompressUpdate(nint context, ReadOnlySpan<byte> source, Span<byte> destination)
    {
        Options options = default;
        fixed (byte* src = source)
        fixed (byte* dst = destination)
        {
            return Written(CompressUpdateFn(context, dst, (nuint)destination.Length, src, (nuint)source.Length, &options), "LZ4F_compressUpdate");
        }
    }

    private static int Written(nuint result, string call) => FrameError(result) != 0
        ? throw new InvalidOperationException($"{call}: error {FrameError(result)}")
        : (int)result;

    /// <summary><see cref="CompressStream(ReadOnlySpan{byte}, Preferences, ValueTuple{FrameStep, int}[], byte[])"/> with a context kept from frame to frame.</summary>
    public static byte[] CompressStream(nint context, ReadOnlySpan<byte> data, Preferences preferences, (FrameStep Step, int Length)[] steps, byte[]? dictionary = null)
    {
        {
            var frame = new List<byte>();
            Preferences begin = preferences;

            // A content size asked for is the data's, which lz4 checks at the end.
            if (begin.FrameInfo.ContentSize != 0)
            {
                begin.FrameInfo.ContentSize = (ulong)data.Length;
            }

            byte[] buffer = new byte[1 << 16];
            byte[] source = data.ToArray();

            // With independent blocks, lz4frame reads the dictionary where it lies, not a copy
            // (LZ4F_digestRawDict: "it must outlive the compression session"), up to the frame's end;
            // linked blocks copy it. So a copy on the pinned object heap, which the garbage collector
            // never moves, kept alive until LZ4F_compressEnd. Pinned for LZ4F_compressBegin_usingDict
            // alone, the array could move before the next call, which then read where it had been: now
            // and then a fault in LZ4F_flush, which took the whole test process down.
            byte[]? pinnedDictionary = dictionary is null ? null : GC.AllocateUninitializedArray<byte>(dictionary.Length, pinned: true);
            dictionary?.CopyTo(pinnedDictionary!, 0);

            void Append(nuint result, string call)
            {
                if (FrameError(result) != 0)
                {
                    throw new InvalidOperationException($"{call}: error {FrameError(result)}");
                }

                frame.AddRange(buffer.AsSpan(0, (int)result));
            }

            void Room(long length)
            {
                long bound = FrameCompressBound(length, preferences) + 32;
                if (buffer.Length < bound)
                {
                    buffer = new byte[bound];
                }
            }

            Room(0);
            fixed (byte* dst = buffer)
            fixed (byte* dict = pinnedDictionary)
            {
                Append(
                    pinnedDictionary is null
                        ? CompressBeginFn(context, dst, (nuint)buffer.Length, &begin)
                        : CompressBeginUsingDictFn(context, dst, (nuint)buffer.Length, dict, (nuint)pinnedDictionary.Length, &begin),
                    "LZ4F_compressBegin");
            }

            int position = 0;
            Options options = default;
            foreach ((FrameStep step, int length) in steps)
            {
                if (step == FrameStep.Flush)
                {
                    Room(0);
                    fixed (byte* dst = buffer)
                    {
                        Append(FlushFn(context, dst, (nuint)buffer.Length, &options), "LZ4F_flush");
                    }

                    continue;
                }

                int take = Math.Min(length, source.Length - position);
                Room(take);
                fixed (byte* dst = buffer)
                fixed (byte* src = &MemoryMarshal.GetArrayDataReference(source))
                {
                    Append(CompressUpdateFn(context, dst, (nuint)buffer.Length, src + position, (nuint)take, &options), "LZ4F_compressUpdate");
                }

                position += take;
            }

            if (position != source.Length)
            {
                throw new ArgumentException("the steps do not cover the data");
            }

            Room(0);
            fixed (byte* dst = buffer)
            {
                Append(CompressEndFn(context, dst, (nuint)buffer.Length, &options), "LZ4F_compressEnd");
            }

            GC.KeepAlive(pinnedDictionary);
            return [.. frame];
        }
    }

    /// <summary>What <c>LZ4F_decompress</c> made of a stream.</summary>
    public readonly record struct FrameResult(int Error, byte[] Content, int Consumed, bool Ended);

    /// <summary>
    /// <c>LZ4F_decompress_usingDict</c> on <paramref name="stream"/>, fed <paramref name="chunk"/> bytes
    /// at a time into outputs of <paramref name="room"/> bytes, until the first frame ends, an error,
    /// or the input runs out: lz4's verdict on the frame.
    /// </summary>
    public static FrameResult DecompressFrame(ReadOnlySpan<byte> stream, byte[]? dictionary = null, int chunk = int.MaxValue, int room = 1 << 23, bool skipChecksums = false)
    {
        nint context;
        if (FrameError(CreateDecompressionContextFn(&context, FrameVersion)) != 0)
        {
            throw new InvalidOperationException("LZ4F_createDecompressionContext");
        }

        try
        {
            var content = new List<byte>();
            byte[] input = stream.ToArray();
            byte[] output = new byte[room];
            Options options = new() { Second = skipChecksums ? 1u : 0u };
            int position = 0;
            fixed (byte* src = &MemoryMarshal.GetArrayDataReference(input))
            fixed (byte* dst = output)
            fixed (byte* dict = dictionary)
            {
                while (true)
                {
                    nuint srcSize = (nuint)Math.Min(chunk, input.Length - position);
                    nuint dstSize = (nuint)output.Length;
                    nuint result = DecompressUsingDictFn(context, dst, &dstSize, src + position, &srcSize, dict, dictionary is null ? 0 : (nuint)dictionary.Length, &options);
                    position += (int)srcSize;
                    content.AddRange(output.AsSpan(0, (int)dstSize));
                    int error = FrameError(result);
                    if (error != 0)
                    {
                        return new FrameResult(error, [.. content], position, false);
                    }

                    if (result == 0)
                    {
                        return new FrameResult(0, [.. content], position, true);
                    }

                    if (srcSize == 0 && dstSize == 0 && position == input.Length)
                    {
                        return new FrameResult(0, [.. content], position, false);
                    }
                }
            }
        }
        finally
        {
            FreeDecompressionContextFn(context);
        }
    }

    private static nint Load(out string name)
    {
        string extension = OperatingSystem.IsWindows() ? "dll" : OperatingSystem.IsMacOS() ? "dylib" : "so";
        name = Environment.GetEnvironmentVariable("LZ4_REF")
            ?? Path.Combine(RepositoryRoot(), "tools", "native-ref", "out", "liblz4_ref." + extension);
        return File.Exists(name)
            ? NativeLibrary.Load(name)
            : throw new FileNotFoundException($"The lz4 oracle is missing: build it with tools/native-ref/build-lz4.sh ({name}).", name);
    }

    private static nint Export(string name) => NativeLibrary.GetExport(Library, name);

    /// <summary>
    /// The repository this file was compiled from: where the fuzzing harness, which links it, runs
    /// from wherever it was published.
    /// </summary>
    private static string RepositoryRoot([CallerFilePath] string here = "")
    {
        string? directory = Path.GetDirectoryName(here);
        while (directory is not null && !File.Exists(Path.Combine(directory, "ManagedCompressions.slnx")))
        {
            directory = Path.GetDirectoryName(directory);
        }

        return directory ?? string.Empty;
    }
}
