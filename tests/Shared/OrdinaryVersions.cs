using System;
using System.Text;

namespace ManagedCompressions.Tests;

/// <summary>
/// Longer contents as services write them: two versions of an export of <see cref="OrdinaryMessages"/>, one
/// after the other, the second with a record changed here and there. Its copies reach back a whole version
/// and run for tens of KiB: a search that works positions ahead of the parser has them cut short.
/// </summary>
internal static class OrdinaryVersions
{
    /// <summary>One content of <paramref name="size"/> bytes.</summary>
    public static byte[] Create(string kind, int size, int seed)
    {
        var random = new Random(seed);
        byte[] content = new byte[size];
        int version = size / 2;
        OrdinaryMessages.Create(kind, version, seed).CopyTo(content, 0);
        content.AsSpan(0, size - version).CopyTo(content.AsSpan(version));
        for (int at = version + random.Next(1000); at < size - 100; at += random.Next(1000, 60_000))
        {
            Encoding.ASCII.GetBytes(random.Next().ToString("x8", null), content.AsSpan(at));
        }

        return content;
    }
}
