// Request flow: everything Application Insights recorded for one request, found from a
// correlation ID, laid out like an error tracker's issue page (highlights, exception,
// timeline, trace waterfall, context).
//
// Same rules as log search: the page sends an ID and a time range, the query is built here
// with the ID escaped, AppIds come from the last check, and nothing found (or the ID itself)
// is written to Vigil's log.

using System.Text.Json.Nodes;

namespace Vigil.Api.Azure;

public sealed record Frame(string Method, string File, long? Line, string Assembly);

/// <summary>One exception in a chain (outer first).</summary>
public sealed record ExceptionPart(string TypeName, string Message, List<Frame> Frames, string? RawStack);

public sealed record Prop(string Key, string Value);

public sealed class FlowItem
{
    public string Time { get; set; } = "";
    /// <summary>Milliseconds after the flow's first item.</summary>
    public double OffsetMs { get; set; }
    /// <summary>"request", "dependency", "trace", "exception" or "event".</summary>
    public string ItemType { get; set; } = "";
    public int Severity { get; set; }
    public Level Level { get; set; }
    public string Name { get; set; } = "";
    /// <summary>URL for requests, command or URL for dependencies, exception type for exceptions.</summary>
    public string Detail { get; set; } = "";
    public string ResultCode { get; set; } = "";
    public bool? Success { get; set; }
    public double? DurationMs { get; set; }
    public string Id { get; set; } = "";
    public string ParentId { get; set; } = "";
    /// <summary>Nesting under its parent request or dependency, for the waterfall.</summary>
    public int Depth { get; set; }
    public string Role { get; set; } = "";
    public string Instance { get; set; } = "";
    public string Operation { get; set; } = "";
    public string DepType { get; set; } = "";
    public string Target { get; set; } = "";
    public List<Prop> Props { get; set; } = [];
    public List<ExceptionPart> Exception { get; set; } = [];
}

/// <param name="Root">Index of the request that started the flow, if one was recorded.</param>
/// <param name="Truncated">More than MaxItems items were recorded; the earliest are shown.</param>
public sealed record FlowTrace(
    string OperationId, string SourceName, string StartedAt, double DurationMs, Level Status, string Title, int? Root,
    List<string> Apps, List<string> Instances, List<string> Sdks, List<string> AppVersions, List<FlowItem> Items, bool Truncated);

/// <param name="Flows">Newest first.</param>
/// <param name="Failed">Resources that refused or failed during this search.</param>
public sealed record FlowResult(List<FlowTrace> Flows, int Searched, int Failed);

public static class Flow
{
    /// <summary>Operations matched per resource: a correlation ID reused across retries shows them all.</summary>
    private const int MaxFlows = 5;
    public const int MaxItems = 500;
    private const int MaxProps = 50;
    private const int MaxValue = 2000;
    private const int MaxText = 8000;
    private const int MaxFrames = 200;
    private const int Parallel = 6;

    /// <summary>1–128 characters of letters, digits and - _ . | : (operation ids, W3C trace ids, GUIDs, "|abc.def." request ids).</summary>
    public static bool ValidId(string? id)
    {
        var t = (id ?? "").Trim();
        return t.Length is > 0 and <= 128 && Guard.AllOf(t, "-_.|:");
    }

    private static (string Ago, string Span)? Range(string r) => r switch
    {
        "24h" => ("24h", "P1D"),
        "7d" or "" => ("7d", "P7D"),
        "30d" => ("30d", "P30D"),
        _ => null,
    };

    /// <summary>
    /// Columns every table projects, with the same names and types, so the union never splits a
    /// column (as it does when types differ) and nothing is named `kind` (a reserved word).
    /// </summary>
    private static string Table(string name, string ago)
    {
        var common = "id = tostring(column_ifexists(\"id\", \"\")), parentId = operation_ParentId, operationId = operation_Id, "
            + $"role = {Logs.AppName}, instance = cloud_RoleInstance, operation = operation_Name, props = customDimensions, "
            + "sdk = sdkVersion, appVersion = application_Version";
        var (itemType, specific) = name switch
        {
            "requests" => ("request",
                "name, detail = url, resultCode = tostring(resultCode), success = tobool(success), duration = todouble(duration), "
                + "severity = toint(iff(tobool(success), 1, 3)), depType = \"\", target = \"\", stack = dynamic(null), method = \"\", assembly = \"\""),
            "dependencies" => ("dependency",
                "name, detail = data, resultCode = tostring(resultCode), success = tobool(success), duration = todouble(duration), "
                + "severity = toint(iff(tobool(success), 1, 3)), depType = type, target, stack = dynamic(null), method = \"\", assembly = \"\""),
            "traces" => ("trace",
                "name = message, detail = \"\", resultCode = \"\", success = bool(null), duration = real(null), "
                + "severity = toint(severityLevel), depType = \"\", target = \"\", stack = dynamic(null), method = \"\", assembly = \"\""),
            "exceptions" => ("exception",
                "name = coalesce(outerMessage, innermostMessage, type), detail = type, resultCode = \"\", success = bool(null), "
                + "duration = real(null), severity = toint(coalesce(severityLevel, 3)), depType = \"\", target = \"\", stack = details, "
                + "method = tostring(method), assembly = tostring(assembly)"),
            _ => ("event",
                "name, detail = \"\", resultCode = \"\", success = bool(null), duration = real(null), severity = toint(1), "
                + "depType = \"\", target = \"\", stack = dynamic(null), method = \"\", assembly = \"\""),
        };
        // Items with no operation (background work outside a request) only join when they carry
        // the ID themselves; otherwise every one of them would land in a single bogus flow.
        return $"({name} | where timestamp > ago({ago}) "
            + "| where operation_Id in (ops) or (isempty(operation_Id) and tostring(customDimensions) has needle) "
            + $"| project timestamp, itemType = \"{itemType}\", {specific}, {common})";
    }

    /// <summary>One query: find the operations the ID belongs to, then everything they recorded.</summary>
    public static (string? Kql, string? Span, string? Refused) Build(string? id, string rangeChoice)
    {
        if (!ValidId(id)) return (null, null, "bad correlation id");
        if (Range(rangeChoice) is not { } range) return (null, null, "unknown time range");
        string[] tables = ["requests", "dependencies", "traces", "exceptions", "customEvents"];
        var kql = $"let needle = {Logs.KqlString(id!.Trim())};\n"
            + "let ops = union isfuzzy=true requests, dependencies, traces, exceptions, customEvents\n"
            + $"| where timestamp > ago({range.Ago}) and isnotempty(operation_Id)\n"
            + "| where operation_Id == needle or tostring(column_ifexists(\"id\", \"\")) == needle or tostring(customDimensions) has needle\n"
            + "| summarize start = min(timestamp) by operation_Id\n"
            + $"| top {MaxFlows} by start desc\n"
            + "| project operation_Id;\n"
            + "union isfuzzy=true\n  " + string.Join(",\n  ", tables.Select(t => Table(t, range.Ago))) + "\n"
            + "| order by timestamp asc\n"
            + $"| take {MaxItems + 1}";
        return (kql, range.Span, null);
    }

    /// <summary>A dynamic column arrives as JSON, or as a string of JSON.</summary>
    private static JsonNode? Dynamic(JsonNode? v) => v.Str() is { } s ? J.Parse(s) : v;

    private static List<Prop> Props(JsonNode? v) =>
        Dynamic(v) is JsonObject o
            ? o.Select(kv => new Prop(Fmt.Cap(kv.Key, 200), Fmt.Cap(kv.Value.Text(), MaxValue)))
                .OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Take(MaxProps).ToList()
            : [];

    /// <summary>
    /// Exception details: parsedStack frames where the SDK sent them, else a raw stack string,
    /// else the exception's own method and assembly as a single frame.
    /// </summary>
    private static List<ExceptionPart> ExceptionParts(JsonNode? stack, string typeName, string message, string method, string assembly)
    {
        var parts = Dynamic(stack).Items().Select(d =>
        {
            var frames = d.P("parsedStack").Items().Take(MaxFrames)
                .Select(f => new Frame(f.P("method").Text(), f.P("fileName").Text(), f.P("line").Long() is > 0 and var l ? l : null, f.P("assembly").Text()))
                .ToList();
            var raw = new[] { d.P("rawStack").Text(), d.P("stack").Text() }.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
            return new ExceptionPart(d.P("type").Text(), Fmt.Cap(d.P("message").Text(), MaxText), frames, raw is null ? null : Fmt.Cap(raw, MaxText));
        }).ToList();
        if (parts.Count == 0) parts.Add(new ExceptionPart(typeName, Fmt.Cap(message, MaxText), [], null));
        if (parts.All(p => p.Frames.Count == 0 && p.RawStack is null) && method.Length > 0)
        {
            parts[0].Frames.Add(new Frame(method, "", null, assembly));
        }
        return parts;
    }

    private sealed record Item(DateTime Time, FlowItem Flow, string OperationId, string Sdk, string AppVersion);

    /// <summary>Reads the API's answer into flows, newest first. Null when it isn't the shape expected.</summary>
    public static List<FlowTrace>? Parse(JsonNode? v, string sourceName)
    {
        var table = v.P("tables").Items().FirstOrDefault();
        var columns = Logs.Columns(table);
        if (!columns.ContainsKey("timestamp") || !columns.ContainsKey("itemType") || !columns.ContainsKey("operationId")) return null;
        if (table.P("rows") is not JsonArray all) return null;
        var truncated = all.Count > MaxItems;
        JsonNode? Get(JsonNode? row, string name) => Logs.Cell(row, columns, name);

        var items = new List<Item>();
        foreach (var row in all.Take(MaxItems))
        {
            if (Fmt.ParseUtc(Get(row, "timestamp").Str()) is not { } time) continue;
            var itemType = Get(row, "itemType").Text();
            var severity = (int)Math.Clamp(Get(row, "severity").Long() ?? 1, 0, 4);
            var name = Fmt.Cap(Get(row, "name").Text(), MaxText);
            var detail = Fmt.Cap(Get(row, "detail").Text(), MaxValue);
            items.Add(new Item(time, new FlowItem
            {
                Time = Fmt.Iso(time),
                ItemType = itemType,
                Severity = severity,
                Level = Logs.LevelOf(severity),
                Name = name,
                Detail = detail,
                ResultCode = Get(row, "resultCode").Text(),
                Success = Get(row, "success").Bool(),
                DurationMs = Get(row, "duration").Num(),
                Id = Get(row, "id").Text(),
                ParentId = Get(row, "parentId").Text(),
                Role = Get(row, "role").Text(),
                Instance = Get(row, "instance").Text(),
                Operation = Get(row, "operation").Text(),
                DepType = Get(row, "depType").Text(),
                Target = Fmt.Cap(Get(row, "target").Text(), MaxValue),
                Props = Props(Get(row, "props")),
                Exception = itemType == "exception"
                    ? ExceptionParts(Get(row, "stack"), detail, name, Get(row, "method").Text(), Get(row, "assembly").Text())
                    : [],
            }, Get(row, "operationId").Text(), Get(row, "sdk").Text(), Get(row, "appVersion").Text()));
        }

        // Group by operation, keeping time order inside each.
        return items.GroupBy(i => i.OperationId)
            .Select(g => BuildFlow(g.Key, g.ToList(), sourceName, truncated))
            .OrderByDescending(f => f.StartedAt, StringComparer.Ordinal)
            .ToList();
    }

    private static FlowTrace BuildFlow(string operationId, List<Item> rows, string sourceName, bool truncated)
    {
        var start = rows[0].Time;
        static List<string> Distinct(IEnumerable<string> values) =>
            values.Where(v => v.Length > 0).Distinct().OrderBy(v => v, StringComparer.Ordinal).ToList();

        var items = rows.Select(r =>
        {
            r.Flow.OffsetMs = (r.Time - start).TotalMilliseconds;
            return r.Flow;
        }).ToList();

        // Depth: follow parentId → id, with a guard against loops.
        var byId = new Dictionary<string, int>();
        for (var n = 0; n < items.Count; n++)
        {
            if (items[n].Id.Length > 0) byId.TryAdd(items[n].Id, n);
        }
        for (var n = 0; n < items.Count; n++)
        {
            var depth = 0;
            var parent = items[n].ParentId;
            while (byId.TryGetValue(parent, out var at) && at != n && depth <= 32)
            {
                depth++;
                parent = items[at].ParentId;
            }
            items[n].Depth = depth;
        }

        // The root: a request whose parent isn't in this flow (it came from outside, or from nowhere).
        var rootAt = items.FindIndex(i => i.ItemType == "request" && !byId.ContainsKey(i.ParentId));
        int? root = rootAt >= 0 ? rootAt : null;
        var status = items.Max(i => i.Level);
        var duration = root is { } r0 && items[r0].DurationMs is { } d ? d : items.Max(i => i.OffsetMs + (i.DurationMs ?? 0));

        string title;
        if (items.FirstOrDefault(i => i.ItemType == "exception") is { } failed)
        {
            var part = failed.Exception.FirstOrDefault();
            var type = string.IsNullOrEmpty(part?.TypeName) ? failed.Detail : part.TypeName;
            var message = string.IsNullOrEmpty(part?.Message) ? failed.Name : part.Message;
            var firstLine = message.Split('\n')[0];
            title = type.Length == 0 ? firstLine : $"{type}: {firstLine}";
        }
        else
        {
            title = root is { } r1 ? items[r1].Name : items[0].Name.Split('\n')[0];
        }

        return new FlowTrace(operationId, sourceName, Fmt.Iso(start), duration, status, Fmt.Cap(title, 300), root,
            Distinct(items.Select(i => i.Role)), Distinct(items.Select(i => i.Instance)),
            Distinct(rows.Select(x => x.Sdk)), Distinct(rows.Select(x => x.AppVersion)), items, truncated);
    }

    /// <summary>
    /// Searches each source in parallel and merges the flows, newest first.
    /// Throws only when every source failed.
    /// </summary>
    public static async Task<(FlowResult? Result, string? Refused)> SearchAsync(
        IAzureClient client, IReadOnlyList<(string Name, string AppId)> sources, string? id, string rangeChoice, CancellationToken ct)
    {
        var (kql, span, refused) = Build(id, rangeChoice);
        if (kql is null) return (null, refused);

        using var gate = new SemaphoreSlim(Parallel);
        var results = await Task.WhenAll(sources.Select(async s =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var flows = Parse(await client.PostJsonUrlAsync(Logs.QueryUrl(s.AppId), Logs.Body(kql, span!), ct), s.Name);
                return (Flows: flows, Error: flows is null ? new AzureException(200, "UnexpectedAnswer") : null);
            }
            catch (AzureException e)
            {
                return (Flows: (List<FlowTrace>?)null, Error: e);
            }
            finally
            {
                gate.Release();
            }
        }));

        var failures = results.Where(r => r.Error is not null).ToList();
        if (failures.Count == sources.Count && failures.Count > 0) throw failures[0].Error!;
        var merged = results.SelectMany(r => r.Flows ?? []).OrderByDescending(f => f.StartedAt, StringComparer.Ordinal).Take(MaxFlows).ToList();
        return (new FlowResult(merged, sources.Count, failures.Count), null);
    }
}
