using Xunit;

namespace ManagedCompressions.Brotli.Tests;

/// <summary>The library's public API, held to <c>PublicApi.txt</c>.</summary>
public sealed class PublicApiTests
{
    [Fact]
    public void The_public_api_is_the_one_written_down() => ManagedCompressions.Tests.PublicApi.Check(typeof(BrotliCompressionStream).Assembly);
}
