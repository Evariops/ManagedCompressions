using System;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using ManagedCompressions.Internal;
using ManagedCompressions.Zstd.Internal;

namespace ManagedCompressions.Zstd;

/// <summary>The fused sequence loop, as x64 runs it.</summary>
/// <remarks>
/// <para>
/// <see cref="ExecuteSequencesFast"/> keeps its whole state in registers, which Arm64's 31 hold:
/// x64 has 14 for the JIT, which, short of them, spills the states it has just computed and reloads
/// them at the top of the next iteration, putting a store and a load on the chain every sequence waits
/// on. This loop decodes and executes the same sequences, in the same order, with the same results
/// and the same handoff to the careful path, from fewer live values:
/// </para>
/// <list type="bullet">
/// <item>The bitstream is one number, the position of the next bit to read, rather than a reference, a
/// count and a container: each sequence loads its container, the eight bytes that end with that bit's.
/// From 64 unread bits, they lie within the stream.</item>
/// <item>Between sequences live the three next entries, not their states, loaded where the last ones are
/// used up: the careful path takes them as they are (<see cref="SequenceState.Loaded"/>).</item>
/// <item>The states' bits end what a sequence takes. Shifted down to bit 0, they are taken one state after
/// the other, a mask and a shift each, from a value of their own.</item>
/// <item>What a sequence only reads or rarely writes stays in memory: the limits, the sequences left,
/// the second and third repeat offsets. x64 compares with a memory operand at the cost of a register
/// compare.</item>
/// <item>Each test is a compare and a branch of its own, which x64 fuses into one operation: the
/// conditions the Arm64 loop combines with <c>&amp;</c> become, without conditional compares,
/// chains of <c>setcc</c>.</item>
/// </list>
/// </remarks>
public sealed partial class ZstdDecompressor
{
    /// <summary>The lowest bits, as many as the low byte of <paramref name="count"/> says: a raw entry serves as it is.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static nuint LowBits(ulong bits, ulong count) =>
        (nuint)(Bmi2.X64.IsSupported ? Bmi2.X64.ZeroHighBits(bits, count) : bits & ((1UL << (int)count) - 1));

    /// <summary>The next entry of a code, whose state's bits are the lowest of <paramref name="bits"/>, which loses them.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong NextEntry(ref SeqSymbol tables, ulong entry, ulong count, ref ulong bits)
    {
        nuint low = LowBits(bits, count);
        bits >>= (int)count;
        return SeqEntry.Load(ref tables, (nint)(entry >> 48) + (nint)(2 * low));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ExecuteSequencesFastX64(ref SequenceState s, ref byte frameStart, ref byte fastLimit, ref byte litEnd)
    {
        nint pos = (s.Ptr * 8) + 63 - s.Consumed;
        ref byte stream = ref s.Bits;
        ref SeqSymbol tables = ref s.Tables;
        ulong llEntry = SeqEntry.Load(ref tables, s.LiteralLengthState);
        ulong mlEntry = SeqEntry.Load(ref tables, s.MatchLengthState);
        ulong ofEntry = SeqEntry.Load(ref tables, s.OffsetState);
        nuint rep0 = s.Rep0;
        ref byte dst = ref s.Dst;
        ref byte lit = ref s.Lit;

        // Counted down there, but for the last sequence, which the careful path takes.
        s.NbSeq--;
        nint litLength;
        nint matchLength;
        nuint offset;

    Loop:
        if (pos < 64)
        {
            goto General;
        }

        {
            // The bits the sequence takes, all its counts in one sum: those in the entries' low bytes add
            // up there, those in their second bytes in the second. Up to 57, with the seven of the first
            // byte that may be read already, the container holds them all, and libzstd's reload inside a
            // sequence of 31 extra bits or more changes nothing.
            ulong counts = llEntry + mlEntry + ofEntry;
            nint total = (nint)(counts + (counts >> 8));
            if ((byte)total > 57)
            {
                goto General;
            }

            ulong container = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref stream, (pos >> 3) - 7));
            nint bc = ~pos & 7;

            // The states' bits, at the low end: a shift sees only the low six bits of its count.
            ulong bits = container >> (int)-(bc + total);
            pos -= (byte)total;
            if (((llEntry | mlEntry) & 0x1F00) != 0)
            {
                goto Extra;
            }

            if ((ofEntry & 0x1E) == 0)
            {
                nuint raw = SeqEntry.OffsetBase(ofEntry) + ReadBits(container, bc, SeqEntry.OffsetExtraBits(ofEntry));
                offset = ResolveOffsetX64(raw, SeqEntry.LengthBase(llEntry) == 0, ref rep0, ref s);
            }
            else
            {
                offset = SeqEntry.OffsetBase(ofEntry) + ReadBitsFast(container, bc, (nint)ofEntry);
                s.Rep2 = s.Rep1;
                s.Rep1 = rep0;
                rep0 = offset;
            }

            // Each entry's fields, then the next entry in its place: no value more than the registers hold.
            ofEntry = NextEntry(ref tables, ofEntry, ofEntry >> 8, ref bits);
            matchLength = (nint)SeqEntry.LengthBase(mlEntry);
            mlEntry = NextEntry(ref tables, mlEntry, mlEntry, ref bits);
            litLength = (nint)SeqEntry.LengthBase(llEntry);
            llEntry = NextEntry(ref tables, llEntry, llEntry, ref bits);

            // A literal length without extra bits is its code, 0 to 15: one 16-byte copy.
            ref byte matchStart = ref Unsafe.Add(ref dst, litLength);
            if (Unsafe.IsAddressGreaterThan(ref Unsafe.Add(ref matchStart, matchLength), ref fastLimit))
            {
                goto Execute;
            }

            if (Unsafe.IsAddressGreaterThan(ref Unsafe.Add(ref lit, litLength), ref litEnd))
            {
                goto Execute;
            }

            if (offset > (nuint)Unsafe.ByteOffset(ref frameStart, ref matchStart))
            {
                goto Execute;
            }

            // An offset under 16 or a match over 32, by the sign of either difference: one branch. The second
            // sixteen bytes are copied whether the match has them or not, which no processor predicts.
            if (((nint)(offset - 16) | (32 - matchLength)) < 0)
            {
                goto Execute;
            }

            AssertLiteralCopy(ref frameStart, ref fastLimit, ref litEnd, ref dst, ref lit, 16);
            AssertMatchCopy(ref frameStart, ref fastLimit, ref matchStart, ref Unsafe.Subtract(ref matchStart, offset), 32);
            Copy16(ref dst, ref lit);
            Copy16(ref matchStart, ref Unsafe.Subtract(ref matchStart, offset));
            Copy16(ref Unsafe.Add(ref matchStart, 16), ref Unsafe.Add(ref Unsafe.Subtract(ref matchStart, offset), 16));
            dst = ref Unsafe.Add(ref matchStart, matchLength);
            lit = ref Unsafe.Add(ref lit, litLength);
            if (--s.NbSeq != 0)
            {
                goto Loop;
            }

            goto Stop;

        // ---- lengths with extra bits
        Extra:
            {
                nint mlAt = bc + (nint)ofEntry;
                nuint raw = SeqEntry.OffsetBase(ofEntry) + ReadBits(container, bc, (nint)ofEntry);
                matchLength = (nint)SeqEntry.LengthBase(mlEntry) + (nint)ReadBits(container, mlAt, (nint)(mlEntry >> 8));
                litLength = (nint)SeqEntry.LengthBase(llEntry) + (nint)ReadBits(container, mlAt + (nint)(mlEntry >> 8), (nint)(llEntry >> 8));
                if ((ofEntry & 0x1E) != 0)
                {
                    offset = raw;
                    s.Rep2 = s.Rep1;
                    s.Rep1 = rep0;
                    rep0 = raw;
                }
                else
                {
                    offset = ResolveOffsetX64(raw, SeqEntry.LengthBase(llEntry) == 0, ref rep0, ref s);
                }

                ofEntry = NextEntry(ref tables, ofEntry, ofEntry >> 8, ref bits);
                mlEntry = NextEntry(ref tables, mlEntry, mlEntry, ref bits);
                llEntry = NextEntry(ref tables, llEntry, llEntry, ref bits);
                goto Execute;
            }
        }

    // ---- libzstd's ZSTD_decodeSequence in full, its reloads clamped: the stream within eight bytes of
    // its start, or a sequence of more bits than one container holds
    General:
        {
            nint ptr = Math.Max((pos >> 3) - 7, 0);
            nint bc = (ptr * 8) + 63 - pos;
            ulong container = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref stream, ptr));
            nint ofBits = SeqEntry.OffsetExtraBits(ofEntry);
            nint mlBits = SeqEntry.LengthExtraBits(mlEntry);
            nint llBits = SeqEntry.LengthExtraBits(llEntry);
            nuint raw = SeqEntry.OffsetBase(ofEntry) + ReadBits(container, bc, ofBits);
            bc += ofBits;
            if (ofBits > 1)
            {
                offset = raw;
                s.Rep2 = s.Rep1;
                s.Rep1 = rep0;
                rep0 = raw;
            }
            else
            {
                offset = ResolveOffsetX64(raw, SeqEntry.LengthBase(llEntry) == 0, ref rep0, ref s);
            }

            matchLength = (nint)SeqEntry.LengthBase(mlEntry) + (nint)ReadBits(container, bc, mlBits);
            bc += mlBits;
            if (ofBits + mlBits + llBits >= 57 - (SequenceCodes.LiteralLengthMaxLog + SequenceCodes.MatchLengthMaxLog + SequenceCodes.OffsetMaxLog))
            {
                ReloadClamped(ref stream, ref ptr, ref bc, ref container);
            }

            litLength = (nint)SeqEntry.LengthBase(llEntry) + (nint)ReadBits(container, bc, llBits);
            bc += llBits;
            nint llState = 0;
            nint mlState = 0;
            nint ofState = 0;
            NextStates(llEntry, mlEntry, ofEntry, container, ref bc, ref llState, ref mlState, ref ofState);
            llEntry = SeqEntry.Load(ref tables, llState);
            mlEntry = SeqEntry.Load(ref tables, mlState);
            ofEntry = SeqEntry.Load(ref tables, ofState);
            pos = (ptr * 8) + 63 - bc;
        }

    // ---- any sequence, decoded: libzstd's ZSTD_execSequence
    Execute:
        {
            ref byte litAfter = ref Unsafe.Add(ref lit, litLength);
            ref byte matchStart = ref Unsafe.Add(ref dst, litLength);
            ref byte matchEnd = ref Unsafe.Add(ref matchStart, matchLength);
            if (Unsafe.IsAddressGreaterThan(ref matchEnd, ref fastLimit))
            {
                goto Pending;
            }

            if (Unsafe.IsAddressGreaterThan(ref litAfter, ref litEnd))
            {
                goto Pending;
            }

            nuint prefix = (nuint)Unsafe.ByteOffset(ref frameStart, ref matchStart);
            if (offset > prefix)
            {
                // A match that starts in the dictionary and ends there: see ExecuteSequencesFast.
                nuint back = offset - prefix;
                if (back > (nuint)s.HistoryLength)
                {
                    goto Pending;
                }

                if ((nint)back - s.HistoryGuard < matchLength)
                {
                    goto Pending;
                }

                AssertLiteralCopy(ref frameStart, ref fastLimit, ref litEnd, ref dst, ref lit, Wide(litLength, 32));
                AssertHistoryCopy(ref s, ref frameStart, ref fastLimit, ref matchStart, ref Unsafe.Subtract(ref s.HistoryEnd, back), Wide(matchLength, 32));
                WildCopyWide(ref dst, ref lit, litLength);
                WildCopyWide(ref matchStart, ref Unsafe.Subtract(ref s.HistoryEnd, back), matchLength);
            }
            else
            {
                // The literals from their own buffer, then the match 32 bytes at a time when it is 32
                // or more back, else 16 at a time, else as a pattern: a copy of up to 32 bytes is one
                // store, its loop not taken.
                ref byte match = ref Unsafe.Subtract(ref matchStart, offset);

                // With room for them at both ends, 64 bytes of each at once, whatever the lengths: how many
                // steps of 32 they take is a branch no processor predicts.
                if (offset >= 32
                    && !Unsafe.IsAddressGreaterThan(ref Unsafe.Add(ref matchEnd, FirstCopy - WildCopyOverlength), ref fastLimit)
                    && !Unsafe.IsAddressGreaterThan(ref Unsafe.Add(ref litAfter, FirstCopy - LiteralsMargin), ref litEnd))
                {
                    AssertLiteralCopy(ref frameStart, ref fastLimit, ref litEnd, ref dst, ref lit, Math.Max(Wide(litLength, 32), FirstCopy));
                    WildCopyFrom64(ref dst, ref lit, litLength);
                    AssertMatchCopy(ref frameStart, ref fastLimit, ref matchStart, ref match, Math.Max(Wide(matchLength, 32), FirstCopy));
                    WildCopyFrom64(ref matchStart, ref match, matchLength);
                    goto Executed;
                }

                AssertLiteralCopy(ref frameStart, ref fastLimit, ref litEnd, ref dst, ref lit, Wide(litLength, 32));
                WildCopyWide(ref dst, ref lit, litLength);
                if (offset >= 32)
                {
                    AssertMatchCopy(ref frameStart, ref fastLimit, ref matchStart, ref match, Wide(matchLength, 32));
                    WildCopyWide(ref matchStart, ref match, matchLength);
                }
                else if (offset >= 16)
                {
                    AssertMatchCopy(ref frameStart, ref fastLimit, ref matchStart, ref match, Wide(matchLength, 16));
                    WildCopy16(ref matchStart, ref match, matchLength);
                }
                else
                {
                    AssertMatchCopy(ref frameStart, ref fastLimit, ref matchStart, ref match, matchLength + 15);
                    OverlapCopy(ref matchStart, ref match, offset, matchLength);
                }
            }

        Executed:
            dst = ref matchEnd;
            lit = ref litAfter;
            if (--s.NbSeq != 0)
            {
                goto Loop;
            }

            goto Stop;
        }

    Pending:
        s.Pending = true;
        s.LitLength = litLength;
        s.MatchLength = matchLength;
        s.Offset = offset;

    Stop:
        s.Ptr = Math.Max((pos >> 3) - 7, 0);
        s.Consumed = (s.Ptr * 8) + 63 - pos;
        s.Container = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref stream, s.Ptr));
        s.Loaded = true;
        s.LiteralLengthEntry = llEntry;
        s.MatchLengthEntry = mlEntry;
        s.OffsetEntry = ofEntry;
        s.Rep0 = rep0;
        s.Dst = ref dst;
        s.Lit = ref lit;
        s.NbSeq++;
    }

    /// <summary>
    /// Copies <paramref name="length"/> bytes 32 at a time, one block at least, between places 32 or
    /// more apart: writing, and reading, up to 31 past the end, as <see cref="WildCopy32"/>, which it
    /// is where 256-bit vectors are not accelerated. With AVX2, one load and one store a block.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WildCopyWide(ref byte dst, ref byte src, nint length)
    {
        if (!Vector256.IsHardwareAccelerated)
        {
            WildCopy32(ref dst, ref src, length);
            return;
        }

        nint i = 0;
        do
        {
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, i), Unsafe.ReadUnaligned<Vector256<byte>>(ref Unsafe.Add(ref src, i)));
            i += 32;
        }
        while (i < length);
    }

    /// <summary>The bytes <see cref="WildCopyFrom64"/> copies whatever the length.</summary>
    private const int FirstCopy = 64;

    /// <summary>
    /// <see cref="WildCopyWide"/>, <see cref="FirstCopy"/> bytes at least: writing, and reading, as many
    /// from the start, or up to 31 past the end.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WildCopyFrom64(ref byte dst, ref byte src, nint length)
    {
        Unsafe.WriteUnaligned(ref dst, Unsafe.ReadUnaligned<Vector256<byte>>(ref src));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 32), Unsafe.ReadUnaligned<Vector256<byte>>(ref Unsafe.Add(ref src, 32)));
        if (length > FirstCopy)
        {
            WildCopyWide(ref Unsafe.Add(ref dst, FirstCopy), ref Unsafe.Add(ref src, FirstCopy), length - FirstCopy);
        }
    }

    /// <summary>
    /// <see cref="ResolveOffset"/> with the second and third repeat offsets in <paramref name="s"/>,
    /// where the x64 loop keeps them.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static nuint ResolveOffsetX64(nuint raw, bool noLiteral, ref nuint rep0, ref SequenceState s)
    {
        nuint index = raw + (noLiteral ? 1u : 0u);
        if (index == 0)
        {
            return rep0;
        }

        nuint rep1 = s.Rep1;
        nuint offset = index == 1 ? rep1 : index == 2 ? s.Rep2 : rep0 - 1;
        offset = offset == 0 ? nuint.MaxValue : offset;
        if (index != 1)
        {
            s.Rep2 = rep1;
        }

        s.Rep1 = rep0;
        rep0 = offset;
        return offset;
    }
}
