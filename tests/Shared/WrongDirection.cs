using System;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace ManagedCompressions.Tests;

/// <summary>
/// A library's stream used in the direction it was not opened for: each member throws what the same
/// member of .NET's <c>DeflateStream</c> throws, as <c>GZipStream</c>, <c>ZLibStream</c>,
/// <c>BrotliStream</c> and .NET 11's <c>ZstandardStream</c> do. That is an
/// <see cref="InvalidOperationException"/> from the reads of a stream that compresses and from the
/// writes of one that decompresses, and a <see cref="NotSupportedException"/> from the copies of a
/// stream that compresses, which is <see cref="Stream"/>'s own for a stream that cannot be read. A
/// flush of a stream that decompresses does nothing. Linked into each library's tests.
/// </summary>
internal static class WrongDirection
{
    /// <summary>
    /// Each read and copy on a stream of <paramref name="compress"/>, each write and flush on one of
    /// <paramref name="decompress"/>, and the same call on a <c>DeflateStream</c> of the same mode: the
    /// same exception, or none.
    /// </summary>
    public static async Task CheckAsync(Func<Stream, Stream> compress, Func<Stream, Stream> decompress)
    {
        byte[] buffer = new byte[16];
        CancellationToken ct = TestContext.Current.CancellationToken;
        (string Name, bool Reads, Func<Stream, Task> Call)[] calls =
        [
            ("Read(byte[], int, int)", true, s => Task.FromResult(s.Read(buffer, 0, buffer.Length))),
            ("Read(Span<byte>)", true, s => Task.FromResult(s.Read(buffer.AsSpan()))),
            ("ReadByte()", true, s => Task.FromResult(s.ReadByte())),
            ("ReadAsync(Memory<byte>)", true, s => s.ReadAsync(buffer.AsMemory(), ct).AsTask()),
            ("ReadAsync(byte[], int, int)", true, s => s.ReadAsync(buffer, 0, buffer.Length, ct)),
            ("CopyTo(Stream)", true, s => { s.CopyTo(Stream.Null); return Task.CompletedTask; }),
            ("CopyToAsync(Stream)", true, s => s.CopyToAsync(Stream.Null, ct)),
            ("Write(byte[], int, int)", false, s => { s.Write(buffer, 0, buffer.Length); return Task.CompletedTask; }),
            ("Write(ReadOnlySpan<byte>)", false, s => { s.Write(buffer.AsSpan()); return Task.CompletedTask; }),
            ("WriteByte(byte)", false, s => { s.WriteByte(1); return Task.CompletedTask; }),
            ("WriteAsync(ReadOnlyMemory<byte>)", false, s => s.WriteAsync(buffer.AsMemory(), ct).AsTask()),
            ("WriteAsync(byte[], int, int)", false, s => s.WriteAsync(buffer, 0, buffer.Length, ct)),
            ("Flush()", false, s => { s.Flush(); return Task.CompletedTask; }),
            ("FlushAsync()", false, s => s.FlushAsync(ct)),
        ];

        foreach ((string name, bool reads, Func<Stream, Task> call) in calls)
        {
            using Stream ours = reads ? compress(new MemoryStream()) : decompress(new MemoryStream());
            using var theirs = new DeflateStream(new MemoryStream(), reads ? CompressionMode.Compress : CompressionMode.Decompress);
            Exception? expected = await Record.ExceptionAsync(() => call(theirs));
            Exception? actual = await Record.ExceptionAsync(() => call(ours));
            Assert.True(
                expected?.GetType() == actual?.GetType(),
                $"{name} on a stream that {(reads ? "compresses" : "decompresses")}: {Named(actual)}, where DeflateStream gives {Named(expected)}");
        }
    }

    private static string Named(Exception? exception) => exception?.GetType().Name ?? "no exception";
}
