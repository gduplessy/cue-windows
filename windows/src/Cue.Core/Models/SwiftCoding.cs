// Support types for the Swift ports (not a ported file): reproduce Swift Codable
// semantics on top of System.Text.Json so the JSON matches the macOS app exactly.
//
// - KeyedDecoder mirrors KeyedDecodingContainer: Decode (required, throws on missing/null),
//   DecodeIfPresent (missing/null -> null, wrong type throws), TryDecodeIfPresent (`try?`).
// - Keys are matched case-sensitively, like Swift.
// - All decode failures surface as JsonException.

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Cue.Core.Models;

internal static class SwiftJson
{
    public static JsonTypeInfo<T> TypeInfo<T>(JsonSerializerOptions options) =>
        (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T));

    /// <summary>Decodes a non-null value; JSON null throws, like Swift's non-optional decode.</summary>
    public static T Value<T>(JsonElement element, JsonSerializerOptions options)
    {
        if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            throw new JsonException($"Expected {typeof(T).Name} but found null.");
        }
        return element.Deserialize(TypeInfo<T>(options))
            ?? throw new JsonException($"Expected {typeof(T).Name} but found null.");
    }

    /// <summary>Decodes a JSON array strictly: every element must decode.</summary>
    public static EquatableArray<T> Array<T>(JsonElement element, JsonSerializerOptions options) =>
        Array(element, item => Value<T>(item, options));

    public static EquatableArray<T> Array<T>(JsonElement element, Func<JsonElement, T> decodeItem)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException($"Expected an array of {typeof(T).Name}.");
        }
        var items = new List<T>(element.GetArrayLength());
        foreach (var item in element.EnumerateArray())
        {
            items.Add(decodeItem(item));
        }
        return EquatableArray<T>.Wrap([.. items]);
    }

    public static void Write<T>(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value, TypeInfo<T>(options));

    public static void WriteArray<T>(Utf8JsonWriter writer, EquatableArray<T> items, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var item in items)
        {
            Write(writer, item, options);
        }
        writer.WriteEndArray();
    }
}

/// <summary>Swift <c>KeyedDecodingContainer</c> over a JSON object.</summary>
internal readonly struct KeyedDecoder
{
    private readonly JsonElement _object;

    public KeyedDecoder(JsonElement element, JsonSerializerOptions options)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Expected a JSON object.");
        }
        _object = element;
        Options = options;
    }

    public JsonSerializerOptions Options { get; }

    public bool Contains(string key) => _object.TryGetProperty(key, out _);

    public bool TryGetRaw(string key, out JsonElement value) => _object.TryGetProperty(key, out value);

    private bool TryGetNonNull(string key, out JsonElement value) =>
        _object.TryGetProperty(key, out value) && value.ValueKind != JsonValueKind.Null;

    private JsonElement Required(string key) =>
        _object.TryGetProperty(key, out var value) ? value : throw new JsonException($"Missing key '{key}'.");

    public T Decode<T>(string key) => SwiftJson.Value<T>(Required(key), Options);

    public EquatableArray<T> DecodeArray<T>(string key) => SwiftJson.Array<T>(Required(key), Options);

    public T? DecodeIfPresent<T>(string key)
        where T : class =>
        TryGetNonNull(key, out var value) ? SwiftJson.Value<T>(value, Options) : null;

    public T? DecodeIfPresentValue<T>(string key)
        where T : struct =>
        TryGetNonNull(key, out var value) ? SwiftJson.Value<T>(value, Options) : null;

    public EquatableArray<T>? DecodeArrayIfPresent<T>(string key) =>
        TryGetNonNull(key, out var value) ? (EquatableArray<T>?)SwiftJson.Array<T>(value, Options) : null;

    /// <summary>Swift <c>try? c.decodeIfPresent(...)</c>: any failure yields null.</summary>
    public T? TryDecodeIfPresent<T>(string key)
        where T : class
    {
        try
        {
            return DecodeIfPresent<T>(key);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Swift <c>try? c.decodeIfPresent(...)</c> for value types.</summary>
    public T? TryDecodeIfPresentValue<T>(string key)
        where T : struct
    {
        try
        {
            return DecodeIfPresentValue<T>(key);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public EquatableArray<T>? TryDecodeArrayIfPresent<T>(string key)
    {
        try
        {
            return DecodeArrayIfPresent<T>(key);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>Swift <c>KeyedEncodingContainer</c> over a JSON object being written.</summary>
internal readonly struct KeyedEncoder(Utf8JsonWriter writer, JsonSerializerOptions options)
{
    public void Encode<T>(string key, T value)
    {
        writer.WritePropertyName(key);
        SwiftJson.Write(writer, value, options);
    }

    public void EncodeArray<T>(string key, EquatableArray<T> items)
    {
        writer.WritePropertyName(key);
        SwiftJson.WriteArray(writer, items, options);
    }

    public void EncodeIfPresent<T>(string key, T? value)
        where T : class
    {
        if (value is not null)
        {
            Encode(key, value);
        }
    }

    public void EncodeIfPresentValue<T>(string key, T? value)
        where T : struct
    {
        if (value.HasValue)
        {
            Encode(key, value.Value);
        }
    }

    public void EncodeArrayIfPresent<T>(string key, EquatableArray<T>? items)
    {
        if (items.HasValue)
        {
            EncodeArray(key, items.Value);
        }
    }
}

/// <summary>
/// Base converter for a Swift <c>Codable</c> type: <see cref="Decode"/> mirrors
/// <c>init(from:)</c>, <see cref="Encode"/> mirrors <c>encode(to:)</c> for a keyed container.
/// </summary>
internal abstract class SwiftCodableConverter<T> : JsonConverter<T>
{
    public sealed override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var element = JsonElement.ParseValue(ref reader);
        return Decode(element, options);
    }

    public sealed override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        Encode(new KeyedEncoder(writer, options), value);
        writer.WriteEndObject();
    }

    protected abstract T Decode(JsonElement element, JsonSerializerOptions options);

    protected abstract void Encode(KeyedEncoder encoder, T value);
}

/// <summary>Raw values of a Swift <c>enum … : String</c>, taken from <see cref="JsonStringEnumMemberNameAttribute"/>.</summary>
internal static class RawValueCache<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields)] T>
    where T : struct, Enum
{
    private static readonly Dictionary<T, string> s_toRaw = [];
    private static readonly Dictionary<string, T> s_fromRaw = new(StringComparer.Ordinal);

    static RawValueCache()
    {
        foreach (var field in typeof(T).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            var value = (T)field.GetValue(null)!;
            var raw = field.GetCustomAttribute<JsonStringEnumMemberNameAttribute>()?.Name ?? field.Name;
            s_toRaw[value] = raw;
            s_fromRaw[raw] = value;
        }
        AllCases = [.. Enum.GetValues<T>()];
    }

    public static IReadOnlyList<T> AllCases { get; }

    public static string RawValue(T value) =>
        s_toRaw.TryGetValue(value, out var raw) ? raw : throw new ArgumentOutOfRangeException(nameof(value));

    /// <summary>Swift <c>init?(rawValue:)</c>: exact, case-sensitive match.</summary>
    public static T? FromRawValue(string raw) => s_fromRaw.TryGetValue(raw, out var value) ? value : null;
}

/// <summary>Encodes a Swift string-backed enum as its raw value; decoding is strict (exact string, no integers).</summary>
internal sealed class RawValueEnumConverter<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields)] T> : JsonConverter<T>
    where T : struct, Enum
{
    public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException($"Expected a string raw value for {typeof(T).Name}.");
        }
        var raw = reader.GetString()!;
        return RawValueCache<T>.FromRawValue(raw)
            ?? throw new JsonException($"Cannot initialize {typeof(T).Name} from invalid raw value '{raw}'.");
    }

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
        writer.WriteStringValue(RawValueCache<T>.RawValue(value));
}

/// <summary>
/// Swift <c>JSONEncoder</c>'s default date strategy (<c>.deferredToDate</c>): a number of seconds
/// since 2001-01-01T00:00:00Z.
/// </summary>
internal sealed class SwiftDateJsonConverter : JsonConverter<DateTimeOffset>
{
    public static readonly DateTimeOffset ReferenceDate = new(2001, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.Number)
        {
            throw new JsonException("Expected a number of seconds since 2001-01-01 for a date.");
        }
        return FromReferenceSeconds(reader.GetDouble());
    }

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
        writer.WriteNumberValue(ToReferenceSeconds(value));

    public static DateTimeOffset FromReferenceSeconds(double seconds) =>
        ReferenceDate.AddTicks((long)Math.Round(seconds * TimeSpan.TicksPerSecond));

    public static double ToReferenceSeconds(DateTimeOffset value) =>
        (value.UtcTicks - ReferenceDate.UtcTicks) / (double)TimeSpan.TicksPerSecond;
}

/// <summary>Swift <c>UUID</c> coding: canonical 8-4-4-4-12 string, written in uppercase.</summary>
internal sealed class SwiftUuidJsonConverter : JsonConverter<Guid>
{
    public override Guid Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String || !Guid.TryParseExact(reader.GetString(), "D", out var value))
        {
            throw new JsonException("Attempted to decode UUID from invalid UUID string.");
        }
        return value;
    }

    public override void Write(Utf8JsonWriter writer, Guid value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString("D").ToUpperInvariant());
}
