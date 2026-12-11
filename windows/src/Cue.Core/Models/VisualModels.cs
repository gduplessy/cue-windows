// Ported from macos/Sources/CueCore/Models/VisualModels.swift @ upstream 3c93cab

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Cue.Core.Platform;

namespace Cue.Core.Models;

// MARK: - Universal Clickable Links (Google Docs, Sheets, Slides, Local Files, Web)

[JsonConverter(typeof(RawValueEnumConverter<LinkKind>))]
public enum LinkKind
{
    [JsonStringEnumMemberName("google_doc")] GoogleDoc,
    [JsonStringEnumMemberName("google_sheet")] GoogleSheet,
    [JsonStringEnumMemberName("google_slides")] GoogleSlides,
    [JsonStringEnumMemberName("google_drive")] GoogleDrive,
    [JsonStringEnumMemberName("gmail")] Gmail,
    [JsonStringEnumMemberName("github")] Github,
    [JsonStringEnumMemberName("notion")] Notion,
    [JsonStringEnumMemberName("linear")] Linear,
    [JsonStringEnumMemberName("figma")] Figma,
    [JsonStringEnumMemberName("granola")] Granola,
    [JsonStringEnumMemberName("local_file")] LocalFile,
    [JsonStringEnumMemberName("web")] Web,
}

public static class LinkKindExtensions
{
    extension(LinkKind kind)
    {
        public string RawValue => RawValueCache<LinkKind>.RawValue(kind);

        public string BadgeLabel => kind switch
        {
            LinkKind.GoogleDoc => "Doc",
            LinkKind.GoogleSheet => "Sheet",
            LinkKind.GoogleSlides => "Slides",
            LinkKind.GoogleDrive => "Drive",
            LinkKind.Gmail => "Gmail",
            LinkKind.Github => "GitHub",
            LinkKind.Notion => "Notion",
            LinkKind.Linear => "Linear",
            LinkKind.Figma => "Figma",
            LinkKind.Granola => "Granola",
            LinkKind.LocalFile => "File",
            LinkKind.Web => "Link",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        /// <summary>SF Symbol name on macOS; the Windows UI maps it to its own icon set.</summary>
        public string SymbolName => kind switch
        {
            LinkKind.GoogleDoc => "doc.text.fill",
            LinkKind.GoogleSheet => "tablecells.fill",
            LinkKind.GoogleSlides => "rectangle.on.rectangle.angled",
            LinkKind.GoogleDrive => "folder.fill",
            LinkKind.Gmail => "envelope.fill",
            LinkKind.Github => "chevron.left.forwardslash.chevron.right",
            LinkKind.Notion => "doc.richtext",
            LinkKind.Linear => "checklist",
            LinkKind.Figma => "paintbrush.pointed.fill",
            LinkKind.Granola => "waveform.circle.fill",
            LinkKind.LocalFile => "doc.fill",
            LinkKind.Web => "safari",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        public static IReadOnlyList<LinkKind> AllCases => RawValueCache<LinkKind>.AllCases;

        public static LinkKind? FromRawValue(string rawValue) => RawValueCache<LinkKind>.FromRawValue(rawValue);
    }
}

[JsonConverter(typeof(CardLinkJsonConverter))]
public sealed partial record CardLink
{
    public CardLink(string label, string urlString, LinkKind? kind = null, Guid? id = null)
    {
        Id = id ?? Guid.NewGuid();
        var trimmedURL = SwiftText.TrimWhitespaceAndNewlines(urlString);
        UrlString = trimmedURL;
        Kind = kind ?? Classify(trimmedURL);
        var trimmedLabel = SwiftText.TrimWhitespaceAndNewlines(label);
        Label = trimmedLabel.Length == 0 ? DefaultLabel(trimmedURL, Kind) : trimmedLabel;
    }

    /// <summary>Decoding path: Swift's synthesized <c>init(from:)</c> stores values as-is.</summary>
    internal CardLink(Guid id, string label, string urlString, LinkKind kind, bool decoded)
    {
        _ = decoded;
        Id = id;
        Label = label;
        UrlString = urlString;
        Kind = kind;
    }

    public Guid Id { get; init; }

    public string Label { get; init; }

#pragma warning disable CA1056 // Swift name kept 1:1; the raw string is validated by ValidatedURL.
    public string UrlString { get; init; }
#pragma warning restore CA1056

    public LinkKind Kind { get; init; }

    /// <summary>Strict allowlist of URL schemes permitted for clickable HUD chips and Markdown exports.</summary>
    public static IReadOnlySet<string> AllowedURLSchemes { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "https",
        "http",
        "file",
        "mailto",
        "notion",
        "slack",
        "obsidian",
        "reflect",
        "linear",
        "zoommtg",
    };

    /// <summary>
    /// Safely parses <see cref="UrlString"/> and ONLY returns a URL when its lowercased scheme is in
    /// <see cref="AllowedURLSchemes"/>. Rejects dangerous schemes (<c>javascript:</c>, <c>data:</c>,
    /// <c>vbscript:</c>, <c>ms-msdt:</c>, <c>search-ms:</c>, <c>smb:</c>, etc.) and UNC file targets by returning null.
    /// </summary>
#pragma warning disable CA1056 // Swift name kept 1:1.
    public Uri? ValidatedURL => ValidatedURLFrom(UrlString);

    /// <summary>
    /// Validates that the URL uses an allowlisted safe scheme AND, for local <c>file://</c> URLs,
    /// verifies the referenced path exists on disk.
    /// </summary>
    public Uri? SafeURL => ResolveSafeURL(UrlString);
#pragma warning restore CA1056

    public bool IsLocalFile => Kind == LinkKind.LocalFile || ValidatedURL?.IsFile == true;

    public string CanonicalKey
    {
        get
        {
            var url = ValidatedURL;
            if (url is not null)
            {
                if (url.IsFile)
                {
                    return url.LocalPath.ToLowerInvariant();
                }
                // Swift: URLComponents(url:) with fragment = nil, i.e. the original string minus "#…".
                var hash = UrlString.IndexOf('#', StringComparison.Ordinal);
                return (hash < 0 ? UrlString : UrlString[..hash]).ToLowerInvariant();
            }
            return UrlString.ToLowerInvariant();
        }
    }

    /// <summary>
    /// Parses and validates a raw URL or local file path against the strict safe scheme allowlist.
    /// Swift: <c>static func validatedURL(from:)</c> (renamed: C# cannot overload a property name).
    /// </summary>
    /// <remarks>
    /// Windows hardening beyond the Swift allowlist: <c>file:</c> URLs and local paths that resolve to a
    /// UNC target (<c>file://server/share</c>, <c>file:////server/share</c>, <c>//server/share</c>) are rejected,
    /// because opening them would make Windows authenticate to a remote host.
    /// Drive-letter absolute paths (<c>C:\notes.md</c>) are local files. Device paths (<c>\\?\</c>, <c>\\.\</c>),
    /// drive-relative paths (<c>C:notes.md</c>) and alternate data streams are rejected.
    /// </remarks>
    public static Uri? ValidatedURLFrom(string raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        var trimmed = SwiftText.TrimWhitespaceAndNewlines(raw);
        if (trimmed.Length == 0)
        {
            return null;
        }
        if (trimmed.Any(SwiftText.IsControlCharacter))
        {
            return null;
        }

        // Local path starting with / or ~/
        // Windows: or a drive letter, which would otherwise read as a one-letter URL scheme.
        if (IsLocalPath(trimmed))
        {
            return LocalPathURL(trimmed);
        }

        var schemeMatch = SchemeRegex().Match(trimmed);
        if (!schemeMatch.Success)
        {
            return null;
        }
        var scheme = schemeMatch.Groups[1].Value.ToLowerInvariant();
        if (!AllowedURLSchemes.Contains(scheme))
        {
            return null;
        }
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var url)
            || !string.Equals(url.Scheme, scheme, StringComparison.Ordinal))
        {
            return null;
        }

        switch (scheme)
        {
            case "https":
            case "http":
                return string.IsNullOrEmpty(url.Host) ? null : url;
            case "file":
                {
                    var host = url.Host.ToLowerInvariant();
                    if (host.Length != 0 && host != "localhost")
                    {
                        return null;
                    }
                    if (url.AbsolutePath.Length == 0 || IsUncLike(url.AbsolutePath) || (host.Length == 0 && url.IsUnc))
                    {
                        return null;
                    }
                    return url;
                }
            case "mailto":
                {
                    var recipient = SwiftText.TrimWhitespaceAndNewlines(trimmed["mailto:".Length..]);
                    return recipient.Length == 0 ? null : url;
                }
            default:
                {
                    // Deep-link app schemes (notion, slack, obsidian, reflect, linear, zoommtg)
                    var hasHost = !string.IsNullOrEmpty(url.Host);
                    var path = url.AbsolutePath;
                    var hasPath = path.Length != 0 && path != "/";
                    var hasQuery = url.Query.Length > 1;
                    return hasHost || hasPath || hasQuery ? url : null;
                }
        }
    }

    public static Uri? ResolveSafeURL(string raw)
    {
        var url = ValidatedURLFrom(raw);
        if (url is null)
        {
            return null;
        }
        if (url.IsFile)
        {
            var path = url.LocalPath;
            if (!File.Exists(path) && !Directory.Exists(path))
            {
                return null;
            }
        }
        return url;
    }

    public static LinkKind Classify(string urlString, string? explicitKind = null)
    {
        ArgumentNullException.ThrowIfNull(urlString);
        if (explicitKind is not null && LinkKind.FromRawValue(explicitKind.ToLowerInvariant()) is { } parsed)
        {
            return parsed;
        }

        var lower = urlString.ToLowerInvariant();
        // Windows: drive-letter paths are local files too.
        if (IsLocalPath(lower) || lower.StartsWith("file://", StringComparison.Ordinal))
        {
            return LinkKind.LocalFile;
        }
        if (lower.Contains("docs.google.com/document", StringComparison.Ordinal))
        {
            return LinkKind.GoogleDoc;
        }
        if (lower.Contains("docs.google.com/spreadsheets", StringComparison.Ordinal))
        {
            return LinkKind.GoogleSheet;
        }
        if (lower.Contains("docs.google.com/presentation", StringComparison.Ordinal))
        {
            return LinkKind.GoogleSlides;
        }
        if (lower.Contains("drive.google.com", StringComparison.Ordinal))
        {
            return LinkKind.GoogleDrive;
        }
        if (lower.Contains("mail.google.com", StringComparison.Ordinal))
        {
            return LinkKind.Gmail;
        }
        if (lower.Contains("github.com", StringComparison.Ordinal))
        {
            return LinkKind.Github;
        }
        if (lower.Contains("notion.so", StringComparison.Ordinal) || lower.Contains("notion.site", StringComparison.Ordinal)
            || lower.StartsWith("notion://", StringComparison.Ordinal))
        {
            return LinkKind.Notion;
        }
        if (lower.Contains("linear.app", StringComparison.Ordinal) || lower.StartsWith("linear://", StringComparison.Ordinal))
        {
            return LinkKind.Linear;
        }
        if (lower.Contains("figma.com", StringComparison.Ordinal))
        {
            return LinkKind.Figma;
        }
        if (lower.Contains("granola.ai", StringComparison.Ordinal))
        {
            return LinkKind.Granola;
        }
        return LinkKind.Web;
    }

    /// <summary>
    /// Extracts safe clickable <see cref="CardLink"/>s automatically from legacy plain-text <c>sources</c> strings
    /// (e.g. containing <c>https://docs.google.com/...</c> or <c>/Users/.../file.md</c>).
    /// </summary>
    public static EquatableArray<CardLink> ExtractFromSources(IEnumerable<string> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var results = new List<CardLink>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var source in sources)
        {
            foreach (Match match in UrlRegex().Matches(source))
            {
                var rawURL = SwiftText.Trim(match.Value, ".,;:)]}");
                if (ResolveSafeURL(rawURL) is not null)
                {
                    var kind = Classify(rawURL);
                    var label = InferLabelFromSource(source, rawURL, kind);
                    var link = new CardLink(label, rawURL, kind);
                    if (seen.Add(link.CanonicalKey))
                    {
                        results.Add(link);
                    }
                }
            }

            foreach (Match match in PathRegex().Matches(source))
            {
                if (match.Groups.Count <= 1)
                {
                    continue;
                }
                var rawPath = SwiftText.Trim(match.Groups[1].Value, ".,;:)]}");
                if (ResolveSafeURL(rawPath) is { } resolved)
                {
                    var label = LastPathComponent(resolved.LocalPath);
                    var link = new CardLink(label, resolved.LocalPath, LinkKind.LocalFile);
                    if (seen.Add(link.CanonicalKey))
                    {
                        results.Add(link);
                    }
                }
            }
        }

        return results;
    }

    private static Uri? LocalPathURL(string trimmed)
    {
        var expanded = ExpandTilde(trimmed);
        var cleanPath = StripLineSuffix(expanded);
        if (cleanPath.Length == 0)
        {
            return null;
        }
        if (cleanPath.StartsWith('/'))
        {
            if (IsUncLike(cleanPath))
            {
                return null;
            }
            return new UriBuilder { Scheme = Uri.UriSchemeFile, Host = "", Path = cleanPath }.Uri;
        }
        // Windows: a drive-letter path, as typed or expanded from `~/`. UNC and device paths never match,
        // and a further ':' would name an NTFS alternate data stream.
        if (!IsDriveLetterPath(cleanPath) || cleanPath.IndexOf(':', 2) >= 0)
        {
            return null;
        }
        // Windows: parsed twice so OriginalString is the file:/// form, which MarkdownMemoryStore writes.
        return Uri.TryCreate(cleanPath, UriKind.Absolute, out var file)
            && Uri.TryCreate(file.AbsoluteUri, UriKind.Absolute, out var url)
                ? url
                : null;
    }

    /// <summary>Whether <paramref name="raw"/> is written as a local path rather than as a URL.</summary>
    internal static bool IsLocalPath(string raw) =>
        raw.StartsWith('/') || raw.StartsWith("~/", StringComparison.Ordinal) || IsDriveLetterPath(raw);

    // Windows: `C:\` or `C:/`. A bare `C:` or drive-relative `C:notes.md` does not count.
    private static bool IsDriveLetterPath(string path) =>
        path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/';

    /// <summary>Swift <c>NSString.expandingTildeInPath</c> for the <c>~/</c> prefix.</summary>
    private static string ExpandTilde(string path) =>
        path.StartsWith("~/", StringComparison.Ordinal) ? Path.Join(CuePaths.Home(), path[2..]) : path;

    private static bool IsUncLike(string path) =>
        path.StartsWith("//", StringComparison.Ordinal)
        || path.StartsWith(@"\\", StringComparison.Ordinal)
        || path.StartsWith(@"/\", StringComparison.Ordinal)
        || path.StartsWith(@"\/", StringComparison.Ordinal);

    private static string StripLineSuffix(string path)
    {
        var colon = path.LastIndexOf(':');
        if (colon >= 0 && path[(colon + 1)..].All(char.IsNumber))
        {
            return path[..colon];
        }
        return path;
    }

    private static string LastPathComponent(string path)
    {
        var trimmed = path.TrimEnd('/', '\\');
        return trimmed.Length == 0 ? path : Path.GetFileName(trimmed);
    }

    private static string InferLabelFromSource(string source, string url, LinkKind kind)
    {
        var stripped = SwiftText.Trim(source.Replace(url, "", StringComparison.Ordinal), " -\u2013\u2014:,()[]'\"");
        if (stripped.Length != 0 && SwiftText.CharacterCount(stripped) <= 42)
        {
            return stripped;
        }
        return DefaultLabel(url, kind);
    }

    private static string DefaultLabel(string urlString, LinkKind kind)
    {
        if (kind == LinkKind.LocalFile)
        {
            return LastPathComponent(ExpandTilde(urlString));
        }
        // Swift `URL(string:)?.host` is nil without an authority ("//"), e.g. for mailto:.
        var schemeMatch = SchemeRegex().Match(urlString);
        var hasAuthority = schemeMatch.Success
            && urlString.AsSpan(schemeMatch.Length).StartsWith("//", StringComparison.Ordinal);
        if (hasAuthority && Uri.TryCreate(urlString, UriKind.Absolute, out var url))
        {
            var cleanHost = url.Host.Replace("www.", "", StringComparison.Ordinal);
            return kind switch
            {
                LinkKind.GoogleDoc => "Google Doc",
                LinkKind.GoogleSheet => "Google Sheet",
                LinkKind.GoogleSlides => "Google Slides",
                LinkKind.GoogleDrive => "Google Drive",
                LinkKind.Gmail => "Gmail Thread",
                LinkKind.Granola => "Granola Note",
                _ => cleanHost,
            };
        }
        return kind.BadgeLabel;
    }

    [GeneratedRegex(@"^([A-Za-z][A-Za-z0-9+.\-]*):", RegexOptions.CultureInvariant)]
    private static partial Regex SchemeRegex();

    [GeneratedRegex(@"https?://[^\s\)\]>,""']+", RegexOptions.CultureInvariant)]
    private static partial Regex UrlRegex();

    // Windows: also matches drive-letter paths; every match is validated by ResolveSafeURL.
    [GeneratedRegex(@"(?:^|[\s(])((?:(?:/Users/|~/)|[A-Za-z]:[\\/])[A-Za-z0-9._/\\\-~]+)", RegexOptions.CultureInvariant)]
    private static partial Regex PathRegex();
}

internal sealed class CardLinkJsonConverter : SwiftCodableConverter<CardLink>
{
    protected override CardLink Decode(JsonElement element, JsonSerializerOptions options)
    {
        var c = new KeyedDecoder(element, options);
        return new CardLink(
            c.Decode<Guid>("id"),
            c.Decode<string>("label"),
            c.Decode<string>("urlString"),
            c.Decode<LinkKind>("kind"),
            decoded: true);
    }

    protected override void Encode(KeyedEncoder e, CardLink value)
    {
        e.Encode("id", value.Id);
        e.Encode("label", value.Label);
        e.Encode("urlString", value.UrlString);
        e.Encode("kind", value.Kind);
    }
}

// MARK: - Native Typed Visual Card Primitives

[JsonConverter(typeof(MetricItemJsonConverter))]
public sealed record MetricItem
{
    public MetricItem(string label, string value, string? note = null, string? accent = null, Guid? id = null)
    {
        Id = id ?? Guid.NewGuid();
        Label = CardVisual.ClampText(label, CardVisual.MaxShortLabelLength);
        Value = CardVisual.ClampText(value, CardVisual.MaxShortLabelLength);
        Note = note is null ? null : CardVisual.ClampText(note, CardVisual.MaxFieldTextLength);
        Accent = accent;
    }

    public Guid Id { get; init; }

    public string Label { get; init; }

    public string Value { get; init; }

    public string? Note { get; init; }

    public string? Accent { get; init; }
}

internal sealed class MetricItemJsonConverter : SwiftCodableConverter<MetricItem>
{
    protected override MetricItem Decode(JsonElement element, JsonSerializerOptions options)
    {
        var c = new KeyedDecoder(element, options);
        var label = c.Decode<string>("label");
        var value = c.Decode<string>("value");
        var note = c.DecodeIfPresent<string>("note");
        var accent = c.DecodeIfPresent<string>("accent");
        return new MetricItem(label, value, note, accent);
    }

    protected override void Encode(KeyedEncoder e, MetricItem value)
    {
        e.Encode("label", value.Label);
        e.Encode("value", value.Value);
        e.EncodeIfPresent("note", value.Note);
        e.EncodeIfPresent("accent", value.Accent);
    }
}

[JsonConverter(typeof(TableVisualJsonConverter))]
public sealed record TableVisual
{
    public TableVisual(IEnumerable<string> headers, IEnumerable<IEnumerable<string>> rows, string? caption = null)
    {
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(rows);
        var clampedHeaders = headers
            .Take(CardVisual.MaxTableColumns)
            .Select(h => CardVisual.ClampText(h, CardVisual.MaxFieldTextLength))
            .ToArray();
        var colCount = clampedHeaders.Length == 0 ? CardVisual.MaxTableColumns : clampedHeaders.Length;
        var clampedRows = rows
            .Take(CardVisual.MaxTableRows)
            .Select(row => (EquatableArray<string>)row
                .Take(colCount)
                .Select(cell => CardVisual.ClampText(cell, CardVisual.MaxFieldTextLength))
                .ToArray())
            .ToArray();
        Headers = clampedHeaders;
        Rows = clampedRows;
        Caption = caption is null ? null : CardVisual.ClampText(caption, CardVisual.MaxFieldTextLength);
    }

    /// <summary>Decoding path: Swift's synthesized <c>init(from:)</c> stores values as-is.</summary>
    internal TableVisual(EquatableArray<string> headers, EquatableArray<EquatableArray<string>> rows, string? caption, bool decoded)
    {
        _ = decoded;
        Headers = headers;
        Rows = rows;
        Caption = caption;
    }

    public EquatableArray<string> Headers { get; init; }

    public EquatableArray<EquatableArray<string>> Rows { get; init; }

    public string? Caption { get; init; }
}

internal sealed class TableVisualJsonConverter : SwiftCodableConverter<TableVisual>
{
    protected override TableVisual Decode(JsonElement element, JsonSerializerOptions options)
    {
        var c = new KeyedDecoder(element, options);
        var headers = c.DecodeArray<string>("headers");
        var rows = DecodeRows(c);
        var caption = c.DecodeIfPresent<string>("caption");
        return new TableVisual(headers, rows, caption, decoded: true);
    }

    internal static EquatableArray<EquatableArray<string>> DecodeRows(KeyedDecoder c)
    {
        if (!c.TryGetRaw("rows", out var raw))
        {
            throw new JsonException("Missing key 'rows'.");
        }
        return SwiftJson.Array(raw, row => SwiftJson.Array<string>(row, c.Options));
    }

    protected override void Encode(KeyedEncoder e, TableVisual value)
    {
        e.EncodeArray("headers", value.Headers);
        e.EncodeArray("rows", value.Rows);
        e.EncodeIfPresent("caption", value.Caption);
    }
}

[JsonConverter(typeof(RawValueEnumConverter<ChartStyle>))]
public enum ChartStyle
{
    [JsonStringEnumMemberName("bar")] Bar,
    [JsonStringEnumMemberName("horizontal_bar")] HorizontalBar,
    [JsonStringEnumMemberName("line")] Line,
}

public static class ChartStyleExtensions
{
    extension(ChartStyle style)
    {
        public string RawValue => RawValueCache<ChartStyle>.RawValue(style);
        public static ChartStyle? FromRawValue(string rawValue) => RawValueCache<ChartStyle>.FromRawValue(rawValue);
    }
}

[JsonConverter(typeof(ChartPointJsonConverter))]
public sealed record ChartPoint
{
    public ChartPoint(string label, double value, string? accent = null, Guid? id = null)
    {
        Id = id ?? Guid.NewGuid();
        Label = CardVisual.ClampText(label, CardVisual.MaxShortLabelLength);
        Value = double.IsFinite(value) ? value : 0;
        Accent = accent;
    }

    public Guid Id { get; init; }

    public string Label { get; init; }

    public double Value { get; init; }

    public string? Accent { get; init; }
}

internal sealed class ChartPointJsonConverter : SwiftCodableConverter<ChartPoint>
{
    protected override ChartPoint Decode(JsonElement element, JsonSerializerOptions options)
    {
        var c = new KeyedDecoder(element, options);
        var label = c.Decode<string>("label");
        var value = c.Decode<double>("value");
        if (!double.IsFinite(value))
        {
            throw new JsonException("Non-finite chart value");
        }
        var accent = c.DecodeIfPresent<string>("accent");
        return new ChartPoint(label, value, accent);
    }

    protected override void Encode(KeyedEncoder e, ChartPoint value)
    {
        e.Encode("label", value.Label);
        e.Encode("value", value.Value);
        e.EncodeIfPresent("accent", value.Accent);
    }
}

[JsonConverter(typeof(ChartVisualJsonConverter))]
public sealed record ChartVisual
{
    public ChartVisual(IEnumerable<ChartPoint> points, ChartStyle style = ChartStyle.Bar, string? unit = null, string? caption = null)
    {
        ArgumentNullException.ThrowIfNull(points);
        Style = style;
        Unit = unit is null ? null : CardVisual.ClampText(unit, 32);
        Points = points.Where(p => double.IsFinite(p.Value)).Take(CardVisual.MaxChartPoints).ToArray();
        Caption = caption is null ? null : CardVisual.ClampText(caption, CardVisual.MaxFieldTextLength);
    }

    /// <summary>Decoding path: Swift's synthesized <c>init(from:)</c> stores values as-is.</summary>
    internal ChartVisual(ChartStyle style, string? unit, EquatableArray<ChartPoint> points, string? caption, bool decoded)
    {
        _ = decoded;
        Style = style;
        Unit = unit;
        Points = points;
        Caption = caption;
    }

    public ChartStyle Style { get; init; }

    public string? Unit { get; init; }

    public EquatableArray<ChartPoint> Points { get; init; }

    public string? Caption { get; init; }
}

internal sealed class ChartVisualJsonConverter : SwiftCodableConverter<ChartVisual>
{
    protected override ChartVisual Decode(JsonElement element, JsonSerializerOptions options)
    {
        var c = new KeyedDecoder(element, options);
        return new ChartVisual(
            c.Decode<ChartStyle>("style"),
            c.DecodeIfPresent<string>("unit"),
            c.DecodeArray<ChartPoint>("points"),
            c.DecodeIfPresent<string>("caption"),
            decoded: true);
    }

    protected override void Encode(KeyedEncoder e, ChartVisual value)
    {
        e.Encode("style", value.Style);
        e.EncodeIfPresent("unit", value.Unit);
        e.EncodeArray("points", value.Points);
        e.EncodeIfPresent("caption", value.Caption);
    }
}

[JsonConverter(typeof(QuoteVisualJsonConverter))]
public sealed record QuoteVisual
{
    public QuoteVisual(string speaker, string text, string? timestamp = null)
    {
        Speaker = CardVisual.ClampText(speaker, CardVisual.MaxShortLabelLength);
        Timestamp = timestamp is null ? null : CardVisual.ClampText(timestamp, 64);
        Text = CardVisual.ClampText(text, CardVisual.MaxQuoteTextLength);
    }

    /// <summary>Decoding path: Swift's synthesized <c>init(from:)</c> stores values as-is.</summary>
    internal QuoteVisual(string speaker, string? timestamp, string text, bool decoded)
    {
        _ = decoded;
        Speaker = speaker;
        Timestamp = timestamp;
        Text = text;
    }

    public string Speaker { get; init; }

    public string? Timestamp { get; init; }

    public string Text { get; init; }
}

internal sealed class QuoteVisualJsonConverter : SwiftCodableConverter<QuoteVisual>
{
    protected override QuoteVisual Decode(JsonElement element, JsonSerializerOptions options)
    {
        var c = new KeyedDecoder(element, options);
        return new QuoteVisual(
            c.Decode<string>("speaker"),
            c.DecodeIfPresent<string>("timestamp"),
            c.Decode<string>("text"),
            decoded: true);
    }

    protected override void Encode(KeyedEncoder e, QuoteVisual value)
    {
        e.Encode("speaker", value.Speaker);
        e.EncodeIfPresent("timestamp", value.Timestamp);
        e.Encode("text", value.Text);
    }
}

[JsonConverter(typeof(PersonVisualJsonConverter))]
public sealed record PersonVisual
{
    public PersonVisual(
        string name,
        string? role = null,
        string? org = null,
        string? lastInteraction = null,
        IEnumerable<string>? facts = null)
    {
        Name = CardVisual.ClampText(name, CardVisual.MaxShortLabelLength);
        Role = role is null ? null : CardVisual.ClampText(role, CardVisual.MaxShortLabelLength);
        Org = org is null ? null : CardVisual.ClampText(org, CardVisual.MaxShortLabelLength);
        LastInteraction = lastInteraction is null ? null : CardVisual.ClampText(lastInteraction, CardVisual.MaxShortLabelLength);
        Facts = (facts ?? [])
            .Select(f => CardVisual.ClampText(f, CardVisual.MaxFieldTextLength))
            .Where(f => f.Length != 0)
            .Take(CardVisual.MaxPersonFacts)
            .ToArray();
    }

    /// <summary>Decoding path: Swift's synthesized <c>init(from:)</c> stores values as-is.</summary>
    internal PersonVisual(string name, string? role, string? org, string? lastInteraction, EquatableArray<string> facts, bool decoded)
    {
        _ = decoded;
        Name = name;
        Role = role;
        Org = org;
        LastInteraction = lastInteraction;
        Facts = facts;
    }

    public string Name { get; init; }

    public string? Role { get; init; }

    public string? Org { get; init; }

    public string? LastInteraction { get; init; }

    public EquatableArray<string> Facts { get; init; }
}

internal sealed class PersonVisualJsonConverter : SwiftCodableConverter<PersonVisual>
{
    protected override PersonVisual Decode(JsonElement element, JsonSerializerOptions options)
    {
        var c = new KeyedDecoder(element, options);
        return new PersonVisual(
            c.Decode<string>("name"),
            c.DecodeIfPresent<string>("role"),
            c.DecodeIfPresent<string>("org"),
            c.DecodeIfPresent<string>("last_interaction"),
            c.DecodeArray<string>("facts"),
            decoded: true);
    }

    protected override void Encode(KeyedEncoder e, PersonVisual value)
    {
        e.Encode("name", value.Name);
        e.EncodeIfPresent("role", value.Role);
        e.EncodeIfPresent("org", value.Org);
        e.EncodeIfPresent("last_interaction", value.LastInteraction);
        e.EncodeArray("facts", value.Facts);
    }
}

[JsonConverter(typeof(ChecklistItemJsonConverter))]
public record struct ChecklistItem
{
    public ChecklistItem(string text, bool isChecked = false, Guid? id = null)
    {
        Id = id ?? Guid.NewGuid();
        Text = CardVisual.ClampText(text, CardVisual.MaxFieldTextLength);
        IsChecked = isChecked;
    }

    public Guid Id { get; init; }

    public string Text { get; init; }

    public bool IsChecked { get; set; }
}

internal sealed class ChecklistItemJsonConverter : SwiftCodableConverter<ChecklistItem>
{
    protected override ChecklistItem Decode(JsonElement element, JsonSerializerOptions options)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            return new ChecklistItem(element.GetString()!, isChecked: false);
        }
        var c = new KeyedDecoder(element, options);
        var text = c.Decode<string>("text");
        var isChecked = c.DecodeIfPresentValue<bool>("checked") ?? false;
        return new ChecklistItem(text, isChecked);
    }

    protected override void Encode(KeyedEncoder e, ChecklistItem value)
    {
        e.Encode("text", value.Text);
        e.Encode("checked", value.IsChecked);
    }
}

/// <summary>
/// Swift <c>enum CardVisual</c> with associated values: a closed record hierarchy.
/// Match with <c>visual is CardVisual.Metrics m</c>.
/// </summary>
[JsonConverter(typeof(CardVisualJsonConverter))]
public abstract record CardVisual
{
    public const int MaxMetricItems = 4;
    public const int MaxTableColumns = 6;
    public const int MaxTableRows = 12;
    public const int MaxChartPoints = 10;
    public const int MaxChecklistItems = 6;
    public const int MaxPersonFacts = 8;
    public const int MaxShortLabelLength = 80;
    public const int MaxFieldTextLength = 240;
    public const int MaxQuoteTextLength = 600;

    private CardVisual()
    {
    }

    public sealed record Metrics(EquatableArray<MetricItem> Items) : CardVisual;

    public sealed record Table(TableVisual Value) : CardVisual;

    public sealed record Chart(ChartVisual Value) : CardVisual;

    public sealed record Quote(QuoteVisual Value) : CardVisual;

    public sealed record Person(PersonVisual Value) : CardVisual;

    public sealed record Checklist(EquatableArray<ChecklistItem> Items) : CardVisual;

    internal static string ClampText(string text, int maxLength)
    {
        var trimmed = SwiftText.TrimWhitespaceAndNewlines(text);
        if (maxLength <= 1 || SwiftText.CharacterCount(trimmed) <= maxLength)
        {
            return trimmed;
        }
        return SwiftText.PrefixCharacters(trimmed, maxLength - 1) + "\u2026";
    }
}

internal sealed class CardVisualJsonConverter : SwiftCodableConverter<CardVisual>
{
    protected override CardVisual Decode(JsonElement element, JsonSerializerOptions options)
    {
        var c = new KeyedDecoder(element, options);
        var type = c.Decode<string>("type").ToLowerInvariant();

        switch (type)
        {
            case "metrics":
                {
                    var rawItems = c.DecodeArray<MetricItem>("items");
                    var items = rawItems
                        .Where(i => i.Label.Length != 0 || i.Value.Length != 0)
                        .Take(CardVisual.MaxMetricItems)
                        .ToArray();
                    if (items.Length == 0)
                    {
                        throw new JsonException("Empty metrics");
                    }
                    return new CardVisual.Metrics(items);
                }

            case "table":
                {
                    var headers = c.DecodeArray<string>("headers");
                    var rows = TableVisualJsonConverter.DecodeRows(c);
                    var caption = c.DecodeIfPresent<string>("caption");
                    var table = new TableVisual(headers, rows.Select(r => (IEnumerable<string>)r), caption);
                    if (table.Headers.IsEmpty || table.Rows.IsEmpty)
                    {
                        throw new JsonException("Empty table");
                    }
                    return new CardVisual.Table(table);
                }

            case "chart":
                {
                    var styleStr = c.DecodeIfPresent<string>("style")?.ToLowerInvariant() ?? "bar";
                    var style = ChartStyle.FromRawValue(styleStr) ?? ChartStyle.Bar;
                    var unit = c.DecodeIfPresent<string>("unit");
                    var points = c.DecodeArray<ChartPoint>("points");
                    var caption = c.DecodeIfPresent<string>("caption");
                    var chart = new ChartVisual(points, style, unit, caption);
                    if (chart.Points.IsEmpty)
                    {
                        throw new JsonException("Empty chart");
                    }
                    return new CardVisual.Chart(chart);
                }

            case "quote":
                {
                    var speaker = c.Decode<string>("speaker");
                    var timestamp = c.DecodeIfPresent<string>("timestamp");
                    var text = c.Decode<string>("text");
                    var quote = new QuoteVisual(speaker, text, timestamp);
                    if (quote.Text.Length == 0)
                    {
                        throw new JsonException("Empty quote");
                    }
                    return new CardVisual.Quote(quote);
                }

            case "person":
                {
                    var name = c.Decode<string>("name");
                    var role = c.DecodeIfPresent<string>("role");
                    var org = c.DecodeIfPresent<string>("org");
                    var lastInteraction = c.DecodeIfPresent<string>("last_interaction");
                    var facts = c.DecodeArrayIfPresent<string>("facts") ?? default;
                    var person = new PersonVisual(name, role, org, lastInteraction, facts);
                    if (person.Name.Length == 0)
                    {
                        throw new JsonException("Empty person name");
                    }
                    return new CardVisual.Person(person);
                }

            case "checklist":
                {
                    var rawItems = c.DecodeArray<ChecklistItem>("items");
                    var items = rawItems
                        .Where(i => i.Text.Length != 0)
                        .Take(CardVisual.MaxChecklistItems)
                        .ToArray();
                    if (items.Length == 0)
                    {
                        throw new JsonException("Empty checklist");
                    }
                    return new CardVisual.Checklist(items);
                }

            default:
                throw new JsonException($"Unknown visual type: {type}");
        }
    }

    protected override void Encode(KeyedEncoder e, CardVisual value)
    {
        switch (value)
        {
            case CardVisual.Metrics metrics:
                e.Encode("type", "metrics");
                e.EncodeArray("items", metrics.Items);
                break;
            case CardVisual.Table { Value: var table }:
                e.Encode("type", "table");
                e.EncodeArray("headers", table.Headers);
                e.EncodeArray("rows", table.Rows);
                e.EncodeIfPresent("caption", table.Caption);
                break;
            case CardVisual.Chart { Value: var chart }:
                e.Encode("type", "chart");
                e.Encode("style", chart.Style.RawValue);
                e.EncodeIfPresent("unit", chart.Unit);
                e.EncodeArray("points", chart.Points);
                e.EncodeIfPresent("caption", chart.Caption);
                break;
            case CardVisual.Quote { Value: var quote }:
                e.Encode("type", "quote");
                e.Encode("speaker", quote.Speaker);
                e.EncodeIfPresent("timestamp", quote.Timestamp);
                e.Encode("text", quote.Text);
                break;
            case CardVisual.Person { Value: var person }:
                e.Encode("type", "person");
                e.Encode("name", person.Name);
                e.EncodeIfPresent("role", person.Role);
                e.EncodeIfPresent("org", person.Org);
                e.EncodeIfPresent("last_interaction", person.LastInteraction);
                e.EncodeArray("facts", person.Facts);
                break;
            case CardVisual.Checklist checklist:
                e.Encode("type", "checklist");
                e.EncodeArray("items", checklist.Items);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(value));
        }
    }
}

/// <summary>
/// Wrapper that decodes <see cref="CardVisual"/> leniently: if an LLM emits an unknown visual type or
/// partial/malformed visual block, it decodes as null instead of failing the entire parent tip payload.
/// </summary>
[JsonConverter(typeof(LenientCardVisualJsonConverter))]
public sealed record LenientCardVisual(CardVisual? Value);

internal sealed class LenientCardVisualJsonConverter : JsonConverter<LenientCardVisual>
{
    public override LenientCardVisual Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var element = JsonElement.ParseValue(ref reader);
        try
        {
            return new LenientCardVisual(SwiftJson.Value<CardVisual>(element, options));
        }
        catch (JsonException)
        {
            return new LenientCardVisual((CardVisual?)null);
        }
    }

    public override void Write(Utf8JsonWriter writer, LenientCardVisual value, JsonSerializerOptions options)
    {
        if (value.Value is not null)
        {
            SwiftJson.Write(writer, value.Value, options);
        }
        else
        {
            writer.WriteStartObject();
            writer.WriteEndObject();
        }
    }
}
