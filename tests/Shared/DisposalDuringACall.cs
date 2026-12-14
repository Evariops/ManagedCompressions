using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace ManagedCompressions.Tests;

/// <summary>
/// A library's stream disposed of on one thread while one of its calls runs on another, blocked in the
/// underlying stream: the misuse the streams' remarks warn of, which must fail rather than corrupt. The
/// stream's codec and buffers stay with the running call: another call meanwhile is refused; the streams
/// opened next, which take their codecs from the pool every stream of the process shares and their
/// buffers from the shared array pool, never get the codec the call still uses, nor its buffers; and the
/// call goes on with them, giving out the start of the content or failing, once its underlying stream,
/// disposed of too, is let go. Linked into each library's tests.
/// </summary>
internal static class DisposalDuringACall
{
    /// <summary>A read blocked in the underlying stream a third of the way through the compressed data.</summary>
    public static void Read(Func<Stream, Stream> open, string codecField, byte[] content, byte[] compressed)
    {
        var gate = new GatedStream(compressed, compressed.Length / 3);
        Stream first = open(gate);
        object? held = Field(first, codecField);
        var read = new MemoryStream();
        Exception? ended = null;
        var thread = new Thread(() =>
        {
            try
            {
                first.CopyTo(read);
            }
            catch (Exception e)
            {
                ended = e;
            }
        });
        thread.Start();
        List<byte[]> rented;
        Task<Exception?> second;
        try
        {
            Assert.True(gate.Waiting.Wait(TimeSpan.FromSeconds(60)), "the read never reached the underlying stream");
            second = Another(() => first.ReadExactly(new byte[16]));
            first.Dispose();
            rented = Rent();
            for (int i = 0; i < 3; i++)
            {
                using Stream other = open(new MemoryStream(compressed));
                Assert.False(held is not null && ReferenceEquals(held, Field(other, codecField)), "a stream opened after the disposal took the codec a call still uses");
                var copy = new MemoryStream();
                other.CopyTo(copy);
                Assert.True(content.AsSpan().SequenceEqual(copy.ToArray()), "a stream opened after the disposal read otherwise");
            }
        }
        finally
        {
            gate.Open();
            thread.Join();
        }

        Refused(second);
        Assert.True(content.AsSpan().StartsWith(read.ToArray()), $"the call read {read.Length} bytes that are not the content's start");
        Assert.True(ended is null or ObjectDisposedException or IOException or InvalidDataException, ended?.ToString());
        Check(rented);
        using Stream after = open(new MemoryStream(compressed));
        Assert.False(held is not null && ReferenceEquals(held, Field(after, codecField)), "the codec went back to the pool once the call ended");
    }

    /// <summary>A write blocked in the underlying stream once it has received a first piece of compressed data.</summary>
    public static void Write(Func<Stream, Stream> open, string codecField, byte[] content, Func<byte[], byte[]> decompress) =>
        Call(open, codecField, content, decompress, flush: false);

    /// <summary>
    /// A flush blocked in the underlying stream, at its first write or at the underlying flush: the content
    /// written before it, a few hundred bytes, which the stream holds, goes out then.
    /// </summary>
    public static void Flush(Func<Stream, Stream> open, string codecField, byte[] content, Func<byte[], byte[]> decompress) =>
        Call(open, codecField, content, decompress, flush: true);

    private static void Call(Func<Stream, Stream> open, string codecField, byte[] content, Func<byte[], byte[]> decompress, bool flush)
    {
        var gate = new GatedStream(flush ? long.MaxValue : 1);
        Stream first = open(gate);
        object? held = Field(first, codecField);
        Exception? ended = null;
        var thread = new Thread(() =>
        {
            try
            {
                if (flush)
                {
                    first.Write(content.AsSpan(0, 300));
                    gate.GateAt = 0;
                    first.Flush();
                }
                else
                {
                    first.Write(content);
                }
            }
            catch (Exception e)
            {
                ended = e;
            }
        });
        thread.Start();
        List<byte[]> rented;
        Task<Exception?> second;
        try
        {
            Assert.True(gate.Waiting.Wait(TimeSpan.FromSeconds(60)), "the write never reached the underlying stream");
            second = Another(() => first.Write(new byte[16]));
            first.Dispose();
            rented = Rent();
            for (int i = 0; i < 3; i++)
            {
                var output = new MemoryStream();
                using (Stream other = open(output))
                {
                    Assert.False(held is not null && ReferenceEquals(held, Field(other, codecField)), "a stream opened after the disposal took the codec a call still uses");
                    other.Write(content);
                }

                Assert.True(content.AsSpan().SequenceEqual(decompress(output.ToArray())), "a stream opened after the disposal wrote otherwise");
            }
        }
        finally
        {
            gate.Open();
            thread.Join();
        }

        Refused(second);
        Assert.True(ended is null or ObjectDisposedException or IOException, ended?.ToString());
        Check(rented);
        using Stream after = open(new MemoryStream());
        Assert.False(held is not null && ReferenceEquals(held, Field(after, codecField)), "the codec went back to the pool once the call ended");
    }

    /// <summary>Another call, on another thread, while the first one waits at the gate: refused at once, or it would wait there too.</summary>
    private static Task<Exception?> Another(Action call)
    {
        Task<Exception?> task = Task.Run(() =>
        {
            try
            {
                call();
                return null;
            }
            catch (Exception e)
            {
                return e;
            }
        });
        task.Wait(TimeSpan.FromSeconds(10));
        return task;
    }

    private static void Refused(Task<Exception?> second)
    {
        Assert.True(second.Wait(TimeSpan.FromSeconds(60)), "a second call never returned");
        Assert.True(second.Result is InvalidOperationException, $"a second call during the first: {second.Result?.GetType().Name ?? "ran"}, not refused");
    }

    private static object? Field(Stream stream, string name) =>
        (stream.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance) ?? throw new InvalidOperationException($"{name} is gone: update the test")).GetValue(stream);

    /// <summary>Arrays of the shared pool, of the sizes the streams rent, filled: no call may write them.</summary>
    private static List<byte[]> Rent()
    {
        var rented = new List<byte[]>();
        foreach (int size in (int[])[16 << 10, 64 << 10, 128 << 10, 1 << 20, 4 << 20, 8 << 20])
        {
            for (int k = 0; k < 3; k++)
            {
                byte[] array = ArrayPool<byte>.Shared.Rent(size);
                array.AsSpan().Fill(0xA5);
                rented.Add(array);
            }
        }

        return rented;
    }

    private static void Check(List<byte[]> rented)
    {
        Assert.Equal(rented.Count, rented.Distinct(ReferenceEqualityComparer.Instance).Count());
        Assert.All(rented, array => Assert.True(array.AsSpan().IndexOfAnyExcept((byte)0xA5) < 0, "an array rented after the disposal was written by the call"));
        foreach (byte[] array in rented)
        {
            ArrayPool<byte>.Shared.Return(array);
        }
    }

    /// <summary>A memory stream whose reads, past a position, or writes, past a length, wait until <see cref="Open"/>.</summary>
    private sealed class GatedStream : MemoryStream
    {
        private readonly ManualResetEventSlim _open = new();

        public GatedStream(byte[] data, long gateAt)
            : base(data) => GateAt = gateAt;

        public GatedStream(long gateAt) => GateAt = gateAt;

        /// <summary>Where a call stops, until <see cref="Open"/>: the position of a read, the length at a write.</summary>
        public long GateAt { get; set; }

        /// <summary>Set once a call waits at the gate.</summary>
        public ManualResetEventSlim Waiting { get; } = new();

        public void Open() => _open.Set();

        public override int Read(byte[] buffer, int offset, int count)
        {
            Gate(Position);
            return base.Read(buffer, offset, count);
        }

        public override int Read(Span<byte> buffer)
        {
            Gate(Position);
            return base.Read(buffer);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Gate(Length);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Gate(Length);
            base.Write(buffer);
        }

        public override void Flush()
        {
            Gate(Length);
            base.Flush();
        }

        private void Gate(long at)
        {
            if (at >= GateAt && !_open.IsSet)
            {
                Waiting.Set();
                _open.Wait();
            }
        }
    }
}
