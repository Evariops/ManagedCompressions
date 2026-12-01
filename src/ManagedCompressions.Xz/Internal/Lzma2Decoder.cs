using System;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Xz.Internal;

/// <summary>How LZMA2 data's decoding stopped.</summary>
internal enum Lzma2Status
{
    /// <summary>The end marker is read: the data is decoded.</summary>
    End,

    /// <summary>The source ends before the end marker.</summary>
    Truncated,

    /// <summary>The destination is full before the end marker.</summary>
    OutputFull,

    /// <summary>The data is corrupt.</summary>
    Corrupt,
}

/// <summary>
/// The LZMA2 decoder of liblzma 5.8.4 (<c>lzma2_decoder.c</c>): chunks of LZMA data or stored bytes,
/// each behind a control byte that says what it resets, until a control byte of zero.
/// </summary>
/// <remarks>
/// <para>
/// A control byte of <c>0x01</c> or <c>0xE0</c> and above resets the dictionary, which the first chunk
/// must do; after a dictionary reset, the next LZMA chunk must bring properties (<c>0xC0</c> and above).
/// <c>0xA0</c> and above reset the LZMA state; <c>0x03</c> to <c>0x7F</c> are invalid. An LZMA chunk
/// must decode to exactly its content and read exactly its compressed bytes, and liblzma lets it read
/// one byte past them to tell so: a chunk that reads that byte is corrupt.
/// </para>
/// <para>
/// The data decodes at once into a destination that is also its dictionary, as liblzma would
/// decode it in one call with all its input and an output buffer of the destination's size.
/// </para>
/// </remarks>
internal sealed unsafe class Lzma2Decoder
{
    private readonly LzmaSymbolDecoder _lzma = new();
    private bool _needDictionaryReset;
    private bool _needProperties;

    /// <summary>
    /// The dictionary size liblzma's LZ decoder works with: at least 4 KiB, rounded up to a multiple of
    /// 16 (<c>lzma_lz_decoder_init</c>). A distance reaches at most this far back.
    /// </summary>
    public static nint RoundDictionarySize(uint size) => (nint)((Math.Max(size, 4096u) + 15L) & ~15L);

    /// <summary>What a control byte starts.</summary>
    public enum Chunk
    {
        /// <summary>Nothing: the end marker.</summary>
        End,

        /// <summary>Stored bytes, behind their size (2 bytes).</summary>
        Stored,

        /// <summary>LZMA data, behind its sizes (4 bytes).</summary>
        Lzma,

        /// <summary>LZMA data, behind its sizes and new properties (5 bytes).</summary>
        LzmaWithProperties,

        /// <summary>A control byte the state does not allow: the data is corrupt.</summary>
        Corrupt,
    }

    /// <summary>Starts new data: the first chunk must reset the dictionary.</summary>
    public void Reset()
    {
        _needDictionaryReset = true;
        _needProperties = true;
    }

    /// <summary>
    /// Reads a control byte, as liblzma's <c>SEQ_CONTROL</c> does: checks it against the resets the
    /// data needs and applies a state reset. <paramref name="dictionaryReset"/> says whether it resets
    /// the dictionary, which the caller does.
    /// </summary>
    public Chunk Control(uint control, out bool dictionaryReset)
    {
        dictionaryReset = false;
        if (control == 0)
        {
            return Chunk.End;
        }

        if (control >= 0xE0 || control == 1)
        {
            _needProperties = true;
            _needDictionaryReset = true;
        }
        else if (_needDictionaryReset)
        {
            return Chunk.Corrupt;
        }

        if (control >= 0x80)
        {
            if (control < 0xC0)
            {
                if (_needProperties)
                {
                    return Chunk.Corrupt;
                }

                if (control >= 0xA0)
                {
                    _lzma.ResetState();
                }
            }
        }
        else if (control > 2)
        {
            return Chunk.Corrupt;
        }

        if (_needDictionaryReset)
        {
            _needDictionaryReset = false;
            dictionaryReset = true;
        }

        return control < 0x80 ? Chunk.Stored : control >= 0xC0 ? Chunk.LzmaWithProperties : Chunk.Lzma;
    }

    /// <summary>
    /// Takes the properties an LZMA chunk brings, <c>(pb * 5 + lp) * 9 + lc</c> with <c>lc + lp</c> at
    /// most 4 (<c>lzma_lzma_lclppb_decode</c>), and resets the state with them; false when they are invalid.
    /// </summary>
    public bool Properties(int properties)
    {
        if (properties > ((4 * 5) + 4) * 9 + 8)
        {
            return false;
        }

        int pb = properties / (9 * 5);
        properties -= pb * 9 * 5;
        int lp = properties / 9;
        int lc = properties - (lp * 9);
        if (lc + lp > 4)
        {
            return false;
        }

        _lzma.Reset(lc, lp, pb);
        _needProperties = false;
        return true;
    }

    /// <summary>An LZMA chunk's content size: bits 16-20 of it, less one, in the control byte, then the low 16 bits, big-endian.</summary>
    public static int ContentSize(uint control, byte high, byte low) => (int)(((control & 0x1F) << 16) | ((uint)high << 8) | low) + 1;

    /// <summary>A size of 16 bits, less one, big-endian: a stored chunk's, an LZMA chunk's compressed size.</summary>
    public static int Size16(byte high, byte low) => ((high << 8) | low) + 1;

    /// <inheritdoc cref="LzmaSymbolDecoder.DecodeChunk"/>
    public LzmaStatus DecodeChunk(
        byte* input, byte* inputEnd, out nint consumed, long sinceReset, nint dictionarySize, ref byte* position, byte* chunkEnd, byte* outputEnd) =>
        _lzma.DecodeChunk(input, inputEnd, out consumed, sinceReset, dictionarySize, ref position, chunkEnd, outputEnd);

    /// <summary>
    /// Decodes LZMA2 data from the start of <paramref name="source"/> into
    /// <paramref name="destination"/> from <paramref name="position"/>, through its end marker.
    /// </summary>
    /// <param name="source">The data, possibly followed by other bytes, which are left alone.</param>
    /// <param name="consumed">The bytes read: through the end marker when the data is decoded.</param>
    /// <param name="destination">The output; nothing before <paramref name="position"/> is read.</param>
    /// <param name="position">Where the content starts; on return, where it stopped.</param>
    /// <param name="dictionarySize">The dictionary's size, as <see cref="RoundDictionarySize"/> rounds it.</param>
    public Lzma2Status Decode(ReadOnlySpan<byte> source, out int consumed, Span<byte> destination, ref int position, nint dictionarySize)
    {
        Reset();
        int inPos = 0;
        int sourceLength = source.Length;
        Lzma2Status status;

        fixed (byte* src = source)
        fixed (byte* dst = destination)
        {
            byte* outputEnd = dst + destination.Length;
            byte* dictionary = dst + position;
            byte* pos = dst + position;
            while (true)
            {
                if (inPos >= sourceLength)
                {
                    status = Lzma2Status.Truncated;
                    break;
                }

                uint control = src[inPos++];
                Chunk chunk = Control(control, out bool dictionaryReset);
                if (chunk == Chunk.End)
                {
                    status = Lzma2Status.End;
                    break;
                }

                if (chunk == Chunk.Corrupt)
                {
                    status = Lzma2Status.Corrupt;
                    break;
                }

                if (dictionaryReset)
                {
                    // liblzma returns to its caller to reset the dictionary, and stops there when
                    // its output is full.
                    dictionary = pos;
                    if (pos == outputEnd)
                    {
                        status = Lzma2Status.OutputFull;
                        break;
                    }
                }

                if (chunk == Chunk.Stored)
                {
                    if (sourceLength - inPos < 2)
                    {
                        status = Lzma2Status.Truncated;
                        break;
                    }

                    int size = Size16(src[inPos], src[inPos + 1]);
                    inPos += 2;

                    // As many as both ends allow, as liblzma copies them: what a container counts of
                    // the data read and written includes them.
                    int available = sourceLength - inPos;
                    int count = (int)Math.Min(Math.Min(size, available), outputEnd - pos);
                    Bounds.Range(inPos, count, sourceLength);
                    Bounds.Within(pos, count, dst, outputEnd);
                    Buffer.MemoryCopy(src + inPos, pos, count, count);
                    inPos += count;
                    pos += count;
                    if (count < size)
                    {
                        // The input ran out first, or with the room: cut short; otherwise no room.
                        status = count == available ? Lzma2Status.Truncated : Lzma2Status.OutputFull;
                        break;
                    }

                    continue;
                }

                int headerLength = chunk == Chunk.LzmaWithProperties ? 5 : 4;
                if (sourceLength - inPos < 4)
                {
                    status = Lzma2Status.Truncated;
                    break;
                }

                int contentSize = ContentSize(control, src[inPos], src[inPos + 1]);
                int compressedSize = Size16(src[inPos + 2], src[inPos + 3]);
                if (headerLength == 5)
                {
                    if (sourceLength - inPos < 5)
                    {
                        status = Lzma2Status.Truncated;
                        break;
                    }

                    if (!Properties(src[inPos + 4]))
                    {
                        status = Lzma2Status.Corrupt;
                        break;
                    }
                }

                inPos += headerLength;
                int inputEnd = (int)Math.Min(sourceLength, (long)inPos + compressedSize + 1);
                LzmaStatus lzma = _lzma.DecodeChunk(
                    src + inPos, src + inputEnd, out nint chunkConsumed, pos - dictionary, dictionarySize, ref pos, pos + contentSize, outputEnd);

                // Read past its compressed size, the chunk is corrupt, whatever else stopped it.
                if (chunkConsumed > compressedSize)
                {
                    inPos += (int)chunkConsumed;
                    status = Lzma2Status.Corrupt;
                    break;
                }

                inPos += (int)chunkConsumed;
                if (lzma == LzmaStatus.Done)
                {
                    if (chunkConsumed != compressedSize)
                    {
                        status = Lzma2Status.Corrupt;
                        break;
                    }

                    continue;
                }

                status = lzma switch
                {
                    LzmaStatus.InputEnd => Lzma2Status.Truncated,
                    LzmaStatus.OutputFull => Lzma2Status.OutputFull,
                    _ => Lzma2Status.Corrupt,
                };
                break;
            }

            position = (int)(pos - dst);
        }

        // Cut short, liblzma reads every byte it is given, a chunk header's included.
        consumed = status == Lzma2Status.Truncated ? sourceLength : inPos;
        return status;
    }
}
