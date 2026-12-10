// Windows-only (plan 022): SwiftUI diffs its view tree; here each HUD section is rebuilt only when the values it
// shows change.

using System.Windows;
using System.Windows.Controls;

namespace Cue.App.Hud;

internal sealed class HudSlot : Border
{
    private object?[]? _key;

    public HudSlot() => Visibility = Visibility.Collapsed;

    /// <summary>Calls <paramref name="build"/> only when <paramref name="key"/> differs from the previous one.</summary>
    public void Set(object?[] key, Func<UIElement?> build)
    {
        if (_key is not null && _key.AsSpan().SequenceEqual(key, EqualityComparer<object?>.Default))
        {
            return;
        }
        _key = key;
        Child = build();
        Visibility = Child is null ? Visibility.Collapsed : Visibility.Visible;
    }
}
