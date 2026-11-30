using Xunit;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>
/// The oracle itself. It must be lz4 1.10.0, the version whose blocks the compressors write: another
/// version fails here, rather than in every differential test at once.
/// </summary>
public sealed class OracleTests
{
    [Fact]
    public void TheOracleIsLz4Version1_10_0() => Assert.Equal(11000, NativeLz4.VersionNumber);
}
