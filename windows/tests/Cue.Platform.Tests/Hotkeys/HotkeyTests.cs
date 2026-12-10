using Cue.Platform.Windows.Hotkeys;

namespace Cue.Platform.Tests.Hotkeys;

public sealed class HotkeyTests
{
    [Theory]
    [InlineData("Ctrl+Shift+H", HotkeyModifiers.Control | HotkeyModifiers.Shift, 0x48u, "Ctrl+Shift+H")]
    [InlineData("shift + control + l", HotkeyModifiers.Control | HotkeyModifiers.Shift, 0x4Cu, "Ctrl+Shift+L")]
    [InlineData("Win+Alt+F12", HotkeyModifiers.Win | HotkeyModifiers.Alt, 0x7Bu, "Alt+Win+F12")]
    [InlineData("Ctrl+7", HotkeyModifiers.Control, 0x37u, "Ctrl+7")]
    [InlineData("Alt+PageDown", HotkeyModifiers.Alt, 0x22u, "Alt+PageDown")]
    public void ParsesAndFormats(string text, HotkeyModifiers modifiers, uint key, string canonical)
    {
        Assert.True(HotkeyGesture.TryParse(text, out var gesture));
        Assert.Equal(new HotkeyGesture(modifiers, key), gesture);
        Assert.Equal(canonical, gesture.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("H")]
    [InlineData("Shift+H")]
    [InlineData("Ctrl+")]
    [InlineData("Ctrl+Ctrl+H")]
    [InlineData("Hyper+H")]
    [InlineData("Ctrl+F25")]
    [InlineData("Ctrl+HH")]
    public void RejectsUnusableGestures(string? text) => Assert.False(HotkeyGesture.TryParse(text, out _));

    [Fact]
    public void ReportsEachActionWithoutThrowing()
    {
        var registrar = new FakeRegistrar { Taken = 0x4C };
        using var hotkeys = new GlobalHotkeys(registrar);

        var statuses = hotkeys.Apply(new Dictionary<HotkeyAction, string>
        {
            [HotkeyAction.ShowHud] = "Ctrl+Shift+H",
            [HotkeyAction.StartSession] = "Ctrl+Shift+L",
            [HotkeyAction.ClearHud] = "nonsense",
        });

        Assert.Equal(
            [HotkeyState.Registered, HotkeyState.Conflict, HotkeyState.Invalid, HotkeyState.Disabled],
            statuses.Select(s => s.State));
        Assert.Equal(HotkeyAction.ShowHud, hotkeys.ActionFor((int)HotkeyAction.ShowHud));
        Assert.Null(hotkeys.ActionFor((int)HotkeyAction.StartSession));
    }

    [Fact]
    public void ReapplyingAndDisposingReleaseRegistrations()
    {
        var registrar = new FakeRegistrar();
        var gestures = new Dictionary<HotkeyAction, string> { [HotkeyAction.ShowHud] = "Ctrl+Shift+H" };
        var hotkeys = new GlobalHotkeys(registrar);

        hotkeys.Apply(gestures);
        hotkeys.Apply(gestures);
        Assert.Equal([(int)HotkeyAction.ShowHud], registrar.Active);

        hotkeys.Dispose();
        Assert.Empty(registrar.Active);
    }

    private sealed class FakeRegistrar : IHotkeyRegistrar
    {
        public uint Taken { get; init; }

        public List<int> Active { get; } = [];

        public int Register(int id, HotkeyModifiers modifiers, uint virtualKey)
        {
            if (virtualKey == Taken)
            {
                return GlobalHotkeys.AlreadyRegisteredError;
            }
            Active.Add(id);
            return 0;
        }

        public void Unregister(int id) => Active.Remove(id);
    }
}
