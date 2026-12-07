// Support type for the Swift ports (not a ported file): Foundation TimeZone / ISO8601DateFormatter
// behavior on top of TimeZoneInfo, so prompt timestamps and calendar blocks match the macOS strings.

using System.Globalization;

namespace Cue.Core.Models;

internal static class SwiftTimeZone
{
    // Windows: TimeZoneInfo has no localized abbreviations. Foundation's en_US names are reproduced for
    // the common US zones; every other zone falls back to Foundation's "GMT", "GMT+2", "GMT+5:30" form.
    private static readonly Dictionary<string, (string Standard, string Daylight)> s_namedAbbreviations =
        new(StringComparer.Ordinal)
        {
            ["America/New_York"] = ("EST", "EDT"),
            ["America/Detroit"] = ("EST", "EDT"),
            ["America/Chicago"] = ("CST", "CDT"),
            ["America/Denver"] = ("MST", "MDT"),
            ["America/Phoenix"] = ("MST", "MST"),
            ["America/Los_Angeles"] = ("PST", "PDT"),
            ["America/Anchorage"] = ("AKST", "AKDT"),
            ["Pacific/Honolulu"] = ("HST", "HST"),
        };

    /// <summary>Swift <c>TimeZone.identifier</c>: the IANA name, converting Windows zone ids when possible.</summary>
    public static string Identifier(TimeZoneInfo timeZone)
    {
        ArgumentNullException.ThrowIfNull(timeZone);
        if (timeZone.HasIanaId)
        {
            return timeZone.Id;
        }
        return TimeZoneInfo.TryConvertWindowsIdToIanaId(timeZone.Id, out var iana) ? iana : timeZone.Id;
    }

    /// <summary>Swift <c>TimeZone.abbreviation(for:)</c>.</summary>
    public static string Abbreviation(TimeZoneInfo timeZone, DateTimeOffset date)
    {
        ArgumentNullException.ThrowIfNull(timeZone);
        if (s_namedAbbreviations.TryGetValue(Identifier(timeZone), out var names))
        {
            return timeZone.IsDaylightSavingTime(date) ? names.Daylight : names.Standard;
        }

        var offset = timeZone.GetUtcOffset(date);
        if (offset == TimeSpan.Zero)
        {
            return "GMT";
        }
        var sign = offset < TimeSpan.Zero ? "-" : "+";
        var magnitude = offset.Duration();
        return magnitude.Minutes == 0
            ? string.Create(CultureInfo.InvariantCulture, $"GMT{sign}{magnitude.Hours}")
            : string.Create(CultureInfo.InvariantCulture, $"GMT{sign}{magnitude.Hours}:{magnitude.Minutes:00}");
    }

    /// <summary><c>ISO8601DateFormatter</c> with <c>.withInternetDateTime</c> in <paramref name="timeZone"/>.</summary>
    public static string Iso8601InternetDateTime(DateTimeOffset date, TimeZoneInfo timeZone)
    {
        var local = TimeZoneInfo.ConvertTime(date, timeZone);
        var stamp = local.ToString("yyyy'-'MM'-'dd'T'HH':'mm':'ss", CultureInfo.InvariantCulture);
        return local.Offset == TimeSpan.Zero
            ? stamp + "Z"
            : stamp + local.ToString("zzz", CultureInfo.InvariantCulture);
    }
}
