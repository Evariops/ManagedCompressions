using System;

namespace ManagedCompressions.Xz.Tests;

/// <summary>Contents that exercise LZMA2's decoder: each shape leans on a part of it.</summary>
internal static class Shapes
{
    public const int Count = 8;

    public static byte[] Make(Random random, int length, int shape)
    {
        byte[] data = new byte[length];
        switch (shape)
        {
            case 0:
                // Noise: chunks stored as they are.
                random.NextBytes(data);
                break;
            case 1:
                // A slow ramp: literals that mostly repeat the previous byte, and short repeats.
                for (int i = 0; i < length; i++)
                {
                    data[i] = (byte)(i / random.Next(1, 300 + 1));
                }

                break;
            case 2:
                byte[] words = "the quick brown fox jumps over the lazy dog, Paris 2026 "u8.ToArray();
                for (int i = 0; i < length; i++)
                {
                    data[i] = random.Next(10) == 0 ? (byte)random.Next(256) : words[(i * 7 / 3) % words.Length];
                }

                break;
            case 3:
                // Repeats from far back, up to a few MiB: the direct bits of long distances.
                for (int i = 0; i < length; i++)
                {
                    data[i] = i >= 300_000 && random.Next(8) != 0
                        ? data[i - 1 - random.Next(Math.Min(i, 4_000_000))]
                        : (byte)random.Next(256);
                }

                break;
            case 4:
                // Short periods: matches that overlap what they write, of the longest lengths.
                int period = random.Next(1, 17);
                for (int i = 0; i < length; i++)
                {
                    data[i] = (byte)(i % period);
                }

                break;
            case 5:
                // A cycle of noise with a few changes: repeated distances, matched literals.
                byte[] cycle = new byte[random.Next(17, 400)];
                random.NextBytes(cycle);
                for (int i = 0; i < length; i++)
                {
                    data[i] = random.Next(64) == 0 ? (byte)random.Next(256) : cycle[i % cycle.Length];
                }

                break;
            case 6:
                // Noise and repeats in turn, by stretches of a few hundred KiB: stored chunks between
                // LZMA chunks that go on with the state before them.
                for (int i = 0; i < length;)
                {
                    int run = Math.Min(length - i, random.Next(1, 400_000));
                    if (random.Next(2) == 0)
                    {
                        random.NextBytes(data.AsSpan(i, run));
                    }
                    else
                    {
                        byte b = (byte)random.Next(256);
                        for (int j = 0; j < run; j++)
                        {
                            data[i + j] = random.Next(50) == 0 ? (byte)random.Next(256) : (byte)(b + (j % 7));
                        }
                    }

                    i += run;
                }

                break;
            default:
                // Structured records: 16-bit and 32-bit fields, which lc, lp and pb model.
                for (int i = 0; i + 4 <= length; i += 4)
                {
                    int value = (i / 4 * 3) + random.Next(4);
                    BitConverter.TryWriteBytes(data.AsSpan(i), random.Next(4) == 0 ? value : value & 0xFFFF);
                }

                break;
        }

        return data;
    }
}
