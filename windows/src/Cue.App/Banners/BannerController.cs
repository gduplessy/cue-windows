// Ported from macos/Sources/CueApp/CueApp.swift @ upstream 3c93cab (call-detected and auto-end panels). Windows: windows
// with the HUD's recipe, bottom-right near the tray, so they follow Stealth. Not Windows notifications: those show in
// screen shares. Banners have no warning of their own; a Stealth failure surfaces in the HUD header and the log.

using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Cue.App.Hud;
using Cue.App.Services;
using Cue.App.Theme;
using Cue.Core.Audio;
using Cue.Core.Models;
using Cue.Platform.Windows.Windowing;

namespace Cue.App.Banners;

internal sealed class BannerController : INotifier, IDisposable
{
    internal const double BannerWidth = 356;
    internal const double BannerHeight = 76;
    private const double Gap = 8;

    private readonly StealthContext _stealth;
    private readonly SettingsStore _settings;
    private readonly DispatcherTimer _noticeTimer = new() { Interval = TimeSpan.FromSeconds(8) };

    // At most two: the question that needs an answer, and a passing notice above it.
    private BannerWindow? _prompt;
    private BannerWindow? _notice;
    private PromptKind _promptKind;
    private Border? _autoEndBox;
    private TextBlock? _autoEndTitle;
    private TextBlock? _autoEndSubtitle;
    private Action? _autoEndKeepListening;
    private Action? _autoEndEndNow;
    private bool _lastStealth;
    private bool _disposed;

    public BannerController(StealthContext stealth, SettingsStore settings)
    {
        _stealth = stealth;
        _settings = settings;
        _lastStealth = settings.Settings.StealthModeEnabled;
        _settings.PropertyChanged += OnSettingsChanged;
        _noticeTimer.Tick += (_, _) => CloseNotice();
    }

    private enum PromptKind
    {
        None,
        CallDetected,
        AutoEnd,
    }

    internal BannerWindow? Prompt => _prompt;

    internal BannerWindow? Notice => _notice;

    public void Show(string title, string message, Action? onClick = null)
    {
        if (_disposed)
        {
            return;
        }
        var window = _notice ??= Create("banner-notice");
        var content = Layout(
            HudIcons.Sparkle,
            HudTheme.Accent,
            title,
            message,
            CloseNotice);
        if (onClick is not null)
        {
            content.Cursor = Cursors.Hand;
            content.MouseLeftButtonUp += (_, _) =>
            {
                CloseNotice();
                onClick();
            };
        }
        window.Content = content;
        Present(window, _prompt is null ? 0 : BannerHeight + Gap);
        _noticeTimer.Stop();
        _noticeTimer.Start();
    }

    public void ShowCallDetected(DetectedCall detected, Action start, Action dismiss)
    {
        ArgumentNullException.ThrowIfNull(detected);
        if (_disposed)
        {
            return;
        }
        ShowPrompt(PromptKind.CallDetected, Layout(
            detected.CameraActive ? HudIcons.Video : HudIcons.Audio,
            HudTheme.Green,
            detected.CameraActive ? "Video call detected · Start Cue?" : "Call audio active · Start Cue?",
            detected.AppName,
            () =>
            {
                ClosePrompt();
                dismiss();
            },
            HudUi.PillButton("Start", () =>
            {
                ClosePrompt();
                start();
            }, HudTheme.Accent, 0.86)));
    }

    public void DismissCallDetected()
    {
        if (_promptKind == PromptKind.CallDetected)
        {
            ClosePrompt();
        }
    }

    public void ShowAutoEnd(PendingAutoEnd pending, Action keepListening, Action endNow)
    {
        ArgumentNullException.ThrowIfNull(pending);
        if (_disposed)
        {
            return;
        }
        _autoEndKeepListening = keepListening;
        _autoEndEndNow = endNow;
        var title = pending.Reason.CountdownTitle;
        var subtitle = HudFormat.CountdownSubtitle(pending);
        if (_promptKind == PromptKind.AutoEnd && _prompt is not null && _autoEndTitle is not null && _autoEndSubtitle is not null)
        {
            _autoEndTitle.Text = title;
            _autoEndSubtitle.Text = subtitle;
            if (_autoEndBox is not null)
            {
                System.Windows.Automation.AutomationProperties.SetName(_autoEndBox, $"{title}. {subtitle}");
            }
            Present(_prompt, 0);
            return;
        }
        var box = Layout(
            HudIcons.Warning,
            HudTheme.Amber,
            title,
            subtitle,
            close: null,
            out var heading,
            out var detail,
            HudUi.PillButton("Keep listening", () =>
            {
                var action = _autoEndKeepListening;
                ClosePrompt();
                action?.Invoke();
            }, HudTheme.White, 0.10),
            HudUi.PillButton("End now", () =>
            {
                var action = _autoEndEndNow;
                ClosePrompt();
                action?.Invoke();
            }, HudTheme.Amber, 0.18, foreground: HudTheme.Tint(HudTheme.Amber)).Margins(left: 6));
        _autoEndBox = box;
        _autoEndTitle = heading;
        _autoEndSubtitle = detail;
        ShowPrompt(PromptKind.AutoEnd, box);
    }

    public void DismissAutoEnd()
    {
        if (_promptKind == PromptKind.AutoEnd)
        {
            ClosePrompt();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _settings.PropertyChanged -= OnSettingsChanged;
        ClosePrompt();
        CloseNotice();
    }

    private void ShowPrompt(PromptKind kind, Border content)
    {
        if (kind != PromptKind.AutoEnd)
        {
            ClearAutoEndState();
        }
        var window = _prompt ??= Create("banner");
        _promptKind = kind;
        window.Content = content;
        // A notice already on screen moves up, out of the way.
        if (_notice is not null)
        {
            _notice.Offset = BannerHeight + Gap;
        }
        Present(window, 0);
    }

    private BannerWindow Create(string surface) => new(_stealth, surface)
    {
        Width = BannerWidth,
        Height = BannerHeight,
    };

    private static void Present(BannerWindow window, double offset)
    {
        window.Offset = offset;
        if (!window.IsVisible)
        {
            window.ShowWithoutActivating();
        }
    }

    private void ClosePrompt()
    {
        _promptKind = PromptKind.None;
        ClearAutoEndState();
        var window = _prompt;
        _prompt = null;
        window?.Close();
        if (_notice is not null)
        {
            _notice.Offset = 0;
        }
    }

    private void ClearAutoEndState()
    {
        _autoEndBox = null;
        _autoEndTitle = null;
        _autoEndSubtitle = null;
        _autoEndKeepListening = null;
        _autoEndEndNow = null;
    }

    private void CloseNotice()
    {
        _noticeTimer.Stop();
        var window = _notice;
        _notice = null;
        window?.Close();
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        var enabled = _settings.Settings.StealthModeEnabled;
        if (enabled == _lastStealth)
        {
            return;
        }
        _lastStealth = enabled;
        _prompt?.ApplyStealth();
        _notice?.ApplyStealth();
    }

    private static Border Layout(
        string glyph,
        Color accent,
        string title,
        string message,
        Action? close,
        params UIElement[] buttons) =>
        Layout(glyph, accent, title, message, close, out _, out _, buttons);

    private static Border Layout(
        string glyph,
        Color accent,
        string title,
        string message,
        Action? close,
        out TextBlock heading,
        out TextBlock detail,
        params UIElement[] buttons)
    {
        var icon = HudUi.Icon(glyph, 15, HudTheme.Tint(accent)).Margins(right: 10);
        heading = HudUi.Text(title, 12, weight: FontWeights.SemiBold, wrap: buttons.Length == 0 ? false : true);
        detail = HudUi.Text(message, 10.5, HudTheme.Secondary);
        detail.TextTrimming = TextTrimming.CharacterEllipsis;
        detail.MaxHeight = 30;
        var text = HudUi.Column(2, heading, detail);
        text.VerticalAlignment = VerticalAlignment.Center;

        var trailing = new List<UIElement>();
        if (buttons.Length > 0)
        {
            trailing.Add(HudUi.Row(0, buttons).Margins(left: 8));
        }
        if (close is not null)
        {
            trailing.Add(HudUi.IconButton(HudIcons.Close, close, "Dismiss", 20, 8.5).Margins(left: 4));
        }

        var box = HudUi.Box(
            HudUi.Spread(icon, text, [.. trailing]),
            HudTheme.PanelFill,
            HudTheme.PanelBorder,
            HudTheme.CardCornerRadius,
            new Thickness(12, 8, 10, 8));
        System.Windows.Documents.TextElement.SetForeground(box, HudTheme.Primary);
        System.Windows.Automation.AutomationProperties.SetName(box, $"{title}. {message}");
        return box;
    }
}

internal sealed class BannerWindow(StealthContext stealth, string surface)
    : StealthHostWindow(stealth, surface, "Cue banner")
{
    private double _offset;

    /// <summary>Height above the bottom-right corner, in DIPs.</summary>
    public double Offset
    {
        get => _offset;
        set
        {
            _offset = value;
            if (Handle != 0)
            {
                Place();
            }
        }
    }

    protected override void Place()
    {
        var monitors = ScreenPlacement.Monitors();
        if (monitors.Count == 0)
        {
            return;
        }
        var at = ScreenPlacement.BottomRight(ScreenPlacement.Target(monitors), Width, Height, _offset);
        StealthWindow.Move(Handle, at.X, at.Y);
    }

    protected override void KeepOnScreen()
    {
        if (Handle != 0)
        {
            Place();
        }
    }
}
