// Windows-only (plan 021): global hotkeys over RegisterHotKey. The window that receives WM_HOTKEY belongs to the
// caller; this type only registers against its handle.

using System.Runtime.InteropServices;

namespace Cue.Platform.Windows.Hotkeys;

public enum HotkeyAction
{
    ShowHud = 1,
    StartSession = 2,
    ClearHud = 3,
    EndAndExport = 4,
}

public enum HotkeyState
{
    /// <summary>No gesture configured.</summary>
    Disabled,
    Registered,
    Invalid,

    /// <summary>Another application (or another Cue action) already owns the gesture.</summary>
    Conflict,
    Failed,
}

public sealed record HotkeyStatus(HotkeyAction Action, string Gesture, HotkeyState State, int Win32Error = 0);

public interface IHotkeyRegistrar
{
    /// <summary>Returns 0 on success, otherwise the Win32 error code.</summary>
    int Register(int id, HotkeyModifiers modifiers, uint virtualKey);

    void Unregister(int id);
}

public sealed partial class Win32HotkeyRegistrar(nint window) : IHotkeyRegistrar
{
    /// <summary><c>WM_HOTKEY</c>; <c>wParam</c> is the id passed to <see cref="Register"/>.</summary>
    public const int WindowMessage = 0x0312;

    private const uint NoRepeat = 0x4000; // MOD_NOREPEAT

    public int Register(int id, HotkeyModifiers modifiers, uint virtualKey) =>
        RegisterHotKey(window, id, (uint)modifiers | NoRepeat, virtualKey) ? 0 : Marshal.GetLastPInvokeError();

    public void Unregister(int id) => UnregisterHotKey(window, id);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnregisterHotKey(nint hWnd, int id);
}

/// <summary>Registers one gesture per <see cref="HotkeyAction"/>. Not thread-safe: use the window's thread.</summary>
public sealed class GlobalHotkeys : IDisposable
{
    public const int AlreadyRegisteredError = 1409; // ERROR_HOTKEY_ALREADY_REGISTERED

    private readonly IHotkeyRegistrar _registrar;
    private readonly HashSet<HotkeyAction> _registered = [];

    public GlobalHotkeys(IHotkeyRegistrar registrar)
    {
        ArgumentNullException.ThrowIfNull(registrar);
        _registrar = registrar;
    }

    /// <summary>Replaces every registration. A gesture that cannot be registered is reported, never thrown.</summary>
    public IReadOnlyList<HotkeyStatus> Apply(IReadOnlyDictionary<HotkeyAction, string> gestures)
    {
        ArgumentNullException.ThrowIfNull(gestures);
        UnregisterAll();
        var statuses = new List<HotkeyStatus>();
        foreach (var action in Enum.GetValues<HotkeyAction>())
        {
            var text = gestures.GetValueOrDefault(action, "").Trim();
            statuses.Add(Register(action, text));
        }
        return statuses;
    }

    /// <summary>The action behind a <c>WM_HOTKEY</c> <c>wParam</c>, if it is one of ours.</summary>
    public HotkeyAction? ActionFor(nint id) =>
        _registered.Contains((HotkeyAction)(int)id) ? (HotkeyAction)(int)id : null;

    public void Dispose() => UnregisterAll();

    private HotkeyStatus Register(HotkeyAction action, string text)
    {
        if (text.Length == 0)
        {
            return new HotkeyStatus(action, text, HotkeyState.Disabled);
        }
        if (!HotkeyGesture.TryParse(text, out var gesture))
        {
            return new HotkeyStatus(action, text, HotkeyState.Invalid);
        }

        var error = _registrar.Register((int)action, gesture.Modifiers, gesture.VirtualKey);
        if (error == 0)
        {
            _registered.Add(action);
            return new HotkeyStatus(action, gesture.ToString(), HotkeyState.Registered);
        }

        var state = error == AlreadyRegisteredError ? HotkeyState.Conflict : HotkeyState.Failed;
        return new HotkeyStatus(action, gesture.ToString(), state, error);
    }

    private void UnregisterAll()
    {
        foreach (var action in _registered)
        {
            _registrar.Unregister((int)action);
        }
        _registered.Clear();
    }
}
