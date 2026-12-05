using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ManagedCompressions.Bench;

/// <summary>
/// The zlib references, through the calls .NET 11's <c>ZLibEncoder.TryCompress</c> and
/// <c>ZLibDecoder.TryDecompress</c> make: a stream initialized, one <c>deflate(Z_FINISH)</c> or
/// <c>inflate(Z_NO_FLUSH)</c> over the whole record, and the stream ended, in the zlib format with a
/// window of 15 bits and a memory level of 8. <see cref="DotNet"/> is zlib-ng 2.2.5 as .NET ships it in
/// <c>System.IO.Compression.Native</c>, through its <c>CompressionNative_*</c> exports; <see cref="Built"/>
/// is zlib-ng built from its sources by <c>tools/native-ref/build-zlib-ng.sh</c> (2.3.3, the latest),
/// <c>libz-ng_ref</c> or the library <c>ZLIBNG_REF</c> names, through its native API.
/// </summary>
internal static unsafe class ZlibNative
{
    private const int Ok = 0;
    private const int StreamEnd = 1;
    private const int NoFlush = 0;
    private const int Finish = 4;
    private const int Deflated = 8;
    private const int WindowBits = 15;
    private const int MemoryLevel = 8;

    /// <summary><c>PAL_ZStream</c>: zlib's <c>z_stream</c> reduced to its pointers, counts and message.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct PalZStream
    {
        public byte* NextIn;
        public byte* NextOut;
        public sbyte* Message;
        public nint InternalState;
        public uint AvailIn;
        public uint AvailOut;
    }

    /// <summary>zlib-ng's <c>zng_stream</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ZngStream
    {
        public byte* NextIn;
        public uint AvailIn;
        public nuint TotalIn;
        public byte* NextOut;
        public uint AvailOut;
        public nuint TotalOut;
        public sbyte* Message;
        public nint State;
        public nint Alloc;
        public nint Free;
        public nint Opaque;
        public int DataType;
        public uint Adler;
        public CULong Reserved;
    }

    /// <summary>zlib-ng 2.2.5 in System.IO.Compression.Native, the zlib .NET's users have.</summary>
    public static class DotNet
    {
        private static readonly nint Library = NativeLibrary.Load("System.IO.Compression.Native", typeof(ZlibNative).Assembly, DllImportSearchPath.SafeDirectories);

        private static readonly delegate* unmanaged<PalZStream*, int, int, int, int, int, int> DeflateInit2 =
            (delegate* unmanaged<PalZStream*, int, int, int, int, int, int>)NativeLibrary.GetExport(Library, "CompressionNative_DeflateInit2_");

        private static readonly delegate* unmanaged<PalZStream*, int, int> DeflateCall =
            (delegate* unmanaged<PalZStream*, int, int>)NativeLibrary.GetExport(Library, "CompressionNative_Deflate");

        private static readonly delegate* unmanaged<PalZStream*, int> DeflateEnd =
            (delegate* unmanaged<PalZStream*, int>)NativeLibrary.GetExport(Library, "CompressionNative_DeflateEnd");

        private static readonly delegate* unmanaged<PalZStream*, int, int> InflateInit2 =
            (delegate* unmanaged<PalZStream*, int, int>)NativeLibrary.GetExport(Library, "CompressionNative_InflateInit2_");

        private static readonly delegate* unmanaged<PalZStream*, int, int> InflateCall =
            (delegate* unmanaged<PalZStream*, int, int>)NativeLibrary.GetExport(Library, "CompressionNative_Inflate");

        private static readonly delegate* unmanaged<PalZStream*, int> InflateEnd =
            (delegate* unmanaged<PalZStream*, int>)NativeLibrary.GetExport(Library, "CompressionNative_InflateEnd");

        /// <summary>The stream's size, or -1 when it does not fit.</summary>
        public static int Compress(ReadOnlySpan<byte> source, Span<byte> destination, int level)
        {
            PalZStream stream = default;
            if (DeflateInit2(&stream, level, Deflated, WindowBits, level == 0 ? MemoryLevel - 1 : MemoryLevel, 0) != Ok)
            {
                throw new InvalidOperationException("deflateInit2 failed");
            }

            byte empty = 0;
            fixed (byte* src = source)
            fixed (byte* dst = destination)
            {
                stream.NextIn = src == null ? &empty : src;
                stream.AvailIn = (uint)source.Length;
                stream.NextOut = dst;
                stream.AvailOut = (uint)destination.Length;
                int result = DeflateCall(&stream, Finish);
                DeflateEnd(&stream);
                return result == StreamEnd ? destination.Length - (int)stream.AvailOut : -1;
            }
        }

        /// <summary>The content's size, or -1 when the stream is not whole and valid.</summary>
        public static int Decompress(ReadOnlySpan<byte> source, Span<byte> destination)
        {
            PalZStream stream = default;
            if (InflateInit2(&stream, WindowBits) != Ok)
            {
                throw new InvalidOperationException("inflateInit2 failed");
            }

            byte empty = 0;
            fixed (byte* src = source)
            fixed (byte* dst = destination)
            {
                stream.NextIn = src == null ? &empty : src;
                stream.AvailIn = (uint)source.Length;
                stream.NextOut = dst == null ? &empty : dst;
                stream.AvailOut = (uint)destination.Length;
                int result = InflateCall(&stream, NoFlush);
                InflateEnd(&stream);
                return result == StreamEnd && stream.AvailIn == 0 ? destination.Length - (int)stream.AvailOut : -1;
            }
        }
    }

    /// <summary>zlib-ng built from its sources, through its native API.</summary>
    public static class Built
    {
        private static readonly nint Library = Load();

        private static readonly delegate* unmanaged<ZngStream*, int, int, int, int, int, int> DeflateInit2 =
            (delegate* unmanaged<ZngStream*, int, int, int, int, int, int>)NativeLibrary.GetExport(Library, "zng_deflateInit2");

        private static readonly delegate* unmanaged<ZngStream*, int, int> DeflateCall =
            (delegate* unmanaged<ZngStream*, int, int>)NativeLibrary.GetExport(Library, "zng_deflate");

        private static readonly delegate* unmanaged<ZngStream*, int> DeflateEnd =
            (delegate* unmanaged<ZngStream*, int>)NativeLibrary.GetExport(Library, "zng_deflateEnd");

        private static readonly delegate* unmanaged<ZngStream*, int, int> InflateInit2 =
            (delegate* unmanaged<ZngStream*, int, int>)NativeLibrary.GetExport(Library, "zng_inflateInit2");

        private static readonly delegate* unmanaged<ZngStream*, int, int> InflateCall =
            (delegate* unmanaged<ZngStream*, int, int>)NativeLibrary.GetExport(Library, "zng_inflate");

        private static readonly delegate* unmanaged<ZngStream*, int> InflateEnd =
            (delegate* unmanaged<ZngStream*, int>)NativeLibrary.GetExport(Library, "zng_inflateEnd");

        private static readonly delegate* unmanaged<sbyte*> VersionCall =
            (delegate* unmanaged<sbyte*>)NativeLibrary.GetExport(Library, "zlibng_version");

        /// <summary>The library's version, as <c>zlibng_version</c> gives it.</summary>
        public static string Version => new(VersionCall());

        /// <inheritdoc cref="DotNet.Compress"/>
        public static int Compress(ReadOnlySpan<byte> source, Span<byte> destination, int level)
        {
            ZngStream stream = default;
            if (DeflateInit2(&stream, level, Deflated, WindowBits, level == 0 ? MemoryLevel - 1 : MemoryLevel, 0) != Ok)
            {
                throw new InvalidOperationException("zng_deflateInit2 failed");
            }

            byte empty = 0;
            fixed (byte* src = source)
            fixed (byte* dst = destination)
            {
                stream.NextIn = src == null ? &empty : src;
                stream.AvailIn = (uint)source.Length;
                stream.NextOut = dst;
                stream.AvailOut = (uint)destination.Length;
                int result = DeflateCall(&stream, Finish);
                DeflateEnd(&stream);
                return result == StreamEnd ? destination.Length - (int)stream.AvailOut : -1;
            }
        }

        /// <inheritdoc cref="DotNet.Decompress"/>
        public static int Decompress(ReadOnlySpan<byte> source, Span<byte> destination)
        {
            ZngStream stream = default;
            if (InflateInit2(&stream, WindowBits) != Ok)
            {
                throw new InvalidOperationException("zng_inflateInit2 failed");
            }

            byte empty = 0;
            fixed (byte* src = source)
            fixed (byte* dst = destination)
            {
                stream.NextIn = src == null ? &empty : src;
                stream.AvailIn = (uint)source.Length;
                stream.NextOut = dst == null ? &empty : dst;
                stream.AvailOut = (uint)destination.Length;
                int result = InflateCall(&stream, NoFlush);
                InflateEnd(&stream);
                return result == StreamEnd && stream.AvailIn == 0 ? destination.Length - (int)stream.AvailOut : -1;
            }
        }

        private static nint Load()
        {
            string extension = OperatingSystem.IsWindows() ? "dll" : OperatingSystem.IsMacOS() ? "dylib" : "so";
            string name = Environment.GetEnvironmentVariable("ZLIBNG_REF")
                ?? Path.Combine(RepositoryRoot(), "tools", "native-ref", "out", "libz-ng_ref." + extension);
            return File.Exists(name)
                ? NativeLibrary.Load(name)
                : throw new FileNotFoundException($"zlib-ng is missing: build it with tools/native-ref/build-zlib-ng.sh ({name}), or name it in ZLIBNG_REF.", name);
        }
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
