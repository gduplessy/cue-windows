// Windows-only (plan 021): the hidden message-only window that receives WM_HOTKEY.

using System.Windows.Interop;
using Cue.Platform.Windows.Hotkeys;

namespace Cue.App.Shell;

public sealed class HotkeyWindow : IDisposable
{
    private static readonly nint MessageOnlyParent = -3; // HWND_MESSAGE

    private readonly HwndSource _source;
    private readonly GlobalHotkeys _hotkeys;
    private readonly Action<HotkeyAction> _onPressed;

    public HotkeyWindow(Action<HotkeyAction> onPressed)
    {
        _onPressed = onPressed;
        _source = new HwndSource(new HwndSourceParameters("Cue hotkeys") { ParentWindow = MessageOnlyParent, WindowStyle = 0 });
        _source.AddHook(WndProc);
        _hotkeys = new GlobalHotkeys(new Win32HotkeyRegistrar(_source.Handle));
    }

    public IReadOnlyList<HotkeyStatus> Apply(IReadOnlyDictionary<HotkeyAction, string> gestures) => _hotkeys.Apply(gestures);

    public void Dispose()
    {
        _hotkeys.Dispose();
        _source.Dispose();
    }

    private nint WndProc(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == Win32HotkeyRegistrar.WindowMessage && _hotkeys.ActionFor(wParam) is { } action)
        {
            handled = true;
            _onPressed(action);
        }
        return 0;
    }
}
