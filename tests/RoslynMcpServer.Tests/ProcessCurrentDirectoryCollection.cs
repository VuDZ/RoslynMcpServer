using Xunit;

namespace RoslynMcpServer.Tests;

/// <summary>
/// A host built in parallel can capture a temporary working directory just before its owner removes it.
/// Keep fixtures that change the process directory isolated from all other test collections.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessCurrentDirectoryCollection
{
    public const string Name = "ProcessCurrentDirectory";
}
