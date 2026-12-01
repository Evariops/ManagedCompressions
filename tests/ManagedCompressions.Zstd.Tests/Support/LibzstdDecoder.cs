using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ManagedCompressions.Zstd.Tests.Support;

/// <summary>
/// The decoder of libzstd 1.6.0 (tools/native-ref/build.sh dec), the oracle of the decoders where
/// libzstd 1.5.7, which the compressor reproduces and NativeCompressions ships, reaches past the window:
/// its streaming decoder, as <see cref="NativeZstd.DecompressStream"/> runs 1.5.7's. Null where it has
/// not been built.
/// </summary>
internal sealed unsafe class LibzstdDecoder
{
    private const int WindowLogMax = 100; // ZSTD_d_windowLogMax

    private readonly delegate* unmanaged<nint> _createDCtx;
    private readonly delegate* unmanaged<nint, nuint> _freeDCtx;
    private readonly delegate* unmanaged<nint, int, int, nuint> _setParameter;
    private readonly delegate* unmanaged<nint, nint, nuint> _refDDict;
    private readonly delegate* unmanaged<byte*, nuint, nint> _createDDict;
    private readonly delegate* unmanaged<nint, nuint> _freeDDict;
    private readonly delegate* unmanaged<nint, OutBuffer*, InBuffer*, nuint> _decompressStream;
    private readonly delegate* unmanaged<nuint, uint> _isError;
    private readonly delegate* unmanaged<uint> _versionNumber;
    private readonly delegate* unmanaged<nint, byte*, nuint, byte*, nuint, nint, nuint> _decompressUsingDDict;

    private LibzstdDecoder(nint library)
    {
        _createDCtx = (delegate* unmanaged<nint>)NativeLibrary.GetExport(library, "ZSTD_createDCtx");
        _freeDCtx = (delegate* unmanaged<nint, nuint>)NativeLibrary.GetExport(library, "ZSTD_freeDCtx");
        _setParameter = (delegate* unmanaged<nint, int, int, nuint>)NativeLibrary.GetExport(library, "ZSTD_DCtx_setParameter");
        _refDDict = (delegate* unmanaged<nint, nint, nuint>)NativeLibrary.GetExport(library, "ZSTD_DCtx_refDDict");
        _createDDict = (delegate* unmanaged<byte*, nuint, nint>)NativeLibrary.GetExport(library, "ZSTD_createDDict");
        _freeDDict = (delegate* unmanaged<nint, nuint>)NativeLibrary.GetExport(library, "ZSTD_freeDDict");
        _decompressStream = (delegate* unmanaged<nint, OutBuffer*, InBuffer*, nuint>)NativeLibrary.GetExport(library, "ZSTD_decompressStream");
        _isError = (delegate* unmanaged<nuint, uint>)NativeLibrary.GetExport(library, "ZSTD_isError");
        _versionNumber = (delegate* unmanaged<uint>)NativeLibrary.GetExport(library, "ZSTD_versionNumber");
        _decompressUsingDDict = (delegate* unmanaged<nint, byte*, nuint, byte*, nuint, nint, nuint>)NativeLibrary.GetExport(library, "ZSTD_decompress_usingDDict");
    }

    /// <summary>
    /// <c>ZSTD_decompress_usingDDict</c>, libzstd 1.6.0's one-shot decoder, on the frames of
    /// <paramref name="source"/>: the content's size, or -1 when it refuses them.
    /// </summary>
    public long Decompress(ReadOnlySpan<byte> source, Span<byte> destination, ReadOnlySpan<byte> dictionary)
    {
        nint context = _createDCtx();
        nint ddict = 0;
        try
        {
            fixed (byte* d = dictionary)
            fixed (byte* src = source)
            fixed (byte* dst = destination)
            {
                if (!dictionary.IsEmpty)
                {
                    ddict = _createDDict(d, (nuint)dictionary.Length);
                }

                nuint result = _decompressUsingDDict(context, dst, (nuint)destination.Length, src, (nuint)source.Length, ddict);
                return _isError(result) != 0 ? -1 : (long)result;
            }
        }
        finally
        {
            _freeDCtx(context);
            if (ddict != 0)
            {
                _freeDDict(ddict);
            }
        }
    }

    private static readonly Lazy<LibzstdDecoder?> Shared = new(Load);

    /// <summary>The oracle, or null when tools/native-ref has not built it.</summary>
    public static LibzstdDecoder? Instance => Shared.Value;

    /// <summary><c>ZSTD_versionNumber</c>: 10600 for zstd 1.6.0.</summary>
    public uint VersionNumber => _versionNumber();

    private static LibzstdDecoder? Load()
    {
        string? root = RepositoryRoot();
        string path = Path.Combine(root ?? ".", "tools", "native-ref", "out", "libzstd_dec" + (OperatingSystem.IsWindows() ? ".dll" : OperatingSystem.IsMacOS() ? ".dylib" : ".so"));
        return File.Exists(path) && NativeLibrary.TryLoad(path, out nint library) ? new LibzstdDecoder(library) : null;
    }

    /// <summary>The repository this file was compiled from, for the tests and for the fuzzer, which links it.</summary>
    private static string? RepositoryRoot([CallerFilePath] string here = "")
    {
        string? directory = Path.GetDirectoryName(here);
        while (directory is not null && !File.Exists(Path.Combine(directory, "ManagedCompressions.slnx")))
        {
            directory = Path.GetDirectoryName(directory);
        }

        return directory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InBuffer
    {
        public byte* Src;
        public nuint Size;
        public nuint Pos;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OutBuffer
    {
        public byte* Dst;
        public nuint Size;
        public nuint Pos;
    }

    /// <summary>
    /// The stream through <c>ZSTD_decompressStream</c>, as <see cref="NativeZstd.DecompressStream"/> runs
    /// 1.5.7's: frame after frame, each call handed all the input left (or <paramref name="piece"/> bytes of
    /// it at most) and all the room left in a destination of <paramref name="capacity"/> bytes.
    /// </summary>
    /// <returns>Whether libzstd 1.6.0 decodes the stream whole; the content is what it wrote, also when it refuses.</returns>
    public bool DecompressStream(
        ReadOnlySpan<byte> stream, int capacity, ReadOnlySpan<byte> dictionary, int windowLogMax, out byte[] content, int piece = int.MaxValue)
    {
        nint context = _createDCtx();
        nint ddict = 0;
        try
        {
            Check(_setParameter(context, WindowLogMax, windowLogMax));
            if (!dictionary.IsEmpty)
            {
                fixed (byte* d = dictionary)
                {
                    ddict = _createDDict(d, (nuint)dictionary.Length);
                }

                Check(_refDDict(context, ddict));
            }

            byte[] output = new byte[Math.Max(capacity, 1)];
            fixed (byte* source = stream)
            fixed (byte* target = output)
            {
                var input = new InBuffer { Src = source, Size = 0, Pos = 0 };
                var buffer = new OutBuffer { Dst = target, Size = (nuint)capacity, Pos = 0 };
                bool atBoundary = true;
                while (true)
                {
                    input.Size = (nuint)Math.Min(stream.Length, (long)input.Pos + piece);
                    nuint read = input.Pos;
                    nuint wrote = buffer.Pos;
                    nuint result = _decompressStream(context, &buffer, &input);
                    if (_isError(result) != 0)
                    {
                        content = output.AsSpan(0, (int)buffer.Pos).ToArray();
                        return false;
                    }

                    atBoundary = result == 0;
                    if (input.Pos == (nuint)stream.Length && atBoundary)
                    {
                        break;
                    }

                    if (input.Pos == read && buffer.Pos == wrote)
                    {
                        break;
                    }
                }

                content = output.AsSpan(0, (int)buffer.Pos).ToArray();
                return atBoundary && input.Pos == (nuint)stream.Length;
            }
        }
        finally
        {
            _freeDCtx(context);
            if (ddict != 0)
            {
                _freeDDict(ddict);
            }
        }
    }

    private nuint Check(nuint result) => _isError(result) != 0 ? throw new InvalidOperationException("libzstd 1.6.0 refused a parameter") : result;
}
