using System;
using System.IO;
using System.Threading.Tasks;
using ManagedCompressions.Zstd.Internal;
using Xunit;

namespace ManagedCompressions.Zstd.Tests.Streaming;

/// <summary>
/// The pool of <see cref="ZstdStream"/>'s codecs keeps no more, all levels together, than one level may
/// hold: streams at many levels at once leave it within its budget.
/// </summary>
public sealed class CodecPoolBudgetTests
{
    [Fact]
    public void Streams_at_many_levels_leave_the_pool_within_its_budget()
    {
        byte[] content = new byte[256 << 10];
        var random = new Random(5);
        for (int i = 0; i < content.Length; i++)
        {
            content[i] = (byte)"abcdefgh ijklm\n"[random.Next(15)];
        }

        int streams = (int)(CodecPool.Budget / CodecPool.MaxRetainedBytes);
        for (int level = 1; level <= 19; level++)
        {
            Parallel.For(0, streams, new ParallelOptions { MaxDegreeOfParallelism = streams }, _ =>
            {
                using var stream = new ZstdStream(Stream.Null, new ZstdCompressionOptions { Level = level }, leaveOpen: true);
                stream.Write(content);
            });

            Assert.InRange(CodecPool.KeptBytes, 0, CodecPool.Budget);
        }
    }
}
