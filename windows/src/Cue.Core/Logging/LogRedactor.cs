// Windows-only (plan 023): calendar sign-in brings tokens, a private feed address and attendee email addresses into
// the process; none of them may reach the logs or the LLM traces.

using System.Text.RegularExpressions;

namespace Cue.Core.Logging;

public static partial class LogRedactor
{
    public static string Redact(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0)
        {
            return text;
        }
        var result = Token().Replace(text, "[token]");
        result = FeedAddress().Replace(result, "[calendar-feed]");
        return result.Contains('@', StringComparison.Ordinal) ? Email().Replace(result, "[email]") : result;
    }

    // Google access tokens, refresh tokens, authorization codes (raw and URL-encoded), client secrets, ID tokens,
    // bearer headers (case-insensitive), and Anthropic/OpenAI API keys.
    // The bracketed X keeps this file out of a scan of the repository for real client secrets.
    [GeneratedRegex(
        @"ya29\.[A-Za-z0-9._\-]+|(?<![A-Za-z0-9:/])1//[A-Za-z0-9_\-]{20,}|(?<![A-Za-z0-9])4(?:/|%2[fF])0[A-Za-z0-9_\-]{20,}|GOCSP[X]-[A-Za-z0-9_\-]+|eyJ[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]*|(?<=\b[Bb][Ee][Aa][Rr][Ee][Rr]\s+)[A-Za-z0-9._~+/\-]{16,}=*|(?<![A-Za-z0-9\-])sk-ant-[A-Za-z0-9_\-]{16,}|(?<![A-Za-z0-9\-])sk-(?:proj-)?[A-Za-z0-9_\-]{20,}",
        RegexOptions.CultureInvariant)]
    private static partial Regex Token();

    // A private ICS address is a password: anyone holding it can read the calendar.
    [GeneratedRegex(@"(?:https?|webcals?)://[^\s""'<>]*(?:\.ics\b|/private-)[^\s""'<>]*", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex FeedAddress();

    [GeneratedRegex(@"[\p{L}\p{N}._%+\-]+@[\p{L}\p{N}\-]+(?:\.[\p{L}\p{N}\-]+)+", RegexOptions.CultureInvariant)]
    private static partial Regex Email();
}
