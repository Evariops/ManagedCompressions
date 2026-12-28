using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Lz4.Internal;

/// <summary>
/// The decoder of the LZ4 block format: a fast loop while both ends have room for its wide copies,
/// then a careful loop for the last bytes.
/// </summary>
/// <remarks>
/// <para>
/// The fast loop decodes a sequence at a time while the source has 18 bytes left and the output 46.
/// A sequence of fewer than 15 literals and a match of at most 18 bytes, nearly every one, takes
/// one test of the token, one copy of sixteen literals, and three words for the match, or a vector
/// shuffled to the period when the match is closer than eight bytes. A longer run reads its length
/// and copies sixty-four bytes at once, whatever its length: most are of 64 bytes or less, and how many
/// steps of 32 they would take is a branch no processor predicts. One that would come too close to
/// either end leaves the fast loop where its sequence starts, and the careful loop, which copies
/// exactly, takes it.
/// </para>
/// <para>
/// The fast loop runs twice: over the output's first 64 KiB, where an offset may reach before the
/// start and every one is checked; then past them, where no offset can, and only zero is refused.
/// </para>
/// <para>
/// For a frame's content checksum, the fast loop also takes the XXH32 stripes of the content it has
/// written (<see cref="DecodeHashing"/>): an instance of its own, the loop of every other decode
/// compiled without them.
/// </para>
/// <para>
/// Every read stays within the source and every write within the destination, whatever the source
/// holds. A block is refused, as -1, when a literal or a match runs past either end, when an offset
/// is zero or reaches before the start, or when the source ends anywhere but after a sequence's literals.
/// </para>
/// <para>
/// <see cref="DecodePartial"/>, which stops once the destination is full, differs in the careful loop
/// alone: the fast loop ends <see cref="OutputMargin"/> before the destination's end, whatever the
/// source goes on with.
/// </para>
/// </remarks>
internal static unsafe class Lz4Decoder
{
    private const int MinMatch = 4;

    /// <summary>
    /// The source the fast loop keeps from a sequence's token on: the sixteen literals read at once end at
    /// the 17th byte, the offset past 14 at the 17th too, and a match's first length byte is the 18th.
    /// </summary>
    private const int InputMargin = 18;

    /// <summary>The output the fast loop keeps past a sequence's start: 14 literals, and the 32 bytes a short match may write.</summary>
    private const int OutputMargin = 46;

    /// <summary>What a long run's copy, 32 bytes a step, keeps past it at both ends.</summary>
    private const int CopyMargin = 32;

    /// <summary>The bytes of a long run copied at once, whatever its length.</summary>
    private const int FirstCopy = 64;

    /// <summary>Past this much output, no offset reaches before the start.</summary>
    private const int MaxOffset = 65535;

    /// <summary>The content <see cref="DecodeHashing"/> takes at once: four XXH32 stripes.</summary>
    private const int HashBatch = 64;

    /// <summary>How far behind the sequence's start the content <see cref="DecodeHashing"/> takes ends, at the least.</summary>
    private const int HashLag = 32;

    /// <summary>Decodes a whole block; the bytes written, or -1 when the block is corrupt or does not fit.</summary>
    public static nint Decode(byte* source, nint sourceLength, byte* destination, nint capacity) =>
        Decode<NoHistory, NoHash, WholeBlock>(source, sourceLength, destination, capacity, destination, null, 0, ref Unsafe.NullRef<Stripes>());

    /// <summary>
    /// Decodes a block until <paramref name="capacity"/> bytes are written or the source ends, as
    /// <c>LZ4_decompress_safe_partial</c> does: nothing past the sequence that fills the destination is
    /// read. The bytes written, or -1 when what was read is corrupt. A source cut inside a sequence's
    /// literals, after them, or in the offset that follows gives the bytes before the cut.
    /// </summary>
    public static nint DecodePartial(byte* source, nint sourceLength, byte* destination, nint capacity) =>
        Decode<NoHistory, NoHash, FirstBytes>(source, sourceLength, destination, capacity, destination, null, 0, ref Unsafe.NullRef<Stripes>());

    /// <summary>
    /// Decodes a whole block whose matches may reach back to <paramref name="prefixStart"/>, contiguous
    /// with the output, as <see cref="Decode(byte*, nint, byte*, nint, byte*, byte*, nint)"/> without an
    /// external history, and takes the XXH32 stripes of the content as it writes it, from
    /// <paramref name="destination"/> on: four stripes of sixteen bytes at the start of a sequence of the
    /// fast loop, when the content written before it holds them and 32 bytes more, into
    /// <paramref name="accumulators"/> (<see cref="Xxh32.Round(Vector128{uint}, Vector128{uint})"/>).
    /// The bytes written, or -1 as <see cref="Decode(byte*, nint, byte*, nint)"/>;
    /// <paramref name="hashed"/>, the bytes the stripes took, a multiple of sixteen and at most the bytes
    /// written: the caller hashes the rest.
    /// </summary>
    /// <remarks>
    /// The hash's multiplications, which the sequences' loads, stores and branches leave idle, run beside
    /// them rather than in a pass of their own after the block. The content is not read again, and the
    /// block is decoded and judged as by <see cref="Decode(byte*, nint, byte*, nint, byte*, byte*, nint)"/>.
    /// </remarks>
    public static nint DecodeHashing(byte* source, nint sourceLength, byte* destination, nint capacity, byte* prefixStart, ref Vector128<uint> accumulators, out nint hashed)
    {
        Debug.Assert(prefixStart <= destination, "a history before the output");
        Stripes stripes = new() { Accumulators = accumulators, Next = destination };
        nint written = Decode<NoHistory, Hashing, WholeBlock>(source, sourceLength, destination, capacity, prefixStart, null, 0, ref stripes);
        accumulators = stripes.Accumulators;
        hashed = (nint)(stripes.Next - destination);
        return written;
    }

    /// <summary>The XXH32 stripes <see cref="DecodeHashing"/> takes: the four accumulators, a lane each, and the first byte not taken.</summary>
    private struct Stripes
    {
        public Vector128<uint> Accumulators;
        public byte* Next;
    }

    /// <summary>
    /// Decodes a whole block whose matches may reach into the content before it, as
    /// <c>LZ4_decompress_safe_usingDict</c> does: the bytes from <paramref name="prefixStart"/> to
    /// <paramref name="destination"/>, contiguous with the output, and before them the
    /// <paramref name="extLength"/> bytes at <paramref name="ext"/>, elsewhere. The bytes written, or -1
    /// when the block is corrupt, reaches before that history, or does not fit.
    /// </summary>
    public static nint Decode(byte* source, nint sourceLength, byte* destination, nint capacity, byte* prefixStart, byte* ext, nint extLength)
    {
        Debug.Assert(prefixStart <= destination && extLength >= 0, "a history before the output");
        return extLength == 0
            ? Decode<NoHistory, NoHash, WholeBlock>(source, sourceLength, destination, capacity, prefixStart, null, 0, ref Unsafe.NullRef<Stripes>())
            : Decode<External, NoHash, WholeBlock>(source, sourceLength, destination, capacity, prefixStart, ext, extLength, ref Unsafe.NullRef<Stripes>());
    }

    /// <summary>
    /// The block's sequences; with <typeparamref name="THash"/>, its XXH32 stripes into
    /// <paramref name="stripes"/>, which is otherwise a null reference, never read; and with
    /// <typeparamref name="TExtent"/>, all of them or those that fill the destination. Not inlined: the
    /// fast loop needs every register, and lost some to the frame decoder around it.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static nint Decode<THistory, THash, TExtent>(byte* source, nint sourceLength, byte* destination, nint capacity, byte* prefixStart, byte* ext, nint extLength, ref Stripes stripes)
        where THistory : struct, IHistory
        where THash : struct, IHash
        where TExtent : struct, IExtent
    {
        if (capacity == 0)
        {
            if (TExtent.Partial)
            {
                // Full before the first byte: nothing is read.
                return 0;
            }

            // An empty block is a lone token of no literal; its match length bits, which no match reads,
            // are free, as they are when there is room (and as in lz4 since 1.12.0).
            return sourceLength == 1 && *source >> 4 == 0 ? 0 : -1;
        }

        if (sourceLength == 0)
        {
            return -1;
        }

        byte* ip = source;
        byte* iend = source + sourceLength;
        byte* op = destination;
        byte* oend = destination + capacity;
        byte* extEnd = ext + extLength;

        if (sourceLength > InputMargin && capacity > OutputMargin)
        {
            byte* ipLimit = iend - InputMargin;
            byte* opLimit = oend - OutputMargin;

            // Past 64 KiB after the prefix's start, no offset reaches before it: nor into the external part.
            byte* farStart = prefixStart + MaxOffset + 1;
            if (op < farStart && !FastLoop<NearStart, THistory, THash>(ref ip, ref op, ipLimit, farStart < opLimit ? farStart : opLimit, prefixStart, iend, oend, extEnd, extLength, ref stripes))
            {
                return -1;
            }

            if (op >= farStart && !FarLoop<THash>(ref ip, ref op, ipLimit, opLimit, prefixStart, iend, oend, ref stripes))
            {
                return -1;
            }
        }

        return Careful<THistory, TExtent>(ip, iend, op, oend, destination, prefixStart, extEnd, extLength);
    }

    /// <summary>
    /// <see cref="FastLoop"/> past 64 KiB of output, in a method of its own: the JIT compiles a method for
    /// what its first calls did, and those of a process that starts with blocks of 64 KiB or less never
    /// come here. Inside <see cref="Decode{THistory, THash, TExtent}"/>, this loop was then compiled as code that
    /// does not run, and larger blocks decoded at two thirds of their speed for as long as the process ran.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool FarLoop<THash>(ref byte* ipRef, ref byte* opRef, byte* ipLimit, byte* opStop, byte* lowLimit, byte* iend, byte* oend, ref Stripes stripes)
        where THash : struct, IHash =>
        FastLoop<FarFromStart, NoHistory, THash>(ref ipRef, ref opRef, ipLimit, opStop, lowLimit, iend, oend, null, 0, ref stripes);

    private interface IOffsetCheck
    {
        /// <summary>Whether an offset may reach before the output's start.</summary>
        static abstract bool NearStart { get; }
    }

    private struct NearStart : IOffsetCheck
    {
        static bool IOffsetCheck.NearStart => true;
    }

    private struct FarFromStart : IOffsetCheck
    {
        static bool IOffsetCheck.NearStart => false;
    }

    /// <summary>Whether a match may start in a history apart from the output, before its prefix.</summary>
    private interface IHistory
    {
        static abstract bool External { get; }
    }

    private struct NoHistory : IHistory
    {
        static bool IHistory.External => false;
    }

    private struct External : IHistory
    {
        static bool IHistory.External => true;
    }

    /// <summary>Whether the fast loop takes the content's XXH32 stripes as it goes (<see cref="DecodeHashing"/>).</summary>
    private interface IHash
    {
        static abstract bool Enabled { get; }
    }

    private struct NoHash : IHash
    {
        static bool IHash.Enabled => false;
    }

    private struct Hashing : IHash
    {
        static bool IHash.Enabled => true;
    }

    /// <summary>Whether the careful loop stops once the destination is full (<see cref="DecodePartial"/>), or reads the block to its end.</summary>
    private interface IExtent
    {
        static abstract bool Partial { get; }
    }

    private struct WholeBlock : IExtent
    {
        static bool IExtent.Partial => false;
    }

    private struct FirstBytes : IExtent
    {
        static bool IExtent.Partial => true;
    }

    /// <summary>
    /// Sequences while the source has more than <see cref="InputMargin"/> bytes and the output reaches
    /// no further than <paramref name="opStop"/>. Leaves <paramref name="ipRef"/> and
    /// <paramref name="opRef"/> at the start of the next sequence; false when the block is corrupt.
    /// A match may reach back to <paramref name="lowLimit"/>, and, with an external history, into the
    /// <paramref name="extLength"/> bytes before <paramref name="extEnd"/>. With
    /// <typeparamref name="THash"/>, four stripes of the content into <paramref name="stripes"/> at the
    /// start of a sequence, when the bytes written before it hold them and <see cref="HashLag"/> more.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool FastLoop<TCheck, THistory, THash>(ref byte* ipRef, ref byte* opRef, byte* ipLimit, byte* opStop, byte* lowLimit, byte* iend, byte* oend, byte* extEnd, nint extLength, ref Stripes stripes)
        where TCheck : struct, IOffsetCheck
        where THistory : struct, IHistory
        where THash : struct, IHash
    {
        byte* destination = lowLimit;
        byte* ip = ipRef;
        byte* op = opRef;
        Vector128<uint> accumulators = THash.Enabled ? stripes.Accumulators : default;
        byte* hashed = THash.Enabled ? stripes.Next : null;
        while (ip <= ipLimit && op <= opStop)
        {
            // The margins every unchecked access below relies on (asserted in the Debug build).
            Debug.Assert(ip + InputMargin <= iend && op + OutputMargin <= oend, "a sequence starts within both margins");
            if (THash.Enabled && (nuint)(op - hashed) >= HashBatch + HashLag)
            {
                // Four stripes at a time, 32 bytes or more behind op. A load across the stores of the
                // last sequences, whose copies overlap, cannot take its bytes from them, most likely, and
                // waits until they reach the cache; and one test for 64 bytes guesses better than one for
                // each stripe where sequences are short (text, some 8 bytes each). NDJSON at 30 bytes a
                // sequence, then Silesia's dickens and x-ray, in frames of 256 KiB (JIT, Ryzen 9 7950X,
                // MB/s): hashed after the block 4,500, 3,680, 7,120; up to two stripes a sequence right
                // behind op 5,690 on NDJSON, 64 bytes behind 6,330, 3,180, 8,130; four stripes 32 bytes
                // behind 6,320, 4,140, 9,150. With two more multiplications in the chain, as slow as
                // Intel's (10 cycles, against 3 here), four stripes decode no file of Silesia slower than
                // hashing after the block, where a stripe at each sequence taken without a branch, which
                // wins on text here, loses 10 % on reymont.
                // SAFETY: the 64 bytes lie in the content written before the sequence, which is final:
                // nothing writes below op again.
                Bounds.Within(hashed, HashBatch, destination, op);
                accumulators = Xxh32.Round(accumulators, Vector128.Load(hashed).AsUInt32());
                accumulators = Xxh32.Round(accumulators, Vector128.Load(hashed + 16).AsUInt32());
                accumulators = Xxh32.Round(accumulators, Vector128.Load(hashed + 32).AsUInt32());
                accumulators = Xxh32.Round(accumulators, Vector128.Load(hashed + 48).AsUInt32());
                hashed += HashBatch;
            }

            // The next token's address is the one chain from sequence to sequence: the token's load,
            // a shift, one add to ip + 3, which does not wait on the load. afterToken is used twice,
            // so the JIT keeps it rather than folding the 3 into an add after the shift.
            byte* sequence = ip;
            byte* sequenceOutput = op;
            byte* afterToken = ip + 3;
            nuint token = *ip;
            nuint literals = token >> 4;
            nuint length = token & 15;
            nuint offset;
            byte* match;
            if (literals == 15)
            {
                goto LongLiterals;
            }

            Debug.Assert(afterToken - 2 + 16 <= iend && op + 16 <= oend, "the literals' wide copy stays in both buffers");
            Copy16(op, afterToken - 2);
            ip = afterToken + literals;
            op += literals;

        Offset:
            offset = Unsafe.ReadUnaligned<ushort>(ip - 2);
            match = op - offset;
            if (length == 15)
            {
                goto LongMatch;
            }

            length += MinMatch;
            if (offset >= 8 && (!TCheck.NearStart || match >= destination))
            {
                Debug.Assert(match >= destination && op + 18 <= oend, "the short match lies in the output, its copy within it");
                // Three words, each read after the one before it is written.
                Unsafe.WriteUnaligned(op, Unsafe.ReadUnaligned<ulong>(match));
                Unsafe.WriteUnaligned(op + 8, Unsafe.ReadUnaligned<ulong>(match + 8));
                Unsafe.WriteUnaligned(op + 16, Unsafe.ReadUnaligned<ushort>(match + 16));
                op += length;
                continue;
            }

            if (TCheck.NearStart ? offset - 1 >= (nuint)(op - destination) : offset == 0)
            {
                if (THistory.External && offset - 1 < (nuint)(op - destination) + (nuint)extLength)
                {
                    // A match from the external history: rare, copied exactly.
                    Debug.Assert(op + length <= oend, "the short match fits in the output");
                    op = CopyFromExternal(op, offset, length, destination, extEnd);
                    continue;
                }

                return false;
            }

            // The pattern's stores end 32 bytes past op at most: a second one, from op + step (12 to 16),
            // only when the match is longer than the step, and a match here is 18 bytes at most. Both
            // ways in leave that room: the short literals and the long ones, 32 bytes before the output's
            // end at the least.
            Debug.Assert(match >= destination && length <= 18 && op + 32 <= oend, "the short pattern lies in the output, its stores within it");
            RepeatPattern(op, match, op + length, offset);
            op += length;
            continue;

        LongLiterals:
            // The first byte of the length, within the source's margin, is nearly always the only one.
            Debug.Assert(sequence + 1 < iend, "the literals' length starts in the source");
            ip = sequence + 2;
            literals = sequence[1];
            if (literals == byte.MaxValue && !ReadLength(ref ip, iend - 15, ref literals))
            {
                // A length that runs too close to the end, or past any block's: the careful loop takes
                // the sequence again and judges it, so that a block is read or refused wherever it lies.
                ip = sequence;
                break;
            }

            // Room for the wild copy past the literals, then the offset, at both ends.
            literals += 15;
            if (literals + CopyMargin > (nuint)(iend - ip) || literals + CopyMargin > (nuint)(oend - op))
            {
                ip = sequence;
                break;
            }

            Debug.Assert(ip + literals + CopyMargin <= iend && op + literals + CopyMargin <= oend, "the long literals' wide copy stays in both buffers");
            if (literals + FirstCopy <= (nuint)(iend - ip) && literals + FirstCopy <= (nuint)(oend - op))
            {
                Vector256.Store(Vector256.Load(ip), op);
                Vector256.Store(Vector256.Load(ip + 32), op + 32);
                if (literals > FirstCopy)
                {
                    WildCopy32(op + FirstCopy, ip + FirstCopy, op + literals);
                }
            }
            else
            {
                WildCopy32(op, ip, op + literals);
            }

            ip += literals + 2;
            op += literals;
            goto Offset;

        LongMatch:
            // As for the literals: the first byte is within the source, past their margin or their copy's.
            Debug.Assert(ip < iend, "the match's length starts in the source");
            length = *ip++;
            if (length == byte.MaxValue && !ReadLength(ref ip, iend - 4, ref length))
            {
                // As for the literals: the careful loop takes the sequence again, literals included.
                ip = sequence;
                op = sequenceOutput;
                break;
            }

            length += 15 + MinMatch;
            if (length + CopyMargin > (nuint)(oend - op))
            {
                // Up to the end: the careful loop takes the sequence again, literals included.
                ip = sequence;
                op = sequenceOutput;
                break;
            }

            if (TCheck.NearStart ? offset - 1 >= (nuint)(op - destination) : offset == 0)
            {
                if (THistory.External && offset - 1 < (nuint)(op - destination) + (nuint)extLength)
                {
                    Debug.Assert(op + length <= oend, "the long match fits in the output");
                    op = CopyFromExternal(op, offset, length, destination, extEnd);
                    continue;
                }

                return false;
            }

            Debug.Assert(match >= destination && op + length + CopyMargin <= oend, "the long match lies in the output, its wide copy within it");
            if (offset >= 16)
            {
                if (length + FirstCopy <= (nuint)(oend - op))
                {
                    // Sixteen bytes at a time, each read after the ones before it are written.
                    Copy16(op, match);
                    Copy16(op + 16, match + 16);
                    Copy16(op + 32, match + 32);
                    Copy16(op + 48, match + 48);
                    if (length > FirstCopy)
                    {
                        WildCopy32(op + FirstCopy, match + FirstCopy, op + length);
                    }
                }
                else
                {
                    WildCopy32(op, match, op + length);
                }
            }
            else
            {
                RepeatPattern(op, match, op + length, offset);
            }

            op += length;
        }

        ipRef = ip;
        opRef = op;
        if (THash.Enabled)
        {
            stripes.Accumulators = accumulators;
            stripes.Next = hashed;
        }

        return true;
    }

    /// <summary>
    /// The careful loop: sequences copied exactly, every length checked against both ends. A match may
    /// reach back to <paramref name="lowLimit"/>, and, with an external history, into it. A partial
    /// decode cuts the literals and the match that would pass the destination's end, and stops there.
    /// </summary>
    private static nint Careful<THistory, TExtent>(byte* ip, byte* iend, byte* op, byte* oend, byte* destination, byte* lowLimit, byte* extEnd, nint extLength)
        where THistory : struct, IHistory
        where TExtent : struct, IExtent
    {
        // SAFETY: every length is checked against both ends before its copy, which the assertions restate.
        while (true)
        {
            if (TExtent.Partial && op == oend)
            {
                // Filled by a match.
                return (nint)(op - destination);
            }

            if (ip >= iend)
            {
                return -1;
            }

            uint token = *ip++;
            nuint length = token >> 4;
            if (length == 15 && !ReadLength(ref ip, iend, ref length))
            {
                return -1;
            }

            if (TExtent.Partial)
            {
                length = Math.Min(length, Math.Min((nuint)(iend - ip), (nuint)(oend - op)));
            }

            if (length > (nuint)(iend - ip) || length > (nuint)(oend - op))
            {
                return -1;
            }

            if (length <= 16 && (nuint)(iend - ip) >= 16 && (nuint)(oend - op) >= 16)
            {
                Bounds.Before(ip, 16, iend);
                Bounds.Within(op, 16, destination, oend);
                Copy16(op, ip);
            }
            else
            {
                Bounds.Before(ip, (nint)length, iend);
                Bounds.Within(op, (nint)length, destination, oend);
                Buffer.MemoryCopy(ip, op, length, length);
            }

            ip += length;
            op += length;
            if (ip == iend)
            {
                // The last sequence: literals and no match.
                return (nint)(op - destination);
            }

            if (TExtent.Partial && (op == oend || iend - ip <= 2))
            {
                // Filled by the literals: what follows, more of the block or not, is not read. Or a source
                // cut before the end of a match, where lz4 stops too.
                return (nint)(op - destination);
            }

            if (iend - ip < 2)
            {
                return -1;
            }

            Bounds.Before(ip, sizeof(ushort), iend);
            nuint offset = Unsafe.ReadUnaligned<ushort>(ip);
            ip += 2;
            length = token & 15;
            if (length == 15 && !ReadLength(ref ip, iend, ref length))
            {
                return -1;
            }

            length += MinMatch;
            if (TExtent.Partial)
            {
                length = Math.Min(length, (nuint)(oend - op));
            }

            if (length > (nuint)(oend - op))
            {
                return -1;
            }

            if (offset - 1 >= (nuint)(op - lowLimit))
            {
                if (THistory.External && offset - 1 < (nuint)(op - lowLimit) + (nuint)extLength)
                {
                    op = CopyFromExternal(op, offset, length, lowLimit, extEnd);
                    continue;
                }

                return -1;
            }

            byte* match = op - offset;
            byte* end = op + length;
            if (offset >= 8 && (nuint)(oend - end) >= 8)
            {
                Bounds.Within(op, (nint)length + 7, destination, oend);
                Bounds.Within(match, (nint)length + 7, lowLimit, oend);
                do
                {
                    Unsafe.WriteUnaligned(op, Unsafe.ReadUnaligned<ulong>(match));
                    op += 8;
                    match += 8;
                }
                while (op < end);
            }
            else
            {
                Bounds.Within(op, (nint)length, destination, oend);
                Bounds.Within(match, (nint)length, lowLimit, oend);
                while (op < end)
                {
                    *op++ = *match++;
                }
            }

            op = end;
        }
    }

    /// <summary>
    /// A match of <paramref name="length"/> bytes at <paramref name="offset"/> that starts in the external
    /// history, before <paramref name="lowLimit"/>, and may run on into the prefix and the output:
    /// <c>LZ4_copyExtDictMatch</c>. Exact, no byte written past the match; the caller checked that the
    /// match fits and starts within the history.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte* CopyFromExternal(byte* op, nuint offset, nuint length, byte* lowLimit, byte* extEnd)
    {
        // The match's distance into the external history, back from its end.
        nuint inExternal = offset - (nuint)(op - lowLimit);
        byte* from = extEnd - inExternal;
        if (length <= inExternal)
        {
            Buffer.MemoryCopy(from, op, length, length);
            return op + length;
        }

        Buffer.MemoryCopy(from, op, inExternal, inExternal);
        op += inExternal;
        length -= inExternal;

        // The rest from the prefix's start, which the copy may overtake: then a byte at a time.
        byte* match = lowLimit;
        if (length <= (nuint)(op - match))
        {
            Buffer.MemoryCopy(match, op, length, length);
            return op + length;
        }

        byte* end = op + length;
        while (op < end)
        {
            *op++ = *match++;
        }

        return op;
    }

    /// <summary>
    /// An extended length: bytes of 255 continue it, the first byte below 255 ends it. False when it
    /// reads at or past <paramref name="limit"/>, or when it would overflow.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ReadLength(ref byte* ip, byte* limit, ref nuint length)
    {
        // SAFETY: each byte is read below the limit, checked first.
        byte* p = ip;
        nuint s;
        do
        {
            if (p >= limit)
            {
                return false;
            }

            s = *p++;
            length += s;
        }
        while (s == 255);

        // In 32 bits, past some 16 million bytes of 255 the sum wraps around and could read as a short
        // length: a length past half the address space is no block's, and takes 8.4 million of them at
        // most. In 64 bits the condition is a constant, and the check is not compiled.
        if (sizeof(nuint) == 4 && p - ip > int.MaxValue / 255)
        {
            return false;
        }

        ip = p;

        // A length past half the address space is no block's.
        return (nint)length >= 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Copy16(byte* destination, byte* source) => Vector128.Store(Vector128.Load(source), destination);

    /// <summary>Copies from <paramref name="source"/> until <paramref name="end"/>, thirty-two bytes a step, up to 31 bytes past it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WildCopy32(byte* destination, byte* source, byte* end)
    {
        do
        {
            // Each half read after the one before it is written: a source sixteen bytes behind
            // reads what the step itself wrote.
            Copy16(destination, source);
            Copy16(destination + 16, source + 16);
            destination += 32;
            source += 32;
        }
        while (destination < end);
    }

    /// <summary>
    /// A match closer than sixteen bytes, a pattern of <paramref name="offset"/> bytes repeated until
    /// <paramref name="end"/>, up to sixteen bytes past it: the pattern read once and spread to a
    /// vector, stored as many times as needed, each store advancing a whole number of periods.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RepeatPattern(byte* op, byte* match, byte* end, nuint offset)
    {
        if (AdvSimd.Arm64.IsSupported || Ssse3.IsSupported)
        {
            Bounds.Range((nint)offset * 16, 16, PatternIndexes.Length);
            Bounds.Index((nint)offset, PatternSteps.Length);
            Vector128<byte> indexes = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(PatternIndexes), offset * 16);
            Vector128<byte> source = Vector128.Load(match);
            Vector128<byte> pattern = AdvSimd.Arm64.IsSupported
                ? AdvSimd.Arm64.VectorTableLookup(source, indexes)
                : Ssse3.Shuffle(source, indexes);
            nuint step = Unsafe.Add(ref MemoryMarshal.GetReference(PatternSteps), offset);
            do
            {
                Vector128.Store(pattern, op);
                op += step;
            }
            while (op < end);

            return;
        }

        while (op < end)
        {
            *op++ = *match++;
        }
    }

    /// <summary>For each offset below 16, the indexes that spread its pattern over sixteen bytes: i % offset.</summary>
    private static ReadOnlySpan<byte> PatternIndexes =>
    [
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1,
        0, 1, 2, 0, 1, 2, 0, 1, 2, 0, 1, 2, 0, 1, 2, 0,
        0, 1, 2, 3, 0, 1, 2, 3, 0, 1, 2, 3, 0, 1, 2, 3,
        0, 1, 2, 3, 4, 0, 1, 2, 3, 4, 0, 1, 2, 3, 4, 0,
        0, 1, 2, 3, 4, 5, 0, 1, 2, 3, 4, 5, 0, 1, 2, 3,
        0, 1, 2, 3, 4, 5, 6, 0, 1, 2, 3, 4, 5, 6, 0, 1,
        0, 1, 2, 3, 4, 5, 6, 7, 0, 1, 2, 3, 4, 5, 6, 7,
        0, 1, 2, 3, 4, 5, 6, 7, 8, 0, 1, 2, 3, 4, 5, 6,
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 0, 1, 2, 3, 4, 5,
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 0, 1, 2, 3, 4,
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 0, 1, 2, 3,
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 0, 1, 2,
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 0, 1,
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 0,
    ];

    /// <summary>For each offset below 16, the most whole periods that fit in sixteen bytes.</summary>
    private static ReadOnlySpan<byte> PatternSteps => [16, 16, 16, 15, 16, 15, 12, 14, 16, 9, 10, 11, 12, 13, 14, 15];
}
