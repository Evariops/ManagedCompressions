using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ManagedCompressions.Bench;

/// <summary>
/// liblzma 5.8.4, the XZ reference: <c>tools/native-ref/out/liblzma_ref</c>, which
/// <c>tools/native-ref/build-xz.sh</c> builds from xz-utils' sources (the tests' oracle), or the library
/// <c>LZMA_REF</c> names. Its buffer calls, as applications make them: each builds and frees its coder.
/// </summary>
internal static unsafe class XzNative
{
    private const int LzmaOk = 0;
    private const int CheckCrc64 = 4;

    private static readonly nint Library = Load();

    private static readonly delegate* unmanaged<uint, int, nint, byte*, nuint, byte*, nuint*, nuint, int> EasyBufferEncode =
        (delegate* unmanaged<uint, int, nint, byte*, nuint, byte*, nuint*, nuint, int>)NativeLibrary.GetExport(Library, "lzma_easy_buffer_encode");

    private static readonly delegate* unmanaged<ulong*, uint, nint, byte*, nuint*, nuint, byte*, nuint*, nuint, int> StreamBufferDecode =
        (delegate* unmanaged<ulong*, uint, nint, byte*, nuint*, nuint, byte*, nuint*, nuint, int>)NativeLibrary.GetExport(Library, "lzma_stream_buffer_decode");

    private static readonly delegate* unmanaged<uint> VersionNumber = (delegate* unmanaged<uint>)NativeLibrary.GetExport(Library, "lzma_version_number");

    /// <summary>The library's version, as <c>lzma_version_number</c> gives it: major * 10000000 + minor * 10000 + patch * 10 + stability.</summary>
    public static string Version
    {
        get
        {
            uint v = VersionNumber();
            return $"{v / 10000000}.{v / 10000 % 1000}.{v / 10 % 1000}";
        }
    }

    /// <summary><c>lzma_easy_buffer_encode</c> at <paramref name="preset"/> with a CRC64 check: the file's size, or -1.</summary>
    public static int Compress(ReadOnlySpan<byte> source, Span<byte> destination, int preset)
    {
        nuint written = 0;
        byte empty = 0;
        fixed (byte* src = source)
        fixed (byte* dst = destination)
        {
            int ret = EasyBufferEncode((uint)preset, CheckCrc64, 0, src == null ? &empty : src, (nuint)source.Length, dst, &written, (nuint)destination.Length);
            return ret == LzmaOk ? (int)written : -1;
        }
    }

    /// <summary><c>lzma_stream_buffer_decode</c> without a memory limit: the content's size, or -1.</summary>
    public static int Decompress(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        ulong memlimit = ulong.MaxValue;
        nuint inPos = 0;
        nuint outPos = 0;
        byte empty = 0;
        fixed (byte* src = source)
        fixed (byte* dst = destination)
        {
            int ret = StreamBufferDecode(&memlimit, 0, 0, src == null ? &empty : src, &inPos, (nuint)source.Length, dst == null ? &empty : dst, &outPos, (nuint)destination.Length);
            return ret == LzmaOk ? (int)outPos : -1;
        }
    }

    private static nint Load()
    {
        string extension = OperatingSystem.IsWindows() ? "dll" : OperatingSystem.IsMacOS() ? "dylib" : "so";
        string name = Environment.GetEnvironmentVariable("LZMA_REF")
            ?? Path.Combine(RepositoryRoot(), "tools", "native-ref", "out", "liblzma_ref." + extension);
        return File.Exists(name)
            ? NativeLibrary.Load(name)
            : throw new FileNotFoundException($"liblzma is missing: build it with tools/native-ref/build-xz.sh ({name}), or name it in LZMA_REF.", name);
    }

    /// <summary>The repository this file was compiled from.</summary>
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
