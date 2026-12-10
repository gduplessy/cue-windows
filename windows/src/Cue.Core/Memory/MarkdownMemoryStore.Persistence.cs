// Ported from macos/Sources/CueCore/Memory/MarkdownMemoryStore.swift @ upstream 3c93cab
// MARK: - File I/O Helpers (plus the Codable VaultMetadata / UndoSnapshot JSON, hand-written for trimming safety).

using System.Globalization;
using System.Text;
using System.Text.Json;
using Cue.Core.Models;

namespace Cue.Core.Memory;

public sealed partial class MarkdownMemoryStore
{
    private const int WriteAttempts = 8;
    private const int FirstRetryDelayMilliseconds = 20;
    private const int MaxRetryDelayMilliseconds = 400;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private void EnsureDirectoriesExist()
    {
        Directory.CreateDirectory(_rootPath);
        foreach (var kind in MemoryEntityKind.AllCases)
        {
            Directory.CreateDirectory(Path.Combine(_rootPath, kind.FolderName));
        }
    }

    private string? ReadRawFile(string relativePath)
    {
        string path;
        try
        {
            path = ValidatedFileURL(relativePath);
        }
        catch (MemoryStoreError)
        {
            return null;
        }
        if (!File.Exists(path))
        {
            return null;
        }
        try
        {
            // Swift: String(contentsOf:encoding: .utf8) returns nil for invalid UTF-8.
            return StrictUtf8.GetString(File.ReadAllBytes(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            return null;
        }
    }

    private static void WriteAtomic(string content, string path) =>
        WriteBytesAtomic(path, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content));

    /// <summary>
    /// Swift <c>Data.write(to:options: .atomic)</c>. Windows: writes a temp file in the same directory, then swaps it in
    /// with <see cref="File.Replace(string, string, string?, bool)"/> (or <see cref="File.Move(string, string, bool)"/> when
    /// the target does not exist yet), trying up to 8 times over about 1.4 s with a
    /// growing delay, so transient sharing violations from OneDrive or antivirus scanners do not lose a memory update.
    /// The delays differ so that retries do not keep landing on a reader that returns at a fixed rhythm.
    /// </summary>
    internal static void WriteBytesAtomic(string path, byte[] data)
    {
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var tempPath = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(tempPath, data);
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    if (File.Exists(path))
                    {
                        File.Replace(tempPath, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
                    }
                    else
                    {
                        File.Move(tempPath, path, overwrite: true);
                    }
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < WriteAttempts)
                {
                    Thread.Sleep(Math.Min(FirstRetryDelayMilliseconds << (attempt - 1), MaxRetryDelayMilliseconds));
                }
            }
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private VaultMetadata? LoadMetadata()
    {
        string path;
        try
        {
            path = ValidatedFileURL(MetadataFileName);
        }
        catch (MemoryStoreError)
        {
            return null;
        }
        if (!File.Exists(path))
        {
            return null;
        }
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            return DecodeVaultMetadata(document.RootElement);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private void SaveMetadata(VaultMetadata meta)
    {
        var path = ValidatedFileURL(MetadataFileName);
        WriteBytesAtomic(path, WriteJson(writer => EncodeVaultMetadata(writer, meta)));
    }

    private List<string> ListMarkdownRelativePaths(string folder)
    {
        var dirPath = Path.Combine(_rootPath, folder);
        string[] entries;
        try
        {
            entries = Directory.GetFileSystemEntries(dirPath).Select(p => Path.GetFileName(p)).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
        return entries
            .Where(e => e.EndsWith(".md", StringComparison.Ordinal) && !e.StartsWith('.'))
            .Order(StringComparer.Ordinal)
            .Select(e => $"{folder}/{e}")
            .ToList();
    }

    private string ComputeEntityIndexSignature()
    {
        var parts = new List<string>();
        foreach (var kind in MemoryEntityKind.AllCases)
        {
            var dirPath = Path.Combine(_rootPath, kind.FolderName);
            FileInfo[] files;
            try
            {
                // Swift: .skipsHiddenFiles. Windows: dot-prefixed names and the Hidden attribute.
                files = new DirectoryInfo(dirPath).GetFiles()
                    .Where(f => !f.Name.StartsWith('.') && !f.Attributes.HasFlag(FileAttributes.Hidden))
                    .ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                parts.Add($"{kind.FolderName}:missing");
                continue;
            }
            var mdFiles = files
                .Where(f => Path.GetExtension(f.Name).Equals(".md", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f.Name, StringComparer.Ordinal);
            foreach (var file in mdFiles)
            {
                var mtime = new DateTimeOffset(file.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                parts.Add($"{kind.FolderName}/{file.Name}:{mtime.ToString(CultureInfo.InvariantCulture)}:{file.Length.ToString(CultureInfo.InvariantCulture)}");
            }
        }
        return string.Join("|", parts);
    }

    private List<IndexedEntity> LoadAllIndexedEntities()
    {
        var signature = ComputeEntityIndexSignature();
        if (_entityIndexCache is { } cached && cached.Signature == signature)
        {
            return cached.Entities;
        }

        var results = new List<IndexedEntity>();
        foreach (var kind in MemoryEntityKind.AllCases)
        {
            foreach (var relPath in ListMarkdownRelativePaths(kind.FolderName))
            {
                if (ReadRawFile(relPath) is not { } raw)
                {
                    continue;
                }
                var (parsedFM, body) = ParseFrontmatter(raw);
                var fm = parsedFM ?? new MemoryFrontmatter(name: FallbackName(relPath));
                if (SwiftText.TrimWhitespaceAndNewlines(fm.Name).Length == 0)
                {
                    fm.Name = FallbackName(relPath);
                }
                var slug = relPath[(kind.FolderName.Length + 1)..^3];
                var key = $"{kind.FolderName}/{slug}";
                var vocab = ExtractVocabularyTerms(fm);
                results.Add(new IndexedEntity(key, kind, relPath, fm, body, raw, vocab));
            }
        }
        _entityIndexCache = new EntityIndexCache(signature, results);
        return results;
    }

    // MARK: - Codable (JSONEncoder .prettyPrinted + .sortedKeys, dates .iso8601)

    private static byte[] WriteJson(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            write(writer);
        }
        return stream.ToArray();
    }

    private static string FormatISO8601(DateTimeOffset date) =>
        date.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static DateTimeOffset? ParseISO8601(string raw) =>
        DateTimeOffset.TryParseExact(raw, "yyyy-MM-dd'T'HH:mm:ssK", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
            ? date
            : null;

    /// <summary>Keys in sorted order, matching Swift's synthesized <c>Encodable</c> with <c>.sortedKeys</c>.</summary>
    private static void EncodeVaultMetadata(Utf8JsonWriter writer, VaultMetadata meta)
    {
        writer.WriteStartObject();
        writer.WriteNumber("callsSinceCompaction", meta.CallsSinceCompaction);
        WriteIntDictionary(writer, "dismissedKindCounts", meta.DismissedKindCounts);
        if (meta.LastCompactedAt is { } lastCompacted)
        {
            writer.WriteString("lastCompactedAt", FormatISO8601(lastCompacted));
        }
        if (meta.LastUpdatedAt is { } lastUpdated)
        {
            writer.WriteString("lastUpdatedAt", FormatISO8601(lastUpdated));
        }
        writer.WriteNumber("manualQuestionCount", meta.ManualQuestionCount);
        WriteIntDictionary(writer, "pinnedKindCounts", meta.PinnedKindCounts);
        writer.WriteNumber("totalCallsRecorded", meta.TotalCallsRecorded);
        writer.WriteNumber("totalTipsShown", meta.TotalTipsShown);
        writer.WriteEndObject();
    }

    private static void WriteIntDictionary(Utf8JsonWriter writer, string name, Dictionary<string, int> values)
    {
        writer.WriteStartObject(name);
        foreach (var key in values.Keys.Order(StringComparer.Ordinal))
        {
            writer.WriteNumber(key, values[key]);
        }
        writer.WriteEndObject();
    }

    /// <summary>
    /// Swift's synthesized <c>Decodable</c> requires every non-optional key (property defaults are not used when
    /// decoding), so a missing or mistyped key yields null, exactly like <c>try? decoder.decode(...)</c>.
    /// </summary>
    private static VaultMetadata? DecodeVaultMetadata(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        if (!TryGetInt(element, "totalCallsRecorded", out var totalCalls)
            || !TryGetInt(element, "callsSinceCompaction", out var sinceCompaction)
            || !TryGetInt(element, "totalTipsShown", out var tipsShown)
            || !TryGetInt(element, "manualQuestionCount", out var manualQuestions)
            || !TryGetIntDictionary(element, "pinnedKindCounts", out var pinned)
            || !TryGetIntDictionary(element, "dismissedKindCounts", out var dismissed)
            || !TryGetOptionalDate(element, "lastUpdatedAt", out var lastUpdated)
            || !TryGetOptionalDate(element, "lastCompactedAt", out var lastCompacted))
        {
            return null;
        }
        return new VaultMetadata
        {
            TotalCallsRecorded = totalCalls,
            CallsSinceCompaction = sinceCompaction,
            TotalTipsShown = tipsShown,
            ManualQuestionCount = manualQuestions,
            PinnedKindCounts = pinned,
            DismissedKindCounts = dismissed,
            LastUpdatedAt = lastUpdated,
            LastCompactedAt = lastCompacted,
        };
    }

    private static byte[] EncodeUndoSnapshot(UndoSnapshot snapshot) => WriteJson(writer =>
    {
        writer.WriteStartObject();
        writer.WriteString("callTitle", snapshot.CallTitle);
        writer.WriteString("createdAt", FormatISO8601(snapshot.CreatedAt));
        writer.WriteStartObject("previousFiles");
        foreach (var key in snapshot.PreviousFiles.Keys.Order(StringComparer.Ordinal))
        {
            if (snapshot.PreviousFiles[key] is { } content)
            {
                writer.WriteString(key, content);
            }
            else
            {
                writer.WriteNull(key);
            }
        }
        writer.WriteEndObject();
        if (snapshot.PreviousMetadata is { } previousMetadata)
        {
            writer.WritePropertyName("previousMetadata");
            EncodeVaultMetadata(writer, previousMetadata);
        }
        writer.WriteEndObject();
    });

    private static UndoSnapshot? DecodeUndoSnapshot(byte[] data)
    {
        try
        {
            using var document = JsonDocument.Parse(data);
            var element = document.RootElement;
            if (element.ValueKind != JsonValueKind.Object
                || !element.TryGetProperty("createdAt", out var createdAtElement)
                || createdAtElement.ValueKind != JsonValueKind.String
                || ParseISO8601(createdAtElement.GetString()!) is not { } createdAt
                || !element.TryGetProperty("callTitle", out var titleElement)
                || titleElement.ValueKind != JsonValueKind.String
                || !element.TryGetProperty("previousFiles", out var filesElement)
                || filesElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var previousFiles = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var property in filesElement.EnumerateObject())
            {
                switch (property.Value.ValueKind)
                {
                    case JsonValueKind.Null:
                        previousFiles[property.Name] = null;
                        break;
                    case JsonValueKind.String:
                        previousFiles[property.Name] = property.Value.GetString();
                        break;
                    default:
                        return null;
                }
            }

            VaultMetadata? previousMetadata = null;
            if (element.TryGetProperty("previousMetadata", out var metaElement) && metaElement.ValueKind != JsonValueKind.Null)
            {
                previousMetadata = DecodeVaultMetadata(metaElement);
                if (previousMetadata is null)
                {
                    return null;
                }
            }

            return new UndoSnapshot(createdAt, titleElement.GetString()!, previousFiles, previousMetadata);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool TryGetInt(JsonElement element, string name, out int value)
    {
        value = 0;
        return element.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.Number
            && property.TryGetInt32(out value);
    }

    private static bool TryGetIntDictionary(JsonElement element, string name, out Dictionary<string, int> value)
    {
        value = new Dictionary<string, int>(StringComparer.Ordinal);
        if (!element.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.Object)
        {
            return false;
        }
        foreach (var entry in property.EnumerateObject())
        {
            if (entry.Value.ValueKind != JsonValueKind.Number || !entry.Value.TryGetInt32(out var count))
            {
                return false;
            }
            value[entry.Name] = count;
        }
        return true;
    }

    private static bool TryGetOptionalDate(JsonElement element, string name, out DateTimeOffset? value)
    {
        value = null;
        if (!element.TryGetProperty(name, out var property) || property.ValueKind == JsonValueKind.Null)
        {
            return true;
        }
        if (property.ValueKind != JsonValueKind.String || ParseISO8601(property.GetString()!) is not { } date)
        {
            return false;
        }
        value = date;
        return true;
    }
}
