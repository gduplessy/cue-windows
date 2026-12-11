namespace Cue.Platform.Tests.Processes;

/// <summary>
/// Serializes test classes that spawn OS child processes so <c>Process.Start</c> calls without
/// <c>PROC_THREAD_ATTRIBUTE_HANDLE_LIST</c> cannot inherit another test's transient pipes or skew
/// <c>testhost</c> descendant counts.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
#pragma warning disable CA1052, CA1711 // xUnit collection definition marker must be non-static and follows xUnit naming.
public sealed class ProcessSpawningCollection
#pragma warning restore CA1052, CA1711
{
    public const string Name = "ProcessSpawning";
}
