using System;
using System.Buffers.Binary;
using System.IO.Hashing;
using System.Security.Cryptography;

namespace ManagedCompressions.Xz.Internal;

/// <summary>
/// A block's check as its content arrives: CRC32, CRC64 or SHA-256, by the stream's check ID; the IDs
/// the format reserves have no algorithm, and match anything, as liblzma lets them.
/// </summary>
internal sealed class XzCheckState
{
    private readonly Crc32 _crc32 = new();
    private ulong _crc64;
    private IncrementalHash? _sha256;
    private int _check;

    /// <summary>Starts a block's check of the type <paramref name="check"/>.</summary>
    public void Reset(int check)
    {
        _check = check;
        _crc32.Reset();
        _crc64 = 0;
        if (check == 10)
        {
            _sha256 ??= IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> discard = stackalloc byte[32];
            _sha256.TryGetHashAndReset(discard, out _);
        }
    }

    /// <summary>For the tests: whether the SHA-256 state, a native handle, is held.</summary>
    internal bool HoldsNativeState => _sha256 is not null;

    /// <summary>
    /// Lets go of the SHA-256 state, a native handle, once its stream is refused: kept otherwise, from
    /// block to block and stream to stream, so that a warm codec allocates nothing. The next block of
    /// that check makes a new one.
    /// </summary>
    public void Release()
    {
        _sha256?.Dispose();
        _sha256 = null;
    }

    /// <summary>The block's content, a piece at a time.</summary>
    public void Append(ReadOnlySpan<byte> content)
    {
        switch (_check)
        {
            case 1:
                _crc32.Append(content);
                break;
            case 4:
                _crc64 = Crc64.Append(_crc64, content);
                break;
            case 10:
                _sha256!.AppendData(content);
                break;
        }
    }

    /// <summary>Writes the check of the content so far into <paramref name="output"/>, of its size.</summary>
    public void Finish(Span<byte> output)
    {
        switch (_check)
        {
            case 1:
                BinaryPrimitives.WriteUInt32LittleEndian(output, _crc32.GetCurrentHashAsUInt32());
                break;
            case 4:
                BinaryPrimitives.WriteUInt64LittleEndian(output, _crc64);
                break;
            case 10:
                _sha256!.TryGetHashAndReset(output, out _);
                break;
        }
    }

    /// <summary>Whether the content so far matches the check that follows it.</summary>
    public bool Matches(ReadOnlySpan<byte> expected)
    {
        switch (_check)
        {
            case 1:
                return _crc32.GetCurrentHashAsUInt32() == BinaryPrimitives.ReadUInt32LittleEndian(expected);
            case 4:
                return _crc64 == BinaryPrimitives.ReadUInt64LittleEndian(expected);
            case 10:
                Span<byte> digest = stackalloc byte[32];
                _sha256!.TryGetHashAndReset(digest, out _);
                return digest.SequenceEqual(expected);
            default:
                return true;
        }
    }

    /// <summary>Writes the check of <paramref name="content"/>, whole, into <paramref name="output"/>, of its size.</summary>
    public static void Compute(int check, ReadOnlySpan<byte> content, Span<byte> output)
    {
        switch (check)
        {
            case 1:
                BinaryPrimitives.WriteUInt32LittleEndian(output, Crc32.HashToUInt32(content));
                break;
            case 4:
                BinaryPrimitives.WriteUInt64LittleEndian(output, Crc64.Append(0, content));
                break;
            case 10:
                SHA256.HashData(content, output);
                break;
        }
    }

    /// <summary>Whether <paramref name="content"/>, whole, matches the check that follows it.</summary>
    public static bool Matches(int check, ReadOnlySpan<byte> content, ReadOnlySpan<byte> expected)
    {
        switch (check)
        {
            case 1:
                return Crc32.HashToUInt32(content) == BinaryPrimitives.ReadUInt32LittleEndian(expected);
            case 4:
                return Crc64.Append(0, content) == BinaryPrimitives.ReadUInt64LittleEndian(expected);
            case 10:
                Span<byte> digest = stackalloc byte[32];
                SHA256.HashData(content, digest);
                return digest.SequenceEqual(expected);
            default:
                return true;
        }
    }
}
