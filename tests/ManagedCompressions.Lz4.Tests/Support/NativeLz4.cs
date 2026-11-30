using System;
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
