using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ManagedCompressions.Zstd.Tests.Support;

/// <summary>
/// zstd 1.6.0's educational decoder (tools/native-ref/build.sh edu, behind edu.c's <c>edu_decompress</c>),
/// which follows RFC 8878 rather than libzstd: the strict oracle that tells the leniencies the decoders
/// share with libzstd from the format's rules. It does not verify checksums. Null where it has not been
/// built.
/// </summary>
internal sealed unsafe class EducationalDecoder
{
    private readonly delegate* unmanaged<byte*, nuint, byte*, nuint, byte*, nuint, long> _decompress;

    private EducationalDecoder(nint library) =>
        _decompress = (delegate* unmanaged<byte*, nuint, byte*, nuint, byte*, nuint, long>)NativeLibrary.GetExport(library, "edu_decompress");

    private static readonly Lazy<EducationalDecoder?> Shared = new(Load);

    /// <summary>The oracle, or null when tools/native-ref has not built it.</summary>
    public static EducationalDecoder? Instance => Shared.Value;

    private static EducationalDecoder? Load()
    {
        string? directory = Path.GetDirectoryName(Here());
        while (directory is not null && !File.Exists(Path.Combine(directory, "ManagedCompressions.slnx")))
        {
            directory = Path.GetDirectoryName(directory);
        }

        string path = Path.Combine(directory ?? ".", "tools", "native-ref", "out", "libzstd_edu" + (OperatingSystem.IsWindows() ? ".dll" : OperatingSystem.IsMacOS() ? ".dylib" : ".so"));
        return File.Exists(path) && NativeLibrary.TryLoad(path, out nint library) ? new EducationalDecoder(library) : null;
    }

    private static string Here([CallerFilePath] string here = "") => here;

    /// <summary>The frames of <paramref name="source"/> into <paramref name="destination"/>: the content's size, or -1 when it refuses them.</summary>
    public long Decompress(ReadOnlySpan<byte> source, Span<byte> destination, ReadOnlySpan<byte> dictionary)
    {
        fixed (byte* src = source)
        fixed (byte* dst = destination)
        fixed (byte* dict = dictionary)
        {
            return _decompress(dst, (nuint)destination.Length, src, (nuint)source.Length, dict, (nuint)dictionary.Length);
        }
    }
}
