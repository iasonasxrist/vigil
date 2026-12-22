// Runtime support dates. Azure publishes an end-of-life date for every App Service runtime
// in its "web app stacks" list, so Vigil reads it instead of keeping its own table.

using System.Globalization;
using System.Text.Json.Nodes;

namespace Vigil.Api.Azure;

public sealed class StackTable
{
    public const string Path = "/providers/Microsoft.Web/webAppStacks?api-version=2023-12-01";

    private readonly Dictionary<string, DateOnly> _endOfLife = new(StringComparer.OrdinalIgnoreCase);

    public bool IsEmpty => _endOfLife.Count == 0;

    /// <summary>
    /// Walks the whole response and keeps every runtimeVersion that has an endOfLifeDate,
    /// so small changes to the response's nesting don't break it.
    /// </summary>
    public static StackTable FromJson(JsonNode? v)
    {
        var table = new StackTable();
        Walk(v, table._endOfLife);
        return table;
    }

    public DateOnly? EndOfLife(string runtime) => _endOfLife.TryGetValue(runtime.Trim(), out var d) ? d : null;

    private static void Walk(JsonNode? v, Dictionary<string, DateOnly> found)
    {
        switch (v)
        {
            case JsonObject o:
                if (o.P("runtimeVersion").Str() is { } runtime && o.P("endOfLifeDate").Str() is { Length: >= 10 } date
                    && DateOnly.TryParseExact(date[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                {
                    found.TryAdd(runtime, d);
                }
                foreach (var (_, child) in o) Walk(child, found);
                break;
            case JsonArray a:
                foreach (var child in a) Walk(child, found);
                break;
        }
    }

    /// <summary>
    /// The runtime a site runs: linuxFxVersion on Linux ("DOTNETCORE|8.0"), or the .NET version
    /// on Windows ("v8.0"). Windows apps on .NET Framework 4.x return null: that framework is
    /// supported for as long as Windows is.
    /// </summary>
    public static string? SiteRuntime(string? linuxFx, string? netFramework)
    {
        if (!string.IsNullOrWhiteSpace(linuxFx)) return linuxFx.Trim();
        var v = netFramework?.Trim();
        if (v is null || v.Length < 2 || char.ToLowerInvariant(v[0]) != 'v') return null;
        return int.TryParse(v[1..].Split('.')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major) && major >= 5 ? v : null;
    }

    /// <summary>"DOTNETCORE|8.0" → ".NET 8", "NODE|22-lts" → "Node 22 LTS", "v8.0" → ".NET 8".</summary>
    public static string RuntimeLabel(string runtime)
    {
        runtime = runtime.Trim();
        static string TrimZero(string v) => v.EndsWith(".0", StringComparison.Ordinal) ? v[..^2] : v;

        var bar = runtime.IndexOf('|');
        if (bar >= 0)
        {
            var stack = runtime[..bar].ToUpperInvariant();
            var version = runtime[(bar + 1)..].Trim();
            switch (stack)
            {
                case "DOTNETCORE" or "DOTNET" or "DOTNET-ISOLATED":
                    return $".NET {TrimZero(version)}";
                case "NODE":
                    var node = version.TrimStart('~').ToLowerInvariant();
                    return node.EndsWith("-lts", StringComparison.Ordinal) ? $"Node {node[..^4]} LTS" : $"Node {node}";
                case "PHP": return $"PHP {version}";
                case "PYTHON": return $"Python {version}";
                case "JAVA": return $"Java {version.Split('-')[0]}";
                case "DOCKER" or "COMPOSE": return "Container";
                default: return $"{stack} {version}";
            }
        }
        return runtime.Length > 1 && char.ToLowerInvariant(runtime[0]) == 'v' ? $".NET {TrimZero(runtime[1..])}" : runtime;
    }
}
