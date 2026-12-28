using System;
using System.Buffers.Binary;
using System.Diagnostics;
using ManagedCompressions.Lz4.Internal;
using static ManagedCompressions.Lz4.Internal.Lz4FrameFormat;

namespace ManagedCompressions.Lz4;

/// <summary>The independent blocks of a frame decoded on several threads.</summary>
public sealed unsafe partial class Lz4FrameDecoder
{
    /// <summary>The content a thread decodes at a time, at least: a tenth of a millisecond's worth.</summary>
    private const int MinGroup = 256 << 10;

    /// <summary>The blocks of a group, at most: as many of the smallest size, 64 KiB, as <see cref="MinGroup"/> holds.</summary>
    private const int MostPerGroup = MinGroup / (64 << 10);

    /// <summary>
    /// Whether a block of the frame decoded on several threads was not where the blocks after it needed it
    /// to end, or was not valid: a frame flushed by its writer, which likely has other short blocks. Its
    /// blocks decode one after the other from there.
    /// </summary>
    private bool _shortBlocks;

    /// <summary>The threads that share the blocks; made by the first call that uses them.</summary>
    private BlockWork? _work;

    /// <summary>For the tests: <see cref="_work"/>, made if it is not yet.</summary>
    internal SharedWork Shared => _work ??= new BlockWork(this);

    /// <summary>
    /// Decodes the blocks next in <paramref name="source"/>, whole in it, into the destination, on several
    /// threads: each where its content goes if those before it are of the frame's block size, which only
    /// the last of a frame that was not flushed is not. The blocks are taken in order, up to the first
    /// that is not valid or that one shorter comes before: that one is left for <see cref="Run"/> to
    /// decode, or to refuse as it does on one thread.
    /// </summary>
    private void DecodeOnThreads(ReadOnlySpan<byte> source, ref int consumed, byte* dst, int capacity, ref int written)
    {
        int perGroup = Math.Max(1, MinGroup / _maxBlockSize);
        while (!_shortBlocks)
        {
            // The content checksum takes a thread of its own when there is room enough for it to.
            int threads = _degree - (_contentChecksum && _verifyContentChecksum && HelperHashes(written, capacity) ? 1 : 0);

            // Blocks for the room left, each a whole block's; a last one in less, when the frame declares
            // content that ends there.
            long room = capacity - written;
            long most = room / _maxBlockSize;
            if (_checkSize && _remaining <= (ulong)room)
            {
                room = (long)_remaining;
                most = (room + _maxBlockSize - 1) / _maxBlockSize;
            }

            if (threads < 2 || most <= perGroup)
            {
                return;
            }

            fixed (byte* src = source)
            {
                BlockWork work = _work ??= new BlockWork(this);
                int blocks = work.Find(src, consumed, source.Length, (int)Math.Min(most, (long)SharedWork.MaxGroups * perGroup), perGroup);
                if (blocks <= perGroup)
                {
                    return;
                }

                int taken = work.Decode(dst, capacity, ref written, room, threads);
                consumed = work.EndOf(taken);
                _shortBlocks = taken != blocks;
            }
        }
    }

    private sealed class BlockWork(Lz4FrameDecoder owner) : SharedWork
    {
        /// <summary>Where each group starts in the source.</summary>
        private readonly int[] _starts = new int[MaxGroups];

        /// <summary>
        /// The blocks' headers, as <see cref="Find"/> read and judged them. They are not read again: a
        /// source another thread changes meanwhile could then declare a block that runs past its end.
        /// </summary>
        private readonly uint[] _headers = new uint[MaxGroups * MostPerGroup];

        /// <summary>
        /// The blocks of each group, once done, up to the first that is not valid, or that is short; and
        /// the content they decoded to.
        /// </summary>
        private readonly int[] _taken = new int[MaxGroups];
        private readonly int[] _sizes = new int[MaxGroups];

        private byte* _src;
        private int _blocks;
        private int _perGroup;
        private byte* _dst;
        private long _room;

        /// <summary>
        /// The blocks the source holds whole from <paramref name="at"/>, in groups of
        /// <paramref name="perGroup"/>, up to <paramref name="most"/>: their number. The end mark, or a
        /// header that is not valid, ends them, and a block stored in less than the block size.
        /// </summary>
        public int Find(byte* src, int at, int length, int most, int perGroup)
        {
            _src = src;
            _perGroup = perGroup;
            _blocks = 0;
            int blockSize = owner._maxBlockSize;
            int checksum = owner._blockChecksum ? ChecksumSize : 0;
            while (_blocks < most && length - at >= BlockHeaderSize)
            {
                uint header = BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(src + at, BlockHeaderSize));
                int size = (int)(header & ~UncompressedFlag);
                if (header == 0 || size > blockSize || length - at - BlockHeaderSize - checksum < size)
                {
                    break;
                }

                if (_blocks % perGroup == 0)
                {
                    _starts[_blocks / perGroup] = at;
                }

                _headers[_blocks++] = header;
                at += BlockHeaderSize + size + checksum;
                if ((header & UncompressedFlag) != 0 && size != blockSize)
                {
                    break;
                }
            }

            return _blocks;
        }

        /// <summary>
        /// Decodes the blocks found into the destination at <paramref name="written"/>, which moves past
        /// the content of those taken, on up to <paramref name="threads"/> threads; none writes past
        /// <paramref name="room"/> bytes. The number of blocks taken: every one, unless one is not valid
        /// or a short one comes before another.
        /// </summary>
        public int Decode(byte* dst, int capacity, ref int written, long room, int threads)
        {
            _dst = dst + written;
            _room = room;
            int groups = (_blocks + _perGroup - 1) / _perGroup;
            int taken = 0;
            try
            {
                Open(groups, Math.Min(threads, groups) - 1);
                for (int group = 0; group < groups;)
                {
                    if (!IsDone(group))
                    {
                        if (RunNext())
                        {
                            continue;
                        }

                        WaitFor(group);
                    }

                    int size = _sizes[group];
                    if (size > 0)
                    {
                        owner._hashedInPlace = 0;
                        owner.ProducedInPlace(dst, written, size, capacity);
                        written += size;
                    }

                    taken += _taken[group++];
                    if (size != (long)_perGroup * owner._maxBlockSize)
                    {
                        break;
                    }
                }
            }
            finally
            {
                Close();
            }

            return taken;
        }

        /// <summary>Where the first <paramref name="blocks"/> blocks of those found end in the source.</summary>
        public int EndOf(int blocks)
        {
            // From the start of the group that holds the last of them.
            int group = Math.Max(blocks - 1, 0) / _perGroup;
            int at = _starts[group];
            int checksum = owner._blockChecksum ? ChecksumSize : 0;
            for (int block = group * _perGroup; block < blocks; block++)
            {
                at += BlockHeaderSize + (int)(_headers[block] & ~UncompressedFlag) + checksum;
            }

            return at;
        }

        protected override void Work(int worker, int group)
        {
            int blockSize = owner._maxBlockSize;
            int at = _starts[group];
            int first = group * _perGroup;
            int count = Math.Min(_perGroup, _blocks - first);
            long start = (long)first * blockSize;
            int taken = 0;
            int written = 0;
            while (taken < count)
            {
                uint header = _headers[first + taken];
                int size = (int)(header & ~UncompressedFlag);
                byte* block = _src + at + BlockHeaderSize;
                if (owner._blockChecksum
                    && owner._verifyBlockChecksums
                    && Xxh32.HashToUInt32(new ReadOnlySpan<byte>(block, size)) != BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(block + size, ChecksumSize)))
                {
                    break;
                }

                int capacity = (int)Math.Min(blockSize, _room - start - written);
                Debug.Assert(capacity > 0, "a block found has room for its content");
                int decoded;
                if ((header & UncompressedFlag) == 0)
                {
                    decoded = owner.DecodeIndependent(block, size, _dst + start + written, capacity);
                }
                else if (size <= capacity)
                {
                    Buffer.MemoryCopy(block, _dst + start + written, capacity, size);
                    decoded = size;
                }
                else
                {
                    decoded = -1;
                }

                if (decoded < 0)
                {
                    break;
                }

                taken++;
                written += decoded;
                at += BlockHeaderSize + size + (owner._blockChecksum ? ChecksumSize : 0);
                if (decoded != blockSize)
                {
                    break;
                }
            }

            _taken[group] = taken;
            _sizes[group] = written;
        }
    }
}
