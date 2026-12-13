using System;
using System.Runtime.InteropServices;

namespace ManagedCompressions.Zlib.Tests.Support;

/// <summary>
/// zlib-ng 2.2.5, the oracle: the zlib .NET 10 and .NET 11 ship in <c>System.IO.Compression.Native</c>,
/// which <c>DeflateStream</c>, <c>ZLibStream</c>, <c>GZipStream</c> and .NET 11's encoders and decoders
/// call through its <c>CompressionNative_*</c> exports, on every platform. They take a
/// <c>PAL_ZStream</c> (pal_zlib.h), zlib's <c>z_stream</c> reduced to its pointers, counts and message.
/// The runtime installed brings it, not a source the repository pins: <see cref="OracleTests"/> checks
/// that its streams are 2.2.5's.
/// </summary>
internal static unsafe class NativeZlib
{
    public const string Library = "System.IO.Compression.Native";

    public const int NoFlush = 0;
    public const int SyncFlush = 2;
    public const int FullFlush = 3;
    public const int Finish = 4;

    public const int Ok = 0;
    public const int StreamEnd = 1;
    public const int NeedDict = 2;
    public const int StreamError = -2;
    public const int DataError = -3;
    public const int BufError = -5;

    [StructLayout(LayoutKind.Sequential)]
    public struct ZStream
    {
        public byte* NextIn;
        public byte* NextOut;
        public sbyte* Message;
        public nint InternalState;
        public uint AvailIn;
        public uint AvailOut;
    }

    private static readonly nint Handle = NativeLibrary.Load(Library, typeof(NativeZlib).Assembly, DllImportSearchPath.SafeDirectories);

    private static readonly delegate* unmanaged<ZStream*, int, int, int, int, int, int> DeflateInit2Fn =
        (delegate* unmanaged<ZStream*, int, int, int, int, int, int>)Export("CompressionNative_DeflateInit2_");
    private static readonly delegate* unmanaged<ZStream*, int, int> DeflateFn = (delegate* unmanaged<ZStream*, int, int>)Export("CompressionNative_Deflate");
    private static readonly delegate* unmanaged<ZStream*, int> DeflateEndFn = (delegate* unmanaged<ZStream*, int>)Export("CompressionNative_DeflateEnd");
    private static readonly delegate* unmanaged<ZStream*, int, int> InflateInit2Fn = (delegate* unmanaged<ZStream*, int, int>)Export("CompressionNative_InflateInit2_");
    private static readonly delegate* unmanaged<ZStream*, int, int> InflateFn = (delegate* unmanaged<ZStream*, int, int>)Export("CompressionNative_Inflate");
    private static readonly delegate* unmanaged<ZStream*, int> InflateEndFn = (delegate* unmanaged<ZStream*, int>)Export("CompressionNative_InflateEnd");
    private static readonly delegate* unmanaged<uint, byte*, int, uint> Crc32Fn = (delegate* unmanaged<uint, byte*, int, uint>)Export("CompressionNative_Crc32");

    /// <summary><c>deflateReset</c>, which .NET 11's encoders call in <c>Reset</c>: exported from .NET 11 on, null before.</summary>
    private static readonly delegate* unmanaged<ZStream*, int> DeflateResetFn =
        NativeLibrary.TryGetExport(Handle, "CompressionNative_DeflateReset", out nint reset) ? (delegate* unmanaged<ZStream*, int>)reset : null;

    /// <summary>Whether the runtime's library exports <c>deflateReset</c>: .NET 11's does.</summary>
    public static bool HasDeflateReset => DeflateResetFn != null;

    /// <summary><c>inflateReset2</c>, which .NET's decoders call in <c>Reset</c>: exported from .NET 10 on.</summary>
    private static readonly delegate* unmanaged<ZStream*, int, int> InflateReset2Fn = (delegate* unmanaged<ZStream*, int, int>)Export("CompressionNative_InflateReset2_");

    private static nint Export(string name) => NativeLibrary.GetExport(Handle, name);

    /// <summary>
    /// zlib's <c>windowBits</c> for a format and a window: negative for raw DEFLATE, +16 for gzip. As .NET's
    /// <c>ResolveWindowBits</c> does, 8 becomes 9 for raw DEFLATE and gzip, which zlib-ng refuses with 8.
    /// </summary>
    public static int WindowBits(ZlibFormat format, int windowLog) => format switch
    {
        ZlibFormat.Deflate => -Math.Max(windowLog, 9),
        ZlibFormat.Zlib => windowLog,
        _ => Math.Max(windowLog, 9) + 16,
    };

    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        fixed (byte* p = data)
        {
            return Crc32Fn(0, p, data.Length);
        }
    }

    /// <summary>
    /// .NET 11's <c>GetMaxCompressedLength</c>: zlib-ng's bound for <c>deflate_quick</c>'s static
    /// blocks (9 bits a literal), and 12 bytes more for gzip's header and trailer.
    /// </summary>
    public static long Bound(long length, ZlibFormat format)
        => (length == 0 ? 13 : length + ((length + 7) >> 3) + ((length + 63) >> 6) + 11) + (format == ZlibFormat.Gzip ? 12 : 0);

    /// <summary>
    /// <c>deflateInit2</c>, then <c>deflate(Z_FINISH)</c> once over the whole input into an output of
    /// <paramref name="outputSize"/> bytes (the bound, by default): what .NET 11's <c>TryCompress</c> does.
    /// </summary>
    public static byte[] Compress(ReadOnlySpan<byte> data, int level, ZlibFormat format, int windowLog = 15, int memLevel = 8, int strategy = 0, int outputSize = -1)
    {
        if (outputSize < 0)
        {
            outputSize = (int)Bound(data.Length, format);
        }

        byte[] output = new byte[Math.Max(outputSize, 1)];
        ZStream stream = default;
        int result = DeflateInit2Fn(&stream, level, 8, WindowBits(format, windowLog), memLevel, strategy);
        if (result != Ok)
        {
            throw new InvalidOperationException($"deflateInit2 returned {result}");
        }

        try
        {
            fixed (byte* src = data)
            fixed (byte* dst = output)
            {
                stream.NextIn = src;
                stream.AvailIn = (uint)data.Length;
                stream.NextOut = dst;
                stream.AvailOut = (uint)outputSize;
                result = DeflateFn(&stream, Finish);
                if (result != StreamEnd)
                {
                    throw new InvalidOperationException($"deflate returned {result}");
                }

                return output.AsSpan(0, outputSize - (int)stream.AvailOut).ToArray();
            }
        }
        finally
        {
            DeflateEndFn(&stream);
        }
    }

    /// <summary>
    /// <c>deflateInit2</c>, then <c>deflate(Z_FINISH)</c> once into <paramref name="capacity"/> bytes: the
    /// stream when it fits (<c>Z_STREAM_END</c>), null otherwise. What .NET 11's <c>TryCompress</c> does,
    /// with the memory level and strategy its options give.
    /// </summary>
    public static byte[]? TryCompress(ReadOnlySpan<byte> data, int level, ZlibFormat format, int windowLog, int memLevel, int strategy, int capacity)
    {
        byte[] output = new byte[Math.Max(capacity, 1)];
        ZStream stream = default;
        int result = DeflateInit2Fn(&stream, level, 8, WindowBits(format, windowLog), memLevel, strategy);
        if (result != Ok)
        {
            throw new InvalidOperationException($"deflateInit2 returned {result}");
        }

        try
        {
            fixed (byte* src = data)
            fixed (byte* dst = output)
            {
                byte dummy = 0;
                stream.NextIn = data.IsEmpty ? &dummy : src;
                stream.AvailIn = (uint)data.Length;
                stream.NextOut = dst;
                stream.AvailOut = (uint)capacity;
                result = capacity == 0 ? BufError : DeflateFn(&stream, Finish);
                return result == StreamEnd ? output.AsSpan(0, capacity - (int)stream.AvailOut).ToArray() : null;
            }
        }
        finally
        {
            DeflateEndFn(&stream);
        }
    }

    /// <summary>
    /// <c>deflateInit2</c>, then <c>deflate(Z_FINISH)</c> once into <paramref name="output"/>, then
    /// <c>deflateEnd</c>, as .NET 11's <c>TryCompress</c> does: the stream's size, or -1 when it does not fit.
    /// Nothing allocated, for the benchmarks.
    /// </summary>
    public static int CompressInto(ReadOnlySpan<byte> data, Span<byte> output, int level, ZlibFormat format)
    {
        ZStream stream = default;
        int result = DeflateInit2Fn(&stream, level, 8, WindowBits(format, 15), 8, 0);
        if (result != Ok)
        {
            throw new InvalidOperationException($"deflateInit2 returned {result}");
        }

        try
        {
            fixed (byte* src = data)
            fixed (byte* dst = output)
            {
                byte dummy = 0;
                stream.NextIn = data.IsEmpty ? &dummy : src;
                stream.AvailIn = (uint)data.Length;
                stream.NextOut = dst;
                stream.AvailOut = (uint)output.Length;
                return DeflateFn(&stream, Finish) == StreamEnd ? output.Length - (int)stream.AvailOut : -1;
            }
        }
        finally
        {
            DeflateEndFn(&stream);
        }
    }

    /// <summary>A deflate stream driven call by call, as a streaming encoder drives it.</summary>
    public sealed class Deflater : IDisposable
    {
        private ZStream _stream;

        public Deflater(int level, ZlibFormat format, int windowLog = 15, int memLevel = 8, int strategy = 0)
        {
            fixed (ZStream* s = &_stream)
            {
                int result = DeflateInit2Fn(s, level, 8, WindowBits(format, windowLog), memLevel, strategy);
                if (result != Ok)
                {
                    throw new InvalidOperationException($"deflateInit2 returned {result}");
                }
            }
        }

        /// <summary><c>deflate(flush)</c> over the input into the output; returns zlib's code and the counts.</summary>
        public int Deflate(ReadOnlySpan<byte> input, Span<byte> output, int flush, out int consumed, out int written)
        {
            fixed (ZStream* s = &_stream)
            fixed (byte* src = input)
            fixed (byte* dst = output)
            {
                // zlib refuses a null next_out, which an empty span's pointer is.
                byte dummy = 0;
                s->NextIn = src;
                s->AvailIn = (uint)input.Length;
                s->NextOut = output.IsEmpty ? &dummy : dst;
                s->AvailOut = (uint)output.Length;
                int result = DeflateFn(s, flush);
                consumed = input.Length - (int)s->AvailIn;
                written = output.Length - (int)s->AvailOut;
                return result;
            }
        }

        /// <summary><c>deflateReset</c>; .NET 11's library only (<see cref="HasDeflateReset"/>).</summary>
        public void Reset()
        {
            fixed (ZStream* s = &_stream)
            {
                int result = DeflateResetFn(s);
                if (result != Ok)
                {
                    throw new InvalidOperationException($"deflateReset returned {result}");
                }
            }
        }

        public void Dispose()
        {
            fixed (ZStream* s = &_stream)
            {
                if (s->InternalState != 0)
                {
                    DeflateEndFn(s);
                }
            }
        }
    }

    /// <summary>What <c>inflate</c> made of a stream: its code, its message, and the counts.</summary>
    public readonly record struct Verdict(int Result, string? Message, int Consumed, int Written);

    /// <summary>
    /// <c>inflateInit2</c>, then <c>inflate(Z_NO_FLUSH)</c> once over the whole input into the output,
    /// what .NET 11's decoders do: the verdict, with zlib-ng's message.
    /// </summary>
    public static Verdict Inflate(ReadOnlySpan<byte> input, Span<byte> output, ZlibFormat format, int windowLog = 15)
    {
        ZStream stream = default;
        int result = InflateInit2Fn(&stream, WindowBits(format, windowLog));
        if (result != Ok)
        {
            throw new InvalidOperationException($"inflateInit2 returned {result}");
        }

        try
        {
            byte dummyIn = 0;
            byte dummyOut = 0;
            fixed (byte* src = input)
            fixed (byte* dst = output)
            {
                stream.NextIn = input.IsEmpty ? &dummyIn : src;
                stream.AvailIn = (uint)input.Length;
                stream.NextOut = output.IsEmpty ? &dummyOut : dst;
                stream.AvailOut = (uint)output.Length;
                result = InflateFn(&stream, NoFlush);
                string? message = stream.Message == null ? null : new string(stream.Message);
                return new Verdict(result, message, input.Length - (int)stream.AvailIn, output.Length - (int)stream.AvailOut);
            }
        }
        finally
        {
            InflateEndFn(&stream);
        }
    }

    /// <summary>An inflate stream driven call by call.</summary>
    public sealed class Inflater : IDisposable
    {
        private readonly int _windowBits;
        private ZStream _stream;

        public Inflater(ZlibFormat format, int windowLog = 15)
        {
            _windowBits = WindowBits(format, windowLog);
            fixed (ZStream* s = &_stream)
            {
                int result = InflateInit2Fn(s, _windowBits);
                if (result != Ok)
                {
                    throw new InvalidOperationException($"inflateInit2 returned {result}");
                }
            }
        }

        public int Inflate(ReadOnlySpan<byte> input, Span<byte> output, out int consumed, out int written, out string? message)
        {
            fixed (ZStream* s = &_stream)
            fixed (byte* src = input)
            fixed (byte* dst = output)
            {
                byte dummyIn = 0;
                byte dummyOut = 0;
                s->NextIn = input.IsEmpty ? &dummyIn : src;
                s->AvailIn = (uint)input.Length;
                s->NextOut = output.IsEmpty ? &dummyOut : dst;
                s->AvailOut = (uint)output.Length;
                int result = InflateFn(s, NoFlush);
                consumed = input.Length - (int)s->AvailIn;
                written = output.Length - (int)s->AvailOut;
                message = s->Message == null ? null : new string(s->Message);
                return result;
            }
        }

        /// <summary><c>inflateReset2</c> with the same window: a new stream, the stream before forgotten.</summary>
        public void Reset()
        {
            fixed (ZStream* s = &_stream)
            {
                int result = InflateReset2Fn(s, _windowBits);
                if (result != Ok)
                {
                    throw new InvalidOperationException($"inflateReset2 returned {result}");
                }
            }
        }

        public void Dispose()
        {
            fixed (ZStream* s = &_stream)
            {
                if (s->InternalState != 0)
                {
                    InflateEndFn(s);
                }
            }
        }
    }
}
