using System;
using System.Buffers;

namespace ManagedCompressions.Fuzz;

/// <summary>A streaming decoder's <c>Decompress</c>.</summary>
internal delegate OperationStatus DecodeCall(ReadOnlySpan<byte> source, Span<byte> destination, out int consumed, out int written);

/// <summary>What a streaming decoder holds to once it has refused its input.</summary>
internal static class Verdicts
{
    /// <summary>
    /// After its refusal, the decoder refuses every call, taking and writing nothing: given
    /// <paramref name="rest"/> into <paramref name="room"/>, then spans of no memory at all, which
    /// guard pages cannot stand for (their pointer is null), then <paramref name="rest"/> again.
    /// </summary>
    public static void RefusesAgain(DecodeCall decode, ReadOnlySpan<byte> rest, Span<byte> room, string what)
    {
        Refused(decode(rest, room, out int consumed, out int written), consumed, written, what, "the rest of the input");
        Refused(decode(default, default, out consumed, out written), consumed, written, what, "nothing, into nothing");
        Refused(decode(rest, default, out consumed, out written), consumed, written, what, "the rest, into nothing");
    }

    /// <summary>Spans of nothing, as <c>default</c> half of the time <paramref name="random"/> says so: a null pointer.</summary>
    public static Span<byte> OrDefault(Span<byte> span, Random random) => span.IsEmpty && random.Next(2) == 0 ? default : span;

    private static void Refused(OperationStatus status, int consumed, int written, string what, string given)
    {
        if (status != OperationStatus.InvalidData || consumed != 0 || written != 0)
        {
            throw new FuzzFailure($"{what}, given {given} after its refusal: {status}, {consumed} bytes taken, {written} written");
        }
    }
}
