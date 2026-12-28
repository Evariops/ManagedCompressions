using System;
using System.Diagnostics;
using ManagedCompressions.Lz4.Internal;

namespace ManagedCompressions.Lz4;

/// <summary>The independent blocks of a frame compressed on several threads: the bytes of one.</summary>
public sealed unsafe partial class Lz4FrameCompressor
{
    /// <summary>
    /// The content a thread takes at a time at the fast levels, half a millisecond's worth; the others,
    /// ten times as slow or more, take a block of 64 KiB.
    /// </summary>
    private const int FastGroup = 256 << 10;

    /// <summary>The threads that share the blocks; made by the first frame that uses them.</summary>
    private BlockWork? _work;

    /// <summary>For the tests: <see cref="_work"/>, made if it is not yet.</summary>
    internal SharedWork Shared => _work ??= new BlockWork(this);

    /// <summary>The content of a group: whole blocks.</summary>
    private int GroupSize(Lz4BlockSize blockSize) =>
        Math.Max(Lz4FrameFormat.BlockSize((int)blockSize), _options.Level < 2 ? FastGroup : 0);

    /// <summary>
    /// The threads to share <paramref name="length"/> bytes of independent blocks with: 0 when there is
    /// only one group, or when the content checksum takes the one other thread there is.
    /// </summary>
    private int Helpers(int length, Lz4BlockSize blockSize, int degree)
    {
        int groups = (int)(((long)length + GroupSize(blockSize) - 1) / GroupSize(blockSize));
        return groups < 2 ? 0 : Math.Min(degree - (_options.ContentChecksum ? 1 : 0), groups) - 1;
    }

    /// <summary>
    /// The blocks of the <paramref name="length"/> bytes at <paramref name="src"/>, shared with
    /// <paramref name="helpers"/> threads, one after the other at <paramref name="dst"/>, which holds their
    /// bound: each group is compressed where the most the groups before it can take ends, then moved down
    /// to where they do. The bytes written.
    /// </summary>
    private int CompressOnThreads(byte* src, int length, byte* dst, Lz4BlockSize blockSize, int helpers)
    {
        BlockWork work = _work ??= new BlockWork(this);
        int written = work.Compress(src, length, dst, blockSize, GroupSize(blockSize), helpers);
        _writer.Took(length);
        return written;
    }

    private sealed class BlockWork(Lz4FrameCompressor owner) : SharedWork
    {
        /// <summary>The bytes each group takes, once done.</summary>
        private readonly int[] _sizes = new int[MaxGroups];

        /// <summary>
        /// The writers of the other threads, which make blocks for the frame of the compressor's own: each
        /// begun as it was, by its thread's first group of the frame (<see cref="_begun"/>).
        /// </summary>
        private Lz4FrameWriter?[] _writers = [];
        private bool[] _begun = [];

        private byte* _src;
        private int _length;
        private byte* _dst;
        private Lz4BlockSize _blockSize;
        private int _groupSize;
        private long _groupBound;

        public int Compress(byte* src, int length, byte* dst, Lz4BlockSize blockSize, int groupSize, int helpers)
        {
            if (_writers.Length <= helpers)
            {
                // The one the test looks at last: an allocation that fails leaves both to be made again.
                Array.Resize(ref _begun, helpers + 1);
                Array.Resize(ref _writers, helpers + 1);
            }

            Array.Clear(_begun);
            _blockSize = blockSize;
            _groupSize = groupSize;
            int blocks = groupSize / Lz4FrameFormat.BlockSize((int)blockSize);
            _groupBound = groupSize + ((long)blocks * (Lz4FrameFormat.BlockHeaderSize + (owner._options.BlockChecksum ? Lz4FrameFormat.ChecksumSize : 0)));
            byte* p = dst;
            for (int offset = 0; offset < length;)
            {
                // As many groups as the work takes at once, from where the blocks so far end.
                int count = (int)Math.Min((long)MaxGroups * groupSize, length - offset);
                int groups = (int)(((long)count + groupSize - 1) / groupSize);
                _src = src + offset;
                _length = count;
                _dst = p;
                try
                {
                    Open(groups, helpers);
                    for (int placed = 0; placed < groups;)
                    {
                        // The groups done are moved down as they come, while they are in the caches.
                        if (!IsDone(placed))
                        {
                            if (RunNext())
                            {
                                continue;
                            }

                            WaitFor(placed);
                        }

                        byte* slot = _dst + (placed * _groupBound);
                        int size = _sizes[placed++];
                        Debug.Assert(p <= slot, "a group ends at its bound at the latest");
                        if (p != slot)
                        {
                            Buffer.MemoryCopy(slot, p, size, size);
                        }

                        p += size;
                    }
                }
                finally
                {
                    Close();
                }

                offset += count;
            }

            return (int)(p - dst);
        }

        protected override void Work(int worker, int group)
        {
            Lz4FrameWriter writer = worker == 0 ? owner._writer : Begun(worker);
            long start = (long)group * _groupSize;
            _sizes[group] = writer.CompressBlocks(_dst + (group * _groupBound), _src + start, (int)Math.Min(_groupSize, _length - start));
        }

        /// <summary>The writer of <paramref name="worker"/>, in the state the frame's own began its blocks in.</summary>
        private Lz4FrameWriter Begun(int worker)
        {
            Lz4FrameWriter writer = _writers[worker] ??= new Lz4FrameWriter();
            if (!_begun[worker])
            {
                byte* header = stackalloc byte[Lz4FrameWriter.MaxHeader];
                Lz4FrameCompressionOptions o = owner._options;
                writer.Fresh();
                writer.Begin(header, o.Level, _blockSize, independent: true, o.BlockChecksum, contentChecksum: false, autoFlush: true, o.FavorDecompressionSpeed, contentSize: 0, dictionaryId: 0, owner._dictionary);
                _begun[worker] = true;
            }

            return writer;
        }
    }
}
