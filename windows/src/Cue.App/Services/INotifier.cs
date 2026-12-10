// Windows: the menu-bar banners of macos/Sources/CueApp/CueApp.swift, behind a seam so the call controller can be tested.

using Cue.Core.Audio;
using Cue.Core.Models;

namespace Cue.App.Services;

/// <summary>Attention-getting surfaces. UI thread only; callbacks run on it too.</summary>
public interface INotifier
{
    /// <summary>A short notice that goes away on its own; <paramref name="onClick"/> runs if it is clicked.</summary>
    void Show(string title, string message, Action? onClick = null);

    /// <summary>Offers to start for a detected call; stays until answered or dismissed.</summary>
    void ShowCallDetected(DetectedCall detected, Action start, Action dismiss);

    void DismissCallDetected();

    /// <summary>The auto-end countdown. Calling again updates it in place.</summary>
    void ShowAutoEnd(PendingAutoEnd pending, Action keepListening, Action endNow);

    void DismissAutoEnd();
}
