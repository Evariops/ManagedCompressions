using System;

namespace ManagedCompressions.Fuzz;

/// <summary>
/// An input's content made long enough for the paths that share a content out between threads: libFuzzer's
/// inputs, 64 KiB at most in a pull request's run, never reach them.
/// </summary>
internal static class Stretched
{
    /// <summary>
    /// <paramref name="size"/> bytes of <paramref name="content"/> written end to end, a byte changed in
    /// each copy, a little farther in each: the matches go from copy to copy, and stop at other places.
    /// </summary>
    public static byte[] Create(ReadOnlySpan<byte> content, int size)
    {
        byte[] stretched = new byte[size];
        if (content.IsEmpty)
        {
            return stretched;
        }

        for (int copy = 0, start = 0; start < size; copy++, start += content.Length)
        {
            Span<byte> room = stretched.AsSpan(start);
            content[..Math.Min(content.Length, room.Length)].CopyTo(room);
            int changed = (int)(copy * 7919L % content.Length);
            if (changed < room.Length)
            {
                room[changed] ^= (byte)(copy + 1);
            }
        }

        return stretched;
    }
}
