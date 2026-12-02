using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace ManagedCompressions.Internal;

/// <summary>
/// Where the codecs run: little-endian processors, in 64-bit processes. They read the formats'
/// little-endian fields, and write them, in the processor's byte order, as unaligned loads and stores
/// of whole words: on a big-endian processor (IBM Z) every block, frame or stream would come out wrong.
/// Their hot loops compare pointers moved by lengths the input declares (<c>op + length &gt; limit</c>):
/// with 32-bit pointers, a buffer near the top of the address space lets such a sum wrap around and the
/// check pass, as lz4 found in its own compressors (commit 7e1e1a2, 2026). Nothing tests the codecs
/// there. They refuse to start on either instead.
/// </summary>
internal static class Platform
{
    /// <summary>
    /// Throws on a big-endian processor, or in a 32-bit process. <see cref="BitConverter.IsLittleEndian"/>
    /// and <see cref="IntPtr.Size"/> are constants to the JIT and to Native AOT, so elsewhere this
    /// compiles to nothing.
    /// </summary>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Require()
    {
        if (!BitConverter.IsLittleEndian || IntPtr.Size != 8)
        {
            ThrowUnsupported();
        }
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowUnsupported() =>
        throw new PlatformNotSupportedException(BitConverter.IsLittleEndian
            ? $"{typeof(Platform).Assembly.GetName().Name} runs in 64-bit processes only: its codecs compare pointers that 32-bit addresses would let wrap around."
            : $"{typeof(Platform).Assembly.GetName().Name} runs on little-endian processors only: it reads and writes its format in the processor's byte order.");
}
