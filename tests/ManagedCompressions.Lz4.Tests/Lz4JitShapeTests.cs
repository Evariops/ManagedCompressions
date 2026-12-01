using System.Reflection;
using Xunit;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>
/// The shape the compressors' hot methods need for the JIT to compile them as they were measured: a
/// method marked to be inlined that the JIT refuses stays a call in the loop, and nothing else tells.
/// </summary>
public sealed class Lz4JitShapeTests
{
    [Fact]
    public void TheHighCompressionSearchStaysWithinWhatTheJitInlines()
    {
        // The JIT inlines no method with more than 32 locals, AggressiveInlining or not. The search of
        // levels 3 to 12 went from 26 locals in 0.4.1 to 42 with the dictionaries: a call at every
        // position, levels 3 and 9 a third slower on JSON records, half as fast on blocks of 256 bytes.
        // With 33 it was still refused, with 30 inlined. In Debug the C# compiler keeps more locals: only
        // the Release build counts.
        MethodInfo search = typeof(Lz4Compressor).Assembly
            .GetType("ManagedCompressions.Lz4.Internal.Lz4HighEncoder", throwOnError: true)!
            .GetMethod("InsertAndGetWiderMatch", BindingFlags.NonPublic | BindingFlags.Instance)!;
        int locals = search.GetMethodBody()!.LocalVariables.Count;
        Assert.True(TestBuild.Debug || locals <= 32, $"{locals} locals");
    }
}
