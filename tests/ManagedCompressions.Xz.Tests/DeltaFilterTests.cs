using System;
using ManagedCompressions.Xz.Internal;
using Xunit;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// The delta filter's vector loops (<see cref="DeltaFilter"/>) against the byte loop liblzma runs, at
/// every distance; the files that carry the filter are checked against liblzma elsewhere.
/// </summary>
public class DeltaFilterTests
{
    [Fact]
    public void TheVectorLoopsDecodeWhatTheByteLoopDecodes()
    {
        // Every distance, a whole buffer and the same in pieces of every size (pieces shorter than the
        // distance included), the history carried from piece to piece; then the streaming encoder, in
        // other pieces, gives the input back.
        Random random = new(4242);
        for (int distance = 1; distance <= 256; distance++)
        {
            for (int round = 0; round < 3; round++)
            {
                int length = round == 0 ? random.Next(0, 40) : random.Next(0, 3000);
                byte[] encoded = new byte[length];
                random.NextBytes(encoded);
                byte[] expected = (byte[])encoded.Clone();
                for (int i = distance; i < expected.Length; i++)
                {
                    expected[i] += expected[i - distance];
                }

                byte[] whole = (byte[])encoded.Clone();
                DeltaFilter.Decode(whole, distance);
                Assert.True(expected.AsSpan().SequenceEqual(whole), $"distance {distance}, {length} bytes at once");

                byte[] pieces = (byte[])encoded.Clone();
                var decoder = new DeltaState();
                decoder.Start(distance);
                ForEachPiece(random, length, (at, n) => decoder.Decode(pieces.AsSpan(at, n)));
                Assert.True(expected.AsSpan().SequenceEqual(pieces), $"distance {distance}, {length} bytes in pieces");

                byte[] back = (byte[])expected.Clone();
                var encoder = new DeltaState();
                encoder.Start(distance);
                ForEachPiece(random, length, (at, n) => encoder.Encode(back.AsSpan(at, n)));
                Assert.True(encoded.AsSpan().SequenceEqual(back), $"distance {distance}, {length} bytes encoded in pieces");
            }
        }
    }

    private static void ForEachPiece(Random random, int length, Action<int, int> piece)
    {
        for (int at = 0; at < length;)
        {
            int n = Math.Min(length - at, random.Next(3) switch { 0 => random.Next(1, 20), 1 => random.Next(1, 300), _ => random.Next(1, 1500) });
            piece(at, n);
            at += n;
        }
    }
}
