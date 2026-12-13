using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace ManagedCompressions.Internal;

/// <summary>
/// The few conditions the libraries check in every build, where <see cref="Bounds"/> asserts in Debug
/// alone: those an access without bounds checks depends on and that no local proof covers, because
/// they hold across calls, from state an earlier call left (the room a decoder set aside for a chunk,
/// the space an encoder's buffer keeps for a block). Each is checked once for many accesses, so that
/// the Release build pays a comparison where a wrong state would otherwise let it read or write out of
/// its buffer.
/// </summary>
/// <remarks>
/// A failed check is a bug of the library, never a property of the input: the input is refused by the
/// codecs' own checks, with their own errors. It throws <see cref="InvalidOperationException"/>, which
/// no codec throws for its data, so that the failure is not mistaken for corrupt data.
/// </remarks>
internal static class Invariant
{
    /// <summary>Throws <see cref="InvalidOperationException"/> unless <paramref name="condition"/> holds.</summary>
    /// <exception cref="InvalidOperationException"><paramref name="condition"/> is false: a bug of the library.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Require([DoesNotReturnIf(false)] bool condition)
    {
        if (!condition)
        {
            Fail();
        }
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Fail() =>
        throw new InvalidOperationException(
            $"{typeof(Invariant).Assembly.GetName().Name}: an internal check failed, which is a bug of the library and not a property of the data. Please report it.");
}
