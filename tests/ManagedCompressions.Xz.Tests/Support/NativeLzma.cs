using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// liblzma, the oracle: <c>tools/native-ref/out/liblzma_ref</c>, built from xz-utils' sources by
/// <c>tools/native-ref/build-xz.sh</c>, or the library <c>LZMA_REF</c> names. The tests require it.
/// </summary>
internal static unsafe class NativeLzma
{
    /// <summary><c>lzma_ret</c>.</summary>
    public enum Ret
    {
        Ok = 0,
        StreamEnd = 1,
        NoCheck = 2,
        UnsupportedCheck = 3,
        GetCheck = 4,
        MemError = 5,
        MemlimitError = 6,
        FormatError = 7,
        OptionsError = 8,
        DataError = 9,
        BufError = 10,
        ProgError = 11,
    }

    /// <summary><c>lzma_action</c>.</summary>
    public enum Action
    {
        Run = 0,
        SyncFlush = 1,
        FullFlush = 2,
        Finish = 3,
        FullBarrier = 4,
    }

    /// <summary><c>lzma_check</c>.</summary>
    public enum Check
    {
        None = 0,
        Crc32 = 1,
        Crc64 = 4,
        Sha256 = 10,
    }

    /// <summary>The filter identifiers of <c>lzma/*.h</c>.</summary>
    public static class FilterId
    {
        public const ulong Lzma1 = 0x4000000000000001;
        public const ulong Lzma1Ext = 0x4000000000000002;
        public const ulong Lzma2 = 0x21;
        public const ulong Delta = 0x03;
        public const ulong X86 = 0x04;
        public const ulong PowerPC = 0x05;
        public const ulong IA64 = 0x06;
        public const ulong Arm = 0x07;
        public const ulong ArmThumb = 0x08;
        public const ulong Sparc = 0x09;
        public const ulong Arm64 = 0x0A;
        public const ulong RiscV = 0x0B;
        public const ulong End = ulong.MaxValue;
    }

    /// <summary><c>lzma_stream_decoder</c>'s flags.</summary>
    public const uint TellNoCheck = 0x01;
    public const uint TellUnsupportedCheck = 0x02;
    public const uint TellAnyCheck = 0x04;
    public const uint Concatenated = 0x08;
    public const uint IgnoreCheck = 0x10;

    /// <summary><c>LZMA_PRESET_EXTREME</c>.</summary>
    public const uint PresetExtreme = 1u << 31;

    /// <summary><c>lzma_filter</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Filter
    {
        public ulong Id;
        public void* Options;
    }

    /// <summary><c>lzma_options_lzma</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct OptionsLzma
    {
        public uint DictSize;
        public byte* PresetDict;
        public uint PresetDictSize;
        public uint Lc;
        public uint Lp;
        public uint Pb;
        public int Mode;
        public uint NiceLen;
        public int MatchFinder;
        public uint Depth;
        public uint ExtFlags;
        public uint ExtSizeLow;
        public uint ExtSizeHigh;
        private uint _reservedInt4;
        private uint _reservedInt5;
        private uint _reservedInt6;
        private uint _reservedInt7;
        private uint _reservedInt8;
        private int _reservedEnum1;
        private int _reservedEnum2;
        private int _reservedEnum3;
        private int _reservedEnum4;
        private nint _reservedPtr1;
        private nint _reservedPtr2;
    }

    /// <summary><c>lzma_options_delta</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct DeltaOptions
    {
        public int Type;
        public uint Dist;
        private uint _reservedInt1;
        private uint _reservedInt2;
        private uint _reservedInt3;
        private uint _reservedInt4;
        private nint _reservedPtr1;
        private nint _reservedPtr2;
    }

    /// <summary><c>lzma_options_bcj</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct BcjOptions
    {
        public uint StartOffset;
    }

    /// <summary><c>lzma_mt</c>: the multithreaded encoder's options.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Mt
    {
        public uint Flags;
        public uint Threads;
        public ulong BlockSize;
        public uint Timeout;
        public uint Preset;
        public Filter* Filters;
        public Check Check;
        private int _reservedEnum1;
        private int _reservedEnum2;
        private int _reservedEnum3;
        private uint _reservedInt1;
        private uint _reservedInt2;
        private uint _reservedInt3;
        private uint _reservedInt4;
        public ulong MemlimitThreading;
        public ulong MemlimitStop;
        private ulong _reservedInt7;
        private ulong _reservedInt8;
        private nint _reservedPtr1;
        private nint _reservedPtr2;
        private nint _reservedPtr3;
        private nint _reservedPtr4;
    }

    /// <summary><c>lzma_stream</c>; <c>LZMA_STREAM_INIT</c> is all zeros.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Stream
    {
        public byte* NextIn;
        public nuint AvailIn;
        public ulong TotalIn;
        public byte* NextOut;
        public nuint AvailOut;
        public ulong TotalOut;
        private nint _allocator;
        private nint _internal;
        private nint _reservedPtr1;
        private nint _reservedPtr2;
        private nint _reservedPtr3;
        private nint _reservedPtr4;
        private ulong _seekPos;
        private ulong _reservedInt2;
        private nuint _reservedInt3;
        private nuint _reservedInt4;
        private int _reservedEnum1;
        private int _reservedEnum2;
    }

    /// <summary><c>lzma_block</c>, version 1.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Block
    {
        public uint Version;
        public uint HeaderSize;
        public Check Check;
        public ulong CompressedSize;
        public ulong UncompressedSize;
        public Filter* Filters;
        public fixed byte RawCheck[64];
        private nint _reservedPtr1;
        private nint _reservedPtr2;
        private nint _reservedPtr3;
        private uint _reservedInt1;
        private uint _reservedInt2;
        private ulong _reservedInt3;
        private ulong _reservedInt4;
        private ulong _reservedInt5;
        private ulong _reservedInt6;
        private ulong _reservedInt7;
        private ulong _reservedInt8;
        private int _reservedEnum1;
        private int _reservedEnum2;
        private int _reservedEnum3;
        private int _reservedEnum4;
        public byte IgnoreCheck;
        private byte _reservedBool2;
        private byte _reservedBool3;
        private byte _reservedBool4;
        private byte _reservedBool5;
        private byte _reservedBool6;
        private byte _reservedBool7;
        private byte _reservedBool8;
    }

    /// <summary>The library loaded.</summary>
    public static readonly string Name;

    private static readonly nint Library = Load(out Name);

    private static readonly delegate* unmanaged<uint> VersionNumberFn = (delegate* unmanaged<uint>)Export("lzma_version_number");
    private static readonly delegate* unmanaged<byte*, nuint, ulong, ulong> Crc64Fn = (delegate* unmanaged<byte*, nuint, ulong, ulong>)Export("lzma_crc64");
    private static readonly delegate* unmanaged<byte*, nuint, uint, uint> Crc32Fn = (delegate* unmanaged<byte*, nuint, uint, uint>)Export("lzma_crc32");
    private static readonly delegate* unmanaged<OptionsLzma*, uint, byte> LzmaPresetFn = (delegate* unmanaged<OptionsLzma*, uint, byte>)Export("lzma_lzma_preset");
    private static readonly delegate* unmanaged<nuint, nuint> StreamBufferBoundFn = (delegate* unmanaged<nuint, nuint>)Export("lzma_stream_buffer_bound");
    private static readonly delegate* unmanaged<Filter*, nint, byte*, nuint, byte*, nuint*, nuint, Ret> RawBufferEncodeFn =
        (delegate* unmanaged<Filter*, nint, byte*, nuint, byte*, nuint*, nuint, Ret>)Export("lzma_raw_buffer_encode");
    private static readonly delegate* unmanaged<Filter*, nint, byte*, nuint*, nuint, byte*, nuint*, nuint, Ret> RawBufferDecodeFn =
        (delegate* unmanaged<Filter*, nint, byte*, nuint*, nuint, byte*, nuint*, nuint, Ret>)Export("lzma_raw_buffer_decode");
    private static readonly delegate* unmanaged<Filter*, Check, nint, byte*, nuint, byte*, nuint*, nuint, Ret> StreamBufferEncodeFn =
        (delegate* unmanaged<Filter*, Check, nint, byte*, nuint, byte*, nuint*, nuint, Ret>)Export("lzma_stream_buffer_encode");
    private static readonly delegate* unmanaged<uint, Check, nint, byte*, nuint, byte*, nuint*, nuint, Ret> EasyBufferEncodeFn =
        (delegate* unmanaged<uint, Check, nint, byte*, nuint, byte*, nuint*, nuint, Ret>)Export("lzma_easy_buffer_encode");
    private static readonly delegate* unmanaged<ulong*, uint, nint, byte*, nuint*, nuint, byte*, nuint*, nuint, Ret> StreamBufferDecodeFn =
        (delegate* unmanaged<ulong*, uint, nint, byte*, nuint*, nuint, byte*, nuint*, nuint, Ret>)Export("lzma_stream_buffer_decode");
    private static readonly delegate* unmanaged<Stream*, ulong, uint, Ret> StreamDecoderFn = (delegate* unmanaged<Stream*, ulong, uint, Ret>)Export("lzma_stream_decoder");
    private static readonly delegate* unmanaged<Stream*, Filter*, Ret> RawEncoderFn = (delegate* unmanaged<Stream*, Filter*, Ret>)Export("lzma_raw_encoder");
    private static readonly delegate* unmanaged<Stream*, Filter*, Ret> RawDecoderFn = (delegate* unmanaged<Stream*, Filter*, Ret>)Export("lzma_raw_decoder");
    private static readonly delegate* unmanaged<Stream*, Filter*, Check, Ret> StreamEncoderFn = (delegate* unmanaged<Stream*, Filter*, Check, Ret>)Export("lzma_stream_encoder");
    private static readonly delegate* unmanaged<Stream*, Mt*, Ret> StreamEncoderMtFn = (delegate* unmanaged<Stream*, Mt*, Ret>)Export("lzma_stream_encoder_mt");
    private static readonly delegate* unmanaged<Stream*, OptionsLzma*, Ret> AloneEncoderFn = (delegate* unmanaged<Stream*, OptionsLzma*, Ret>)Export("lzma_alone_encoder");
    private static readonly delegate* unmanaged<Stream*, ulong, Ret> AloneDecoderFn = (delegate* unmanaged<Stream*, ulong, Ret>)Export("lzma_alone_decoder");
    private static readonly delegate* unmanaged<Block*, nint, byte*, Ret> BlockHeaderDecodeFn = (delegate* unmanaged<Block*, nint, byte*, Ret>)Export("lzma_block_header_decode");
    private static readonly delegate* unmanaged<Stream*, Block*, Ret> BlockDecoderFn = (delegate* unmanaged<Stream*, Block*, Ret>)Export("lzma_block_decoder");
    private static readonly delegate* unmanaged<Filter*, nint, void> FiltersFreeFn = (delegate* unmanaged<Filter*, nint, void>)Export("lzma_filters_free");
    private static readonly delegate* unmanaged<Stream*, Action, Ret> CodeFn = (delegate* unmanaged<Stream*, Action, Ret>)Export("lzma_code");
    private static readonly delegate* unmanaged<Stream*, void> EndFn = (delegate* unmanaged<Stream*, void>)Export("lzma_end");

    /// <summary><c>lzma_version_number</c>: major * 10000000 + minor * 10000 + patch * 10 + stability (2 = stable).</summary>
    public static uint VersionNumber => VersionNumberFn();

    /// <summary><c>lzma_crc64</c>: the CRC-64 of <paramref name="crc"/>'s data followed by <paramref name="data"/>.</summary>
    public static ulong Crc64(ReadOnlySpan<byte> data, ulong crc = 0)
    {
        fixed (byte* p = data)
        {
            return Crc64Fn(p, (nuint)data.Length, crc);
        }
    }

    /// <summary><c>lzma_crc32</c>.</summary>
    public static uint Crc32(ReadOnlySpan<byte> data, uint crc = 0)
    {
        fixed (byte* p = data)
        {
            return Crc32Fn(p, (nuint)data.Length, crc);
        }
    }

    /// <summary><c>lzma_stream_buffer_bound</c>.</summary>
    public static long StreamBufferBound(long length) => (long)StreamBufferBoundFn((nuint)length);

    /// <summary><c>lzma_lzma_preset</c>: the LZMA options of a preset, 0 to 9, <see cref="PresetExtreme"/> or-ed in.</summary>
    public static OptionsLzma Preset(uint preset)
    {
        OptionsLzma options = default;
        if (LzmaPresetFn(&options, preset) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(preset), preset, "liblzma has no such preset");
        }

        return options;
    }

    /// <summary>
    /// Raw LZMA2 (no container) as <c>lzma_raw_buffer_encode</c> writes it with <paramref name="options"/>,
    /// after the filters <paramref name="before"/> it, if any.
    /// </summary>
    public static byte[] RawEncode(ReadOnlySpan<byte> data, OptionsLzma options, params ReadOnlySpan<Filter> before)
    {
        byte[] output = new byte[data.Length + data.Length / 8 + 4096];
        Filter* chain = stackalloc Filter[before.Length + 2];
        for (int i = 0; i < before.Length; i++)
        {
            chain[i] = before[i];
        }

        chain[before.Length] = new Filter { Id = FilterId.Lzma2, Options = &options };
        chain[before.Length + 1] = new Filter { Id = FilterId.End };
        nuint written = 0;
        Ret ret;
        byte dummy = 0;
        fixed (byte* src = data)
        fixed (byte* dst = output)
        {
            ret = RawBufferEncodeFn(chain, 0, src == null ? &dummy : src, (nuint)data.Length, dst, &written, (nuint)output.Length);
        }

        return ret == Ret.Ok ? output.AsSpan(0, (int)written).ToArray() : throw new InvalidOperationException($"lzma_raw_buffer_encode: {ret}");
    }


    /// <summary>
    /// Raw LZMA1 as <c>lzma_raw_buffer_encode</c> writes it with <c>LZMA_FILTER_LZMA1EXT</c>: ended by the
    /// end of payload marker when <paramref name="endMarker"/>, otherwise by nothing (its size known elsewhere).
    /// </summary>
    public static byte[] RawLzma1Encode(ReadOnlySpan<byte> data, OptionsLzma options, bool endMarker)
    {
        options.ExtFlags = endMarker ? 1u : 0u;
        byte[] output = new byte[data.Length + (data.Length / 4) + 4096];
        Filter* chain = stackalloc Filter[2];
        chain[0] = new Filter { Id = FilterId.Lzma1Ext, Options = &options };
        chain[1] = new Filter { Id = FilterId.End };
        nuint written = 0;
        Ret ret;
        byte dummy = 0;
        fixed (byte* src = data)
        fixed (byte* dst = output)
        {
            ret = RawBufferEncodeFn(chain, 0, src == null ? &dummy : src, (nuint)data.Length, dst, &written, (nuint)output.Length);
        }

        return ret == Ret.Ok ? output.AsSpan(0, (int)written).ToArray() : throw new InvalidOperationException($"lzma_raw_buffer_encode: {ret}");
    }

    /// <summary>A <c>.lzma</c> header: the properties of <paramref name="options"/>, <paramref name="dictionary"/>, <paramref name="size"/>.</summary>
    public static byte[] AloneHeader(OptionsLzma options, uint dictionary, ulong size)
    {
        byte[] header = new byte[13];
        header[0] = (byte)((((options.Pb * 5) + options.Lp) * 9) + options.Lc);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(1), dictionary);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(5), size);
        return header;
    }
    /// <summary>
    /// <c>lzma_raw_buffer_decode</c> of raw LZMA2 with a dictionary of <paramref name="dictionarySize"/>
    /// bytes, after the filters <paramref name="before"/> it, if any, into <paramref name="destination"/>:
    /// its verdict, and on <see cref="Ret.Ok"/> the bytes read and written.
    /// </summary>
    public static Ret RawDecode(ReadOnlySpan<byte> raw, uint dictionarySize, Span<byte> destination, out int consumed, out int written, params ReadOnlySpan<Filter> before)
    {
        OptionsLzma options = Preset(6);
        options.DictSize = dictionarySize;
        Filter* chain = stackalloc Filter[before.Length + 2];
        for (int i = 0; i < before.Length; i++)
        {
            chain[i] = before[i];
        }

        chain[before.Length] = new Filter { Id = FilterId.Lzma2, Options = &options };
        chain[before.Length + 1] = new Filter { Id = FilterId.End };
        nuint inPos = 0;
        nuint outPos = 0;
        Ret ret;

        // Never null pointers: liblzma refuses them.
        byte dummyIn = 0;
        byte dummyOut = 0;
        fixed (byte* src = raw)
        fixed (byte* dst = destination)
        {
            ret = RawBufferDecodeFn(chain, 0, src == null ? &dummyIn : src, &inPos, (nuint)raw.Length, dst == null ? &dummyOut : dst, &outPos, (nuint)destination.Length);
        }

        consumed = (int)inPos;
        written = (int)outPos;
        return ret;
    }

    /// <summary>A <c>.xz</c> stream as <c>lzma_easy_buffer_encode</c> writes it.</summary>
    public static byte[] EasyEncode(ReadOnlySpan<byte> data, uint preset, Check check = Check.Crc64)
    {
        byte[] output = new byte[StreamBufferBound(data.Length)];
        nuint written = 0;
        Ret ret;
        byte dummy = 0;
        fixed (byte* src = data)
        fixed (byte* dst = output)
        {
            ret = EasyBufferEncodeFn(preset, check, 0, src == null ? &dummy : src, (nuint)data.Length, dst, &written, (nuint)output.Length);
        }

        return ret == Ret.Ok ? output.AsSpan(0, (int)written).ToArray() : throw new InvalidOperationException($"lzma_easy_buffer_encode: {ret}");
    }

    /// <summary>
    /// A <c>.xz</c> stream as <c>lzma_stream_buffer_encode</c> writes it: the filters
    /// <paramref name="before"/>, then LZMA2 with <paramref name="options"/>.
    /// </summary>
    public static byte[] StreamEncode(ReadOnlySpan<byte> data, OptionsLzma options, Check check, params ReadOnlySpan<Filter> before)
    {
        byte[] output = new byte[StreamBufferBound(data.Length)];
        Filter* chain = stackalloc Filter[before.Length + 2];
        for (int i = 0; i < before.Length; i++)
        {
            chain[i] = before[i];
        }

        chain[before.Length] = new Filter { Id = FilterId.Lzma2, Options = &options };
        chain[before.Length + 1] = new Filter { Id = FilterId.End };
        nuint written = 0;
        Ret ret;
        byte dummy = 0;
        fixed (byte* src = data)
        fixed (byte* dst = output)
        {
            ret = StreamBufferEncodeFn(chain, check, 0, src == null ? &dummy : src, (nuint)data.Length, dst, &written, (nuint)output.Length);
        }

        return ret == Ret.Ok ? output.AsSpan(0, (int)written).ToArray() : throw new InvalidOperationException($"lzma_stream_buffer_encode: {ret}");
    }

    /// <summary>
    /// A <c>.xz</c> stream as <c>lzma_stream_encoder</c> writes it, the input given in pieces of the
    /// lengths <paramref name="steps"/> lists (the rest at once after them), each followed by
    /// <paramref name="between"/>, then <see cref="Action.Finish"/>.
    /// </summary>
    public static byte[] StreamEncodeInSteps(ReadOnlySpan<byte> data, OptionsLzma options, Check check, ReadOnlySpan<int> steps, Action between = Action.Run, ReadOnlySpan<Filter> before = default) =>
        EncodeInSteps(data, options, check, steps, between, before, threads: 0, blockSize: 0);

    /// <summary>
    /// A <c>.xz</c> stream as <c>lzma_stream_encoder_mt</c> writes it with <paramref name="threads"/> and
    /// blocks of <paramref name="blockSize"/> (0 for <c>lzma_mt_block_size</c>), the input given as
    /// <see cref="StreamEncodeInSteps"/> gives it (<paramref name="between"/> is <see cref="Action.Run"/>
    /// or <see cref="Action.FullFlush"/>).
    /// </summary>
    public static byte[] StreamEncodeMt(
        ReadOnlySpan<byte> data, OptionsLzma options, Check check, uint threads, ulong blockSize, ReadOnlySpan<int> steps = default, Action between = Action.Run,
        ReadOnlySpan<Filter> before = default) =>
        EncodeInSteps(data, options, check, steps, between, before, threads, blockSize);

    private static byte[] EncodeInSteps(
        ReadOnlySpan<byte> data, OptionsLzma options, Check check, ReadOnlySpan<int> steps, Action between, ReadOnlySpan<Filter> before, uint threads, ulong blockSize)
    {
        Filter* chain = stackalloc Filter[before.Length + 2];
        for (int i = 0; i < before.Length; i++)
        {
            chain[i] = before[i];
        }

        chain[before.Length] = new Filter { Id = FilterId.Lzma2, Options = &options };
        chain[before.Length + 1] = new Filter { Id = FilterId.End };
        Stream stream = default;
        Mt mt = new() { Threads = threads, BlockSize = blockSize, Filters = chain, Check = check };
        Ret ret = threads == 0 ? StreamEncoderFn(&stream, chain, check) : StreamEncoderMtFn(&stream, &mt);
        if (ret != Ret.Ok)
        {
            throw new InvalidOperationException($"lzma_stream_encoder{(threads == 0 ? string.Empty : "_mt")}: {ret}");
        }

        try
        {
            return Drive(&stream, data, steps, between);
        }
        finally
        {
            EndFn(&stream);
        }
    }

    /// <summary>
    /// A <c>.lzma</c> file as <c>lzma_alone_encoder</c> writes it with <paramref name="options"/>, the input
    /// given in pieces of the lengths <paramref name="steps"/> lists, then the rest with <see cref="Action.Finish"/>.
    /// </summary>
    public static byte[] AloneEncode(ReadOnlySpan<byte> data, OptionsLzma options, ReadOnlySpan<int> steps = default)
    {
        Stream stream = default;
        Ret ret = AloneEncoderFn(&stream, &options);
        if (ret != Ret.Ok)
        {
            throw new InvalidOperationException($"lzma_alone_encoder: {ret}");
        }

        try
        {
            return Drive(&stream, data, steps, Action.Run);
        }
        finally
        {
            EndFn(&stream);
        }
    }

    /// <summary>
    /// <c>lzma_alone_decoder</c> with <paramref name="memlimit"/>, given the whole file with
    /// <see cref="Action.Finish"/> and up to <paramref name="room"/> bytes of output: its verdict, the
    /// content, and the input it left (data after the stream's end, which the xz program refuses). The
    /// first <paramref name="cut"/> bytes, if any, are given on their own before, with <see cref="Action.Run"/>.
    /// </summary>
    public static Ret AloneDecode(ReadOnlySpan<byte> file, out byte[] content, out int leftover, ulong memlimit = ulong.MaxValue, int room = int.MaxValue, int cut = 0)
    {
        Stream stream = default;
        Ret ret = AloneDecoderFn(&stream, memlimit);
        if (ret != Ret.Ok)
        {
            throw new InvalidOperationException($"lzma_alone_decoder: {ret}");
        }

        try
        {
            return DecodeWhole(&stream, file, out content, out leftover, room, cut);
        }
        finally
        {
            EndFn(&stream);
        }
    }

    /// <summary>
    /// A decoder given the whole input with <see cref="Action.Finish"/>, its output taken in pieces up to
    /// <paramref name="room"/> bytes in all: its last verdict, the content, the input it left. The first
    /// <paramref name="cut"/> bytes, if any, are given on their own before, with <see cref="Action.Run"/>.
    /// </summary>
    private static Ret DecodeWhole(Stream* stream, ReadOnlySpan<byte> input, out byte[] content, out int leftover, int room, int cut = 0)
    {
        var output = new MemoryStream();
        byte[] buffer = new byte[1 << 16];
        Ret ret;
        byte dummy = 0;
        fixed (byte* src = input)
        fixed (byte* dst = buffer)
        {
            stream->NextIn = src == null ? &dummy : src;
            stream->AvailIn = (nuint)cut;
            while (stream->AvailIn > 0)
            {
                stream->NextOut = dst;
                stream->AvailOut = (nuint)buffer.Length;
                ret = CodeFn(stream, Action.Run);
                output.Write(buffer, 0, buffer.Length - (int)stream->AvailOut);
                if (ret != Ret.Ok)
                {
                    leftover = input.Length - cut + (int)stream->AvailIn;
                    content = output.ToArray();
                    return ret;
                }
            }

            stream->AvailIn = (nuint)(input.Length - cut);
            do
            {
                int piece = (int)Math.Min(buffer.Length, room - output.Length);
                stream->NextOut = dst;
                stream->AvailOut = (nuint)piece;
                ret = CodeFn(stream, Action.Finish);
                output.Write(buffer, 0, piece - (int)stream->AvailOut);
            }
            while (ret == Ret.Ok && output.Length < room);

            leftover = (int)stream->AvailIn;
        }

        content = output.ToArray();
        return ret;
    }

    /// <summary>
    /// An encoder given <paramref name="data"/> in pieces of the lengths <paramref name="steps"/> lists (the
    /// rest at once after them), each followed by <paramref name="between"/>, then <see cref="Action.Finish"/>.
    /// </summary>
    private static byte[] Drive(Stream* stream, ReadOnlySpan<byte> data, ReadOnlySpan<int> steps, Action between)
    {
        var output = new MemoryStream();
        byte[] buffer = new byte[1 << 16];
        byte dummy = 0;
        Ret ret;
        fixed (byte* src = data)
        fixed (byte* dst = buffer)
        {
            byte* next = src == null ? &dummy : src;
            int position = 0;
            int step = 0;
            while (true)
            {
                bool last = step >= steps.Length;
                int length = last ? data.Length - position : Math.Min(steps[step], data.Length - position);
                Action action = last ? Action.Finish : between;
                stream->NextIn = next + position;
                stream->AvailIn = (nuint)length;
                position += length;
                step++;
                do
                {
                    stream->NextOut = dst;
                    stream->AvailOut = (nuint)buffer.Length;
                    ret = CodeFn(stream, action);
                    output.Write(buffer, 0, buffer.Length - (int)stream->AvailOut);

                    // A piece that brings nothing new makes no progress, which lzma_code reports.
                    if (ret == Ret.BufError && action == Action.Run)
                    {
                        break;
                    }

                    if (ret != Ret.Ok && ret != Ret.StreamEnd)
                    {
                        throw new InvalidOperationException($"lzma_code: {ret}");
                    }
                }
                while (stream->AvailIn > 0 || stream->AvailOut == 0 || (action != Action.Run && ret != Ret.StreamEnd));

                if (last)
                {
                    return output.ToArray();
                }
            }
        }
    }

    /// <summary>
    /// <c>lzma_stream_buffer_decode</c> with <paramref name="flags"/> (<see cref="Concatenated"/> to read
    /// every stream) and no memory limit: its verdict, and on <see cref="Ret.Ok"/> the bytes read and written.
    /// </summary>
    public static Ret StreamBufferDecode(ReadOnlySpan<byte> xz, Span<byte> destination, uint flags, out int consumed, out int written)
    {
        ulong memlimit = ulong.MaxValue;
        nuint inPos = 0;
        nuint outPos = 0;
        Ret ret;
        byte dummyIn = 0;
        byte dummyOut = 0;
        fixed (byte* src = xz)
        fixed (byte* dst = destination)
        {
            ret = StreamBufferDecodeFn(&memlimit, flags, 0, src == null ? &dummyIn : src, &inPos, (nuint)xz.Length, dst == null ? &dummyOut : dst, &outPos, (nuint)destination.Length);
        }

        consumed = (int)inPos;
        written = (int)outPos;
        return ret;
    }

    /// <summary>
    /// <c>lzma_stream_decoder</c> with <paramref name="flags"/>, fed the whole input with
    /// <see cref="Action.Finish"/> into an unbounded output: the verdict of the stream as it arrives
    /// (<see cref="Ret.StreamEnd"/> when it decodes), and what it decoded until then. Past
    /// <paramref name="maxContent"/> bytes of content, it gives up with <see cref="Ret.MemError"/>.
    /// </summary>
    public static Ret StreamDecode(ReadOnlySpan<byte> xz, uint flags, out byte[] content, ulong memlimit = ulong.MaxValue, long maxContent = long.MaxValue)
    {
        Stream stream = default;
        Ret ret = StreamDecoderFn(&stream, memlimit, flags);
        if (ret != Ret.Ok)
        {
            throw new InvalidOperationException($"lzma_stream_decoder: {ret}");
        }

        try
        {
            var output = new MemoryStream();
            byte[] buffer = new byte[1 << 16];
            byte dummy = 0;
            fixed (byte* src = xz)
            fixed (byte* dst = buffer)
            {
                stream.NextIn = src == null ? &dummy : src;
                stream.AvailIn = (nuint)xz.Length;
                do
                {
                    stream.NextOut = dst;
                    stream.AvailOut = (nuint)buffer.Length;
                    ret = CodeFn(&stream, Action.Finish);
                    output.Write(buffer, 0, buffer.Length - (int)stream.AvailOut);
                    if (output.Length > maxContent)
                    {
                        content = [];
                        return Ret.MemError;
                    }
                }
                while (ret == Ret.Ok);
            }

            content = output.ToArray();
            return ret;
        }
        finally
        {
            EndFn(&stream);
        }
    }


    /// <summary>
    /// The block at the start of <paramref name="input"/>, in a stream of check <paramref name="check"/>,
    /// through <c>lzma_block_decoder</c> without the branch filters its header names, given the rest of
    /// <paramref name="input"/> with <see cref="Action.Finish"/>: its verdict, where a branch filter's
    /// buffer cannot hide how far the data goes. The check is not verified: without the filters, the
    /// content is not the one it covers. Null when the header does not decode or names no branch filter.
    /// </summary>
    public static Ret? BlockDecodeWithoutBranchFilters(ReadOnlySpan<byte> input, int check)
    {
        if (input.IsEmpty || input.Length < (input[0] + 1) * 4)
        {
            return null;
        }

        Filter* filters = stackalloc Filter[5];
        Block block = new() { Version = 1, HeaderSize = (uint)((input[0] + 1) * 4), Check = (Check)check, Filters = filters };
        Ret ret;
        fixed (byte* src = input)
        {
            ret = BlockHeaderDecodeFn(&block, 0, src);
        }

        if (ret != Ret.Ok)
        {
            return null;
        }

        try
        {
            int kept = 0;
            bool dropped = false;
            Filter* chain = stackalloc Filter[5];
            for (int i = 0; filters[i].Id != FilterId.End; i++)
            {
                if (filters[i].Id is >= FilterId.X86 and <= FilterId.RiscV)
                {
                    dropped = true;
                }
                else
                {
                    chain[kept++] = filters[i];
                }
            }

            if (!dropped)
            {
                return null;
            }

            chain[kept] = new Filter { Id = FilterId.End };
            block.Filters = chain;

            // Set after lzma_block_header_decode, which clears it.
            block.IgnoreCheck = 1;
            Stream stream = default;
            ret = BlockDecoderFn(&stream, &block);
            if (ret != Ret.Ok)
            {
                return ret;
            }

            try
            {
                byte[] buffer = new byte[1 << 16];
                fixed (byte* src = input)
                fixed (byte* dst = buffer)
                {
                    stream.NextIn = src + block.HeaderSize;
                    stream.AvailIn = (nuint)(input.Length - (int)block.HeaderSize);
                    do
                    {
                        stream.NextOut = dst;
                        stream.AvailOut = (nuint)buffer.Length;
                        ret = CodeFn(&stream, Action.Finish);
                    }
                    while (ret == Ret.Ok);
                }

                return ret;
            }
            finally
            {
                EndFn(&stream);
            }
        }
        finally
        {
            FiltersFreeFn(filters, 0);
        }
    }

    /// <summary>
    /// Raw LZMA1 (<c>LZMA_FILTER_LZMA1EXT</c>, the end of payload marker when <paramref name="endMarker"/>)
    /// or LZMA2 as <c>lzma_raw_encoder</c> writes it, the input given in pieces of the lengths
    /// <paramref name="steps"/> lists, each followed by <paramref name="between"/>, then the rest with
    /// <see cref="Action.Finish"/>.
    /// </summary>
    public static byte[] RawEncodeInSteps(ReadOnlySpan<byte> data, OptionsLzma options, bool lzma2, bool endMarker, ReadOnlySpan<int> steps, Action between = Action.Run)
    {
        options.ExtFlags = endMarker ? 1u : 0u;
        Filter* chain = stackalloc Filter[2];
        chain[0] = new Filter { Id = lzma2 ? FilterId.Lzma2 : FilterId.Lzma1Ext, Options = &options };
        chain[1] = new Filter { Id = FilterId.End };
        Stream stream = default;
        Ret ret = RawEncoderFn(&stream, chain);
        if (ret != Ret.Ok)
        {
            throw new InvalidOperationException($"lzma_raw_encoder: {ret}");
        }

        try
        {
            return Drive(&stream, data, steps, between);
        }
        finally
        {
            EndFn(&stream);
        }
    }

    /// <summary>
    /// <c>lzma_raw_decoder</c> of LZMA1 (<c>LZMA_FILTER_LZMA1EXT</c>: <paramref name="size"/>, all ones
    /// when unknown, the marker allowed after a known size) or of LZMA2, with <paramref name="options"/>'
    /// properties, given the whole input with <see cref="Action.Finish"/>: its verdict, the content, the
    /// input it left.
    /// </summary>
    public static Ret RawDecodeWhole(ReadOnlySpan<byte> raw, OptionsLzma options, bool lzma2, ulong size, out byte[] content, out int leftover, int room = int.MaxValue)
    {
        options.ExtFlags = 1;
        options.ExtSizeLow = (uint)size;
        options.ExtSizeHigh = (uint)(size >> 32);
        Filter* chain = stackalloc Filter[2];
        chain[0] = new Filter { Id = lzma2 ? FilterId.Lzma2 : FilterId.Lzma1Ext, Options = &options };
        chain[1] = new Filter { Id = FilterId.End };
        Stream stream = default;
        Ret ret = RawDecoderFn(&stream, chain);
        if (ret != Ret.Ok)
        {
            content = [];
            leftover = raw.Length;
            return ret;
        }

        try
        {
            return DecodeWhole(&stream, raw, out content, out leftover, room);
        }
        finally
        {
            EndFn(&stream);
        }
    }
    /// <summary>
    /// <c>lzma_raw_decoder</c> of LZMA2 with a dictionary of <paramref name="dictionarySize"/> bytes,
    /// fed the whole input with <see cref="Action.Finish"/> into an unbounded output.
    /// </summary>
    public static Ret RawStreamDecode(ReadOnlySpan<byte> raw, uint dictionarySize, out byte[] content)
    {
        OptionsLzma options = Preset(6);
        options.DictSize = dictionarySize;
        Filter* chain = stackalloc Filter[2];
        chain[0] = new Filter { Id = FilterId.Lzma2, Options = &options };
        chain[1] = new Filter { Id = FilterId.End };
        Stream stream = default;
        Ret ret = RawDecoderFn(&stream, chain);
        if (ret != Ret.Ok)
        {
            throw new InvalidOperationException($"lzma_raw_decoder: {ret}");
        }

        try
        {
            var output = new MemoryStream();
            byte[] buffer = new byte[1 << 16];
            byte dummy = 0;
            fixed (byte* src = raw)
            fixed (byte* dst = buffer)
            {
                stream.NextIn = src == null ? &dummy : src;
                stream.AvailIn = (nuint)raw.Length;
                do
                {
                    stream.NextOut = dst;
                    stream.AvailOut = (nuint)buffer.Length;
                    ret = CodeFn(&stream, Action.Finish);
                    output.Write(buffer, 0, buffer.Length - (int)stream.AvailOut);
                }
                while (ret == Ret.Ok);
            }

            content = output.ToArray();
            return ret;
        }
        finally
        {
            EndFn(&stream);
        }
    }

    private static nint Load(out string name)
    {
        string extension = OperatingSystem.IsWindows() ? "dll" : OperatingSystem.IsMacOS() ? "dylib" : "so";
        name = Environment.GetEnvironmentVariable("LZMA_REF")
            ?? Path.Combine(RepositoryRoot(), "tools", "native-ref", "out", "liblzma_ref." + extension);
        return File.Exists(name)
            ? NativeLibrary.Load(name)
            : throw new FileNotFoundException($"The liblzma oracle is missing: build it with tools/native-ref/build-xz.sh ({name}).", name);
    }

    private static nint Export(string name) => NativeLibrary.GetExport(Library, name);

    /// <summary>
    /// The repository this file was compiled from: where the fuzzing harness, which links it, runs
    /// from wherever it was published.
    /// </summary>
    private static string RepositoryRoot([CallerFilePath] string here = "")
    {
        string? directory = Path.GetDirectoryName(here);
        while (directory is not null && !File.Exists(Path.Combine(directory, "ManagedCompressions.slnx")))
        {
            directory = Path.GetDirectoryName(directory);
        }

        return directory ?? string.Empty;
    }
}
