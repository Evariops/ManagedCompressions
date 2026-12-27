using System;
using System.Collections.Generic;
using System.Linq;
using ManagedCompressions.Xz.Internal;
using Xunit;
using static ManagedCompressions.Xz.Tests.NativeLzma;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// A symbol that takes nearly all the input a symbol can, cut at each of its bytes against an
/// inaccessible page: the decoder's loop, which reads without a check while 20 bytes are left, faults
/// there if it starts on such a symbol with fewer than it takes. Ordinary symbols, corrupted or not,
/// take a few bytes and never show it: here each bit goes against what the model has learnt.
/// </summary>
public sealed unsafe class LongestSymbolTests
{
    /// <summary>What the symbol takes at least, for the cuts to reach below the margin.</summary>
    private const int Longest = 17;

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    [InlineData(20)]
    [InlineData(30)]
    [InlineData(40)]
    public void A_cut_in_the_longest_symbol_reads_nothing_past_it(int literalsBefore)
    {
        SymbolWriter writer = Write(literalsBefore, out int before, out int symbolStart);
        int symbolEnd = writer.Taken;
        int taken = symbolEnd - symbolStart;
        Assert.InRange(taken, Longest, LzmaSymbolDecoder.InputRequired);
        byte[] content = writer.Content.ToArray();
        byte[] input = [.. writer.Finish(), 0];

        // The stream is one: liblzma reads it.
        OptionsLzma options = Preset(6);
        (options.Lc, options.Lp, options.Pb) = (0, 0, 0);
        Assert.Equal(Ret.StreamEnd, RawDecodeWhole(input, options, lzma2: false, (ulong)content.Length, out byte[] theirs, out int leftover));
        Assert.InRange(leftover, 0, 1);
        Assert.True(content.AsSpan().SequenceEqual(theirs));

        using var source = new GuardedBuffer(input.Length);
        using var destination = new GuardedBuffer(content.Length);
        var decoder = new LzmaSymbolDecoder();
        for (int cut = symbolStart; cut <= input.Length; cut++)
        {
            Span<byte> src = source.AtEnd(cut);
            input.AsSpan(0, cut).CopyTo(src);
            Span<byte> dst = destination.AtEnd(content.Length);
            decoder.Reset(0, 0, 0);
            fixed (byte* start = src)
            fixed (byte* output = dst)
            {
                byte* position = output;
                byte* end = output + content.Length;
                LzmaStatus status = decoder.DecodeChunk(start, start + cut, out nint consumed, 0, content.Length, ref position, end, end);
                int written = (int)(position - output);
                Assert.True(content.AsSpan(0, written).SequenceEqual(dst[..written]), $"cut at {cut} of {input.Length}: another content");
                Assert.Equal(cut < symbolEnd ? before : content.Length, written);
                Assert.Equal(cut < input.Length - leftover ? LzmaStatus.InputEnd : LzmaStatus.Done, status);
                Assert.Equal(Math.Min(cut, input.Length - leftover), consumed);
            }
        }
    }

    /// <summary>
    /// The model trained against the last symbol, a match of 273 bytes at a distance of 16 bits: each of its
    /// probabilities is taught the other bit, those deepest in their trees first, since those above are
    /// on their way. <paramref name="literals"/> more literals shift where the symbol falls in its bytes.
    /// </summary>
    private static SymbolWriter Write(int literals, out int before, out int symbolStart)
    {
        const int Times = 160;
        const int Slot = 0b011111;
        const int Aligned = 0b1111;
        const int OtherSlot = 0b100000;
        const int OtherAligned = 0;
        var writer = new SymbolWriter();

        // Every distance of 16 bits, and the first of 17, within the content.
        writer.Literal(0);
        while (writer.Content.Count <= 1 << 16)
        {
            writer.Repeat(273);
        }

        // The low four bits of a distance, least significant first. From there on, the other slot and the
        // other low bits leave these trees at their first bit.
        for (int bit = 3; bit >= 0; bit--)
        {
            int other = (Aligned ^ (1 << bit)) & ((2 << bit) - 1);
            Teach(() => writer.Match(OtherSlot, other, 273));
        }

        // The slot, most significant bit first, then the length's last eight bits.
        for (int bit = 0; bit < 6; bit++)
        {
            int other = ((Slot >> bit) ^ 1) << bit;
            Teach(() => writer.Match(other, OtherAligned, 273));
        }

        for (int bit = 0; bit < 8; bit++)
        {
            int other = ((0xFF >> bit) ^ 1) << bit;
            Teach(() => writer.Match(OtherSlot, OtherAligned, 18 + other));
        }

        // The length's first two bits, then a match rather than a repeat, and a match rather than a
        // literal, after three literals.
        Teach(() => writer.Match(OtherSlot, OtherAligned, 10));
        Teach(() => writer.Match(OtherSlot, OtherAligned, 2));
        Teach(() =>
        {
            writer.Literal(0);
            writer.Literal(0);
            writer.Literal(0);
            writer.Repeat(2);
        });
        for (int i = 0; i < Times + literals; i++)
        {
            writer.Literal(0);
        }

        // One whose last bit goes against the model too, and leaves the range low for the symbol to come.
        writer.Literal(1);
        before = writer.Content.Count;
        symbolStart = writer.Taken;
        writer.Match(Slot, Aligned, 273);
        return writer;

        static void Teach(System.Action symbol)
        {
            for (int i = 0; i < Times; i++)
            {
                symbol();
            }
        }
    }

    /// <summary>LZMA's symbols as <c>lzma_encoder.c</c> writes them, with lc, lp and pb at 0, and the content they stand for.</summary>
    private sealed class SymbolWriter
    {
        private readonly ushort[] _isMatch = Half(12);
        private readonly ushort[] _isRep = Half(12);
        private readonly ushort[] _isRep0 = Half(12);
        private readonly ushort[] _isRep0Long = Half(12);
        private readonly ushort[] _slots = Half(4 << 6);
        private readonly ushort[] _near = Half(1 << 7);
        private readonly ushort[] _align = Half(1 << 4);
        private readonly ushort[] _matchLengths = Half(2 + 256 + 256);
        private readonly ushort[] _repeatLengths = Half(2 + 256 + 256);
        private readonly ushort[] _literals = Half(0x300);
        private readonly List<byte> _output = [];
        private ulong _low;
        private uint _range = uint.MaxValue;
        private byte _cache;
        private int _pending = 1;
        private int _state;
        private int _distance;

        public List<byte> Content { get; } = [];

        /// <summary>The bytes a decoder has taken at this point: five to start, then one each time the range is low.</summary>
        public int Taken { get; private set; } = 5;

        private static ushort[] Half(int count) => Enumerable.Repeat((ushort)1024, count).ToArray();

        public void Literal(byte value)
        {
            Bit(ref _isMatch[_state], 0);
            if (_state < 7)
            {
                Tree(_literals, 0, 8, value);
                _state = Math.Max(_state - 3, 0);
            }
            else
            {
                int match = Content[^(_distance + 1)];
                int agree = 0x100;
                for (int node = 1, bit = 7; bit >= 0; bit--)
                {
                    int there = ((match >> bit) & 1) << 8;
                    int own = (value >> bit) & 1;
                    Bit(ref _literals[agree + (there & agree) + node], own);
                    agree = there == own << 8 ? agree : 0;
                    node = (2 * node) + own;
                }

                _state -= _state < 10 ? 3 : 6;
            }

            Content.Add(value);
        }

        /// <summary>
        /// A match at the first distance of <paramref name="slot"/>, plus, from slot 14 on, its low four bits,
        /// <paramref name="aligned"/>.
        /// </summary>
        public void Match(int slot, int aligned, int length)
        {
            Bit(ref _isMatch[_state], 1);
            Bit(ref _isRep[_state], 0);
            Length(_matchLengths, length);
            Tree(_slots, Math.Min(length - 2, 3) << 6, 6, slot);
            _distance = slot;
            if (slot >= 4)
            {
                int bits = (slot >> 1) - 1;
                _distance = (2 | (slot & 1)) << bits;
                if (slot < 14)
                {
                    // The first distance of the slot: a tree of its own, and zeros.
                    for (int node = 1, bit = 0; bit < bits; bit++, node *= 2)
                    {
                        Bit(ref _near[_distance - slot + node], 0);
                    }
                }
                else
                {
                    for (int bit = bits; bit > 4; bit--)
                    {
                        Direct(0);
                    }

                    _distance += aligned;
                    for (int node = 1, bit = 0; bit < 4; bit++)
                    {
                        int own = (aligned >> bit) & 1;
                        Bit(ref _align[node], own);
                        node = (2 * node) + own;
                    }
                }
            }

            _state = _state < 7 ? 7 : 10;
            Copy(length);
        }

        /// <summary>A match at the last distance.</summary>
        public void Repeat(int length)
        {
            Bit(ref _isMatch[_state], 1);
            Bit(ref _isRep[_state], 1);
            Bit(ref _isRep0[_state], 0);
            Bit(ref _isRep0Long[_state], 1);
            Length(_repeatLengths, length);
            _state = _state < 7 ? 8 : 11;
            Copy(length);
        }

        /// <summary>The range coder's last five bytes, and the stream.</summary>
        public byte[] Finish()
        {
            for (int i = 0; i < 5; i++)
            {
                ShiftLow();
            }

            return _output.ToArray();
        }

        private void Copy(int length)
        {
            for (int i = 0; i < length; i++)
            {
                Content.Add(Content[^(_distance + 1)]);
            }
        }

        /// <summary>Two choices, then the trees of 8 lengths, 8 more, and the last 256.</summary>
        private void Length(ushort[] coder, int length)
        {
            Bit(ref coder[0], length < 10 ? 0 : 1);
            if (length < 10)
            {
                Tree(coder, 2, 3, length - 2);
                return;
            }

            Bit(ref coder[1], length < 18 ? 0 : 1);
            if (length < 18)
            {
                Tree(coder, 130, 3, length - 10);
            }
            else
            {
                Tree(coder, 258, 8, length - 18);
            }
        }

        private void Tree(ushort[] probabilities, int first, int bits, int value)
        {
            for (int node = 1, bit = bits - 1; bit >= 0; bit--)
            {
                int own = (value >> bit) & 1;
                Bit(ref probabilities[first + node], own);
                node = (2 * node) + own;
            }
        }

        private void Bit(ref ushort probability, int bit)
        {
            Normalize();
            uint bound = (_range >> 11) * probability;
            if (bit == 0)
            {
                _range = bound;
                probability += (ushort)((2048 - probability) >> 5);
            }
            else
            {
                _low += bound;
                _range -= bound;
                probability -= (ushort)(probability >> 5);
            }
        }

        private void Direct(int bit)
        {
            Normalize();
            _range >>= 1;
            _low += bit == 0 ? 0 : _range;
        }

        private void Normalize()
        {
            if (_range < 1 << 24)
            {
                _range <<= 8;
                ShiftLow();
                Taken++;
            }
        }

        private void ShiftLow()
        {
            if ((uint)_low < 0xFF000000 || _low >> 32 != 0)
            {
                for (; _pending != 0; _pending--)
                {
                    _output.Add((byte)(_cache + (byte)(_low >> 32)));
                    _cache = 0xFF;
                }

                _cache = (byte)(_low >> 24);
            }

            _pending++;
            _low = (_low & 0x00FFFFFF) << 8;
        }
    }
}
