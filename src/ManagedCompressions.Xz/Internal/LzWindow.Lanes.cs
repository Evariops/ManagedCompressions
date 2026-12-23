using System;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Xz.Internal;

/// <content>
/// hc4's chains, in one lane or in four. liblzma's have one: the hash table holds the last position of each
/// hash, and each position links to the one before it. A walk then loads a link to know where the next one is,
/// up to 48 times at preset 3, and in a table larger than the caches it waits for each in turn: three quarters
/// of that preset's time. In four lanes the hash table holds the last four positions of each hash, and each
/// position links to the fourth before it. The walk takes the four lanes in turn and so meets the same
/// positions in the same order, with four loads under way instead of one.
/// </content>
internal sealed unsafe partial class LzWindow
{
    private const uint Lanes = 4;

    /// <summary>The input from which the walks take four lanes: 1 MiB of links, half as many bytes as a second level cache holds.</summary>
    private const int FourLanesFrom = 1 << 18;

    /// <summary>The most hashes whose heads are kept: 64 MiB of them, for a dictionary of 8 MiB. Preset 3's take 32 MiB, preset 1's 8.</summary>
    private const uint FourLanesHashes = 1 << 22;

    /// <summary>The last four positions of each hash, the newest first: used past <see cref="FourLanesFrom"/>, in place of the hash table's last part.</summary>
    private uint[] _heads = [];
    private bool _fourLanes;

    /// <summary>The number of lanes, as a type argument of the searches.</summary>
    private interface IChainLanes
    {
        static abstract bool Four { get; }
    }

    private readonly struct OneLane : IChainLanes
    {
        public static bool Four => false;
    }

    private readonly struct FourLanes : IChainLanes
    {
        public static bool Four => true;
    }

    /// <summary>Goes on in four lanes, from the chains so far.</summary>
    private void TakeFourLanes()
    {
        int count = checked((int)((HashMask + 1) * Lanes));
        if (_heads.Length < count)
        {
            _heads = GC.AllocateArray<uint>(count, pinned: true);
        }

        _fourLanes = true;
        uint hashed = (uint)Math.Min(_filled - Avail, CyclicSize - 1);
        if (hashed == 0)
        {
            // The heads are none, or a former stream's: too far, as the hash table's are (Init).
            return;
        }

        uint pos = ReadPos + Offset;
        ReadOnlySpan<uint> hash = _hash.AsSpan((int)Fix4HashSize, (int)HashMask + 1);
        for (int i = 0; i < hash.Length; i++)
        {
            uint at = hash[i];
            for (int lane = 0; lane < Lanes; lane++)
            {
                _heads[(i * (int)Lanes) + lane] = at;
                at = LinkOf(pos, at);
            }
        }

        // From the newest position to the oldest: a link is made of older ones, not rewritten yet.
        for (uint delta = 1; delta <= hashed; delta++)
        {
            uint at = pos - delta;
            for (int lane = 0; lane < Lanes; lane++)
            {
                at = LinkOf(pos, at);
            }

            _son[LinkIndex(delta, CyclicPos, CyclicSize)] = at;
        }
    }

    /// <summary>The position <paramref name="at"/> links to; for one out of the window, zero, which is too.</summary>
    private uint LinkOf(uint pos, uint at) =>
        pos - at < CyclicSize ? _son[LinkIndex(pos - at, CyclicPos, CyclicSize)] : 0;

    /// <summary>Where the link of the position <paramref name="delta"/> back is.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint LinkIndex(uint delta, uint cyclicPos, uint cyclicSize) =>
        cyclicPos - delta + (delta > cyclicPos ? cyclicSize : 0);

    /// <summary>Puts the position at the head of its hash's chain; returns the heads before it, one for each lane.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Vector128<uint> Chain<TLanes>(uint hashValue, uint pos, uint* hash, uint* heads, uint* son)
        where TLanes : struct, IChainLanes
    {
        Bounds.Index((nint)CyclicPos, _son.Length);
        if (TLanes.Four)
        {
            Bounds.Range((nint)(hashValue * Lanes), (nint)Lanes, _heads.Length);
            uint* head = heads + (hashValue * Lanes);
            Vector128<uint> last = Vector128.Load(head);
            Vector128.Shuffle(last, Vector128.Create(0u, 0, 1, 2)).WithElement(0, pos).Store(head);
            son[CyclicPos] = last.GetElement(3);
            return last;
        }

        HashedAt(Fix4HashSize + hashValue);
        uint match = hash[Fix4HashSize + hashValue];
        hash[Fix4HashSize + hashValue] = pos;
        son[CyclicPos] = match;
        return Vector128.CreateScalarUnsafe(match);
    }

    /// <summary>As <see cref="PrefetchNext"/>, for each lane of the next position if it is <paramref name="searched"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PrefetchChains<TLanes>(byte* cur, uint pos, uint* hash, uint* heads, uint* son, bool searched)
        where TLanes : struct, IChainLanes
    {
        if (!TLanes.Four)
        {
            PrefetchNext(cur, pos, hash, son, tree: false);
            return;
        }

        if (!Sse.IsSupported)
        {
            return;
        }

        // SAFETY: as PrefetchNext's.
        Hash4(cur + 2, out _, out _, out uint far);
        Sse.Prefetch0(heads + (far * Lanes));
        if (!searched)
        {
            return;
        }

        Hash4(cur + 1, out _, out _, out uint near);
        Bounds.Range((nint)(near * Lanes), (nint)Lanes, _heads.Length);
        for (uint lane = 0; lane < Lanes; lane++)
        {
            uint delta = pos + 1 - heads[(near * Lanes) + lane];
            if (delta >= CyclicSize)
            {
                break;
            }

            Sse.Prefetch0(son + LinkIndex(delta, CyclicPos + 1, CyclicSize));
            Sse.Prefetch0(cur + 1 - delta);
        }
    }

    /// <summary>The hash chain's matches, <c>hc_find_func</c>, from the lanes' first positions.</summary>
    private LzmaMatch* Hc4Find<TLanes>(uint lenLimit, uint pos, byte* cur, Vector128<uint> last, uint* son, LzmaMatch* matches, uint lenBest)
        where TLanes : struct, IChainLanes
    {
        if (!TLanes.Four)
        {
            return HcFind(lenLimit, pos, cur, last.ToScalar(), son, matches, lenBest);
        }

        uint depth = Depth;
        uint cyclicPos = CyclicPos;
        uint cyclicSize = CyclicSize;
        uint* next = (uint*)&last;
        for (nuint lane = 0; ; lane = (lane + 1) % Lanes)
        {
            uint delta = pos - next[lane];
            if (depth-- == 0 || delta >= cyclicSize)
            {
                return matches;
            }

            // SAFETY: as HcFind's.
            byte* pb = cur - delta;
            uint link = LinkIndex(delta, cyclicPos, cyclicSize);
            Bounds.Index((nint)link, _son.Length);
            next[lane] = son[link];
            if (pb[lenBest] == cur[lenBest] && pb[0] == cur[0])
            {
                uint len = CompareLength(pb, cur, 1, lenLimit);
                if (lenBest < len)
                {
                    lenBest = len;
                    matches->Len = len;
                    matches->Dist = delta - 1;
                    ++matches;
                    if (len == lenLimit)
                    {
                        return matches;
                    }
                }
            }
        }
    }
}
