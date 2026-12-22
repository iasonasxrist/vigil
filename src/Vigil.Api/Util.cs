using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Vigil.Api;

/// <summary>Loose reads from Azure's JSON: a missing or oddly typed value is "not there", never an exception.</summary>
public static class J
{
    public static readonly JsonSerializerOptions Options = Configure(new JsonSerializerOptions());

    public static JsonSerializerOptions Configure(JsonSerializerOptions o)
    {
        o.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        o.DictionaryKeyPolicy = null;
        o.PropertyNameCaseInsensitive = true;
        o.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
        o.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return o;
    }

    /// <summary>A property of an object, or null when the node isn't an object or has no such property.</summary>
    public static JsonNode? P(this JsonNode? node, string key) =>
        node is JsonObject o && o.TryGetPropertyValue(key, out var v) ? v : null;

    public static IEnumerable<JsonNode?> Items(this JsonNode? node) => node is JsonArray a ? a : [];

    /// <summary>A non-empty string, trimmed. Resource Graph turns missing values into "" with tostring().</summary>
    public static string? Str(this JsonNode? node)
    {
        if (node is JsonValue v && v.GetValueKind() == JsonValueKind.String)
        {
            var s = v.GetValue<string>().Trim();
            return s.Length == 0 ? null : s;
        }
        return null;
    }

    /// <summary>Any value as text: "" for null, a string as it is, JSON for the rest.</summary>
    public static string Text(this JsonNode? node) => node switch
    {
        null => "",
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
        _ => node.ToJsonString(),
    };

    /// <summary>A number, however the node holds it (parsed from Azure's JSON, or built in code).</summary>
    public static double? Num(this JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.Number
        && double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
            ? d
            : null;

    public static long? Long(this JsonNode? node)
    {
        var d = node.Num();
        return d is null || double.IsNaN(d.Value) || double.IsInfinity(d.Value) ? null : (long)d.Value;
    }

    /// <summary>true/false, 1/0 or "true"/"false": Resource Graph's tobool() comes back as 1/0.</summary>
    public static bool? Bool(this JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        return v.GetValueKind() switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => node.Num() is { } d ? d != 0 : null,
            JsonValueKind.String => v.GetValue<string>().Trim().ToLowerInvariant() switch
            {
                "true" or "1" => true,
                "false" or "0" => false,
                _ => null,
            },
            _ => null,
        };
    }

    public static JsonNode? Parse(string json)
    {
        try { return JsonNode.Parse(json); }
        catch (JsonException) { return null; }
    }
}

public static class Fmt
{
    /// <summary>"9 Dec 2026".</summary>
    public static string Day(DateTime d) => d.ToString("d MMM yyyy", CultureInfo.InvariantCulture);

    public static string Day(DateOnly d) => d.ToString("d MMM yyyy", CultureInfo.InvariantCulture);

    /// <summary>1284 → "1,284".</summary>
    public static string Count(double n) => Math.Max(0, Math.Round(n)).ToString("N0", CultureInfo.InvariantCulture);

    public static string Whole(double n) => Math.Round(n).ToString("0", CultureInfo.InvariantCulture);

    public static string Iso(DateTime utc) => utc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    public static DateTime? ParseUtc(string? s) =>
        s is not null && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d)
            ? d.UtcDateTime
            : null;

    public static string Capitalise(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    /// <summary>Cuts text to <paramref name="max"/> characters, marking the cut.</summary>
    public static string Cap(string s, int max) => s.Length > max ? s[..max] + " …" : s;
}

public static class Guard
{
    /// <summary>36 characters of hex in the usual 8-4-4-4-12 layout.</summary>
    public static bool IsGuid(string? s)
    {
        if (s is null || s.Length != 36) return false;
        for (var i = 0; i < s.Length; i++)
        {
            var dash = i is 8 or 13 or 18 or 23;
            if (dash ? s[i] != '-' : !Uri.IsHexDigit(s[i])) return false;
        }
        return true;
    }

    public static bool IsAsciiAlnum(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9';

    public static bool AllOf(string s, string alsoAllowed) => s.All(c => IsAsciiAlnum(c) || alsoAllowed.Contains(c));
}

/// <summary>A small JSON file in Vigil's data folder, written to a temporary file and renamed so a crash can't leave half of it.</summary>
public static class JsonFile
{
    public static T? Load<T>(string path) where T : class
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), J.Options) : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    public static void Save<T>(string path, T value)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, new JsonSerializerOptions(J.Options) { WriteIndented = true }));
        File.Move(tmp, path, overwrite: true);
    }
}
