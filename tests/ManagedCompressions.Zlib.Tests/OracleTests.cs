using System;
using System.Buffers.Binary;
using System.Security.Cryptography;
using ManagedCompressions.Zlib.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>
/// The oracle itself. It must be zlib-ng 2.2.5, the one .NET 10 and .NET 11 build into
/// <c>System.IO.Compression.Native</c> (<c>src/native/external/zlib-ng-version.txt</c> in dotnet/runtime):
/// the runtime brings it, where the four other oracles are built from sources the repository pins, so a
/// runtime that moves to another zlib-ng fails here, rather than in every differential test at once.
/// The library exports no version: its streams, at every level and strategy, are compared with those
/// 2.2.5 writes. They do not depend on the machine: 2.2.5's functions of its own per instruction set
/// are the checksums, the copies, <c>compare256</c>, <c>longest_match</c> and <c>slide_hash</c>, which
/// give the same results, and its hash is the same everywhere.
/// </summary>
public sealed class OracleTests
{
    /// <summary>
    /// 192 KiB that every strategy treats differently: words, noise, runs and repeats at distances up to
    /// the window, from a generator of its own, which no change to the tests' data moves.
    /// </summary>
    private static byte[] Content()
    {
        byte[] content = new byte[192 << 10];
        uint state = 0x2545F491;
        uint Next()
        {
            state = (state * 1664525) + 1013904223;
            return state >> 8;
        }

        string[] words = ["the", "deflate", "window", "of", "zlib-ng", "stream", "a", "block", "huffman", "match"];
        int position = 0;
        while (position < content.Length)
        {
            int length = Math.Min(content.Length - position, 16 + (int)(Next() % 2000));
            Span<byte> piece = content.AsSpan(position, length);
            switch (Next() % 4)
            {
                case 0:
                    for (int i = 0; i < piece.Length;)
                    {
                        foreach (char c in words[Next() % (uint)words.Length] + " ")
                        {
                            if (i < piece.Length)
                            {
                                piece[i++] = (byte)c;
                            }
                        }
                    }

                    break;

                case 1:
                    for (int i = 0; i < piece.Length; i++)
                    {
                        piece[i] = (byte)Next();
                    }

                    break;

                case 2:
                    piece.Fill((byte)Next());
                    break;

                default:
                    int distance = 1 + (int)(Next() % (uint)Math.Max(1, Math.Min(position, 32768)));
                    for (int i = 0; i < piece.Length; i++)
                    {
                        piece[i] = position >= distance ? content[position + i - distance] : (byte)i;
                    }

                    break;
            }

            position += length;
        }

        return content;
    }

    [Fact]
    public void TheOracleIsZlibNg2_2_5()
    {
        byte[] content = Content();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(int level, ZlibFormat format, int windowLog, int memLevel, int strategy)
        {
            byte[] stream = NativeZlib.Compress(content, level, format, windowLog, memLevel, strategy);
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(length, stream.Length);
            hash.AppendData(length);
            hash.AppendData(stream);
        }

        for (int level = 0; level <= 9; level++)
        {
            Add(level, ZlibFormat.Zlib, 15, 8, 0);
        }

        for (int strategy = 1; strategy <= 4; strategy++)
        {
            Add(6, ZlibFormat.Deflate, 15, 8, strategy);
        }

        Add(9, ZlibFormat.Deflate, 9, 1, 0);
        Add(1, ZlibFormat.Deflate, 12, 9, 0);
        Add(4, ZlibFormat.Zlib, 10, 3, 0);

        string fingerprint = Convert.ToHexString(hash.GetHashAndReset());
        Assert.True(
            fingerprint == "94BCB355ACAD246D8429DE7FD1941657CE9A5D388FCC2F16C1B75BD580D987D2",
            $"Fingerprint {fingerprint}. The runtime's System.IO.Compression.Native writes other streams than zlib-ng 2.2.5: the oracle "
            + $"has changed (.NET {Environment.Version}; see src/native/external/zlib-ng-version.txt in dotnet/runtime). "
            + "Check what the new version changes, then this fingerprint and NativeZlib's summary.");
    }
}
