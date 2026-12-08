using Cue.App.Shell;
using Cue.Core.Agents.Orchestrator;

namespace Cue.App.Tests;

public sealed class TrayIconImageTests
{
    [Theory]
    [InlineData(CallSessionState.Idle, false, false, TrayState.Idle)]
    [InlineData(CallSessionState.Idle, true, false, TrayState.Idle)]
    [InlineData(CallSessionState.Idle, false, true, TrayState.Attention)]
    [InlineData(CallSessionState.Starting, false, false, TrayState.Listening)]
    [InlineData(CallSessionState.Active, false, false, TrayState.Listening)]
    [InlineData(CallSessionState.Active, false, true, TrayState.Attention)]
    [InlineData(CallSessionState.Active, true, true, TrayState.Ending)]
    [InlineData(CallSessionState.Finishing, false, false, TrayState.Ending)]
    public void StateFollowsTheSession(CallSessionState session, bool pending, bool attention, TrayState expected) =>
        Assert.Equal(expected, TrayIconImage.StateFor(session, pending, attention));

    [Fact]
    public void EveryStateAndThemeHasAnIcon()
    {
        foreach (var state in Enum.GetValues<TrayState>())
        {
            foreach (var light in new[] { false, true })
            {
                using var icon = TrayIconImage.Load(state, light);
                Assert.True(icon.Width >= 16);
            }
        }
    }
}
