using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace ManagedCompressions.Tests;

/// <summary>
/// A stream whose codec fails to allocate in the middle of a call, and which is used on: what was in the
/// works is lost, and neither the file written nor the content read may look whole without it. In a
/// process of its own, whose heap is held (<see cref="LimitedHeap"/>). Linked into each library's tests.
/// </summary>
internal static class StreamsOutOfMemory
{
    private const int Piece = 100_000;

    /// <summary>
    /// The first call that fails throws the exception, the ones after an <see cref="IOException"/>, and the
    /// disposal nothing unless it is the first; the file is empty, or refused by the reader.
    /// </summary>
    /// <param name="mebibytes">The heap of the process.</param>
    /// <param name="openWriter">A compressing stream over the underlying stream, left open.</param>
    /// <param name="openReader">A decompressing stream over the bytes written.</param>
    /// <param name="kibibytes">The most to leave free in the heap: some of the codec's allocations take more.</param>
    public static Task CheckWriterAsync(int mebibytes, Func<Stream, Stream> openWriter, Func<Stream, Stream> openReader, int kibibytes) => LimitedHeap.Run(mebibytes, () =>
    {
        byte[] content = Content();
        byte[] file = new byte[content.Length * 2];

        // The codec's tables, which it makes once for the process, are not what fails here.
        using (Stream first = openWriter(new MemoryStream(file)))
        {
            first.Write(content);
        }

        int failures = 0;
        for (int step = 0; step < 40; step++)
        {
            int free = kibibytes * step / 40;
            bool goOn = step % 2 == 0;
            string where = $"{free} KiB left, {(goOn ? "written on" : "disposed of at once")}";
            EmptyPools();
            var underlying = new MemoryStream(file);
            Stream stream = openWriter(underlying);
            List<byte[]> ballast = LimitedHeap.LeaveOnly(free);
            bool failed = false;
            for (int at = 0; at < content.Length && !failed; at += Piece)
            {
                try
                {
                    stream.Write(content, at, Math.Min(Piece, content.Length - at));
                }
                catch (OutOfMemoryException)
                {
                    failed = true;
                }
            }

            // Emptied, not let go of: without optimizations, the local lives to the end of the method.
            ballast.Clear();
            Collect();
            if (failed)
            {
                failures++;
                if (goOn)
                {
                    Assert.Throws<IOException>(() => stream.Write(content, 0, Piece));
                    Assert.Throws<IOException>(stream.Flush);
                }
            }

            // With blocks on several threads, the one that met no memory may be handed out by the disposal only.
            Exception? disposal = Record.Exception(stream.Dispose);
            Assert.True(disposal is null || (disposal is OutOfMemoryException && !failed), $"{where}: the disposal threw {disposal}");
            failures += disposal is null ? 0 : 1;
            failed |= disposal is not null;
            long length = underlying.Position;
            var back = new MemoryStream(content.Length);
            Exception? read = Record.Exception(() =>
            {
                using Stream reader = openReader(new MemoryStream(file, 0, (int)length));
                reader.CopyTo(back);
            });
            if (failed)
            {
                Assert.True(length == 0 ? read is null && back.Length == 0 : read is InvalidDataException,
                    $"{where}: {length} bytes written, {back.Length} read back with {read?.GetType().Name ?? "no error"}");
            }
            else
            {
                Assert.True(read is null && content.AsSpan().SequenceEqual(back.GetBuffer().AsSpan(0, (int)back.Length)), $"{where}: another content");
            }
        }

        Assert.True(failures > 0, "every allocation succeeded: the test shows nothing");
    });

    /// <summary>
    /// The first read that fails throws the exception, and the ones after an <see cref="IOException"/>
    /// rather than the content past what was lost; they go on where nothing was.
    /// </summary>
    /// <param name="mebibytes">The heap of the process.</param>
    /// <param name="openWriter">A compressing stream over the underlying stream, left open.</param>
    /// <param name="openReader">A decompressing stream over the bytes written.</param>
    /// <param name="kibibytes">The most to leave free in the heap: some of the codec's allocations take more.</param>
    public static Task CheckReaderAsync(int mebibytes, Func<Stream, Stream> openWriter, Func<Stream, Stream> openReader, int kibibytes) => LimitedHeap.Run(mebibytes, () =>
    {
        byte[] content = Content();
        var written = new MemoryStream();
        using (Stream writer = openWriter(written))
        {
            writer.Write(content);
        }

        byte[] file = written.ToArray();
        byte[] back = new byte[content.Length + 1];
        using (Stream first = openReader(new MemoryStream(file)))
        {
            first.CopyTo(Stream.Null);
        }

        int failures = 0;
        for (int step = 0; step < 40; step++)
        {
            int free = kibibytes * step / 40;
            EmptyPools();
            using Stream stream = openReader(new MemoryStream(file));
            int length = step % 2 == 0 ? 0 : stream.Read(back, 0, 1000);
            List<byte[]> ballast = LimitedHeap.LeaveOnly(free);
            bool failed = false;
            try
            {
                for (int read; (read = stream.Read(back, length, Math.Min(Piece, back.Length - length))) > 0;)
                {
                    length += read;
                }
            }
            catch (OutOfMemoryException)
            {
                failed = true;
            }

            // Emptied, not let go of: without optimizations, the local lives to the end of the method.
            ballast.Clear();
            Collect();
            Assert.True(content.AsSpan(0, length).SequenceEqual(back.AsSpan(0, length)), $"{free} KiB left: another content");
            if (failed)
            {
                // The input's own buffer may be what met no memory: nothing is lost then, and the reads go on.
                failures++;
                var rest = new MemoryStream();
                Exception? next = Record.Exception(() => stream.CopyTo(rest));
                Assert.True(next is IOException ? rest.Length == 0 : next is null && content.AsSpan(length).SequenceEqual(rest.ToArray()),
                    $"{free} KiB left, {length} bytes read before the failure: {rest.Length} read after it, {next?.GetType().Name ?? "no error"}");
            }
            else
            {
                Assert.Equal(content.Length, length);
            }
        }

        Assert.True(failures > 0, "every allocation succeeded: the test shows nothing");
    });

    /// <summary>Two megabytes that compress to half, with matches at every distance.</summary>
    private static byte[] Content()
    {
        var random = new Random(11);
        byte[] content = new byte[2_000_000];
        for (int at = 0; at < content.Length;)
        {
            int length = Math.Min(content.Length - at, random.Next(20, 400));
            if (at > 1000 && random.Next(2) == 0)
            {
                content.AsSpan(random.Next(at - 500), Math.Min(length, 500)).CopyTo(content.AsSpan(at));
            }
            else
            {
                random.NextBytes(content.AsSpan(at, length));
            }

            at += length;
        }

        return content;
    }

    /// <summary>
    /// No codec left in the streams' pools, which let go of those not taken between two gen 2 collections,
    /// and no large array in the shared one, which would spare the next stream the allocations.
    /// </summary>
    private static void EmptyPools()
    {
        for (int size = 1 << 12; size <= 1 << 24; size <<= 1)
        {
            try
            {
                for (int i = 0; i < 4; i++)
                {
                    _ = ArrayPool<byte>.Shared.Rent(size);
                }
            }
            catch (OutOfMemoryException)
            {
                // It had to allocate one: it holds none of this size.
            }
        }

        for (int i = 0; i < 4; i++)
        {
            Collect();
            GC.WaitForPendingFinalizers();
        }
    }

    /// <summary>
    /// Gives the memory of the dead arrays back to the system. A plain collection may keep it for arrays of
    /// their kind: it counts in the heap's limit, and the next step, of others, would meet no memory.
    /// </summary>
    private static void Collect() => GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
}
