using System.Diagnostics.CodeAnalysis;
using System.IO;

namespace ManagedCompressions.Internal;

/// <summary>
/// What the streams throw once one of their calls has failed in its middle, part of the output or of the
/// content lost with it for good. A stream that went on would write what reads as whole without it, or
/// read past it without a word.
/// </summary>
internal static class BrokenStream
{
    /// <summary>Throws from a write or a flush when an earlier one broke the stream.</summary>
    public static void ThrowIfOutputLost(bool broken)
    {
        if (broken)
        {
            Throw("An earlier write or flush of this stream failed, and some of its output is lost: nothing more is written. Start again with a new stream.");
        }
    }

    /// <summary>Throws from a read when an earlier one broke the stream.</summary>
    public static void ThrowIfContentLost(bool broken)
    {
        if (broken)
        {
            Throw("An earlier read of this stream failed, and some of its content is lost. Start again with a new stream.");
        }
    }

    [DoesNotReturn]
    private static void Throw(string message) => throw new IOException(message);
}
