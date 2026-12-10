// Ported from macos/Tests/CueCoreTests/LaunchSpecAndBackendsTests.swift @ upstream 3c93cab
// Plan 018: the process registry test, over IManagedProcess fakes.

using Cue.Core.Agents;

namespace Cue.Core.Tests;

public partial class LaunchSpecAndBackendsTests
{
    [Fact(DisplayName = "ManagedProcessRegistry tracks active count, unregisters cleanly, and terminates running child processes")]
    public async Task ManagedProcessRegistryLifecycle()
    {
        var registry = new ManagedProcessRegistry();
        Assert.Equal(0, registry.ActiveCount);

        // Register & unregister an idle process
        var idle = new FakeProcess(new ProcessLaunchSpec { Executable = "idle.exe" });
        registry.Register(idle);
        Assert.Equal(1, registry.ActiveCount);
        // Re-registering the same process is idempotent
        registry.Register(idle);
        Assert.Equal(1, registry.ActiveCount);
        registry.Unregister(idle);
        Assert.Equal(0, registry.ActiveCount);

        // A live child: terminateAll() terminates it and clears the registry
        var live = new FakeProcess(new ProcessLaunchSpec { Executable = "sleep.exe" });
        registry.Register(live);

        Assert.False(live.WaitForExitAsync().IsCompleted);
        Assert.Equal(1, registry.ActiveCount);

        registry.TerminateAll();
        Assert.Equal(0, registry.ActiveCount);

        await live.WaitForExitAsync();
        Assert.True(live.Killed);
    }
}
