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
    private readonly LzmaDecoder _lzma = new();

    /// <summary>
    /// The dictionary size liblzma's LZ decoder works with: at least 4 KiB, rounded up to a multiple of
    /// 16 (<c>lzma_lz_decoder_init</c>). A distance reaches at most this far back.
    /// </summary>
    public static nint RoundDictionarySize(uint size) => (nint)((Math.Max(size, 4096u) + 15L) & ~15L);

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
        bool needDictionaryReset = true;
        bool needProperties = true;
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
                if (control == 0)
                {
                    status = Lzma2Status.End;
                    break;
                }

                if (control >= 0xE0 || control == 1)
                {
                    needProperties = true;
                    needDictionaryReset = true;
                }
                else if (needDictionaryReset)
                {
                    status = Lzma2Status.Corrupt;
                    break;
                }

                if (control >= 0x80)
                {
                    if (control < 0xC0)
                    {
                        if (needProperties)
                        {
                            status = Lzma2Status.Corrupt;
                            break;
                        }

                        if (control >= 0xA0)
                        {
                            _lzma.ResetState();
                        }
                    }
                }
                else if (control > 2)
                {
                    status = Lzma2Status.Corrupt;
                    break;
                }

                if (needDictionaryReset)
                {
                    // liblzma returns to its caller to reset the dictionary, and stops there when
                    // its output is full.
                    needDictionaryReset = false;
                    dictionary = pos;
                    if (pos == outputEnd)
                    {
                        status = Lzma2Status.OutputFull;
                        break;
                    }
                }

                if (control < 0x80)
                {
                    // Stored bytes: their size - 1, big-endian, then the bytes.
                    if (sourceLength - inPos < 2)
                    {
                        status = Lzma2Status.Truncated;
                        break;
                    }

                    int size = ((src[inPos] << 8) | src[inPos + 1]) + 1;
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

                // An LZMA chunk: bits 16-20 of its content's size - 1 in the control byte, then the
                // low 16 bits and its compressed size - 1, big-endian, then properties when it brings them.
                int headerLeft = control >= 0xC0 ? 5 : 4;
                if (sourceLength - inPos < 4)
                {
                    status = Lzma2Status.Truncated;
                    break;
                }

                int contentSize = (int)(((control & 0x1F) << 16) | ((uint)src[inPos] << 8) | src[inPos + 1]) + 1;
                int compressedSize = ((src[inPos + 2] << 8) | src[inPos + 3]) + 1;
                if (headerLeft == 5)
                {
                    if (sourceLength - inPos < 5)
                    {
                        status = Lzma2Status.Truncated;
                        break;
                    }

                    // lzma_lzma_lclppb_decode: (pb * 5 + lp) * 9 + lc, with lc + lp at most 4.
                    int properties = src[inPos + 4];
                    if (properties > ((4 * 5) + 4) * 9 + 8)
                    {
                        status = Lzma2Status.Corrupt;
                        break;
                    }

                    int pb = properties / (9 * 5);
                    properties -= pb * 9 * 5;
                    int lp = properties / 9;
                    int lc = properties - (lp * 9);
                    if (lc + lp > 4)
                    {
                        status = Lzma2Status.Corrupt;
                        break;
                    }

                    _lzma.Reset(lc, lp, pb);
                    needProperties = false;
                }

                inPos += headerLeft;
                int inputEnd = (int)Math.Min(sourceLength, (long)inPos + compressedSize + 1);
                LzmaStatus chunk = _lzma.DecodeChunk(
                    src + inPos, src + inputEnd, out nint chunkConsumed, dictionary, dictionarySize, ref pos, pos + contentSize, outputEnd);

                // Read past its compressed size, the chunk is corrupt, whatever else stopped it.
                if (chunkConsumed > compressedSize)
                {
                    inPos += (int)chunkConsumed;
                    status = Lzma2Status.Corrupt;
                    break;
                }

                inPos += (int)chunkConsumed;
                if (chunk == LzmaStatus.Done)
                {
                    if (chunkConsumed != compressedSize)
                    {
                        status = Lzma2Status.Corrupt;
                        break;
                    }

                    continue;
                }

                status = chunk switch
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
