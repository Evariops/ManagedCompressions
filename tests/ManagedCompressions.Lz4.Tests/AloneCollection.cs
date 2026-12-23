using Xunit;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>
/// The tests that need the pool's threads or gigabytes of memory for themselves: run one at a time,
/// after the others.
/// </summary>
[CollectionDefinition(nameof(AloneCollection), DisableParallelization = true)]
public sealed class AloneCollection;
