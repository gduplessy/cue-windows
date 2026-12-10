// Windows-only (plan 023): the text rules shared by the Google and ICS mappings.

using System.Net;
using System.Text.RegularExpressions;

namespace Cue.Platform.Windows.Calendar;

internal static partial class CalendarText
{
    private const int MaxDescriptionChars = 20_000;

    public static string? NonEmpty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    /// <summary>Lower-cased, without <c>mailto:</c>; null when it is not an address.</summary>
    public static string? Email(string? raw)
    {
        var text = raw?.Trim() ?? "";
        if (text.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
        {
            text = Uri.UnescapeDataString(text["mailto:".Length..]).Trim();
        }
        return text.Contains('@', StringComparison.Ordinal) ? text.ToLowerInvariant() : null;
    }

    /// <summary>Rooms, equipment and shared calendars, which Google gives addresses of their own.</summary>
    public static bool IsMachineAddress(string? email) =>
        email is not null && (email.EndsWith("@resource.calendar.google.com", StringComparison.OrdinalIgnoreCase)
            || email.EndsWith("@group.calendar.google.com", StringComparison.OrdinalIgnoreCase));

    /// <summary>The display name, else the part of the address before the <c>@</c>.</summary>
    public static string AttendeeName(string? displayName, string? email) =>
        NonEmpty(displayName) is { } name ? name
        : email is not null && email.IndexOf('@', StringComparison.Ordinal) is > 0 and var at ? email[..at]
        : "Unknown";

    // A calendar named after its owner's address would put that address into the log line for the match.
    public static string CalendarName(string? raw) =>
        NonEmpty(raw) is { } name && !name.Contains('@', StringComparison.Ordinal) ? name : "Calendar";

    public static Uri? Link(string? raw) =>
        Uri.TryCreate(raw?.Trim(), UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? new Uri(raw!.Trim())
            : null;

    /// <summary>
    /// Google descriptions are often HTML. Tags are removed, line breaks and link targets kept, so a join link
    /// hidden behind "Click here" still counts.
    /// </summary>
    public static string? PlainText(string? description)
    {
        if (NonEmpty(description) is not { } text)
        {
            return null;
        }
        if (text.Length > MaxDescriptionChars)
        {
            text = text[..MaxDescriptionChars];
        }
        if (!HtmlTag().IsMatch(text))
        {
            return text;
        }
        text = Anchor().Replace(text, match =>
        {
            var target = match.Groups["href"].Value;
            var label = match.Groups["label"].Value;
            return label.Contains(target, StringComparison.OrdinalIgnoreCase) ? label : $"{label} {target}";
        });
        text = LineBreak().Replace(text, "\n");
        text = HtmlTag().Replace(text, "");
        return NonEmpty(WebUtility.HtmlDecode(text));
    }

    [GeneratedRegex(@"<a\b[^<>]*?href\s*=\s*[""'](?<href>https?://[^""'<>]+)[""'][^<>]*>(?<label>[^<]*)</a>", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Anchor();

    [GeneratedRegex(@"<br\s*/?>|</(?:p|div|li|h[1-6]|tr)>", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex LineBreak();

    // Known elements only: "Name <name@example.com>" is not HTML.
    [GeneratedRegex(@"</?(?:a|b|i|u|s|em|strong|br|p|div|span|ul|ol|li|h[1-6]|table|tbody|tr|td|th|font|hr|html|body|img)\b[^<>]*>", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex HtmlTag();
}
