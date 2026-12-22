// A small Azure client: plain GET/POST with one bearer token, Resource Graph queries with
// paging, and Azure Monitor metrics. TLS verification is always on.

using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Vigil.Api.Azure;

public sealed class AzureException : Exception
{
    /// <summary>The HTTP status, or 0 when Azure couldn't be reached at all.</summary>
    public int Status { get; }
    /// <summary>Azure's error code, e.g. "Forbidden/ForbiddenByFirewall" from Key Vault.</summary>
    public string Code { get; }
    public bool IsNetwork => Status == 0;

    public AzureException(int status, string code) : base($"Azure returned HTTP {status} {code}".Trim())
    {
        Status = status;
        Code = code;
    }

    public AzureException(string networkProblem) : base($"network error: {networkProblem}")
    {
        Status = 0;
        Code = "";
    }
}

/// <summary>One metric's values over time, oldest first.</summary>
public sealed record Series(string Name, List<MetricPoint> Points)
{
    public double? SumTotal()
    {
        var v = Points.Where(p => p.Total is not null).Select(p => p.Total!.Value).ToList();
        return v.Count == 0 ? null : v.Sum();
    }

    public double? MeanAverage()
    {
        var v = Points.Where(p => p.Average is not null).Select(p => p.Average!.Value).ToList();
        return v.Count == 0 ? null : v.Average();
    }

    public double? LastAverage() => Points.LastOrDefault(p => p.Average is not null)?.Average;
}

public sealed record MetricPoint(double? Total, double? Average);

public interface IAzureClient
{
    Task<JsonNode?> GetAsync(string path, CancellationToken ct);
    Task<JsonNode?> PostEmptyAsync(string path, CancellationToken ct);
    Task<JsonNode?> GetUrlAsync(string url, CancellationToken ct);
    Task<JsonNode?> PostJsonUrlAsync(string url, JsonNode body, CancellationToken ct);
    Task<(bool Ok, JsonNode? Body)> PostQueryAsync(string url, JsonNode body, CancellationToken ct);
    Task<List<JsonNode>> GraphAsync(IReadOnlyList<string> subscriptions, string query, CancellationToken ct);
    Task<List<Series>> MetricsAsync(string resourceId, string name, string aggregation, string interval, int hours, CancellationToken ct);
}

public sealed class AzureClient : IAzureClient
{
    public const string Arm = "https://management.azure.com";
    private const string GraphApi = "2022-10-01";
    private const string MetricsApi = "2018-01-01";
    /// <summary>Stop paging Resource Graph after this many rows.</summary>
    private const int GraphRowLimit = 20_000;

    private static readonly HttpClient Shared = new(new SocketsHttpHandler
    {
        // Private-endpoint vaults just don't answer from outside; give up quickly.
        ConnectTimeout = TimeSpan.FromSeconds(8),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        AllowAutoRedirect = false,
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    private readonly HttpMessageInvoker _http;
    private readonly string _token;
    private readonly TimeSpan _timeout;

    /// <param name="timeout">30 seconds unless given: KQL queries people write get longer.</param>
    public AzureClient(string token, TimeSpan? timeout = null, HttpMessageInvoker? http = null)
    {
        _token = token;
        _timeout = timeout ?? TimeSpan.FromSeconds(30);
        _http = http ?? Shared;
    }

    private async Task<(int Status, JsonNode? Body)> SendRawAsync(HttpMethod method, string url, JsonNode? body, bool emptyBody, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        request.Headers.UserAgent.ParseAdd("Vigil/0.1");
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        else if (emptyBody) request.Content = new ByteArrayContent([]);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_timeout);
        try
        {
            using var response = await _http.SendAsync(request, timeout.Token);
            var text = await response.Content.ReadAsStringAsync(timeout.Token);
            return ((int)response.StatusCode, text.Length == 0 ? null : J.Parse(text));
        }
        catch (HttpRequestException e)
        {
            // The message names the kind of failure, never the address or the token.
            throw new AzureException(e.HttpRequestError.ToString());
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AzureException("timed out");
        }
    }

    private static JsonNode? Check(int status, JsonNode? body)
    {
        if (status is >= 200 and < 300) return body;
        var error = body.P("error");
        var codes = new[] { error.P("code").Str(), error.P("innererror").P("code").Str() }.Where(c => c is not null);
        throw new AzureException(status, string.Join("/", codes));
    }

    private async Task<JsonNode?> SendAsync(HttpMethod method, string url, JsonNode? body, bool emptyBody, CancellationToken ct)
    {
        var (status, json) = await SendRawAsync(method, url, body, emptyBody, ct);
        return Check(status, json);
    }

    /// <summary>GET a path under management.azure.com, e.g. "/subscriptions/…?api-version=…".</summary>
    public Task<JsonNode?> GetAsync(string path, CancellationToken ct) => SendAsync(HttpMethod.Get, Arm + path, null, false, ct);

    /// <summary>POST with an empty body to a path under management.azure.com (restart, stop, start).</summary>
    public Task<JsonNode?> PostEmptyAsync(string path, CancellationToken ct) => SendAsync(HttpMethod.Post, Arm + path, null, true, ct);

    /// <summary>
    /// GET an absolute URL with this client's token. Callers check the host first (a vault
    /// address, graph.microsoft.com), so the token only goes where it belongs.
    /// </summary>
    public Task<JsonNode?> GetUrlAsync(string url, CancellationToken ct) => SendAsync(HttpMethod.Get, url, null, false, ct);

    /// <summary>POST JSON to an absolute URL. Same rule as GetUrlAsync: callers fix the host.</summary>
    public Task<JsonNode?> PostJsonUrlAsync(string url, JsonNode body, CancellationToken ct) => SendAsync(HttpMethod.Post, url, body, false, ct);

    /// <summary>
    /// Like PostJsonUrlAsync, but a 400's body comes back with Ok = false rather than as an error:
    /// for queries people write, whose mistakes (and where they are) they need to see.
    /// </summary>
    public async Task<(bool Ok, JsonNode? Body)> PostQueryAsync(string url, JsonNode body, CancellationToken ct)
    {
        var (status, json) = await SendRawAsync(HttpMethod.Post, url, body, false, ct);
        return status == 400 ? (false, json) : (true, Check(status, json));
    }

    /// <summary>Runs a Resource Graph (KQL) query across the subscriptions, following page tokens.</summary>
    public async Task<List<JsonNode>> GraphAsync(IReadOnlyList<string> subscriptions, string query, CancellationToken ct)
    {
        var url = $"{Arm}/providers/Microsoft.ResourceGraph/resources?api-version={GraphApi}";
        var rows = new List<JsonNode>();
        string? skipToken = null;
        while (true)
        {
            var options = new JsonObject { ["$top"] = 1000, ["resultFormat"] = "objectArray" };
            if (skipToken is not null) options["$skipToken"] = skipToken;
            var body = new JsonObject
            {
                ["subscriptions"] = new JsonArray(subscriptions.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
                ["query"] = query,
                ["options"] = options,
            };
            var page = await SendAsync(HttpMethod.Post, url, body, false, ct);
            if (page.P("data") is not JsonArray data) throw new AzureException(200, "UnexpectedResourceGraphAnswer");
            rows.AddRange(data.Where(r => r is not null).Select(r => r!));
            skipToken = page.P("$skipToken").Str();
            if (skipToken is null || rows.Count >= GraphRowLimit) break;
        }
        return rows;
    }

    /// <summary>Azure Monitor metrics for one resource over the last <paramref name="hours"/>.</summary>
    public async Task<List<Series>> MetricsAsync(string resourceId, string name, string aggregation, string interval, int hours, CancellationToken ct)
    {
        var end = DateTime.UtcNow;
        var start = end.AddHours(-hours);
        const string format = "yyyy-MM-ddTHH:mm:ssZ";
        var timespan = $"{start.ToString(format, CultureInfo.InvariantCulture)}/{end.ToString(format, CultureInfo.InvariantCulture)}";
        var url = $"{Arm}{resourceId}/providers/Microsoft.Insights/metrics?api-version={MetricsApi}"
            + $"&metricnames={Uri.EscapeDataString(name)}&aggregation={Uri.EscapeDataString(aggregation)}"
            + $"&interval={Uri.EscapeDataString(interval)}&timespan={Uri.EscapeDataString(timespan)}";
        return ParseMetrics(await SendAsync(HttpMethod.Get, url, null, false, ct));
    }

    public static List<Series> ParseMetrics(JsonNode? v) =>
        v.P("value").Items().Select(m => new Series(
            m.P("name").P("value").Str() ?? "",
            m.P("timeseries").Items().FirstOrDefault().P("data").Items()
                // A metric asked for by its maximum (storage used, Redis load) is read like an average.
                .Select(p => new MetricPoint(p.P("total").Num(), p.P("average").Num() ?? p.P("maximum").Num()))
                .ToList())).ToList();
}

public static class SeriesExtensions
{
    public static Series? Find(this IEnumerable<Series>? series, string name) =>
        series?.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
}
