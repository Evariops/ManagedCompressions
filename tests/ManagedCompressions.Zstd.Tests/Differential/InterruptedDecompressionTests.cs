using System;
using System.Buffers;
using System.IO;
using System.Threading;
using ManagedCompressions.Zstd.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zstd.Tests.Differential;

/// <summary>
/// <see cref="Thread.Interrupt"/> on a thread that decodes a frame with the help of others: wherever it
/// waits for them, the call ends with none of them at work, and the decompressor serves the next one.
/// </summary>
public sealed class InterruptedDecompressionTests
{
    /// <summary>
    /// The thread is interrupted before the call, which the first wait of the call finds. The second block
    /// of the frame is wrong: the call ends while its helpers read the blocks after it, and so it is most
    /// often the wait for them that is interrupted.
    /// </summary>
    [Theory]
    [InlineData(1 << 20, 4)]
    [InlineData(5 << 20, 5)]
    public void The_next_frame_is_decoded_whatever_wait_was_interrupted(int size, int degree)
    {
        byte[] content = DataKinds.Generate("text", size, 1);
        byte[] output = new byte[size];
        byte[] frame = Frame(content);
        byte[] refused = WithAWrongSecondBlock(Frame(DataKinds.Generate("text", size, 2)), output);
        var decompressor = new ZstdDecompressor();
        Exception? failure = null;
        int interrupted = 0;
        int kept = 0;
        int round = 0;
        var thread = new Thread(() =>
        {
            try
            {
                for (; round < 300; round++)
                {
                    Thread.CurrentThread.Interrupt();
                    try
                    {
                        decompressor.DecompressAsync(refused, output, degree, CancellationToken.None).AsTask().GetAwaiter().GetResult();
                        Assert.Fail("a frame whose second block is wrong was decoded");
                    }
                    catch (ThreadInterruptedException)
                    {
                        interrupted++;
                    }
                    catch (InvalidDataException)
                    {
                        // Not interrupted, or only once the frame was refused: the thread still is.
                        Assert.Throws<ThreadInterruptedException>(() => Thread.Sleep(1));
                        kept++;
                    }

                    Assert.Equal(OperationStatus.Done, decompressor.Decompress(frame, output, out _, out int written));
                    Assert.True(content.AsSpan().SequenceEqual(output.AsSpan(0, written)), "another content");
                }
            }
            catch (Exception e)
            {
                failure = e;
            }
        })
        { IsBackground = true };
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromMinutes(2)), $"round {Volatile.Read(ref round)}: the call after an interrupted one never returns");
        Assert.True(failure is null, $"round {round}, {interrupted} calls interrupted and {kept} refused: {failure}");
    }

    private static byte[] Frame(byte[] content)
    {
        byte[] frame = new byte[ZstdCompressor.GetMaxCompressedLength(content.Length)];
        var compressor = new ZstdCompressor(1) { AppendChecksum = true };
        Assert.Equal(OperationStatus.Done, compressor.Compress(content, frame, out _, out int written));
        return frame.AsSpan(0, written).ToArray();
    }

    /// <summary>The frame with a byte of its second block changed, so that it is refused.</summary>
    private static byte[] WithAWrongSecondBlock(byte[] frame, byte[] output)
    {
        // The header: magic, descriptor, and four bytes of content size, in a single segment or after the window's byte.
        int block = 4 + 1 + (((frame[4] >> 5) & 1) != 0 ? 0 : 1) + 4;
        block += 3 + ((frame[block] | (frame[block + 1] << 8) | (frame[block + 2] << 16)) >> 3) + 3;
        for (int at = block; ; at++)
        {
            byte[] changed = (byte[])frame.Clone();
            changed[at] ^= 0xFF;
            var decompressor = new ZstdDecompressor();
            if (decompressor.Decompress(changed, output, out _, out _) != OperationStatus.Done && decompressor.LastError != ZstdError.ChecksumMismatch)
            {
                return changed;
            }
        }
    }
}
