// Ported from macos/Tests/CueCoreTests/OrchestratorAndPromptsTests.swift @ upstream 3c93cab
// Plan 018: ClaudePersistentSession.

using Cue.Core.Agents.Claude;

namespace Cue.Core.Tests;

public partial class OrchestratorAndPromptsTests
{
    [Fact(DisplayName = "ClaudePersistentSession.needsFreshContext() returns true on a freshly initialized unstarted session")]
    public void ClaudePersistentSessionNeedsFreshContextBeforeStart()
    {
        using var fake = new FakeCliHost();
        var session = new ClaudePersistentSession(fake.Host, "You are a concise real-time meeting coach.", "/tmp");

        Assert.True(session.NeedsFreshContext());
        Assert.Equal(0UL, session.CurrentGeneration());
    }
}
