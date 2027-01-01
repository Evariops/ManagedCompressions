using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace ManagedCompressions.Zlib.Internal;

/// <summary>
/// The prefix codes the compressor writes: the lengths of a minimum-redundancy code for the frequencies of
/// a block, or nearly one at level 1, limited to the longest length DEFLATE allows, and the canonical codes of
/// RFC 1951 for them.
/// </summary>
/// <remarks>
/// <para>
/// The lengths come from Moffat and Katajainen's in-place calculation ("In-Place Calculation of
/// Minimum-Redundancy Codes", WADS 1995), but at level 1 (<see cref="BuildQuickLengths"/>): the weights sorted, a first pass that pairs them into the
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
    /// <summary>The halvings that bring the multiple of <see cref="BuildQuickLengths"/> near the largest.</summary>
    private const int QuickHalvings = 4;

    /// <summary>
    /// The code lengths of the symbols, from their frequencies: 0 for a symbol that does not occur,
    /// <paramref name="maxLength"/> at most.
    /// </summary>
    /// <param name="frequencies">How often each symbol occurs.</param>
    /// <param name="maxLength">The longest length allowed.</param>
    /// <param name="lengths">Where the lengths go, one per frequency.</param>
    /// <param name="bits">The bits the code takes for the frequencies: each frequency times its length.</param>
    /// <returns>How many symbols have a code: 0 when none occurs, 2 at least otherwise.</returns>
    public static int BuildLengths(ReadOnlySpan<int> frequencies, int maxLength, Span<byte> lengths, out long bits)
    {
        bits = 0;
        Debug.Assert(frequencies.Length <= 512 && lengths.Length >= frequencies.Length, "a DEFLATE alphabet");
        lengths[..frequencies.Length].Clear();

        Span<uint> keys = stackalloc uint[frequencies.Length];
        int count = Occurring(frequencies, keys, out int highest);
        if (count == 0)
        {
            return 0;
        }

        if (count == 1)
        {
            int only = (int)(keys[0] & 0x1FF);
            lengths[only] = 1;
            lengths[only == 0 ? 1 : 0] = 1;
            bits = keys[0] >> 9;
            return 2;
        }

        // Sorted, the rarest first, and among equals the lowest symbol first.
        keys = keys[..count];
        SortByFrequency(keys, stackalloc uint[count], highest);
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

        long total = 0;
        for (int i = 0; i < count; i++)
        {
            lengths[(int)(keys[i] & 0x1FF)] = (byte)a[i];
            total += (long)(keys[i] >> 9) * a[i];
        }

        bits = total;
        return count;
    }

    /// <summary>
    /// The same, in a fraction of the time and nearly as short: the lengths come from each symbol's share of the
    /// total rather than from a sort and a tree.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A symbol that is a share <c>p</c> of the block deserves <c>-log2(p)</c> bits. Rounded up, these lengths
    /// always make a code, but one with room left. So they come from a multiple of the shares: the largest,
    /// found by halves, whose lengths still make a code. What room is left then goes to the symbols that the
    /// next multiple would have shortened, and the code is complete.
    /// </para>
    /// <para>
    /// A length is the exponent of the product of two numbers, and the code's room a sum of powers of two,
    /// which is exact: the code is the same on every processor.
    /// </para>
    /// </remarks>
    /// <inheritdoc cref="BuildLengths"/>
    public static int BuildQuickLengths(ReadOnlySpan<int> frequencies, int maxLength, Span<byte> lengths, out long bits)
    {
        Debug.Assert(frequencies.Length < 1 << (maxLength - 1), "half of the code has room for every symbol at the longest length");
        Span<uint> keys = stackalloc uint[frequencies.Length];
        int count = Occurring(frequencies, keys, out _);
        if (count <= 2)
        {
            return BuildLengths(frequencies, maxLength, lengths, out bits);
        }

        // The frequencies as numbers, and zeros up to a whole vector.
        keys = keys[..count];
        Span<Vector256<float>> vectors = stackalloc Vector256<float>[(count + 7) >> 3];
        Span<float> numbers = MemoryMarshal.Cast<Vector256<float>, float>(vectors);
        int total = 0;
        for (int i = 0; i < keys.Length; i++)
        {
            int frequency = (int)(keys[i] >> 9);
            numbers[i] = frequency;
            total += frequency;
        }

        numbers[count..].Clear();

        // The longest length, as a share of the code. The zeros take as much each, for which room is made.
        float least = BitConverter.Int32BitsToSingle((127 - maxLength) << 23);
        float room = 1 + ((numbers.Length - count) * least);

        // Two multiples of the shares, one the double of the other: the first fits, the second does not. Half of
        // the shares always fit, whatever the longest length cuts; and with three symbols, some multiple does not.
        float fits = 1f / total;
        float over = 2 * fits;
        if (Taken(vectors, fits, least) > room)
        {
            over = fits;
            fits *= 0.5f;
        }
        else
        {
            while (Taken(vectors, over, least) <= room)
            {
                fits = over;
                over *= 2;
            }
        }

        for (int i = 0; i < QuickHalvings; i++)
        {
            float middle = (fits + over) * 0.5f;
            if (Taken(vectors, middle, least) > room)
            {
                over = middle;
            }
            else
            {
                fits = middle;
            }
        }

        Span<Vector256<int>> chosenVectors = stackalloc Vector256<int>[vectors.Length];
        Span<int> chosen = MemoryMarshal.Cast<Vector256<int>, int>(chosenVectors)[..count];
        LengthsOf(vectors, fits, least, chosenVectors);
        int full = 1 << maxLength;
        int left = (int)((room - Taken(vectors, fits, least)) * full);
        if (left > 0)
        {
            Span<Vector256<int>> shorterVectors = stackalloc Vector256<int>[vectors.Length];
            Span<int> shorter = MemoryMarshal.Cast<Vector256<int>, int>(shorterVectors)[..count];
            LengthsOf(vectors, over, least, shorterVectors);
            for (int i = 0; i < chosen.Length; i++)
            {
                int cost = full >> chosen[i];
                if (shorter[i] < chosen[i] && cost <= left)
                {
                    chosen[i]--;
                    left -= cost;
                }
            }

            // What is left for none of them goes to the others. It is a multiple of what the longest length
            // takes: as long as there is some, a symbol of that length has room for one bit less.
            while (left > 0)
            {
                for (int i = 0; i < chosen.Length; i++)
                {
                    int cost = full >> chosen[i];
                    if (cost <= left && chosen[i] > 1)
                    {
                        chosen[i]--;
                        left -= cost;
                    }
                }
            }
        }

        lengths[..frequencies.Length].Clear();
        long sum = 0;
        for (int i = 0; i < keys.Length; i++)
        {
            lengths[(int)(keys[i] & 0x1FF)] = (byte)chosen[i];
            sum += (long)(keys[i] >> 9) * chosen[i];
        }

        bits = sum;
        return count;
    }

    /// <summary>
    /// How much of the code the symbols take, as a share of it, with the lengths that <see cref="LengthsOf"/>
    /// gives them: a sum of powers of two of 23 bits at most, which a number of 24 holds exactly.
    /// </summary>
    private static float Taken(ReadOnlySpan<Vector256<float>> frequencies, float multiple, float least)
    {
        Vector256<float> by = Vector256.Create(multiple);
        Vector256<float> longest = Vector256.Create(least);
        Vector256<float> sum = Vector256<float>.Zero;
        foreach (Vector256<float> eight in frequencies)
        {
            sum += Share(eight * by, longest);
        }

        return Vector256.Sum(sum);
    }

    /// <summary>The length of each symbol at a <paramref name="multiple"/> of its frequency: the bits its share of the code takes, rounded up.</summary>
    private static void LengthsOf(ReadOnlySpan<Vector256<float>> frequencies, float multiple, float least, Span<Vector256<int>> lengths)
    {
        Vector256<float> by = Vector256.Create(multiple);
        Vector256<float> longest = Vector256.Create(least);
        for (int i = 0; i < lengths.Length; i++)
        {
            lengths[i] = Vector256.Create(127) - (Share(frequencies[i] * by, longest).AsInt32() >> 23);
        }
    }

    /// <summary>The power of two at or below each share, which its exponent alone is: from <paramref name="least"/> to a half.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Share(Vector256<float> shares, Vector256<float> least) =>
        Vector256.MinNative(Vector256.Create(0.5f), Vector256.MaxNative(least, shares & Vector256.Create(0x7F800000).AsSingle()));

    /// <summary>
    /// The symbols that occur, their frequency above their symbol, in the order of their symbols: how many, and
    /// the <paramref name="highest"/> frequency.
    /// </summary>
    private static int Occurring(ReadOnlySpan<int> frequencies, Span<uint> keys, out int highest)
    {
        // Found eight at a time by a vector compare, as most of a small block's do not occur.
        int count = 0;
        Vector256<int> top = Vector256<int>.Zero;
        int s = 0;
        for (; s + 8 <= frequencies.Length; s += 8)
        {
            Vector256<int> eight = Vector256.Create(frequencies.Slice(s, 8));
            top = Vector256.Max(top, eight);
            uint present = ~Vector256.ExtractMostSignificantBits(Vector256.Equals(eight, Vector256<int>.Zero)) & 0xFF;
            while (present != 0)
            {
                int symbol = s + BitOperations.TrailingZeroCount(present);
                present &= present - 1;
                Debug.Assert(frequencies[symbol] < 1 << 23, "a frequency that leaves the symbol its 9 bits");
                keys[count++] = ((uint)frequencies[symbol] << 9) | (uint)symbol;
            }
        }

        highest = 0;
        for (int i = 0; i < Vector256<int>.Count; i++)
        {
            highest = Math.Max(highest, top[i]);
        }

        for (; s < frequencies.Length; s++)
        {
            if (frequencies[s] != 0)
            {
                keys[count++] = ((uint)frequencies[s] << 9) | (uint)s;
                highest = Math.Max(highest, frequencies[s]);
            }
        }

        return count;
    }

    /// <summary>
    /// The canonical codes of RFC 1951 (3.2.2) for the lengths, bit-reversed: the stream holds a code's
    /// first bit lowest, so that a code is written as its value below the bits already there.
    /// </summary>
    public static void BuildCodes(ReadOnlySpan<byte> lengths, Span<ushort> codes)
    {
        Debug.Assert(lengths.Length <= 512 && codes.Length >= lengths.Length, "a DEFLATE alphabet");
        codes[..lengths.Length].Clear();

        // The symbols that have a code, found sixteen at a time by a vector compare: most of a small
        // block's have none, and counting them all would chain the increments of the count of 0.
        Span<ushort> symbols = stackalloc ushort[lengths.Length];
        Span<int> count = stackalloc int[DecodeTable.MaxCodeLength + 1];
        count.Clear();
        int coded = 0;
        int s = 0;
        for (; s + 16 <= lengths.Length; s += 16)
        {
            uint present = ~Vector128.ExtractMostSignificantBits(Vector128.Equals(Vector128.Create(lengths.Slice(s, 16)), Vector128<byte>.Zero)) & 0xFFFF;
            while (present != 0)
            {
                int symbol = s + BitOperations.TrailingZeroCount(present);
                present &= present - 1;
                symbols[coded++] = (ushort)symbol;
                count[lengths[symbol]]++;
            }
        }

        for (; s < lengths.Length; s++)
        {
            if (lengths[s] != 0)
            {
                symbols[coded++] = (ushort)s;
                count[lengths[s]]++;
            }
        }

        Span<int> next = stackalloc int[DecodeTable.MaxCodeLength + 1];
        int code = 0;
        next[0] = 0;
        for (int length = 1; length <= DecodeTable.MaxCodeLength; length++)
        {
            code = (code + count[length - 1]) << 1;
            next[length] = code;
        }

        // In the order of the symbols, as canonical codes are handed out within a length.
        foreach (ushort symbol in symbols[..coded])
        {
            int length = lengths[symbol];
            codes[symbol] = (ushort)Reverse(next[length]++, length);
        }
    }

    /// <summary>
    /// Sorts <paramref name="keys"/>, in the order of their symbols, by their frequency, the highest
    /// <paramref name="highest"/>: a stable counting sort on each byte of the frequency, the lowest byte
    /// first, so that equal frequencies keep the order of their symbols. It compares nothing: on the
    /// frequencies of a new block, a comparison sort mispredicts a branch at about every other step.
    /// </summary>
    private static void SortByFrequency(Span<uint> keys, Span<uint> spare, int highest)
    {
        Span<int> starts = stackalloc int[256];
        Span<uint> from = keys;
        Span<uint> to = spare;
        for (int shift = 9; ; shift += 8)
        {
            int digits = Math.Min(255, highest >> (shift - 9)) + 1;
            starts[..digits].Clear();
            foreach (uint key in from)
            {
                starts[(int)(key >> shift) & 0xFF]++;
            }

            int sum = 0;
            for (int d = 0; d < digits; d++)
            {
                int c = starts[d];
                starts[d] = sum;
                sum += c;
            }

            foreach (uint key in from)
            {
                to[starts[(int)(key >> shift) & 0xFF]++] = key;
            }

            Span<uint> sorted = to;
            to = from;
            from = sorted;
            if (highest >> (shift - 1) == 0)
            {
                break;
            }
        }

        if (from != keys)
        {
            from.CopyTo(keys);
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
        // left, a node's slot then pointing to its parent. (Chosen without a branch, each choice waits
        // for the one before: slower than the branches it saves.)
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
