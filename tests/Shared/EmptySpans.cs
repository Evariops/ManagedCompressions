using System;
using System.Buffers;
using System.Collections.Generic;
using Xunit;

namespace ManagedCompressions.Tests;

/// <summary>A codec's call, its final flag left to encoders: decoders and one-shot codecs ignore it.</summary>
internal delegate OperationStatus Coder(ReadOnlySpan<byte> source, Span<byte> destination, bool final, out int bytesConsumed, out int bytesWritten);

/// <summary>
/// A codec given empty spans, as callers write them: <c>default</c> or <see cref="Span{T}.Empty"/>,
/// whose address is zero, <see cref="Array.Empty{T}"/>, and an empty slice inside an array. The same
/// calls (an empty destination first, then an empty source, then pieces with empty calls between) give
/// the same statuses, counts and output whichever empty span they get, and never throw. The zlib
/// decoders moved the ends of their spans back by their margins before comparing them: at address
/// zero they wrapped around, the comparison passed, and the fast loop read or wrote at address zero (a
/// NullReferenceException). Linked into each library's tests.
/// </summary>
internal static class EmptySpans
{
    private static readonly byte[] Inside = new byte[64];

    /// <summary>Text-like content of <paramref name="length"/> bytes: words, with a byte of noise now and then.</summary>
    public static byte[] Content(int length, int seed)
    {
        var random = new Random(seed);
        byte[] words = "empty spans at address zero, a margin moved back, the comparison that wraps "u8.ToArray();
        byte[] content = new byte[length];
        for (int i = 0; i < length; i++)
        {
            content[i] = random.Next(16) == 0 ? (byte)random.Next(256) : words[(i * 5 / 3) % words.Length];
        }

        return content;
    }

    private enum Kind
    {
        Default,
        ArrayEmpty,
        Slice,
    }

    /// <summary>
    /// <paramref name="input"/> through a new codec of <paramref name="create"/> for each kind of empty
    /// span, into <paramref name="room"/> bytes at most: the same outcomes for all three, and, given
    /// <paramref name="expected"/>, that output once the codec is done.
    /// </summary>
    public static void Check(Func<Coder> create, byte[] input, int room, byte[]? expected, bool decoder, string what)
    {
        (List<string> Calls, byte[] Output) reference = Run(create(), input, room, decoder, Kind.ArrayEmpty, what);
        foreach (Kind kind in new[] { Kind.Default, Kind.Slice })
        {
            (List<string> calls, byte[] output) = Run(create(), input, room, decoder, kind, what);
            Assert.True(
                string.Join(" | ", reference.Calls) == string.Join(" | ", calls),
                $"{what}, {kind}: {string.Join(" | ", calls)}; with Array.Empty: {string.Join(" | ", reference.Calls)}");
            Assert.True(reference.Output.AsSpan().SequenceEqual(output), $"{what}, {kind}: another output");
        }

        if (expected is not null)
        {
            Assert.True(expected.AsSpan().SequenceEqual(reference.Output), $"{what}: {reference.Output.Length} bytes out, not the {expected.Length} expected; calls {string.Join(" | ", reference.Calls)}");
        }
    }

    private static (List<string> Calls, byte[] Output) Run(Coder coder, byte[] input, int room, bool decoder, Kind kind, string what)
    {
        var calls = new List<string>();
        byte[] output = new byte[room];
        int taken = 0;
        int written = 0;
        bool done = false;
        OperationStatus Step(ReadOnlySpan<byte> source, Span<byte> destination, bool final)
        {
            OperationStatus status;
            int consumed;
            int wrote;
            try
            {
                status = coder(source, destination, final, out consumed, out wrote);
            }
            catch (Exception e)
            {
                throw new Xunit.Sdk.XunitException($"{what}, {kind}: call {calls.Count + 1} ({source.Length} in, {destination.Length} of room) threw {e.GetType().Name}: {e.Message}; before it {string.Join(" | ", calls)}");
            }

            calls.Add($"{status} {consumed} {wrote}");
            taken += consumed;
            written += wrote;
            done |= status == OperationStatus.Done && taken == input.Length && (decoder || final);
            return status;
        }

        ReadOnlySpan<byte> EmptySource() => kind switch
        {
            Kind.Default => default,
            Kind.ArrayEmpty => Array.Empty<byte>(),
            _ => Inside.AsSpan(32, 0),
        };

        Span<byte> EmptyDestination() => kind switch
        {
            Kind.Default => default,
            Kind.ArrayEmpty => Array.Empty<byte>(),
            _ => new byte[64].AsSpan(32, 0),
        };

        int half = input.Length / 2;
        Step(input, EmptyDestination(), final: false);
        Step(EmptySource(), output.AsSpan(written), final: false);
        Step(input.AsSpan(taken, Math.Max(half - taken, 0)), EmptyDestination(), final: false);
        Step(EmptySource(), EmptyDestination(), final: false);
        Step(input.AsSpan(taken, Math.Max(half - taken, 0)), output.AsSpan(written, Math.Min(1000, room - written)), final: false);
        Step(EmptySource(), output.AsSpan(written, Math.Min(10, room - written)), final: false);
        OperationStatus status = OperationStatus.NeedMoreData;
        for (int round = 0, idle = 0; !done && round < 100_000 && idle < 3; round++)
        {
            int before = taken + written;
            status = Step(input.AsSpan(taken), output.AsSpan(written), final: true);
            if (status is OperationStatus.Done or OperationStatus.InvalidData)
            {
                break;
            }

            idle = taken + written == before ? idle + 1 : 0;
        }

        if (decoder && done)
        {
            // Past the end: an empty source and an empty destination.
            Step(EmptySource(), EmptyDestination(), final: true);
        }

        return (calls, done ? output[..written] : []);
    }
}
