using System;
using System.Buffers.Binary;
using NativeCompressions.Interop;

namespace ManagedCompressions.Zstd.Tests.Support;

/// <summary>
/// libzstd 1.6.0 as NativeCompressions ships it, called one-shot, the semantics ManagedCompressions.Zstd
/// mirrors: the fuzzing oracle. NativeZstd decodes with libzstd's streaming decoder, whose path
/// applies rules the one-shot path does not (a window cap, a per-block size check), so on corrupted
/// frames it would disagree for reasons that are not bugs.
/// </summary>
internal static unsafe class LibzstdOracle
{
    /// <summary>
    /// This thread's decompression context, never freed (tests are short-lived): a context decodes
    /// one frame at a time, and the tests that ask the oracle run side by side.
    /// </summary>
    [ThreadStatic]
    private static ZSTD_DCtx_s* t_context;

    /// <summary>A digested dictionary for <see cref="Decompress"/>; never freed (tests are short-lived).</summary>
    public static nint CreateDictionary(ReadOnlySpan<byte> dictionary)
    {
        fixed (byte* d = dictionary)
        {
            return (nint)ZstandardNativeMethods.ZSTD_createDDict(d, (nuint)dictionary.Length);
        }
    }

    /// <summary>
    /// Decodes exactly one frame: the first frame of <paramref name="source"/> as libzstd delimits it.
    /// </summary>
    /// <returns>
    /// The content size, or -1 when libzstd refuses the frame. It refuses the formats before v0.8 here:
    /// NativeCompressions builds libzstd with their decoders, which RFC 8878 does not define.
    /// </returns>
    public static int Decompress(ReadOnlySpan<byte> source, Span<byte> destination, nint dictionary, out int frameSize)
    {
        frameSize = 0;
        if (source.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(source) is 0xFD2FB51E or >= 0xFD2FB522 and <= 0xFD2FB527)
        {
            return -1;
        }

        fixed (byte* src = source)
        fixed (byte* dst = destination)
        {
            nuint size = ZstandardNativeMethods.ZSTD_findFrameCompressedSize(src, (nuint)source.Length);
            if (ZstandardNativeMethods.ZSTD_isError(size) != 0)
            {
                return -1;
            }

            frameSize = (int)size;
            if (t_context == null)
            {
                t_context = ZstandardNativeMethods.ZSTD_createDCtx();
            }

            nuint result = ZstandardNativeMethods.ZSTD_decompress_usingDDict(
                t_context, dst, (nuint)destination.Length, src, size, (ZSTD_DDict_s*)dictionary);
            return ZstandardNativeMethods.ZSTD_isError(result) != 0 ? -1 : (int)result;
        }
    }
}
