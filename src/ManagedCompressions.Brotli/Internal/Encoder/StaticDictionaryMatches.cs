using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Brotli.Internal;

/// <summary>
/// brotli's <c>BrotliFindAllStaticDictionaryMatches</c> (<c>c/enc/static_dict.c</c>): every static
/// dictionary word, under every transform the lookup table knows, that the data starts with; qualities
/// 10 and 11 weigh them all.
/// </summary>
internal static unsafe partial class StaticDictionaryLut
{
    /// <summary>brotli's <c>kInvalidMatch</c>: no match of that length.</summary>
    public const uint InvalidMatch = 0xFFFFFFF;

    /// <summary>brotli's <c>BROTLI_MAX_STATIC_DICTIONARY_MATCH_LEN</c>.</summary>
    public const int MaxStaticDictionaryMatchLen = 37;

    private const int DictNumBits = 15;
    private const uint DictHashMul32 = 0x1E35A7BD;
    private const ulong CutoffTransforms = 0x071B520ADA2D3200;
    private const int UppercaseFirst = 10;

    private static byte* DictionaryData => (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(StaticDictionary.Data));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Hash(byte* data) => (Unsafe.ReadUnaligned<uint>(data) * DictHashMul32) >> (32 - DictNumBits);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SizeBits(nuint length) => StaticDictionary.SizeBitsByLength[(int)length];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Transform(uint word) => (word >> 8) & 0xFF;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte* Word(nuint length, nuint id)
    {
        // SAFETY: the words' table is constant, its ids below the count of words of their length.
        Debug.Assert(id < (nuint)1 << SizeBits(length) && (nuint)StaticDictionary.OffsetsByLength[(int)length] + (length * (id + 1)) <= StaticDictionary.Size, "a word of the static dictionary");
        return DictionaryData + (nuint)StaticDictionary.OffsetsByLength[(int)length] + (length * id);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddMatch(nuint distance, nuint len, nuint lenCode, uint* matches)
    {
        // SAFETY: a match is no longer than the longest word with the longest suffix, and the table holds one
        // entry for each length up to it (HashToBinaryTree).
        Bounds.Index((nint)len, MaxStaticDictionaryMatchLen + 1);
        uint match = (uint)((distance << 5) + lenCode);
        matches[len] = Math.Min(matches[len], match);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static nuint DictMatchLength(byte* data, nuint id, nuint len, nuint maxLen) =>
        FindMatchLength.WithLimit(Word(len, id), data, Math.Min(len, maxLen));

    /// <summary>brotli's <c>IsMatch</c>: the word, as is, with its first letter or all its letters upper case.</summary>
    private static bool IsMatch(nuint len, nuint idx, uint transform, byte* data, nuint maxLength)
    {
        if (len > maxLength)
        {
            return false;
        }

        byte* dict = Word(len, idx);
        if (transform == 0)
        {
            return FindMatchLength.WithLimit(dict, data, len) == len;
        }

        if (transform == 10)
        {
            return dict[0] >= 'a' && dict[0] <= 'z' && (dict[0] ^ 32) == data[0] && FindMatchLength.WithLimit(dict + 1, data + 1, len - 1) == len - 1;
        }

        for (nuint i = 0; i < len; ++i)
        {
            if (dict[i] >= 'a' && dict[i] <= 'z')
            {
                if ((dict[i] ^ 32) != data[i])
                {
                    return false;
                }
            }
            else if (dict[i] != data[i])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The fifth and the sixth bytes the data must have for a word of the table to be of use, 0 for any byte,
    /// and the ends of the lists of words, a bit each: made from the tables at the first use.
    /// </summary>
    /// <remarks>
    /// A list holds the words that begin with the same four bytes, more or less. At a position with a match of
    /// four bytes or more already, a word whose fifth byte is not the data's gives nothing longer, unless its
    /// last letters may be cut off or it ends there; nor does one whose sixth byte is not, past five bytes.
    /// Nearly all of the words fail that, sixteen at a time, without being read.
    /// </remarks>
    private static class WordTags
    {
        private static readonly ushort[] BytesArray = MakeBytes();
        private static readonly byte[] EndsArray = MakeEnds();

        // SAFETY: arrays of the pinned heap, that the fields above keep.
        public static readonly ushort* Bytes = (ushort*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(BytesArray));
        public static readonly byte* Ends = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(EndsArray));

        private static ushort[] MakeBytes()
        {
            ushort[] tags = GC.AllocateArray<ushort>(Words.Length + WordList.AtOnce, pinned: true);
            for (int i = 1; i < Words.Length; i++)
            {
                // As is, all letters but the last are enough; with letters upper case, every one counts.
                uint w = Words[i];
                uint transform = Transform(w);
                nuint length = w & 0x1F;
                nuint needed = transform == 0 ? length - 1 : length;
                byte* word = Word(length, w >> 16);
                int fifth = needed > 4 ? Expected(word[4], transform) : 0;
                int sixth = needed > 5 ? Expected(word[5], transform) : 0;
                tags[i] = (ushort)(fifth | (sixth << 8));
            }

            return tags;
        }

        private static byte[] MakeEnds()
        {
            byte[] ends = GC.AllocateArray<byte>((Words.Length / 8) + 1 + sizeof(uint), pinned: true);
            for (int i = 1; i < Words.Length; i++)
            {
                ends[i >> 3] |= (byte)((Words[i] >> 7 & 1) << (i & 7));
            }

            return ends;
        }

        private static byte Expected(byte letter, uint transform) =>
            transform is not (0 or UppercaseFirst) && letter is >= (byte)'a' and <= (byte)'z' ? (byte)(letter ^ 32) : letter;
    }

    /// <summary>The words of a list that may be of use, by their tags.</summary>
    private ref struct WordList
    {
        public const int AtOnce = 16;

        private readonly Vector256<byte> _data;
        private readonly Vector256<byte> _any;
        private nuint _offset;
        private uint _left;
        private bool _last;

        /// <summary>
        /// The list at <paramref name="offset"/>, empty at 0, for the words <paramref name="data"/> starts with;
        /// whether their fifth byte must be the data's, and their sixth.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public WordList(nuint offset, byte* data, bool fifth, bool sixth)
        {
            _offset = offset;
            _left = 0;
            _last = offset == 0;
            _data = default;
            _any = default;
            if (!_last)
            {
                _data = Vector256.Create(Unsafe.ReadUnaligned<ushort>(data + 4)).AsByte();
                _any = Vector256.Create((ushort)((fifth ? 0 : 0xFF) | (sixth ? 0 : 0xFF00))).AsByte();
                Load();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext(out uint word)
        {
            while (_left == 0)
            {
                if (_last)
                {
                    word = 0;
                    return false;
                }

                _offset += AtOnce;
                Load();
            }

            word = Words[(int)_offset + BitOperations.TrailingZeroCount(_left)];
            _left &= _left - 1;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Load()
        {
            // SAFETY: a list ends within the table, whose tags and ends have that many more than its words.
            uint ends = (Unsafe.ReadUnaligned<uint>(WordTags.Ends + (_offset >> 3)) >> (int)(_offset & 7)) & 0xFFFF;
            _last = ends != 0;
            _left = (ends ^ (ends - 1)) & 0xFFFF;
            if (Vector128.IsHardwareAccelerated)
            {
                Vector256<byte> tags = Vector256.Load(WordTags.Bytes + _offset).AsByte();
                Vector256<byte> same = Vector256.Equals(tags, _data) | Vector256.Equals(tags, Vector256<byte>.Zero) | _any;
                _left &= Vector256.Equals(same.AsUInt16(), Vector256<ushort>.AllBitsSet).ExtractMostSignificantBits();
            }
        }
    }

    /// <summary>
    /// The matches of <paramref name="minLength"/> to <paramref name="maxLength"/> bytes into
    /// <paramref name="matches"/>, indexed by length: the smallest of distance &lt;&lt; 5 plus the word's length.
    /// There may be shorter ones too, but not all of them.
    /// </summary>
    public static bool FindAllStaticDictionaryMatches(byte* data, nuint minLength, nuint maxLength, uint* matches)
    {
        bool hasFoundMatch = false;
        {
            WordList list = new(Buckets[(int)Hash(data)], data, minLength > 4, minLength > 5);
            while (list.MoveNext(out uint w))
            {
                nuint l = w & 0x1F;
                nuint n = (nuint)1 << SizeBits(l);
                nuint id = w >> 16;
                if (Transform(w) == 0)
                {
                    nuint matchlen =
                        DictMatchLength(data, id, l, maxLength);
                    byte* s;
                    nuint minlen;
                    nuint maxlen;
                    nuint len;
                    /* Transform "" + BROTLI_TRANSFORM_IDENTITY + "" */
                    if (matchlen == l)
                    {
                        AddMatch(id, l, l, matches);
                        hasFoundMatch = true;
                    }
                    /* Transforms "" + BROTLI_TRANSFORM_OMIT_LAST_1 + "" and
                                  "" + BROTLI_TRANSFORM_OMIT_LAST_1 + "ing " */
                    if (matchlen >= l - 1)
                    {
                        AddMatch(id + 12 * n, l - 1, l, matches);
                        if (l + 2 < maxLength &&
                            data[l - 1] == 'i' && data[l] == 'n' && data[l + 1] == 'g' &&
                            data[l + 2] == ' ')
                        {
                            AddMatch(id + 49 * n, l + 3, l, matches);
                        }
                        hasFoundMatch = true;
                    }
                    /* Transform "" + BROTLI_TRANSFORM_OMIT_LAST_# + "" (# = 2 .. 9) */
                    minlen = minLength;
                    if (l > 9) minlen = Math.Max(minlen, l - 9);
                    maxlen = Math.Min(matchlen, l - 2);
                    for (len = minlen; len <= maxlen; ++len)
                    {
                        nuint cut = l - len;
                        nuint transformId = (cut << 2) +
                            (nuint)((CutoffTransforms >> (int)(cut * 6)) & 0x3F);
                        AddMatch(id + transformId * n, len, l, matches);
                        hasFoundMatch = true;
                    }
                    if (matchlen < l || l + 6 >= maxLength)
                    {
                        continue;
                    }
                    s = &data[l];
                    /* Transforms "" + BROTLI_TRANSFORM_IDENTITY + <suffix> */
                    if (s[0] == ' ')
                    {
                        AddMatch(id + n, l + 1, l, matches);
                        if (s[1] == 'a')
                        {
                            if (s[2] == ' ')
                            {
                                AddMatch(id + 28 * n, l + 3, l, matches);
                            }
                            else if (s[2] == 's')
                            {
                                if (s[3] == ' ') AddMatch(id + 46 * n, l + 4, l, matches);
                            }
                            else if (s[2] == 't')
                            {
                                if (s[3] == ' ') AddMatch(id + 60 * n, l + 4, l, matches);
                            }
                            else if (s[2] == 'n')
                            {
                                if (s[3] == 'd' && s[4] == ' ')
                                {
                                    AddMatch(id + 10 * n, l + 5, l, matches);
                                }
                            }
                        }
                        else if (s[1] == 'b')
                        {
                            if (s[2] == 'y' && s[3] == ' ')
                            {
                                AddMatch(id + 38 * n, l + 4, l, matches);
                            }
                        }
                        else if (s[1] == 'i')
                        {
                            if (s[2] == 'n')
                            {
                                if (s[3] == ' ') AddMatch(id + 16 * n, l + 4, l, matches);
                            }
                            else if (s[2] == 's')
                            {
                                if (s[3] == ' ') AddMatch(id + 47 * n, l + 4, l, matches);
                            }
                        }
                        else if (s[1] == 'f')
                        {
                            if (s[2] == 'o')
                            {
                                if (s[3] == 'r' && s[4] == ' ')
                                {
                                    AddMatch(id + 25 * n, l + 5, l, matches);
                                }
                            }
                            else if (s[2] == 'r')
                            {
                                if (s[3] == 'o' && s[4] == 'm' && s[5] == ' ')
                                {
                                    AddMatch(id + 37 * n, l + 6, l, matches);
                                }
                            }
                        }
                        else if (s[1] == 'o')
                        {
                            if (s[2] == 'f')
                            {
                                if (s[3] == ' ') AddMatch(id + 8 * n, l + 4, l, matches);
                            }
                            else if (s[2] == 'n')
                            {
                                if (s[3] == ' ') AddMatch(id + 45 * n, l + 4, l, matches);
                            }
                        }
                        else if (s[1] == 'n')
                        {
                            if (s[2] == 'o' && s[3] == 't' && s[4] == ' ')
                            {
                                AddMatch(id + 80 * n, l + 5, l, matches);
                            }
                        }
                        else if (s[1] == 't')
                        {
                            if (s[2] == 'h')
                            {
                                if (s[3] == 'e')
                                {
                                    if (s[4] == ' ') AddMatch(id + 5 * n, l + 5, l, matches);
                                }
                                else if (s[3] == 'a')
                                {
                                    if (s[4] == 't' && s[5] == ' ')
                                    {
                                        AddMatch(id + 29 * n, l + 6, l, matches);
                                    }
                                }
                            }
                            else if (s[2] == 'o')
                            {
                                if (s[3] == ' ') AddMatch(id + 17 * n, l + 4, l, matches);
                            }
                        }
                        else if (s[1] == 'w')
                        {
                            if (s[2] == 'i' && s[3] == 't' && s[4] == 'h' && s[5] == ' ')
                            {
                                AddMatch(id + 35 * n, l + 6, l, matches);
                            }
                        }
                    }
                    else if (s[0] == '"')
                    {
                        AddMatch(id + 19 * n, l + 1, l, matches);
                        if (s[1] == '>')
                        {
                            AddMatch(id + 21 * n, l + 2, l, matches);
                        }
                    }
                    else if (s[0] == '.')
                    {
                        AddMatch(id + 20 * n, l + 1, l, matches);
                        if (s[1] == ' ')
                        {
                            AddMatch(id + 31 * n, l + 2, l, matches);
                            if (s[2] == 'T' && s[3] == 'h')
                            {
                                if (s[4] == 'e')
                                {
                                    if (s[5] == ' ') AddMatch(id + 43 * n, l + 6, l, matches);
                                }
                                else if (s[4] == 'i')
                                {
                                    if (s[5] == 's' && s[6] == ' ')
                                    {
                                        AddMatch(id + 75 * n, l + 7, l, matches);
                                    }
                                }
                            }
                        }
                    }
                    else if (s[0] == ',')
                    {
                        AddMatch(id + 76 * n, l + 1, l, matches);
                        if (s[1] == ' ')
                        {
                            AddMatch(id + 14 * n, l + 2, l, matches);
                        }
                    }
                    else if (s[0] == '\n')
                    {
                        AddMatch(id + 22 * n, l + 1, l, matches);
                        if (s[1] == '\t')
                        {
                            AddMatch(id + 50 * n, l + 2, l, matches);
                        }
                    }
                    else if (s[0] == ']')
                    {
                        AddMatch(id + 24 * n, l + 1, l, matches);
                    }
                    else if (s[0] == '\'')
                    {
                        AddMatch(id + 36 * n, l + 1, l, matches);
                    }
                    else if (s[0] == ':')
                    {
                        AddMatch(id + 51 * n, l + 1, l, matches);
                    }
                    else if (s[0] == '(')
                    {
                        AddMatch(id + 57 * n, l + 1, l, matches);
                    }
                    else if (s[0] == '=')
                    {
                        if (s[1] == '"')
                        {
                            AddMatch(id + 70 * n, l + 2, l, matches);
                        }
                        else if (s[1] == '\'')
                        {
                            AddMatch(id + 86 * n, l + 2, l, matches);
                        }
                    }
                    else if (s[0] == 'a')
                    {
                        if (s[1] == 'l' && s[2] == ' ')
                        {
                            AddMatch(id + 84 * n, l + 3, l, matches);
                        }
                    }
                    else if (s[0] == 'e')
                    {
                        if (s[1] == 'd')
                        {
                            if (s[2] == ' ') AddMatch(id + 53 * n, l + 3, l, matches);
                        }
                        else if (s[1] == 'r')
                        {
                            if (s[2] == ' ') AddMatch(id + 82 * n, l + 3, l, matches);
                        }
                        else if (s[1] == 's')
                        {
                            if (s[2] == 't' && s[3] == ' ')
                            {
                                AddMatch(id + 95 * n, l + 4, l, matches);
                            }
                        }
                    }
                    else if (s[0] == 'f')
                    {
                        if (s[1] == 'u' && s[2] == 'l' && s[3] == ' ')
                        {
                            AddMatch(id + 90 * n, l + 4, l, matches);
                        }
                    }
                    else if (s[0] == 'i')
                    {
                        if (s[1] == 'v')
                        {
                            if (s[2] == 'e' && s[3] == ' ')
                            {
                                AddMatch(id + 92 * n, l + 4, l, matches);
                            }
                        }
                        else if (s[1] == 'z')
                        {
                            if (s[2] == 'e' && s[3] == ' ')
                            {
                                AddMatch(id + 100 * n, l + 4, l, matches);
                            }
                        }
                    }
                    else if (s[0] == 'l')
                    {
                        if (s[1] == 'e')
                        {
                            if (s[2] == 's' && s[3] == 's' && s[4] == ' ')
                            {
                                AddMatch(id + 93 * n, l + 5, l, matches);
                            }
                        }
                        else if (s[1] == 'y')
                        {
                            if (s[2] == ' ') AddMatch(id + 61 * n, l + 3, l, matches);
                        }
                    }
                    else if (s[0] == 'o')
                    {
                        if (s[1] == 'u' && s[2] == 's' && s[3] == ' ')
                        {
                            AddMatch(id + 106 * n, l + 4, l, matches);
                        }
                    }
                }
                else
                {
                    /* Set isAllCaps=0 for UppercaseFirst and
                           isAllCaps=1 otherwise (BROTLI_TRANSFORM_UPPERCASE_ALL)
                       transform. */
                    bool isAllCaps =
                        (Transform(w) != UppercaseFirst);
                    byte* s;
                    if (!IsMatch(l, id, Transform(w), data, maxLength))
                    {
                        continue;
                    }
                    /* Transform "" + kUppercase{First,All} + "" */
                    AddMatch(id + (nuint)(isAllCaps ? 44 : 9) * n, l, l, matches);
                    hasFoundMatch = true;
                    if (l + 1 >= maxLength)
                    {
                        continue;
                    }
                    /* Transforms "" + kUppercase{First,All} + <suffix> */
                    s = &data[l];
                    if (s[0] == ' ')
                    {
                        AddMatch(id + (nuint)(isAllCaps ? 68 : 4) * n, l + 1, l, matches);
                    }
                    else if (s[0] == '"')
                    {
                        AddMatch(id + (nuint)(isAllCaps ? 87 : 66) * n, l + 1, l, matches);
                        if (s[1] == '>')
                        {
                            AddMatch(id + (nuint)(isAllCaps ? 97 : 69) * n, l + 2, l, matches);
                        }
                    }
                    else if (s[0] == '.')
                    {
                        AddMatch(id + (nuint)(isAllCaps ? 101 : 79) * n, l + 1, l, matches);
                        if (s[1] == ' ')
                        {
                            AddMatch(id + (nuint)(isAllCaps ? 114 : 88) * n, l + 2, l, matches);
                        }
                    }
                    else if (s[0] == ',')
                    {
                        AddMatch(id + (nuint)(isAllCaps ? 112 : 99) * n, l + 1, l, matches);
                        if (s[1] == ' ')
                        {
                            AddMatch(id + (nuint)(isAllCaps ? 107 : 58) * n, l + 2, l, matches);
                        }
                    }
                    else if (s[0] == '\'')
                    {
                        AddMatch(id + (nuint)(isAllCaps ? 94 : 74) * n, l + 1, l, matches);
                    }
                    else if (s[0] == '(')
                    {
                        AddMatch(id + (nuint)(isAllCaps ? 113 : 78) * n, l + 1, l, matches);
                    }
                    else if (s[0] == '=')
                    {
                        if (s[1] == '"')
                        {
                            AddMatch(id + (nuint)(isAllCaps ? 105 : 104) * n, l + 2, l, matches);
                        }
                        else if (s[1] == '\'')
                        {
                            AddMatch(id + (nuint)(isAllCaps ? 116 : 108) * n, l + 2, l, matches);
                        }
                    }
                }
            }
        }
        /* Transforms with prefixes " " and "." */
        if (maxLength >= 5 && (data[0] == ' ' || data[0] == '.'))
        {
            bool isSpace = (data[0] == ' ');
            WordList list = new(Buckets[(int)Hash(&data[1])], data + 1, true, true);
            while (list.MoveNext(out uint w))
            {
                nuint l = w & 0x1F;
                nuint n = (nuint)1 << SizeBits(l);
                nuint id = w >> 16;
                if (Transform(w) == 0)
                {
                    byte* s;
                    if (!IsMatch(l, id, Transform(w), &data[1], maxLength - 1))
                    {
                        continue;
                    }
                    /* Transforms " " + BROTLI_TRANSFORM_IDENTITY + "" and
                                  "." + BROTLI_TRANSFORM_IDENTITY + "" */
                    AddMatch(id + (nuint)(isSpace ? 6 : 32) * n, l + 1, l, matches);
                    hasFoundMatch = true;
                    if (l + 2 >= maxLength)
                    {
                        continue;
                    }
                    /* Transforms " " + BROTLI_TRANSFORM_IDENTITY + <suffix> and
                                  "." + BROTLI_TRANSFORM_IDENTITY + <suffix>
                    */
                    s = &data[l + 1];
                    if (s[0] == ' ')
                    {
                        AddMatch(id + (nuint)(isSpace ? 2 : 77) * n, l + 2, l, matches);
                    }
                    else if (s[0] == '(')
                    {
                        AddMatch(id + (nuint)(isSpace ? 89 : 67) * n, l + 2, l, matches);
                    }
                    else if (isSpace)
                    {
                        if (s[0] == ',')
                        {
                            AddMatch(id + 103 * n, l + 2, l, matches);
                            if (s[1] == ' ')
                            {
                                AddMatch(id + 33 * n, l + 3, l, matches);
                            }
                        }
                        else if (s[0] == '.')
                        {
                            AddMatch(id + 71 * n, l + 2, l, matches);
                            if (s[1] == ' ')
                            {
                                AddMatch(id + 52 * n, l + 3, l, matches);
                            }
                        }
                        else if (s[0] == '=')
                        {
                            if (s[1] == '"')
                            {
                                AddMatch(id + 81 * n, l + 3, l, matches);
                            }
                            else if (s[1] == '\'')
                            {
                                AddMatch(id + 98 * n, l + 3, l, matches);
                            }
                        }
                    }
                }
                else if (isSpace)
                {
                    /* Set isAllCaps=0 for UppercaseFirst and
                           isAllCaps=1 otherwise (BROTLI_TRANSFORM_UPPERCASE_ALL)
                       transform. */
                    bool isAllCaps =
                        (Transform(w) != UppercaseFirst);
                    byte* s;
                    if (!IsMatch(l, id, Transform(w), &data[1], maxLength - 1))
                    {
                        continue;
                    }
                    /* Transforms " " + kUppercase{First,All} + "" */
                    AddMatch(id + (nuint)(isAllCaps ? 85 : 30) * n, l + 1, l, matches);
                    hasFoundMatch = true;
                    if (l + 2 >= maxLength)
                    {
                        continue;
                    }
                    /* Transforms " " + kUppercase{First,All} + <suffix> */
                    s = &data[l + 1];
                    if (s[0] == ' ')
                    {
                        AddMatch(id + (nuint)(isAllCaps ? 83 : 15) * n, l + 2, l, matches);
                    }
                    else if (s[0] == ',')
                    {
                        if (!isAllCaps)
                        {
                            AddMatch(id + 109 * n, l + 2, l, matches);
                        }
                        if (s[1] == ' ')
                        {
                            AddMatch(id + (nuint)(isAllCaps ? 111 : 65) * n, l + 3, l, matches);
                        }
                    }
                    else if (s[0] == '.')
                    {
                        AddMatch(id + (nuint)(isAllCaps ? 115 : 96) * n, l + 2, l, matches);
                        if (s[1] == ' ')
                        {
                            AddMatch(id + (nuint)(isAllCaps ? 117 : 91) * n, l + 3, l, matches);
                        }
                    }
                    else if (s[0] == '=')
                    {
                        if (s[1] == '"')
                        {
                            AddMatch(id + (nuint)(isAllCaps ? 110 : 118) * n, l + 3, l, matches);
                        }
                        else if (s[1] == '\'')
                        {
                            AddMatch(id + (nuint)(isAllCaps ? 119 : 120) * n, l + 3, l, matches);
                        }
                    }
                }
            }
        }
        if (maxLength >= 6)
        {
            /* Transforms with prefixes "e ", "s ", ", " and "\xC2\xA0" */
            if ((data[1] == ' ' &&
                 (data[0] == 'e' || data[0] == 's' || data[0] == ',')) ||
                (data[0] == 0xC2 && data[1] == 0xA0))
            {
                WordList list = new(Buckets[(int)Hash(&data[2])], data + 2, true, true);
                while (list.MoveNext(out uint w))
                {
                    nuint l = w & 0x1F;
                    nuint n = (nuint)1 << SizeBits(l);
                    nuint id = w >> 16;
                    if (Transform(w) == 0 &&
                        IsMatch(l, id, Transform(w), &data[2], maxLength - 2))
                    {
                        if (data[0] == 0xC2)
                        {
                            AddMatch(id + 102 * n, l + 2, l, matches);
                            hasFoundMatch = true;
                        }
                        else if (l + 2 < maxLength && data[l + 2] == ' ')
                        {
                            nuint t = (nuint)(data[0] == 'e' ? 18 : (data[0] == 's' ? 7 : 13));
                            AddMatch(id + t * n, l + 3, l, matches);
                            hasFoundMatch = true;
                        }
                    }
                }
            }
        }
        if (maxLength >= 9)
        {
            /* Transforms with prefixes " the " and ".com/" */
            if ((data[0] == ' ' && data[1] == 't' && data[2] == 'h' &&
                 data[3] == 'e' && data[4] == ' ') ||
                (data[0] == '.' && data[1] == 'c' && data[2] == 'o' &&
                 data[3] == 'm' && data[4] == '/'))
            {
                WordList list = new(Buckets[(int)Hash(&data[5])], data + 5, true, true);
                while (list.MoveNext(out uint w))
                {
                    nuint l = w & 0x1F;
                    nuint n = (nuint)1 << SizeBits(l);
                    nuint id = w >> 16;
                    if (Transform(w) == 0 &&
                        IsMatch(l, id, Transform(w), &data[5], maxLength - 5))
                    {
                        AddMatch(id + (nuint)(data[0] == ' ' ? 41 : 72) * n, l + 5, l, matches);
                        hasFoundMatch = true;
                        if (l + 5 < maxLength)
                        {
                            byte* s = &data[l + 5];
                            if (data[0] == ' ')
                            {
                                if (l + 8 < maxLength &&
                                    s[0] == ' ' && s[1] == 'o' && s[2] == 'f' && s[3] == ' ')
                                {
                                    AddMatch(id + 62 * n, l + 9, l, matches);
                                    if (l + 12 < maxLength &&
                                        s[4] == 't' && s[5] == 'h' && s[6] == 'e' && s[7] == ' ')
                                    {
                                        AddMatch(id + 73 * n, l + 13, l, matches);
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
        return hasFoundMatch;
    }
}
