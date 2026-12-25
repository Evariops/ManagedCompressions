using Xunit;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>
/// The oracle itself. It must be lz4 1.12.0, the version whose blocks the compressors write: another
/// version fails here, rather than in every differential test at once.
/// </summary>
public sealed class OracleTests
{
    [Fact]
    public void TheOracleIsLz4Version1_12_0() => Assert.Equal(11200, NativeLz4.VersionNumber);
}
