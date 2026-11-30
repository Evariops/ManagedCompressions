using Xunit;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>
/// The oracle itself. It must be lz4 1.11.1, the version whose blocks the compressors write: another
/// version fails here, rather than in every differential test at once.
/// </summary>
public sealed class OracleTests
{
    [Fact]
    public void TheOracleIsLz4Version1_11_1() => Assert.Equal(11101, NativeLz4.VersionNumber);
}
