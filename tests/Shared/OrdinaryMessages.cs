using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ManagedCompressions.Tests;

/// <summary>
/// Messages as services write them: records of JSON, lines of CSV and of a log, whose numbers and
/// identifiers differ from one to the next while the text around them repeats. A search meets in them
/// what neither texts, nor noise, nor a fuzzer's mutations hold often: many places that begin otherwise
/// and go on alike. The same ones on every run.
/// </summary>
internal static class OrdinaryMessages
{
    /// <summary>The kinds of message.</summary>
    public static readonly string[] Kinds = ["identifiers", "measures", "numbers", "log"];

    /// <summary><paramref name="count"/> messages of <paramref name="size"/> bytes, cut wherever that falls.</summary>
    public static IEnumerable<byte[]> Create(string kind, int count, int size, int seed)
    {
        var random = new Random(seed);
        var text = new StringBuilder();
        for (int i = 0; i < count; i++)
        {
            text.Clear();
            while (text.Length < size)
            {
                Append(text, kind, random);
            }

            yield return Encoding.ASCII.GetBytes(text.ToString(0, size));
        }
    }

    /// <summary>One content of <paramref name="size"/> bytes, for a dictionary or a longer source.</summary>
    public static byte[] Create(string kind, int size, int seed)
    {
        foreach (byte[] message in Create(kind, 1, size, seed))
        {
            return message;
        }

        return [];
    }

    private static void Append(StringBuilder text, string kind, Random random)
    {
        CultureInfo culture = CultureInfo.InvariantCulture;
        switch (kind)
        {
            case "identifiers":
                text.Append(culture, $"{{\"id\":\"{random.Next(1 << 28):x7}\",\"parent\":\"{random.Next(1 << 28):x7}\",\"n\":{random.Next(100)}}}\n");
                break;
            case "measures":
                text.Append(culture, $"{{\"t\":{1766800000 + random.Next(1000000)},\"v\":{random.Next(100)}.{random.Next(1000):000},\"s\":\"sensor-{random.Next(200)}\"}}\n");
                break;
            case "numbers":
                text.Append(culture, $"{random.Next(100000)},{random.Next(100000)},{random.Next(1000)}.{random.Next(100):00},{random.Next(100000)}\n");
                break;
            case "log":
                text.Append(culture, $"2026-12-{random.Next(1, 28):00}T{random.Next(24):00}:{random.Next(60):00}:{random.Next(60):00}.{random.Next(1000):000}Z INFO [{random.Next(1, 64)}] ");
                text.Append(culture, $"request {random.Next():x8}-{random.Next(1 << 16):x4} GET /api/v1/items/{random.Next(100000)} {random.Next(200, 505)} {random.Next(2000)}ms\n");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not a kind of message.");
        }
    }
}
