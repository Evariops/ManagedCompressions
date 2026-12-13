using System;
using System.Buffers;

namespace ManagedCompressions.Zlib.Tests.Support;

/// <summary>zlib-ng's verdicts, in the decompressors' terms.</summary>
internal static class Oracle
{
    /// <summary>The error a message of zlib-ng's <c>inflate</c> names.</summary>
    public static ZlibError ErrorOf(string? message) => message switch
    {
        "incorrect header check" => ZlibError.IncorrectHeaderCheck,
        "unknown compression method" => ZlibError.UnknownCompressionMethod,
        "invalid window size" => ZlibError.InvalidWindowSize,
        "unknown header flags set" => ZlibError.UnknownHeaderFlags,
        "header crc mismatch" => ZlibError.HeaderCrcMismatch,
        "invalid block type" => ZlibError.InvalidBlockType,
        "invalid stored block lengths" => ZlibError.InvalidStoredBlockLengths,
        "too many length or distance symbols" => ZlibError.TooManyLengthOrDistanceSymbols,
        "invalid code lengths set" => ZlibError.InvalidCodeLengthsSet,
        "invalid bit length repeat" => ZlibError.InvalidBitLengthRepeat,
        "invalid code -- missing end-of-block" => ZlibError.MissingEndOfBlock,
        "invalid literal/lengths set" => ZlibError.InvalidLiteralLengthsSet,
        "invalid distances set" => ZlibError.InvalidDistancesSet,
        "invalid literal/length code" => ZlibError.InvalidLiteralLengthCode,
        "invalid distance code" => ZlibError.InvalidDistanceCode,
        "invalid distance too far back" => ZlibError.InvalidDistanceTooFarBack,
        "incorrect data check" => ZlibError.IncorrectDataCheck,
        "incorrect length check" => ZlibError.IncorrectLengthCheck,
        _ => throw new InvalidOperationException($"zlib-ng's message \"{message}\" has no ZlibError"),
    };

    /// <summary>
    /// What a one-shot decompressor should return for <paramref name="input"/> into a destination of
    /// <paramref name="capacity"/> bytes: zlib-ng's <c>inflate</c>, called once, mapped as .NET 11's
    /// decoders map it. <paramref name="content"/> is what it wrote.
    /// </summary>
    public static (OperationStatus Status, ZlibError Error, int Consumed, byte[] Content) Expected(ReadOnlySpan<byte> input, int capacity, ZlibFormat format)
    {
        byte[] output = new byte[capacity];
        NativeZlib.Verdict verdict = NativeZlib.Inflate(input, output, format);
        byte[] content = output.AsSpan(0, verdict.Written).ToArray();
        return verdict.Result switch
        {
            NativeZlib.StreamEnd => (OperationStatus.Done, ZlibError.None, verdict.Consumed, content),
            NativeZlib.NeedDict => (OperationStatus.InvalidData, ZlibError.NeedDictionary, 0, content),
            NativeZlib.DataError => (OperationStatus.InvalidData, ErrorOf(verdict.Message), 0, content),
            NativeZlib.Ok or NativeZlib.BufError => verdict.Written == capacity
                ? (OperationStatus.DestinationTooSmall, ZlibError.DestinationTooSmall, 0, content)
                : (OperationStatus.NeedMoreData, ZlibError.Truncated, 0, content),
            _ => throw new InvalidOperationException($"inflate returned {verdict.Result}"),
        };
    }
}
