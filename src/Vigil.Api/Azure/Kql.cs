// Log Search's KQL mode: a query the person writes, run on one Application Insights resource
// with their own access. The query API only reads (it won't run control commands), so a query
// can't change anything. Neither the query nor what it finds is written to Vigil's log.

using System.Text.Json.Nodes;

namespace Vigil.Api.Azure;

/// <param name="Type">Kusto's type: string, datetime, long, int, real, bool, dynamic, guid, timespan, decimal.</param>
public sealed record KqlColumn(string Name, string Type);

/// <summary>Where a query went wrong, in Azure's words. Line and column are 1-based; absent when Azure doesn't say.</summary>
public sealed record KqlProblem(string Message, long? Line = null, long? Column = null);

/// <param name="Rows">Each cell as text (numbers, true/false, JSON for dynamic values), or null.</param>
/// <param name="Total">Rows the query returned, of which at most MaxRows are here.</param>
/// <param name="Problem">Why the query didn't run, or (with rows) why it only partly did.</param>
public sealed record KqlResult(List<KqlColumn> Columns, List<List<string?>> Rows, int Total, bool Truncated, KqlProblem? Problem)
{
    public static KqlResult Failed(KqlProblem problem) => new([], [], 0, false, problem);
}

public static class Kql
{
    public const int MaxQuery = 20_000;
    public const int MaxRows = 500;
    private const int MaxColumns = 100;
    private const int MaxCell = 8_000;
    private const int MaxProblem = 600;
    /// <summary>How long a query may run before Vigil stops waiting for it.</summary>
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(120);

    /// <summary>The API's timespan for a Time choice. The query's own ago() filters can only narrow it.</summary>
    public static string? Timespan(string range) => range switch
    {
        "1h" => "PT1H",
        "24h" or "" => "P1D",
        "7d" => "P7D",
        "30d" => "P30D",
        _ => null,
    };

    /// <summary>Why a query can't be sent as it is, before asking Azure.</summary>
    public static string? Refuse(string query)
    {
        var first = query.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && !l.StartsWith("//", StringComparison.Ordinal));
        if (first is null) return "Write a query first.";
        if (query.Length > MaxQuery) return "That query is too long: 20,000 characters at most.";
        if (first.StartsWith('.')) return "Control commands (the ones starting with a dot) can’t run here: queries only.";
        return null;
    }

    private static string Clean(string s, int max)
    {
        var kept = new string(s.Where(c => !char.IsControl(c) || c is '\n' or '\t').Take(max).ToArray());
        return s.Length > max ? kept + " …" : kept;
    }

    private static string? Cell(JsonNode? v) => v is null ? null : Clean(v.Text(), MaxCell);

    /// <summary>
    /// Reads the API's { tables: [{ columns: [{ name, type }], rows }] } answer: the first table,
    /// which is the query's result. A 200 can still carry an error (a partial result).
    /// </summary>
    public static KqlResult Parse(JsonNode? v)
    {
        var table = v.P("tables").Items().FirstOrDefault();
        var columns = table.P("columns").Items().Take(MaxColumns)
            .Select(c => new KqlColumn(Clean(c.P("name").Str() ?? "", 200), Clean(c.P("type").Str() ?? "string", 20)))
            .ToList();
        var all = table.P("rows").Items().ToList();
        var rows = all.Take(MaxRows)
            .Select(r => Enumerable.Range(0, columns.Count).Select(i => r is JsonArray a && i < a.Count ? Cell(a[i]) : null).ToList())
            .ToList();
        var problem = v.P("error") is JsonObject error ? ProblemIn(error) : null;
        return new KqlResult(columns, rows, all.Count, all.Count > MaxRows, problem);
    }

    /// <summary>
    /// The most specific message in Azure's nested { error: { innererror: { innererror } } }, with
    /// the line and column where it says (syntax errors have them, name errors don't).
    /// </summary>
    public static KqlProblem ProblemIn(JsonNode? error)
    {
        string? message = null;
        long? line = null, column = null;
        for (var at = error; at is JsonObject; at = at.P("innererror"))
        {
            message = at.P("message").Str() ?? message;
            line = at.P("line").Long() ?? line;
            column = at.P("pos").Long() ?? column;
        }
        return new KqlProblem(Clean(message ?? "Application Insights couldn’t run that query.", MaxProblem), line, column);
    }

    public static async Task<KqlResult> RunAsync(IAzureClient client, string appId, string query, string timespan, CancellationToken ct)
    {
        if (Refuse(query) is { } why) return KqlResult.Failed(new KqlProblem(why));
        try
        {
            var (ok, body) = await client.PostQueryAsync(Logs.QueryUrl(appId), Logs.Body(query, timespan), ct);
            return ok ? Parse(body) : KqlResult.Failed(ProblemIn(body.P("error")));
        }
        catch (AzureException e) when (e.IsNetwork && e.Message.Contains("timed out", StringComparison.Ordinal))
        {
            return KqlResult.Failed(new KqlProblem(
                "The query was still running after 2 minutes, so Vigil stopped waiting. Try a shorter time range, or filter earlier in the query."));
        }
    }
}
