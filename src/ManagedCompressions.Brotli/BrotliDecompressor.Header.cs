using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using ManagedCompressions.Brotli.Internal;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Brotli;

/// <summary>
/// A compressed meta-block's header (RFC 7932, sections 3, 6, 7 and 9.2): the block types and their
/// codes, the distance parameters, the context modes and maps, and the three groups of prefix codes.
/// The validation is brotli's (<c>c/dec/decode.c</c>), check for check.
/// </summary>
public sealed unsafe partial class BrotliDecompressor
{
    /// <summary>The size of a block type code's table: brotli's <c>BROTLI_HUFFMAN_MAX_SIZE_258</c>.</summary>
    private const int BlockTypeTableSize = 632;

    /// <summary>The size of a block length code's table: brotli's <c>BROTLI_HUFFMAN_MAX_SIZE_26</c>.</summary>
    private const int BlockLengthTableSize = 396;

    /// <summary>The size of a context map code's table: brotli's <c>BROTLI_HUFFMAN_MAX_SIZE_272</c>.</summary>
    private const int ContextMapTableSize = 646;

    /// <summary>The largest distance alphabet outside the large window: 16 + 120 + (24 &lt;&lt; 4).</summary>
    private const int MaxDistanceAlphabet = 16 + 120 + (Prefix.MaxDistanceBits << 4);

    private uint* _blockTypeTrees;
    private uint* _blockLengthTrees;
    private uint* _contextMapTree;
    private byte* _contextModes;
    private byte* _contextMap;
    private byte* _distContextMap;
    private byte* _distExtraBits;
    private int* _distOffset;

    /// <summary>The scratch of a code's reading: the lengths of its symbols, and those by increasing length.</summary>
    private byte* _codeLengths;
    private ushort* _sortedSymbols;

    private byte[] _headerBytes = [];
    private uint[] _headerTables = [];
    private int[] _distOffsetArray = [];
    private byte[] _codeLengthsArray = [];
    private ushort[] _sortedSymbolsArray = [];

    /// <summary>The bytes the decoder's tables hold: its prefix codes and the header's tables.</summary>
    internal long RetainedBytes =>
        (long)_headerBytes.Length + (4L * _headerTables.Length) + (4L * _distOffsetArray.Length) + _codeLengthsArray.Length + (2L * _sortedSymbolsArray.Length)
        + ((long)IntPtr.Size * _contextTreesArray.Length) + _literalGroup.RetainedBytes + _commandGroup.RetainedBytes
        + _distanceGroup.RetainedBytes;

    private int _numLiteralTrees;
    private int _numDistanceTrees;
    private int _distancePostfixBits;
    private int _numDirectDistanceCodes;
    private int _distanceAlphabetSize;

    private readonly TreeGroup _literalGroup = new(WideLiteralRootBits);
    private readonly TreeGroup _commandGroup = new(CommandRootBits);
    private readonly TreeGroup _distanceGroup = new(DistanceRootBits);

    /// <summary>
    /// The width of the literal codes' root tables in a meta-block with at least
    /// <see cref="WideRootContentPerCode"/> bytes of content for each literal code. Wider than brotli's 8
    /// bits: a literal of 9 or 10 bits then takes one lookup instead of two. A meta-block with less
    /// content for its codes keeps 8 bits, as filling 1024 entries for each code would cost it more
    /// than it saves: at quality 11, JSON records of 800 bytes decode 2 % faster so, while at quality 1,
    /// where a single code decodes most of a record, they decode 4 % faster with 10 bits.
    /// </summary>
    internal const int WideLiteralRootBits = 10;

    /// <summary>The content for each literal code from which their root tables are 10 bits wide.</summary>
    internal const int WideRootContentPerCode = 1024;

    /// <summary>The width of the insert-and-copy codes' root tables.</summary>
    internal const int CommandRootBits = StaticCommandCode.RootBits;

    /// <summary>The width of the distance codes' root tables.</summary>
    internal const int DistanceRootBits = 8;

    /// <summary>
    /// A group of prefix codes over one alphabet, built one after the other into a table that grows as
    /// streams need, never shrinks.
    /// </summary>
    private sealed class TreeGroup
    {
        private uint[] _codes = [];
        private nint[] _trees = [];

        public TreeGroup(int rootBits) => RootBits = rootBits;

        /// <summary>The bytes the group's codes and roots hold.</summary>
        public long RetainedBytes => (4L * _codes.Length) + ((long)IntPtr.Size * _trees.Length);

        /// <summary>The width of each code's root table.</summary>
        public int RootBits { get; set; }

        public uint* Codes;

        public int Capacity;

        /// <summary>The root of each code: a pointer into <see cref="Codes"/>.</summary>
        public nint* Trees;

        /// <summary>
        /// The largest table of a code of <paramref name="alphabetSize"/> symbols: brotli's bound for its
        /// 8-bit root tables; for wider ones, the root table plus, for each symbol, the half of the widest
        /// second-level table its code could take at most.
        /// </summary>
        public int MaxTableSize(int alphabetSize) =>
            RootBits == Huffman.RootBits
                ? Huffman.MaxTableSize(alphabetSize)
                : (1 << RootBits) + (alphabetSize << (Huffman.MaxCodeLength - 1 - RootBits));

        public void ReserveTrees(int count)
        {
            if (_trees.Length < count)
            {
                _trees = Pinned<nint>(Math.Max(count, 8));
                Trees = Pointer(_trees);
            }
        }

        /// <summary>
        /// Room for <paramref name="size"/> entries past the <paramref name="used"/> first, which are kept,
        /// as are the roots of the <paramref name="built"/> codes built in them.
        /// </summary>
        public void Ensure(int used, int size, int built)
        {
            if (used + size <= Capacity)
            {
                return;
            }

            int capacity = Math.Max(used + size, Capacity * 2);
            uint[] codes = Pinned<uint>(capacity);
            uint* moved = Pointer(codes);
            Buffer.MemoryCopy(Codes, moved, (long)used * sizeof(uint), (long)used * sizeof(uint));
            for (int i = 0; i < built; i++)
            {
                Trees[i] = (nint)(moved + ((uint*)Trees[i] - Codes));
            }

            _codes = codes;
            Codes = moved;
            Capacity = capacity;
        }
    }

    private void AllocateHeaderTables()
    {
        _headerTables = Pinned<uint>((3 * BlockTypeTableSize) + (3 * BlockLengthTableSize) + ContextMapTableSize + (2 * 32));
        uint* tables = Pointer(_headerTables);
        _blockTypeTrees = tables;
        _blockLengthTrees = tables + (3 * BlockTypeTableSize);
        _contextMapTree = _blockLengthTrees + (3 * BlockLengthTableSize);

        const int ContextMapSize = Prefix.MaxBlockTypes << Prefix.LiteralContextBits;
        const int DistContextMapSize = Prefix.MaxBlockTypes << Prefix.DistanceContextBits;
        _headerBytes = Pinned<byte>(Prefix.MaxBlockTypes + ContextMapSize + DistContextMapSize + MaxDistanceAlphabet);
        byte* bytes = Pointer(_headerBytes);
        _contextModes = bytes;
        _contextMap = bytes + Prefix.MaxBlockTypes;
        _distContextMap = _contextMap + ContextMapSize;
        _distExtraBits = _distContextMap + DistContextMapSize;

        _distOffsetArray = Pinned<int>(MaxDistanceAlphabet);
        _distOffset = Pointer(_distOffsetArray);

        _codeLengthsArray = Pinned<byte>(Prefix.NumCommandSymbols + Vector256<byte>.Count);
        _codeLengths = Pointer(_codeLengthsArray);
        _sortedSymbolsArray = Pinned<ushort>(Prefix.NumCommandSymbols);
        _sortedSymbols = Pointer(_sortedSymbolsArray);
    }

    /// <summary>The header of a compressed meta-block, up to its first command.</summary>
    private BrotliError DecodeCompressedHeader()
    {
        for (int i = 0; i < 3; i++)
        {
            BrotliError error = DecodeBlockTypes(i);
            if (error != BrotliError.None)
            {
                return error;
            }
        }

        DecodeDistanceParametersAndModes();
        BrotliError result = DecodeContextMap(_s.NumBlockTypes[0] << Prefix.LiteralContextBits, out _numLiteralTrees, _contextMap);
        if (result != BrotliError.None)
        {
            return result;
        }

        DetectTrivialLiteralBlockTypes();
        _literalGroup.RootBits = _metaBlockRemaining / WideRootContentPerCode >= _numLiteralTrees ? WideLiteralRootBits : Huffman.RootBits;

        _distanceAlphabetSize = Prefix.DistanceAlphabetSize(_distancePostfixBits, _numDirectDistanceCodes, Prefix.MaxDistanceBits);
        result = DecodeContextMap(_s.NumBlockTypes[2] << Prefix.DistanceContextBits, out _numDistanceTrees, _distContextMap);
        if (result != BrotliError.None)
        {
            return result;
        }

        result = DecodeTreeGroup(_literalGroup, Prefix.NumLiteralSymbols, Prefix.NumLiteralSymbols, _numLiteralTrees);
        if (result != BrotliError.None)
        {
            return result;
        }

        result = DecodeTreeGroup(_commandGroup, Prefix.NumCommandSymbols, Prefix.NumCommandSymbols, _s.NumBlockTypes[1]);
        if (result != BrotliError.None)
        {
            return result;
        }

        result = DecodeTreeGroup(_distanceGroup, _distanceAlphabetSize, _distanceAlphabetSize, _numDistanceTrees);
        if (result != BrotliError.None)
        {
            return result;
        }

        CalculateDistanceLut();
        return BrotliError.None;
    }

    /// <summary>
    /// The block types of category <paramref name="i"/> (literals, commands, distances): their number,
    /// and from two of them on, the codes of the block types and lengths, and the first block's length.
    /// </summary>
    private BrotliError DecodeBlockTypes(int i)
    {
        _s.BlockLength[i] = Prefix.BlockSizeCap;
        _s.BlockTypeRb[(i * 2) + 0] = 1;
        _s.BlockTypeRb[(i * 2) + 1] = 0;
        int types = DecodeVarLenUint8() + 1;
        _s.NumBlockTypes[i] = types;
        if (types < 2)
        {
            return BrotliError.None;
        }

        BrotliError error = ReadHuffmanCode(types + 2, types + 2, _blockTypeTrees + (i * BlockTypeTableSize), out int tableSize);
        if (error != BrotliError.None)
        {
            return error;
        }

        Debug.Assert(tableSize <= BlockTypeTableSize, "a block type code within its table");
        error = ReadHuffmanCode(Prefix.NumBlockLengthSymbols, Prefix.NumBlockLengthSymbols, _blockLengthTrees + (i * BlockLengthTableSize), out tableSize);
        if (error != BrotliError.None)
        {
            return error;
        }

        Debug.Assert(tableSize <= BlockLengthTableSize, "a block length code within its table");

        _s.BlockLength[i] = ReadBlockLength(_blockLengthTrees + (i * BlockLengthTableSize));
        return BrotliError.None;
    }

    /// <summary>NPOSTFIX and NDIRECT, then the context mode of each literal block type.</summary>
    private void DecodeDistanceParametersAndModes()
    {
        uint bits = _br.Read(6);
        _distancePostfixBits = (int)(bits & 3);
        _numDirectDistanceCodes = (int)(bits >> 2) << _distancePostfixBits;

        for (int i = 0; i < _s.NumBlockTypes[0]; i++)
        {
            _contextModes[i] = (byte)_br.Read(2);
        }
    }

    /// <summary>A number of 0 to 255 in 1 to 11 bits (RFC 7932, section 9.2).</summary>
    private int DecodeVarLenUint8()
    {
        if (_br.Read(1) == 0)
        {
            return 0;
        }

        int n = (int)_br.Read(3);
        if (n == 0)
        {
            return 1;
        }

        return (1 << n) + (int)_br.Read(n);
    }

    private int ReadBlockLength(uint* table)
    {
        int code = _br.ReadSymbol(table);
        return Prefix.BlockLengthOffset[code] + (int)_br.Read(Prefix.BlockLengthBits[code]);
    }

    private BrotliError DecodeTreeGroup(TreeGroup group, int alphabetSizeMax, int alphabetSizeLimit, int count)
    {
        int maxTableSize = group.MaxTableSize(alphabetSizeLimit);
        group.ReserveTrees(count);
        if (IsStaticCommandCode(group, count))
        {
            return BrotliError.None;
        }

        int used = 0;
        for (int i = 0; i < count; i++)
        {
            group.Ensure(used, maxTableSize, i);
            uint* table = group.Codes + used;
            BrotliError error = ReadHuffmanCode(alphabetSizeMax, alphabetSizeLimit, table, out int tableSize, group.RootBits);
            if (error != BrotliError.None)
            {
                return error;
            }

            Debug.Assert(tableSize <= maxTableSize, "a code within the room of its table");

            group.Trees[i] = (nint)table;
            used += tableSize;
        }

        return BrotliError.None;
    }

    /// <summary>
    /// Whether the next code is brotli's static one, the only one of the command group: read, its root is then
    /// <see cref="StaticCommandCode.Table"/>, outside the group's codes, which only a group of one never moves.
    /// </summary>
    private bool IsStaticCommandCode(TreeGroup group, int count)
    {
        if (count != 1 || group != _commandGroup || !StaticCommandCode.TryRead(ref _br))
        {
            return false;
        }

        group.Trees[0] = (nint)StaticCommandCode.Table;
        return true;
    }

    /// <summary>
    /// A prefix code (RFC 7932, section 3.4 and 3.5), into <paramref name="table"/>: a simple code of 1 to
    /// 4 symbols, or the lengths of every symbol through the code length code.
    /// </summary>
    private BrotliError ReadHuffmanCode(int alphabetSizeMax, int alphabetSizeLimit, uint* table, out int tableSize, int rootBits = Huffman.RootBits)
    {
        tableSize = 0;
        int kind = (int)_br.Read(2);
        if (kind == 1)
        {
            return ReadSimpleHuffmanCode(alphabetSizeMax, alphabetSizeLimit, table, out tableSize, rootBits);
        }

        // The code length code: kind is how many of its first lengths are skipped (0, 2 or 3).
        byte* codeLengthCodeLengths = stackalloc byte[Huffman.CodeLengthsSize];
        new Span<byte>(codeLengthCodeLengths, Huffman.CodeLengthsSize).Clear();
        uint space = 32;
        int numCodes = 0;
        ref byte order = ref MemoryMarshal.GetReference(Prefix.CodeLengthCodeOrder);
        ref byte prefixLength = ref MemoryMarshal.GetReference(Prefix.CodeLengthPrefixLength);
        ref byte prefixValue = ref MemoryMarshal.GetReference(Prefix.CodeLengthPrefixValue);
        for (int i = kind; i < Prefix.NumCodeLengthCodes; i++)
        {
            if (_br.Count < 4)
            {
                _br.Refill();
            }

            int ix = (int)(_br.Bits & 0xF);
            int v = Unsafe.Add(ref prefixValue, ix);
            int drop = Unsafe.Add(ref prefixLength, ix);
            _br.Bits >>= drop;
            _br.Count -= drop;
            codeLengthCodeLengths[Unsafe.Add(ref order, i)] = (byte)v;
            if (v != 0)
            {
                space -= 32u >> v;
                numCodes++;
                if (space - 1u >= 32u)
                {
                    // Space is 0, or has wrapped around.
                    break;
                }
            }
        }

        if (!(numCodes == 1 || space == 0))
        {
            return Fail(BrotliError.CodeLengthSpace);
        }

        ulong* codeLengthTable = (ulong*)(_contextMapTree + ContextMapTableSize);
        Huffman.BuildCodeLengthsTable(codeLengthTable, codeLengthCodeLengths, numCodes);

        // The lengths of every symbol, and the number of symbols of each length.
        Debug.Assert(alphabetSizeLimit <= Prefix.NumCommandSymbols, "an alphabet the lengths hold");
        ushort* histogram = stackalloc ushort[Huffman.MaxCodeLength + 1];
        BitReader start = _br;
        int symbols = ReadCodeLengths<WithinInput>(ref _br, codeLengthTable, alphabetSizeLimit, _codeLengths, histogram);
        if (symbols < 0)
        {
            // The input's last bytes: once more, byte by byte.
            _br = start;
            symbols = ReadCodeLengths<ToTheEnd>(ref _br, codeLengthTable, alphabetSizeLimit, _codeLengths, histogram);
        }

        if (symbols == 0)
        {
            return Fail(BrotliError.HuffmanSpace);
        }

        Huffman.SortSymbols(_codeLengths, symbols, histogram, _sortedSymbols);
        tableSize = Huffman.BuildTable(table, rootBits, _sortedSymbols, histogram);
        return BrotliError.None;
    }

    /// <summary>How <see cref="ReadCodeLengths"/> refills.</summary>
    private interface IRefill
    {
        static abstract bool ByteByByte { get; }
    }

    private struct WithinInput : IRefill
    {
        public static bool ByteByByte => false;
    }

    private struct ToTheEnd : IRefill
    {
        public static bool ByteByByte => true;
    }

    /// <summary>
    /// The lengths of a code's symbols (RFC 7932, section 3.5), a byte each into <paramref name="lengths"/>, and
    /// the number of symbols of each length into <paramref name="count"/>. Returns how many symbols have
    /// theirs, up to the last that is not 0; 0 for lengths that make no complete code; -1 when fewer than
    /// eight bytes of input are left and <typeparamref name="TRefill"/> does not take them.
    /// </summary>
    /// <remarks>
    /// Which of the 18 codes comes next is what a branch predictor guesses worst here, so all of them
    /// take the same path: a run of 1 symbol for a length, of 3 or more for a repetition, written sixteen at
    /// a time. Only a repetition that goes on with the one before it has its own.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ReadCodeLengths<TRefill>(ref BitReader reader, ulong* table, int limit, byte* lengths, ushort* count)
        where TRefill : struct, IRefill
    {
        Vector256<ushort>.Zero.Store(count);
        ulong bits = reader.Bits;
        int bitCount = reader.Count;
        byte* next = reader.Next;
        byte* lastFull = reader.End - sizeof(ulong);
        int symbol = 0;
        int previous = Prefix.InitialRepeatedCodeLength;
        int run = 0;
        ulong last = 0;
        uint space = 32768;
        do
        {
            if (bitCount < 8)
            {
                if (next <= lastFull)
                {
                    bits |= Unsafe.ReadUnaligned<ulong>(next) << bitCount;
                    next += (63 - bitCount) >> 3;
                    bitCount |= 56;
                }
                else if (TRefill.ByteByByte)
                {
                    reader.Bits = bits;
                    reader.Count = bitCount;
                    reader.Next = next;
                    reader.RefillCareful();
                    bits = reader.Bits;
                    bitCount = reader.Count;
                    next = reader.Next;
                }
                else
                {
                    return -1;
                }
            }

            // SAFETY: the table has 32 entries. A run is written from a symbol below the limit, sixteen bytes
            // at once, which the lengths have room for past the limit, or else within it.
            ulong entry = table[(int)(bits & 31)];
            int symbols = (byte)(entry >> Huffman.RunShift) + ((int)(bits >> (byte)(entry >> Huffman.CodeBitsShift)) & (byte)(entry >> Huffman.ExtraMaskShift));
            bits >>= (int)entry;
            bitCount -= (byte)entry;
            int length = (byte)(entry >> Huffman.LengthShift) | (previous & (byte)(entry >> Huffman.PreviousMaskShift));
            int present = -length >> 31;
            previous ^= (previous ^ length) & present;
            Vector128.Create((byte)length).Store(lengths + symbol);
            if ((entry & last & Huffman.Repetitions) != 0)
            {
                int before = run;
                run = ((before - 2) << BitOperations.PopCount((uint)(byte)(entry >> Huffman.ExtraMaskShift))) + symbols;
                symbols = run - before;
                if (symbols > limit - symbol)
                {
                    symbol = limit;
                    space = 1;
                    break;
                }

                new Span<byte>(lengths + symbol, symbols).Fill((byte)length);
            }
            else
            {
                run = symbols;
            }

            last = entry;
            count[length] += (ushort)symbols;
            space -= (uint)((symbols << (15 - length)) & present);
            symbol += symbols;
        }
        while (symbol < limit && space != 0);

        reader.Bits = bits;
        reader.Count = bitCount;
        reader.Next = next;
        return space == 0 && symbol <= limit ? symbol : 0;
    }

    private BrotliError ReadSimpleHuffmanCode(int alphabetSizeMax, int alphabetSizeLimit, uint* table, out int tableSize, int rootBits)
    {
        tableSize = 0;
        int numSymbols = (int)_br.Read(2);
        int maxBits = 32 - BitOperations.LeadingZeroCount((uint)(alphabetSizeMax - 1));
        ushort* symbols = stackalloc ushort[4];
        for (int i = 0; i <= numSymbols; i++)
        {
            uint v = _br.Read(maxBits);
            if (v >= (uint)alphabetSizeLimit)
            {
                return Fail(BrotliError.SimpleHuffmanAlphabet);
            }

            symbols[i] = (ushort)v;
        }

        for (int i = 0; i < numSymbols; i++)
        {
            for (int k = i + 1; k <= numSymbols; k++)
            {
                if (symbols[i] == symbols[k])
                {
                    return Fail(BrotliError.SimpleHuffmanSame);
                }
            }
        }

        if (numSymbols == 3)
        {
            numSymbols += (int)_br.Read(1);
        }

        tableSize = Huffman.BuildSimpleTable(table, rootBits, symbols, numSymbols);
        return BrotliError.None;
    }

    /// <summary>
    /// A context map (RFC 7932, section 7.3): its number of codes, then its runs and values, each below
    /// the number of codes, which the command loop relies on to pick a code without a check.
    /// </summary>
    private BrotliError DecodeContextMap(int contextMapSize, out int numTrees, byte* contextMap)
    {
        Debug.Assert(contextMapSize <= Prefix.MaxBlockTypes << Prefix.LiteralContextBits, "a context map within its table");
        numTrees = DecodeVarLenUint8() + 1;
        if (numTrees <= 1)
        {
            new Span<byte>(contextMap, contextMapSize).Clear();
            return BrotliError.None;
        }

        int maxRunLengthPrefix = 0;
        if (_br.Count < 5)
        {
            _br.Refill();
        }

        uint bits = (uint)(_br.Bits & 31);
        if ((bits & 1) != 0)
        {
            // Runs of zeros.
            maxRunLengthPrefix = (int)(bits >> 1) + 1;
            _br.Bits >>= 5;
            _br.Count -= 5;
        }
        else
        {
            _br.Bits >>= 1;
            _br.Count -= 1;
        }

        int alphabetSize = numTrees + maxRunLengthPrefix;
        BrotliError error = ReadHuffmanCode(alphabetSize, alphabetSize, _contextMapTree, out int tableSize);
        if (error != BrotliError.None)
        {
            return error;
        }

        Debug.Assert(tableSize <= ContextMapTableSize, "a context map code within its table");

        int index = 0;
        while (index < contextMapSize)
        {
            int code = _br.ReadSymbol(_contextMapTree);
            if (code == 0)
            {
                contextMap[index++] = 0;
                continue;
            }

            if (code > maxRunLengthPrefix)
            {
                contextMap[index++] = (byte)(code - maxRunLengthPrefix);
                continue;
            }

            int repeat = (int)_br.Read(code) + (1 << code);
            if (index + repeat > contextMapSize)
            {
                return Fail(BrotliError.ContextMapRepeat);
            }

            new Span<byte>(contextMap + index, repeat).Clear();
            index += repeat;
        }

        if (_br.Read(1) != 0)
        {
            InverseMoveToFront(contextMap, contextMapSize, numTrees);
        }

        // The values are the symbols past the runs, below the number of codes, and the move to front
        // permutes the values below it among themselves.
        Debug.Assert(new ReadOnlySpan<byte>(contextMap, contextMapSize).IndexOfAnyExceptInRange((byte)0, (byte)(numTrees - 1)) < 0, "a context map's values below its number of codes");
        return BrotliError.None;
    }

    /// <summary>The inverse of the move-to-front transform (RFC 7932, section 7.3).</summary>
    internal static void InverseMoveToFront(byte* values, int length, int count)
    {
        // SAFETY: the values are below the count, 256 at most. The list has sixteen bytes before it, which
        // the last of the moves of sixteen bytes reads and writes.
        byte* room = stackalloc byte[16 + 256];
        byte* list = room + 16;
        for (int i = 0; i < count; i += Vector128<byte>.Count)
        {
            (Vector128<byte>.Indices + Vector128.Create((byte)i)).Store(list + i);
        }

        byte first = 0;
        for (int i = 0; i < length; i++)
        {
            int index = values[i];
            if (index != 0)
            {
                Bounds.Index(index, count);
                first = list[index];
                for (; index > 0; index -= Vector128<byte>.Count)
                {
                    Vector128.Load(list + index - 16).Store(list + index - 15);
                }

                list[0] = first;
            }

            values[i] = first;
        }
    }

    /// <summary>The literal block types whose 64 contexts all use the same code, which then needs no context.</summary>
    private void DetectTrivialLiteralBlockTypes()
    {
        for (int i = 0; i < 8; i++)
        {
            _s.TrivialLiteralContexts[i] = 0;
        }

        for (int i = 0; i < _s.NumBlockTypes[0]; i++)
        {
            byte* map = _contextMap + (i << Prefix.LiteralContextBits);
            byte sample = map[0];
            int error = 0;
            for (int j = 0; j < 1 << Prefix.LiteralContextBits; j++)
            {
                error |= map[j] ^ sample;
            }

            if (error == 0)
            {
                _s.TrivialLiteralContexts[i >> 5] |= 1u << (i & 31);
            }
        }
    }

    /// <summary>The extra bits and offset of each distance code, for this meta-block's NPOSTFIX and NDIRECT.</summary>
    private void CalculateDistanceLut()
    {
        int npostfix = _distancePostfixBits;
        int ndirect = _numDirectDistanceCodes;
        int postfix = 1 << npostfix;
        int bits = 1;
        int half = 0;
        int i = Prefix.NumDistanceShortCodes;

        // The alphabet ends on a multiple of the postfix past the direct codes: the last run fills it.
        Debug.Assert(_distanceAlphabetSize <= MaxDistanceAlphabet && (_distanceAlphabetSize - Prefix.NumDistanceShortCodes - ndirect) % postfix == 0, "a distance alphabet within its tables");
        for (int j = 0; j < ndirect; ++j)
        {
            _distExtraBits[i] = 0;
            _distOffset[i] = j + 1;
            ++i;
        }

        while (i < _distanceAlphabetSize)
        {
            int baseDistance = ndirect + ((((2 + half) << bits) - 4) << npostfix) + 1;
            for (int j = 0; j < postfix; ++j)
            {
                _distExtraBits[i] = (byte)bits;
                _distOffset[i] = baseDistance + j;
                ++i;
            }

            bits += half;
            half ^= 1;
        }
    }
}
