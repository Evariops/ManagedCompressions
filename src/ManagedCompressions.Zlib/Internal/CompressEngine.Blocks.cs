using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using ManagedCompressions.Internal;
using static ManagedCompressions.Zlib.Internal.DecodeTable;

namespace ManagedCompressions.Zlib.Internal;

/// <summary>A block's three forms, their exact sizes, and the writing of the shortest.</summary>
internal sealed unsafe partial class CompressEngine
{
    /// <summary>The most bytes a stored block holds.</summary>
    private const int MaxStored = 65535;

    /// <summary>The code lengths of the fixed literal/length code (RFC 1951, 3.2.6), and its codes.</summary>
    private static readonly byte[] FixedLiteralLengths = FixedLengths(288, 0);
    private static readonly ushort[] FixedLiteralCodes = Codes(FixedLiteralLengths);

    /// <summary>The fixed distance code: 5 bits for each of the 30 distances.</summary>
    private static readonly byte[] FixedDistanceLengths = FixedLengths(30, 5);
    private static readonly ushort[] FixedDistanceCodes = Codes(FixedDistanceLengths);

    /// <summary>The most code lengths a dynamic block's header holds: those of 286 literals and lengths, and of 30 distances.</summary>
    private const int MaxCodeLengths = 286 + 30;

    /// <summary>The length symbol of each length minus 3, as an index past 257.</summary>
    private static readonly byte[] LengthSymbols = BuildLengthSymbols();

    /// <summary>
    /// Writes the block of the symbols gathered, whose input is the <paramref name="length"/> bytes at
    /// <paramref name="data"/>: dynamic, fixed or stored, whichever is the shortest, the fixed codes
    /// alone among the first two with <see cref="ZlibStrategy.Fixed"/>. False when it does not fit.
    /// </summary>
    private bool WriteBlock(ref BitOutput o, byte* data, int length, bool final)
    {
        Span<int> literalFrequencies = stackalloc int[286];
        Span<int> distanceFrequencies = stackalloc int[30];
        CountLiterals(_literals.AsSpan(0, _literalCount), literalFrequencies);
        literalFrequencies[256..].Clear();
        distanceFrequencies.Clear();
        literalFrequencies[256] = 1;
        CountMatches(literalFrequencies[257..], distanceFrequencies);

        long extraBits = ExtraBits(literalFrequencies[257..], distanceFrequencies);
        long fixedBits = 3 + extraBits + FixedCost(literalFrequencies);
        long storedBits = StoredBits(o.Count, length);

        Span<byte> literalLengths = stackalloc byte[286];
        Span<byte> distanceLengths = stackalloc byte[30];
        Span<ushort> tokens = stackalloc ushort[MaxCodeLengths + 2];
        Span<byte> codeLengthLengths = stackalloc byte[CodeLengthSymbols];
        ReadOnlySpan<byte> order = CodeLengthOrder;
        int literalCount = 0;
        int distanceCount = 0;
        int tokenCount = 0;
        int codeLengthCount = 0;
        long dynamicBits = long.MaxValue;
        if (Strategy != ZlibStrategy.Fixed)
        {
            BuildLengths(literalFrequencies, MaxCodeLength, literalLengths, out long literalBits);
            if (BuildLengths(distanceFrequencies, MaxCodeLength, distanceLengths, out long distanceBits) == 0)
            {
                // No match: a distance code all the same, of two codes, complete as every decoder takes it.
                distanceLengths[0] = 1;
                distanceLengths[1] = 1;
            }

            // The dynamic header: the code lengths, run-length coded with the code length code.
            literalCount = 258 + literalLengths[257..].LastIndexOfAnyExcept((byte)0);
            distanceCount = 1 + distanceLengths.LastIndexOfAnyExcept((byte)0);
            Span<int> codeLengthFrequencies = stackalloc int[CodeLengthSymbols];
            tokenCount = RunLengths(literalLengths[..literalCount], distanceLengths[..distanceCount], tokens, codeLengthFrequencies, out int tokenExtraBits);
            BuildLengths(codeLengthFrequencies, 7, codeLengthLengths, out long tokenBits);
            codeLengthCount = CodeLengthSymbols;
            while (codeLengthCount > 4 && codeLengthLengths[order[codeLengthCount - 1]] == 0)
            {
                codeLengthCount--;
            }

            long headerBits = 5 + 5 + 4 + (3 * codeLengthCount) + tokenBits + tokenExtraBits;
            dynamicBits = 3 + headerBits + extraBits + literalBits + distanceBits;
        }

        if (storedBits <= dynamicBits && storedBits <= fixedBits)
        {
            return WriteStored(ref o, data, length, final);
        }

        bool dynamic = dynamicBits < fixedBits;
        long bits = dynamic ? dynamicBits : fixedBits;
        if (o.End - o.Next < (o.Count + bits + 7) >> 3)
        {
            return false;
        }

        Put(ref o, (final ? 1u : 0u) | (dynamic ? 2u << 1 : 1u << 1), 3);
        if (!dynamic)
        {
            WriteSymbols(ref o, FixedLiteralLengths, FixedLiteralCodes, FixedDistanceLengths, FixedDistanceCodes);
            return true;
        }

        Put(ref o, (uint)(literalCount - 257) | ((uint)(distanceCount - 1) << 5) | ((uint)(codeLengthCount - 4) << 10), 14);
        WriteCodeLengths(ref o, codeLengthLengths, codeLengthCount, tokens[..tokenCount]);
        Span<ushort> literalCodes = stackalloc ushort[286];
        Span<ushort> distanceCodes = stackalloc ushort[30];
        HuffmanCode.BuildCodes(literalLengths, literalCodes);
        HuffmanCode.BuildCodes(distanceLengths, distanceCodes);
        WriteSymbols(ref o, literalLengths, literalCodes, distanceLengths, distanceCodes);
        return true;
    }

    /// <summary>The 256 literals' codes, each with its length in each byte from bit 32.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CombineLiterals(ReadOnlySpan<byte> lengths, ReadOnlySpan<ushort> codes, ulong* literal)
    {
        // By halves where that is the width of a vector: .NET shuffles a wider one there a byte at a time.
        if (!Vector256.IsHardwareAccelerated)
        {
            Vector128<byte> firstFour = Vector128.Create((byte)0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3);
            Vector128<byte> lastFour = Vector128.Create((byte)4, 4, 4, 4, 5, 5, 5, 5, 6, 6, 6, 6, 7, 7, 7, 7);
            for (int v = 0; v < 256; v += 8)
            {
                Vector128<ushort> eightCodes = Vector128.Create(codes.Slice(v, 8));
                Vector128<byte> eightLengths = Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(lengths.Slice(v, 8))).AsByte();
                CombineFour(Vector128.WidenLower(eightCodes), Vector128.Shuffle(eightLengths, firstFour).AsUInt32(), literal + v);
                CombineFour(Vector128.WidenUpper(eightCodes), Vector128.Shuffle(eightLengths, lastFour).AsUInt32(), literal + v + 4);
            }

            return;
        }

        Vector256<byte> fourTimes = Vector256.Create((byte)0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 20, 20, 20, 20, 21, 21, 21, 21, 22, 22, 22, 22, 23, 23, 23, 23);
        for (int v = 0; v < 256; v += 8)
        {
            Vector256<uint> wideCodes = Vector256.WidenLower(Vector128.Create(codes.Slice(v, 8)).ToVector256Unsafe());
            Vector256<byte> eight = Vector256.Create(BinaryPrimitives.ReadUInt64LittleEndian(lengths.Slice(v, 8))).AsByte();
            Vector256<uint> wideLengths = Vector256.Shuffle(eight, fourTimes).AsUInt32();
            (Vector256.WidenLower(wideCodes) | (Vector256.WidenLower(wideLengths) << 32)).Store(literal + v);
            (Vector256.WidenUpper(wideCodes) | (Vector256.WidenUpper(wideLengths) << 32)).Store(literal + v + 4);
        }
    }

    /// <summary>Four of <see cref="CombineLiterals"/>'s.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CombineFour(Vector128<uint> codes, Vector128<uint> lengths, ulong* literal)
    {
        (Vector128.WidenLower(codes) | (Vector128.WidenLower(lengths) << 32)).Store(literal);
        (Vector128.WidenUpper(codes) | (Vector128.WidenUpper(lengths) << 32)).Store(literal + 2);
    }

    /// <summary>The lengths of a code: those of the fewest bits, or nearly those at level 1.</summary>
    private int BuildLengths(ReadOnlySpan<int> frequencies, int maxLength, Span<byte> lengths, out long bits) =>
        Config.Quick ? HuffmanCode.BuildQuickLengths(frequencies, maxLength, lengths, out bits) : HuffmanCode.BuildLengths(frequencies, maxLength, lengths, out bits);

    /// <summary>
    /// The end of a dynamic block's header: the lengths of the code length code, <paramref name="count"/> of
    /// them, and the code lengths of the block, as the <paramref name="tokens"/> of <see cref="RunLengths"/>.
    /// </summary>
    private static void WriteCodeLengths(ref BitOutput o, ReadOnlySpan<byte> codeLengthLengths, int count, ReadOnlySpan<ushort> tokens)
    {
        // Three bits each, 57 at most.
        ReadOnlySpan<byte> order = CodeLengthOrder;
        ulong all = 0;
        for (int i = 0; i < count; i++)
        {
            all |= (ulong)codeLengthLengths[order[i]] << (3 * i);
        }

        o.Write((uint)all, Math.Min(3 * count, 32));
        o.Write(all >> 32, Math.Max((3 * count) - 32, 0));

        // Each symbol's code, its length from bit 16, and from bit 24 the bits it takes with its extra ones.
        Span<ushort> codes = stackalloc ushort[CodeLengthSymbols];
        HuffmanCode.BuildCodes(codeLengthLengths, codes);
        ReadOnlySpan<byte> extra = CodeLengthExtra;
        uint* entries = stackalloc uint[32];
        for (int i = 0; i < codes.Length; i++)
        {
            entries[i] = codes[i] | ((uint)codeLengthLengths[i] << 16) | ((uint)(codeLengthLengths[i] + extra[i]) << 24);
        }

        // A token takes 14 bits at most: four in a write.
        for (; tokens.Length >= 4; tokens = tokens[4..])
        {
            ulong value = 0;
            int bits = 0;
            for (int i = 0; i < 4; i++)
            {
                uint entry = entries[tokens[i] & 0x1F];
                value |= TokenCode(tokens[i], entry) << bits;
                bits += (int)(entry >> 24);
            }

            o.Write(value, bits);
        }

        foreach (ushort token in tokens)
        {
            uint entry = entries[token & 0x1F];
            o.Write(TokenCode(token, entry), (int)(entry >> 24));
        }
    }

    /// <summary>The code of a token and its extra bits above, from its symbol's entry (<see cref="WriteCodeLengths"/>).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong TokenCode(ushort token, uint entry) => (ushort)entry | ((ulong)(uint)(token >> 5) << (byte)(entry >> 16));

    /// <summary>
    /// The block's symbols, then its end, with the codes given: a literal's code, or a length's code and
    /// extra bits then its distance's, each written at once below the bits already there.
    /// </summary>
    private void WriteSymbols(ref BitOutput output, ReadOnlySpan<byte> literalLengths, ReadOnlySpan<ushort> literalCodes, ReadOnlySpan<byte> distanceLengths, ReadOnlySpan<ushort> distanceCodes)
    {
        // Each length minus 3: its code, its extra bits above, and their count, for the block.
        uint* lengthCodes = stackalloc uint[256];
        for (int symbol = 0; symbol < 29; symbol++)
        {
            int codeLength = literalLengths[257 + symbol];
            if (codeLength == 0)
            {
                // Not in the block.
                continue;
            }

            uint code = literalCodes[257 + symbol];
            uint bitCount = (uint)(codeLength + LengthExtra[symbol]);
            int first = LengthBase[symbol] - 3;
            int last = symbol == 27 ? 254 : symbol == 28 ? 255 : LengthBase[symbol + 1] - 4;
            for (int v = first; v <= last; v++)
            {
                lengthCodes[v] = ((code | ((uint)(v - first) << codeLength)) << 5) | bitCount;
            }
        }

        // Each literal's code, and its length in each byte from bit 32 (Three): eight at a time, as a small
        // block takes most of its time to set up.
        ulong* literal = stackalloc ulong[256];
        CombineLiterals(literalLengths, literalCodes, literal);

        uint* distance = stackalloc uint[30];
        for (int s = 0; s < 30; s++)
        {
            distance[s] = ((uint)distanceCodes[s] << 5) | distanceLengths[s];
        }

        byte* run = Pointer(_literals);
        byte* literalsEnd = run + _literalCount;
        ulong* match = Pointer(_matches);
        ulong* matchEnd = match + _matchCount;

        // In locals, which the JIT keeps in registers.
        BitOutput o = output;
        byte* next = o.Next;
        ulong bits = o.Bits;
        int count = o.Count;
        for (; match < matchEnd; match++)
        {
            ulong m = *match;
            nint left = (nint)(m >> 32);

            // SAFETY: a literal takes 15 bits at most, a match 48, and each write stores eight bytes from the
            // first that is not whole: with this room, all of them fit. The last matches go the way below.
            if (o.End - next < (2 * left) + 24)
            {
                break;
            }

            // The literals before the match: three at a time, then those that remain, none to three, in one
            // write whatever their number, which no processor predicts.
            ulong value;
            uint sums;
            int length;
            for (; left > 3; left -= 3)
            {
                value = Three(literal, run, out sums);
                length = (int)(sums >> 24);
                bits |= value << count;
                count += length;
                Unsafe.WriteUnaligned(next, bits);
                next += count >> 3;
                bits >>= count & 56;
                count &= 7;
                run += 3;
            }

            value = Three(literal, run, out sums);
            length = (byte)((ulong)sums >> (int)(8 * left));
            bits |= (value & ((1UL << length) - 1)) << count;
            count += length;
            Unsafe.WriteUnaligned(next, bits);
            next += count >> 3;
            bits >>= count & 56;
            count &= 7;
            run += left;

            value = MatchCode(m, lengthCodes, distance, out length);
            bits |= value << count;
            count += length;
            Unsafe.WriteUnaligned(next, bits);
            next += count >> 3;
            bits >>= count & 56;
            count &= 7;
        }

        o.Next = next;
        o.Bits = bits;
        o.Count = count;
        for (; match < matchEnd; match++)
        {
            byte* runEnd = run + (int)(*match >> 32);
            WriteLiterals(ref o, run, runEnd, literal);
            run = runEnd;
            ulong value = MatchCode(*match, lengthCodes, distance, out int length);
            o.Write(value, length);
        }

        WriteLiterals(ref o, run, literalsEnd, literal);

        // The end of the block.
        Put(ref o, (uint)(literalCodes[256]), literalLengths[256]);
        output = o;
    }

    /// <summary>
    /// The codes of the next three literals, one above the other, 45 bits at most; and, in the bytes of
    /// <paramref name="sums"/>, the bits that none, one, two and three of them take. The block's literals
    /// have room past the last for those read in vain.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Three(ulong* codes, byte* run, out uint sums)
    {
        ulong first = codes[run[0]];
        ulong second = codes[run[1]];
        ulong third = codes[run[2]];
        ulong lengths = ((first >> 32) << 8) + ((second >> 32) << 16) + ((third >> 32) << 24);
        sums = (uint)lengths;
        return (uint)first | ((ulong)(uint)second << (int)(first >> 56)) | ((ulong)(uint)third << (int)(lengths >> 16));
    }

    /// <summary>
    /// The code of a match (<see cref="Gathered.Match"/>): its length's and its extra bits, its distance's and
    /// its own; and the <paramref name="count"/> of its bits, 48 at most.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong MatchCode(ulong match, uint* lengthCodes, uint* distanceCodes, out int count)
    {
        uint entry = lengthCodes[(byte)match];
        count = (int)(entry & 0x1F);

        uint distance = (uint)match >> 8;
        uint code = distanceCodes[DistanceSymbolOf(distance, out int extraCount)];
        int codeLength = (int)(code & 0x1F);
        ulong value = (entry >> 5) | (((code >> 5) | ((ulong)(distance & ((1u << extraCount) - 1)) << codeLength)) << count);
        count += codeLength + extraCount;
        return value;
    }

    /// <summary>The codes of the literals from <paramref name="run"/> to <paramref name="end"/>, three to a write.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteLiterals(ref BitOutput o, byte* run, byte* end, ulong* codes)
    {
        for (; end - run >= 3; run += 3)
        {
            ulong value = Three(codes, run, out uint sums);
            o.Write(value, (int)(sums >> 24));
        }

        for (; run < end; run++)
        {
            ulong code = codes[*run];
            o.Write((uint)code, (int)(code >> 56));
        }
    }

    /// <summary>
    /// How often each byte occurs in <paramref name="literals"/>, in four tables, a literal's by its place
    /// modulo 4, so that a byte repeated does not wait on its own count.
    /// </summary>
    private static void CountLiterals(ReadOnlySpan<byte> literals, Span<int> frequencies)
    {
        uint* counts = stackalloc uint[4 * 256];
        new Span<uint>(counts, 4 * 256).Clear();
        fixed (byte* start = literals)
        {
            byte* p = start;
            byte* end = start + literals.Length;
            for (; end - p >= 8; p += 8)
            {
                ulong eight = Unsafe.ReadUnaligned<ulong>(p);
                counts[(byte)eight]++;
                counts[256 + (byte)(eight >> 8)]++;
                counts[512 + (byte)(eight >> 16)]++;
                counts[768 + (byte)(eight >> 24)]++;
                counts[(byte)(eight >> 32)]++;
                counts[256 + (byte)(eight >> 40)]++;
                counts[512 + (byte)(eight >> 48)]++;
                counts[768 + (eight >> 56)]++;
            }

            for (; p < end; p++)
            {
                counts[*p]++;
            }
        }

        for (int b = 0; b < 256; b += Vector128<int>.Count)
        {
            Vector128<uint> sum = Vector128.Load(counts + b) + Vector128.Load(counts + 256 + b) + Vector128.Load(counts + 512 + b) + Vector128.Load(counts + 768 + b);
            sum.AsInt32().CopyTo(frequencies[b..]);
        }
    }

    /// <summary>How often each length symbol and each distance symbol occurs in the block's matches.</summary>
    /// <remarks>In two tables, one match in the one and the next in the other, so that a symbol repeated does not wait on its own count.</remarks>
    private void CountMatches(Span<int> lengths, Span<int> distances)
    {
        uint* counts = stackalloc uint[4 * 32];
        new Span<uint>(counts, 4 * 32).Clear();
        fixed (byte* symbols = LengthSymbols)
        {
            ulong* match = Pointer(_matches);
            ulong* end = match + _matchCount;
            for (; end - match >= 2; match += 2)
            {
                Count(match[0], symbols, counts);
                Count(match[1], symbols, counts + 64);
            }

            if (match < end)
            {
                Count(*match, symbols, counts);
            }
        }

        for (int i = 0; i < lengths.Length; i++)
        {
            lengths[i] = (int)(counts[i] + counts[64 + i]);
        }

        for (int i = 0; i < distances.Length; i++)
        {
            distances[i] = (int)(counts[32 + i] + counts[96 + i]);
        }
    }

    /// <summary>One more of a match's length symbol, and of its distance's 32 counts after.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Count(ulong match, byte* lengthSymbols, uint* counts)
    {
        int distance = DistanceSymbolOf((uint)match >> 8, out _);
        Bounds.Index(distance, 30);
        counts[lengthSymbols[(byte)match]]++;
        counts[32 + distance]++;
    }

    /// <summary>Writes <paramref name="count"/> bits, below 32, then the whole bytes they complete, each checked against the end.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Put(ref BitOutput o, uint value, int count)
    {
        o.Bits |= (ulong)value << o.Count;
        o.Count += count;
        while (o.Count >= 8)
        {
            Invariant.Require(o.Next < o.End);
            *o.Next++ = (byte)o.Bits;
            o.Bits >>= 8;
            o.Count -= 8;
        }
    }

    /// <summary>
    /// The <paramref name="length"/> bytes at <paramref name="data"/> as stored blocks of 65,535 bytes at
    /// most, the last one final when <paramref name="final"/> is; one empty block for no bytes. False when
    /// they do not fit.
    /// </summary>
    private static bool WriteStored(ref BitOutput o, byte* data, int length, bool final)
    {
        if (o.End - o.Next < (StoredBits(o.Count, length) + o.Count + 7) >> 3)
        {
            return false;
        }

        do
        {
            int chunk = Math.Min(length, MaxStored);
            length -= chunk;
            Put(ref o, final && length == 0 ? 1u : 0u, 3);
            o.Align();
            o.Next[0] = (byte)chunk;
            o.Next[1] = (byte)(chunk >> 8);
            o.Next[2] = (byte)~chunk;
            o.Next[3] = (byte)(~chunk >> 8);
            new ReadOnlySpan<byte>(data, chunk).CopyTo(new Span<byte>(o.Next + 4, chunk));
            o.Next += 4 + chunk;
            data += chunk;
        }
        while (length > 0);

        return true;
    }

    /// <summary>The bits stored blocks of <paramref name="length"/> bytes take, after <paramref name="count"/> bits of a byte begun.</summary>
    private static long StoredBits(int count, int length)
    {
        // In a long: a length near int.MaxValue would overflow the sum, and count one block for 32,768.
        long chunks = Math.Max(1, (length + (long)MaxStored - 1) / MaxStored);

        // The first block's header, then the bits to the byte boundary; then LEN, NLEN and the bytes;
        // each block after starts at a boundary: its header and its padding take a byte.
        long first = 3 + ((8 - ((count + 3) & 7)) & 7);
        return first + (8L * (chunks - 1)) + (32L * chunks) + (8L * length);
    }

    /// <summary>The extra bits that follow each code length symbol: 2 after 16, 3 after 17, 7 after 18.</summary>
    private static ReadOnlySpan<byte> CodeLengthExtra => [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 2, 3, 7];

    /// <summary>
    /// The bits the fixed codes take for the block's symbols (RFC 1951, 3.2.6): 8 bits for the literals 0 to
    /// 143, 9 for 144 to 255, 7 for the end of the block and the lengths up to 279, 8 for the others; 5
    /// for each distance. How many literals and matches there are is known: only those that take a bit more
    /// are summed.
    /// </summary>
    private long FixedCost(ReadOnlySpan<int> literalFrequencies) =>
        (8L * _literalCount) + Sum(literalFrequencies[144..256]) + 7 + ((7L + 5) * _matchCount) + Sum(literalFrequencies[280..]);

    /// <summary>The sum of the frequencies, eight at a time: a block's are below 2^16 each, their sum below 2^31.</summary>
    private static int Sum(ReadOnlySpan<int> values)
    {
        Vector256<int> sum = Vector256<int>.Zero;
        int i = 0;
        for (; i + Vector256<int>.Count <= values.Length; i += Vector256<int>.Count)
        {
            sum += Vector256.Create(values.Slice(i, Vector256<int>.Count));
        }

        int total = Vector256.Sum(sum);
        for (; i < values.Length; i++)
        {
            total += values[i];
        }

        return total;
    }

    /// <summary>The extra bits of the lengths and distances, whatever the codes.</summary>
    private static long ExtraBits(ReadOnlySpan<int> lengthFrequencies, ReadOnlySpan<int> distanceFrequencies)
    {
        // Eight at a time: the lengths but the last five, and the distances from the seventh.
        Vector256<int> sum = Vector256<int>.Zero;
        for (int i = 0; i < 24; i += Vector256<int>.Count)
        {
            sum += Vector256.Create(lengthFrequencies.Slice(i, 8)) * Widened(LengthExtra.Slice(i, 8));
            sum += Vector256.Create(distanceFrequencies.Slice(6 + i, 8)) * Widened(DistanceExtra.Slice(6 + i, 8));
        }

        long bits = Vector256.Sum(sum) + distanceFrequencies[4] + distanceFrequencies[5];
        for (int i = 24; i < 29; i++)
        {
            bits += (long)lengthFrequencies[i] * LengthExtra[i];
        }

        return bits;
    }

    /// <summary>Eight numbers of a byte each.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Widened(ReadOnlySpan<byte> eight) =>
        Vector256.WidenLower(Vector128.WidenLower(Vector128.CreateScalarUnsafe(BinaryPrimitives.ReadUInt64LittleEndian(eight)).AsByte()).ToVector256Unsafe()).AsInt32();

    /// <summary>
    /// The code lengths of both codes, one after the other, run-length coded as RFC 1951 (3.2.7) allows: runs of
    /// zeros as 17 (3 to 10) and 18 (11 to 138), a length repeated after itself as 16 (3 to 6 more). A token
    /// holds its symbol in its low 5 bits and its extra value above; the frequencies of the symbols are
    /// counted, and the extra bits of the tokens added up in <paramref name="extraBits"/>.
    /// </summary>
    private static int RunLengths(ReadOnlySpan<byte> literalLengths, ReadOnlySpan<byte> distanceLengths, Span<ushort> tokens, Span<int> frequencies, out int extraBits)
    {
        // Between two bytes that are no length, a run starts where a length is not the one before: found 32 at
        // a time, up to the byte after the last.
        const byte None = 0xFF;
        int end = literalLengths.Length + distanceLengths.Length;
        byte* lengths = stackalloc byte[1 + MaxCodeLengths + Vector256<byte>.Count];
        *lengths++ = None;
        literalLengths.CopyTo(new Span<byte>(lengths, MaxCodeLengths));
        distanceLengths.CopyTo(new Span<byte>(lengths + literalLengths.Length, MaxCodeLengths - literalLengths.Length));
        lengths[end] = None;

        Bounds.Range(0, end + 2, tokens.Length);
        frequencies.Clear();
        int extra = 0;
        int start = 0;
        fixed (ushort* first = tokens)
        {
            ushort* token = first;
            for (int at = 0; ; at += Vector256<byte>.Count)
            {
                Bounds.Range(1 + at, Vector256<byte>.Count, 1 + MaxCodeLengths + Vector256<byte>.Count);
                uint starts = ~Vector256.Equals(Vector256.Load(lengths + at), Vector256.Load(lengths + at - 1)).ExtractMostSignificantBits();
                if (at == 0)
                {
                    // The first run's own.
                    starts &= ~1u;
                }

                for (; starts != 0; starts &= starts - 1)
                {
                    int next = at + BitOperations.TrailingZeroCount(starts);
                    int run = next - start;
                    byte length = lengths[start];
                    start = next;
                    if (length == 0)
                    {
                        while (run >= 11)
                        {
                            int n = Math.Min(run, 138);
                            *token++ = (ushort)(18 | ((n - 11) << 5));
                            frequencies[18]++;
                            extra += 7;
                            run -= n;
                        }

                        if (run >= 3)
                        {
                            *token++ = (ushort)(17 | ((run - 3) << 5));
                            frequencies[17]++;
                            extra += 3;
                            run = 0;
                        }
                    }
                    else
                    {
                        *token++ = length;
                        frequencies[length]++;
                        run--;
                        while (run >= 3)
                        {
                            int n = Math.Min(run, 6);
                            *token++ = (ushort)(16 | ((n - 3) << 5));
                            frequencies[16]++;
                            extra += 2;
                            run -= n;
                        }
                    }

                    // None, one or two more: written in any case, for how many is not to be foreseen.
                    token[0] = length;
                    token[1] = length;
                    token += run;
                    frequencies[length] += run;
                    if (next == end)
                    {
                        extraBits = extra;
                        return (int)(token - first);
                    }
                }
            }
        }
    }

    private static byte[] FixedLengths(int count, int length)
    {
        byte[] lengths = new byte[count];
        if (length != 0)
        {
            lengths.AsSpan().Fill((byte)length);
            return lengths;
        }

        lengths.AsSpan(0, 144).Fill(8);
        lengths.AsSpan(144, 112).Fill(9);
        lengths.AsSpan(256, 24).Fill(7);
        lengths.AsSpan(280, 8).Fill(8);
        return lengths;
    }

    private static ushort[] Codes(byte[] lengths)
    {
        ushort[] codes = new ushort[lengths.Length];
        HuffmanCode.BuildCodes(lengths, codes);
        return codes;
    }

    private static byte[] BuildLengthSymbols()
    {
        byte[] symbols = new byte[256];
        for (int symbol = 0; symbol < 29; symbol++)
        {
            int first = LengthBase[symbol] - 3;
            int last = symbol == 28 ? 255 : LengthBase[symbol + 1] - 4;
            for (int v = first; v <= last; v++)
            {
                symbols[v] = (byte)symbol;
            }
        }

        // 258 has a code of its own, 285, rather than 284's last extra value.
        symbols[255] = 28;
        return symbols;
    }
}
