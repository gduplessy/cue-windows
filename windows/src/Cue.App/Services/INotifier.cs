// Windows: stands in for the menu-bar banners until the stealth banners of plan 022.

namespace Cue.App.Services;

public interface INotifier
{
    /// <summary>Shows a Windows notification; <paramref name="onClick"/> runs on the UI thread.</summary>
    void Show(string title, string message, Action? onClick = null);
}
