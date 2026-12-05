using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.Intrinsics;

namespace ManagedCompressions.Zlib.Internal;

/// <summary>
/// The prefix codes the compressor writes: the lengths of a minimum-redundancy code for the frequencies of
/// a block, limited to the longest length DEFLATE allows, and the canonical codes of RFC 1951 for them.
/// </summary>
/// <remarks>
/// <para>
/// The lengths come from Moffat and Katajainen's in-place calculation ("In-Place Calculation of
/// Minimum-Redundancy Codes", WADS 1995): the weights sorted, a first pass that pairs them into the
/// internal nodes of a Huffman tree, written over the weights, a second that turns the parents into
/// depths, a third that turns the internal depths into the leaves' lengths, the rarest symbols longest.
/// </para>
/// <para>
/// A code longer than the limit is shortened as the JPEG standard does it (ITU-T T.81, annex K.3): the
/// counts of each length are adjusted, two leaves of the longest length at a time moving up while a leaf
/// above moves down, which keeps the code complete; then the rarest symbols take the longest lengths
/// again. The code is then no longer minimal, but close: it happens only for skewed frequencies.
/// </para>
/// <para>
/// Every code built has at least two codes, and is complete: a symbol alone takes a length of one, and
/// another symbol takes the other code of one bit. Any decoder takes a complete code; some refuse an
/// incomplete one.
/// </para>
/// </remarks>
internal static class HuffmanCode
{
    /// <summary>
    /// The code lengths of the symbols, from their frequencies: 0 for a symbol that does not occur,
    /// <paramref name="maxLength"/> at most.
    /// </summary>
    /// <returns>How many symbols have a code: 0 when none occurs, 2 at least otherwise.</returns>
    public static int BuildLengths(ReadOnlySpan<int> frequencies, int maxLength, Span<byte> lengths)
    {
        Debug.Assert(frequencies.Length <= 512 && lengths.Length >= frequencies.Length, "a DEFLATE alphabet");
        lengths[..frequencies.Length].Clear();

        // The symbols that occur, their frequency above their symbol: sorted, the rarest first, and
        // among equals the lowest symbol first.
        // The symbols that occur, found eight at a time by a vector compare: most of a small block's do not.
        Span<uint> keys = stackalloc uint[frequencies.Length];
        int count = 0;
        int s = 0;
        for (; s + 8 <= frequencies.Length; s += 8)
        {
            uint present = ~Vector256.ExtractMostSignificantBits(Vector256.Equals(Vector256.Create(frequencies.Slice(s, 8)), Vector256<int>.Zero)) & 0xFF;
            while (present != 0)
            {
                int symbol = s + BitOperations.TrailingZeroCount(present);
                present &= present - 1;
                Debug.Assert(frequencies[symbol] < 1 << 23, "a frequency that leaves the symbol its 9 bits");
                keys[count++] = ((uint)frequencies[symbol] << 9) | (uint)symbol;
            }
        }

        for (; s < frequencies.Length; s++)
        {
            if (frequencies[s] != 0)
            {
                keys[count++] = ((uint)frequencies[s] << 9) | (uint)s;
            }
        }

        if (count == 0)
        {
            return 0;
        }

        if (count == 1)
        {
            int only = (int)(keys[0] & 0x1FF);
            lengths[only] = 1;
            lengths[only == 0 ? 1 : 0] = 1;
            return 2;
        }

        keys = keys[..count];
        keys.Sort();
        Span<int> a = stackalloc int[count];
        for (int i = 0; i < count; i++)
        {
            a[i] = (int)(keys[i] >> 9);
        }

        MinimumRedundancy(a);
        if (a[0] > maxLength)
        {
            Limit(a, maxLength);
        }

        for (int i = 0; i < count; i++)
        {
            lengths[(int)(keys[i] & 0x1FF)] = (byte)a[i];
        }

        return count;
    }

    /// <summary>
    /// The canonical codes of RFC 1951 (3.2.2) for the lengths, bit-reversed: the stream holds a code's
    /// first bit lowest, so that a code is written as its value below the bits already there.
    /// </summary>
    public static void BuildCodes(ReadOnlySpan<byte> lengths, Span<ushort> codes)
    {
        Span<int> count = stackalloc int[DecodeTable.MaxCodeLength + 1];
        count.Clear();
        foreach (byte length in lengths)
        {
            count[length]++;
        }

        count[0] = 0;
        Span<int> next = stackalloc int[DecodeTable.MaxCodeLength + 1];
        int code = 0;
        next[0] = 0;
        for (int length = 1; length <= DecodeTable.MaxCodeLength; length++)
        {
            code = (code + count[length - 1]) << 1;
            next[length] = code;
        }

        for (int symbol = 0; symbol < lengths.Length; symbol++)
        {
            int length = lengths[symbol];
            codes[symbol] = length == 0 ? (ushort)0 : (ushort)Reverse(next[length]++, length);
        }
    }

    /// <summary>The <paramref name="length"/> low bits of <paramref name="code"/>, in the reverse order.</summary>
    public static int Reverse(int code, int length) => DecodeTable.Reverse(code, length);

    /// <summary>
    /// Moffat and Katajainen's calculation: <paramref name="a"/> holds the weights in ascending order, two
    /// at least, and gets the code lengths of the same symbols, the first the longest.
    /// </summary>
    private static void MinimumRedundancy(Span<int> a)
    {
        int n = a.Length;

        // The internal nodes, left to right: each the sum of the two lightest of the leaves and nodes
        // left, a node's slot then pointing to its parent.
        a[0] += a[1];
        int root = 0;
        int leaf = 2;
        for (int next = 1; next < n - 1; next++)
        {
            if (leaf >= n || a[root] < a[leaf])
            {
                a[next] = a[root];
                a[root++] = next;
            }
            else
            {
                a[next] = a[leaf++];
            }

            if (leaf >= n || (root < next && a[root] < a[leaf]))
            {
                a[next] += a[root];
                a[root++] = next;
            }
            else
            {
                a[next] += a[leaf++];
            }
        }

        // The depth of each internal node, right to left from the root.
        a[n - 2] = 0;
        for (int next = n - 3; next >= 0; next--)
        {
            a[next] = a[a[next]] + 1;
        }

        // The leaves at each depth: the slots a depth's internal nodes leave free below them.
        int available = 1;
        int used = 0;
        int depth = 0;
        int node = n - 2;
        int at = n - 1;
        while (available > 0)
        {
            while (node >= 0 && a[node] == depth)
            {
                used++;
                node--;
            }

            while (available > used)
            {
                a[at--] = depth;
                available--;
            }

            available = 2 * used;
            depth++;
            used = 0;
        }
    }

    /// <summary>
    /// Shortens the lengths to <paramref name="maxLength"/>: the counts of each length adjusted as JPEG's
    /// annex K.3 adjusts them, then handed out again, the longest to the first, the rarest.
    /// </summary>
    private static void Limit(Span<int> a, int maxLength)
    {
        Span<int> count = stackalloc int[32];
        count.Clear();
        int longest = 0;
        foreach (int length in a)
        {
            count[length]++;
            longest = Math.Max(longest, length);
        }

        for (int i = longest; i > maxLength; i--)
        {
            while (count[i] > 0)
            {
                // Two leaves of length i: one moves up to i - 1, where it takes its parent's place,
                // the other below a leaf of the longest length short of i - 1, which becomes their parent.
                int j = i - 2;
                while (count[j] == 0)
                {
                    j--;
                }

                count[i] -= 2;
                count[i - 1]++;
                count[j + 1] += 2;
                count[j]--;
            }
        }

        int at = 0;
        for (int length = maxLength; length >= 1; length--)
        {
            for (int k = 0; k < count[length]; k++)
            {
                a[at++] = length;
            }
        }

        Debug.Assert(at == a.Length, "as many lengths as symbols");
    }
}
