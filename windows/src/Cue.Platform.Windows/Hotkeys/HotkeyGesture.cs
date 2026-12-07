// Windows-only (plan 021): macOS menu key equivalents become global hotkeys, written as "Ctrl+Shift+H".

using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Cue.Platform.Windows.Hotkeys;

/// <summary><c>RegisterHotKey</c> modifier flags (<c>MOD_*</c>).</summary>
[Flags]
public enum HotkeyModifiers : uint
{
    None = 0,
    Alt = 0x1,
    Control = 0x2,
    Shift = 0x4,
    Win = 0x8,
}

/// <summary>A modifier set plus one virtual key.</summary>
public readonly record struct HotkeyGesture(HotkeyModifiers Modifiers, uint VirtualKey)
{
    private const uint FirstFunctionKey = 0x70; // VK_F1

    private static readonly Dictionary<string, uint> NamedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Space"] = 0x20,
        ["PageUp"] = 0x21,
        ["PageDown"] = 0x22,
        ["End"] = 0x23,
        ["Home"] = 0x24,
        ["Left"] = 0x25,
        ["Up"] = 0x26,
        ["Right"] = 0x27,
        ["Down"] = 0x28,
        ["Insert"] = 0x2D,
        ["Delete"] = 0x2E,
    };

    /// <summary>
    /// Parses <c>Ctrl+Shift+H</c>. Requires Ctrl, Alt or Win: a bare or Shift-only global hotkey would swallow
    /// ordinary typing in every application.
    /// </summary>
    public static bool TryParse(string? text, out HotkeyGesture gesture)
    {
        gesture = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var parts = text.Split('+', StringSplitOptions.TrimEntries);
        var modifiers = HotkeyModifiers.None;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            if (!TryParseModifier(parts[i], out var modifier) || modifiers.HasFlag(modifier))
            {
                return false;
            }
            modifiers |= modifier;
        }

        if ((modifiers & (HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Win)) == 0
            || !TryParseKey(parts[^1], out var key))
        {
            return false;
        }

        gesture = new HotkeyGesture(modifiers, key);
        return true;
    }

    /// <summary>Canonical form: modifiers in Ctrl, Alt, Shift, Win order.</summary>
    public override string ToString()
    {
        var parts = new List<string>(5);
        if (Modifiers.HasFlag(HotkeyModifiers.Control))
        {
            parts.Add("Ctrl");
        }
        if (Modifiers.HasFlag(HotkeyModifiers.Alt))
        {
            parts.Add("Alt");
        }
        if (Modifiers.HasFlag(HotkeyModifiers.Shift))
        {
            parts.Add("Shift");
        }
        if (Modifiers.HasFlag(HotkeyModifiers.Win))
        {
            parts.Add("Win");
        }
        parts.Add(KeyName(VirtualKey));
        return string.Join('+', parts);
    }

    private static bool TryParseModifier(string text, out HotkeyModifiers modifier)
    {
        modifier = text.ToUpperInvariant() switch
        {
            "CTRL" or "CONTROL" => HotkeyModifiers.Control,
            "ALT" => HotkeyModifiers.Alt,
            "SHIFT" => HotkeyModifiers.Shift,
            "WIN" or "WINDOWS" => HotkeyModifiers.Win,
            _ => HotkeyModifiers.None,
        };
        return modifier != HotkeyModifiers.None;
    }

    private static bool TryParseKey(string text, [NotNullWhen(true)] out uint key)
    {
        if (text.Length == 1 && char.IsAsciiLetterOrDigit(text[0]))
        {
            // Virtual-key codes for 0-9 and A-Z equal their ASCII values.
            key = char.ToUpperInvariant(text[0]);
            return true;
        }
        if (text.Length is 2 or 3
            && text[0] is 'F' or 'f'
            && int.TryParse(text.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            && number is >= 1 and <= 24)
        {
            key = FirstFunctionKey + (uint)number - 1;
            return true;
        }
        return NamedKeys.TryGetValue(text, out key);
    }

    private static string KeyName(uint key)
    {
        if (key is >= '0' and <= '9' or >= 'A' and <= 'Z')
        {
            return ((char)key).ToString();
        }
        if (key is >= FirstFunctionKey and < FirstFunctionKey + 24)
        {
            return string.Create(CultureInfo.InvariantCulture, $"F{key - FirstFunctionKey + 1}");
        }
        return NamedKeys.FirstOrDefault(pair => pair.Value == key).Key
            ?? string.Create(CultureInfo.InvariantCulture, $"0x{key:X2}");
    }
}
