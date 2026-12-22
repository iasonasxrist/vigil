// Application Insights log search, with the signed-in person's own access.
//
// With the filters, the page never sends a query. It sends choices (which tables, time range,
// errors only, an app name, an operation id, search text), and the query is built here, with
// every typed value escaped as a string literal. Log text is shown on the page only: it isn't
// saved, and neither it nor the search text is written to Vigil's log.

using System.Text.Json.Nodes;

namespace Vigil.Api.Azure;

public sealed class LogQuery
{
    /// <summary>Any of "request", "exception", "trace", "dependency"; empty means all.</summary>
    public List<string> Kinds { get; set; } = [];
    public bool ErrorsOnly { get; set; }
    /// <summary>"1h", "24h" or "7d".</summary>
    public string Range { get; set; } = "";
    public string? Text { get; set; }
    /// <summary>The app name, usually the App Service's name.</summary>
    public string? Role { get; set; }
    public string? OperationId { get; set; }
}

/// <param name="Severity">0 verbose, 1 information, 2 warning, 3 error, 4 critical.</param>
public sealed record LogRow(string Time, string Kind, int Severity, Level Level, string Message, string Operation, string Role, string OperationId);

public sealed record LogResult(List<LogRow> Rows, bool Truncated);

public static class Logs
{
    public const string Api = "https://api.applicationinsights.io/v1/apps";
    public const int MaxRows = 200;
    private const int MaxInput = 200;
    private const int MaxMessage = 8000;

    /// <summary>
    /// An item's app name: cloud_RoleName, or for apps that leave it blank (Serilog's sink, set up
    /// with a connection string) the Application property they log instead.
    /// </summary>
    public const string AppName = "iff(isnotempty(cloud_RoleName), cloud_RoleName, tostring(customDimensions.Application))";

    /// <summary>A KQL string literal, at most 200 characters: typed text can only ever be text.</summary>
    public static string KqlString(string s) => WatchRules.KqlString(s, MaxInput);

    public static string QueryUrl(string appId) => $"{Api}/{appId}/query";

    public static JsonObject Body(string query, string timespan) => new() { ["query"] = query, ["timespan"] = timespan };

    private static (string Ago, string Span)? Range(string r) => r switch
    {
        "1h" or "" => ("1h", "PT1H"),
        "24h" => ("24h", "P1D"),
        "7d" => ("7d", "P7D"),
        _ => null,
    };

    private static string? Table(string kind, string ago)
    {
        var common = $"operation = operation_Name, role = {AppName}, operationId = operation_Id";
        var body = kind switch
        {
            "request" => $"requests | where timestamp > ago({ago}) | project timestamp, logType = \"request\", severity = toint(iff(tobool(success), 1, 3)), "
                + $"message = strcat(name, \" → \", resultCode, \" · \", tostring(toint(duration)), \" ms\"), {common}",
            "exception" => $"exceptions | where timestamp > ago({ago}) | project timestamp, logType = \"exception\", severity = toint(coalesce(severityLevel, 3)), "
                + $"message = strcat(type, \": \", coalesce(outerMessage, innermostMessage, \"\")), {common}",
            "trace" => $"traces | where timestamp > ago({ago}) | project timestamp, logType = \"trace\", severity = toint(severityLevel), message, {common}",
            "dependency" => $"dependencies | where timestamp > ago({ago}) | project timestamp, logType = \"dependency\", severity = toint(iff(tobool(success), 1, 3)), "
                + $"message = strcat(type, \" \", target, \" · \", name, \" → \", resultCode), {common}",
            _ => null,
        };
        return body is null ? null : $"({body})";
    }

    private static string? Given(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();

    public static bool ValidOperationId(string op) => op.Length <= 128 && Guard.AllOf(op, "-|.");

    /// <summary>The KQL and the API's timespan for a set of choices, or why the choices aren't allowed.</summary>
    public static (string? Kql, string? Span, string? Refused) Build(LogQuery q)
    {
        if (Range(q.Range) is not { } range) return (null, null, "unknown time range");
        var kinds = q.Kinds.Count == 0 ? ["request", "exception", "trace", "dependency"] : q.Kinds;
        var tables = kinds.Select(k => Table(k, range.Ago)).ToList();
        if (tables.Any(t => t is null)) return (null, null, "unknown log type");

        var kql = "union isfuzzy=true\n  " + string.Join(",\n  ", tables);
        if (q.ErrorsOnly) kql += "\n| where severity >= 3";
        if (Given(q.Role) is { } role) kql += $"\n| where role =~ {KqlString(role)}";
        if (Given(q.OperationId) is { } op)
        {
            if (!ValidOperationId(op)) return (null, null, "bad operation id");
            kql += $"\n| where operationId == {KqlString(op)}";
        }
        if (Given(q.Text) is { } text)
        {
            var lit = KqlString(text);
            kql += $"\n| where message contains {lit} or operation contains {lit}";
        }
        kql += $"\n| order by timestamp desc\n| take {MaxRows + 1}";
        return (kql, range.Span, null);
    }

    /// <summary>
    /// A short, readable query for the KQL editor that looks for the same things as a set of
    /// choices, over the raw tables: somewhere to start rather than the exact search. The time
    /// range isn't in it: the Time choice beside the editor sets that.
    /// </summary>
    public static (string? Kql, string? Refused) Starter(LogQuery q)
    {
        var names = (q.Kinds.Count == 0 ? ["request", "exception", "trace", "dependency"] : q.Kinds).Select(k => k switch
        {
            "request" => "requests",
            "exception" => "exceptions",
            "trace" => "traces",
            "dependency" => "dependencies",
            _ => null,
        }).ToList();
        if (names.Any(n => n is null)) return (null, "unknown log type");

        var kql = names.Count == 1 ? names[0]! : $"union {string.Join(", ", names)}";
        kql += $"\n| extend app = {AppName}";
        if (Given(q.Role) is { } role) kql += $"\n| where app =~ {KqlString(role)}";
        if (Given(q.OperationId) is { } op)
        {
            if (!ValidOperationId(op)) return (null, "bad operation id");
            kql += $"\n| where operation_Id == {KqlString(op)}";
        }
        if (q.ErrorsOnly) kql += "\n| where success == false or severityLevel >= 3 or (itemType == \"exception\" and isnull(severityLevel))";
        if (Given(q.Text) is { } text)
        {
            var lit = KqlString(text);
            kql += $"\n| where message contains {lit} or outerMessage contains {lit} or name contains {lit} or operation_Name contains {lit}";
        }
        kql += "\n| project timestamp, itemType, app, operation_Name, message = coalesce(message, outerMessage, name), "
            + "severityLevel, success, resultCode, duration, operation_Id, customDimensions\n| order by timestamp desc\n| take 100";
        return (kql, null);
    }

    public static Level LevelOf(int severity) => severity switch
    {
        >= 3 => Level.Error,
        2 => Level.Warning,
        1 => Level.Ok,
        _ => Level.Unknown,
    };

    /// <summary>Column name → index, for the API's { tables: [{ columns, rows }] } answer.</summary>
    public static Dictionary<string, int> Columns(JsonNode? table)
    {
        var columns = new Dictionary<string, int>();
        var i = 0;
        foreach (var c in table.P("columns").Items()) columns.TryAdd(c.P("name").Str() ?? "", i++);
        return columns;
    }

    public static JsonNode? Cell(JsonNode? row, Dictionary<string, int> columns, string name) =>
        row is JsonArray a && columns.TryGetValue(name, out var i) && i < a.Count ? a[i] : null;

    /// <summary>Reads the API's answer by column name. Null when it isn't the shape expected.</summary>
    public static LogResult? Parse(JsonNode? v)
    {
        var table = v.P("tables").Items().FirstOrDefault();
        var columns = Columns(table);
        if (!columns.ContainsKey("timestamp") || !columns.ContainsKey("logType") || !columns.ContainsKey("message")) return null;
        if (table.P("rows") is not JsonArray all) return null;

        var rows = all.Take(MaxRows).Select(row =>
        {
            var severity = (int)Math.Clamp(Cell(row, columns, "severity").Long() ?? 1, 0, 4);
            return new LogRow(
                Cell(row, columns, "timestamp").Text(), Cell(row, columns, "logType").Text(), severity, LevelOf(severity),
                Fmt.Cap(Cell(row, columns, "message").Text(), MaxMessage), Cell(row, columns, "operation").Text(),
                Cell(row, columns, "role").Text(), Cell(row, columns, "operationId").Text());
        }).ToList();
        return new LogResult(rows, all.Count > MaxRows);
    }

    public static async Task<(LogResult? Result, string? Refused)> SearchAsync(IAzureClient client, string appId, LogQuery q, CancellationToken ct)
    {
        var (kql, span, refused) = Build(q);
        if (kql is null) return (null, refused);
        var parsed = Parse(await client.PostJsonUrlAsync(QueryUrl(appId), Body(kql, span!), ct));
        return parsed is null ? (null, "Application Insights sent an answer Vigil couldn’t read.") : (parsed, null);
    }

    /// <summary>App names seen in a resource's telemetry, for the App list and to link it to App Services.</summary>
    public static async Task<List<string>> RolesAsync(IAzureClient client, string appId, CancellationToken ct)
    {
        var query = "union isfuzzy=true requests, traces, exceptions, dependencies "
            + $"| where timestamp > ago(7d) | summarize by role = {AppName} | where isnotempty(role) | take 200";
        var v = await client.PostJsonUrlAsync(QueryUrl(appId), Body(query, "P7D"), ct);
        return v.P("tables").Items().FirstOrDefault().P("rows").Items()
            .Select(r => r.Items().FirstOrDefault().Str())
            .Where(r => r is not null).Select(r => r!)
            .DistinctBy(r => r.ToLowerInvariant())
            .OrderBy(r => r, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Which of a resource's role names belongs to a site: the same name, or the name followed
    /// by "-" or "_" (slots and workers often report that way).
    /// </summary>
    public static string? RoleForSite(IReadOnlyList<string> roles, string site) =>
        roles.FirstOrDefault(r => r.Equals(site, StringComparison.OrdinalIgnoreCase))
        ?? roles.FirstOrDefault(r => r.Length > site.Length && r.StartsWith(site, StringComparison.OrdinalIgnoreCase) && r[site.Length] is '-' or '_');
}
