// Vigil: health checks for your Azure resources, problems first.
// A local web app: this API on 127.0.0.1, and a React single-page app it serves from wwwroot.

using System.Net;
using System.Reflection;
using Vigil.Api;
using Vigil.Api.Azure;
using Vigil.Api.Demo;

var demoMode = args.Contains("--demo") || Environment.GetEnvironmentVariable("VIGIL_DEMO") is "1" or "true";
var dataDir = Environment.GetEnvironmentVariable("VIGIL_DATA_DIR") is { Length: > 0 } custom
    ? custom
    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Vigil");
if (demoMode) dataDir = Path.Combine(dataDir, "demo");

var builder = WebApplication.CreateBuilder(args);

// Only this computer can reach it: Vigil acts with your Azure sign-in, so it never listens on the network.
if (string.IsNullOrEmpty(builder.Configuration["urls"]) && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")))
{
    builder.WebHost.UseUrls("http://127.0.0.1:5180");
}

builder.Services.ConfigureHttpJsonOptions(o => J.Configure(o.SerializerOptions));
builder.Services.AddSingleton(new VigilOptions { Demo = demoMode, DataDir = dataDir });
builder.Services.AddSingleton<IAzCli, AzCli>();
builder.Services.AddSingleton(new LimitStore(Path.Combine(dataDir, "limits.json")));
builder.Services.AddSingleton(new WatchStore(Path.Combine(dataDir, "watch.json")));
builder.Services.AddSingleton(new AlertMemory(Path.Combine(dataDir, "memory.json")));
builder.Services.AddSingleton<EventBus>();
builder.Services.AddSingleton<DemoAzure>();
builder.Services.AddSingleton<CheckService>();
builder.Services.AddHostedService<CheckTimer>();

var app = builder.Build();
var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";

// ---------- Guard rails ----------
// The API can restart apps with your Azure access, so a web page you happen to visit must not be
// able to call it. Requests must be addressed to this computer by name (which stops DNS rebinding),
// come from this page (Origin), and anything that changes something must carry a header that a
// cross-site form or script can't add without asking first.
app.Use(async (context, next) =>
{
    static bool Local(string host) => host is "localhost" or "127.0.0.1" or "[::1]" or "::1";
    var request = context.Request;
    var refuse = !Local(request.Host.Host);
    if (request.Headers.Origin.FirstOrDefault() is { Length: > 0 } origin)
    {
        refuse |= !Uri.TryCreate(origin, UriKind.Absolute, out var from) || !Local(from.Host);
    }
    if (request.Path.StartsWithSegments("/api") && !HttpMethods.IsGet(request.Method))
    {
        refuse |= request.Headers["X-Vigil"].FirstOrDefault() != "1";
    }
    if (refuse)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsJsonAsync(new ErrorInfo(AppErrorKind.InvalidRequest, "Vigil only answers its own page on this computer."));
        return;
    }
    context.Response.Headers.XContentTypeOptions = "nosniff";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    context.Response.Headers.ContentSecurityPolicy =
        "default-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
    await next();
});

// Errors the page can show, in plain words. Details stay in the server's log.
app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (AppException e) when (!context.Response.HasStarted)
    {
        if (e.Detail is not null) app.Logger.LogInformation("{Kind}: {Detail}", e.Kind, e.Detail);
        context.Response.StatusCode = e.Kind switch
        {
            AppErrorKind.InvalidRequest => 400,
            AppErrorKind.NotFound => 404,
            AppErrorKind.NotSignedIn or AppErrorKind.AzureCliMissing => 401,
            AppErrorKind.Azure => 502,
            _ => 500,
        };
        await context.Response.WriteAsJsonAsync(new ErrorInfo(e.Kind, e.Message), J.Options);
    }
    catch (BadHttpRequestException) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = 400;
        await context.Response.WriteAsJsonAsync(new ErrorInfo(AppErrorKind.InvalidRequest, "That request couldn’t be read."), J.Options);
    }
});

app.UseDefaultFiles();
app.UseStaticFiles();

var api = app.MapGroup("/api");

api.MapGet("/info", (VigilOptions o) => new
{
    version,
    demo = o.Demo,
    intervalMinutes = (int)o.Interval.TotalMinutes,
    typeNames = WatchRules.TypeNames.ToDictionary(t => t.Type, t => t.Label),
});

api.MapGet("/tenants", (CheckService checks, bool? fresh, CancellationToken ct) => checks.TenantsAsync(fresh == true, ct));

api.MapGet("/tenants/{tenantId}", (string tenantId, CheckService checks) => checks.View(tenantId));

api.MapPost("/tenants/{tenantId}/check", (string tenantId, CheckService checks) =>
{
    checks.StartCheck(tenantId, freshAccounts: true);
    return Results.Accepted();
});

api.MapPost("/tenants/{tenantId}/actions", async (string tenantId, ActionRequest body, CheckService checks, CancellationToken ct) =>
{
    await checks.ActAsync(tenantId, body.ResourceId, body.Action, ct);
    return Results.Accepted();
});

api.MapGet("/limits", (LimitStore limits) => limits.All());

api.MapPut("/limits", (LimitsRequest body, LimitStore limits, CheckService checks) =>
{
    var saved = limits.SetDefaults(body.Defaults);
    checks.Rescore();
    return saved;
});

api.MapPut("/limits/resource", (ResourceLimitsRequest body, LimitStore limits, CheckService checks) =>
{
    var saved = limits.SetResource(body.ResourceId ?? "", body.Overrides)
        ?? throw new AppException(AppErrorKind.InvalidRequest, "That resource can’t have limits of its own.");
    checks.Rescore();
    return saved;
});

api.MapGet("/tenants/{tenantId}/watch", (string tenantId, CheckService checks) => checks.GetWatch(tenantId));

api.MapPut("/tenants/{tenantId}/watch", (string tenantId, Watch body, CheckService checks) => checks.SetWatch(tenantId, body));

api.MapGet("/tenants/{tenantId}/watch/search", (string tenantId, string? q, CheckService checks, CancellationToken ct) => checks.FindAsync(tenantId, q, ct));

api.MapPost("/tenants/{tenantId}/logs/search", (string tenantId, LogSearchRequest body, CheckService checks, CancellationToken ct) =>
    checks.SearchLogsAsync(tenantId, body.SourceId, body.Query ?? new LogQuery(), ct));

api.MapPost("/tenants/{tenantId}/logs/starter", (string tenantId, LogSearchRequest body) =>
{
    var (kql, refused) = Logs.Starter(body.Query ?? new LogQuery());
    return kql is null ? throw new AppException(AppErrorKind.InvalidRequest, $"Those filters aren’t allowed ({refused}).") : new { query = kql };
});

api.MapPost("/tenants/{tenantId}/logs/kql", (string tenantId, KqlRequest body, CheckService checks, CancellationToken ct) =>
    checks.RunKqlAsync(tenantId, body.SourceId, body.Query, body.Range, ct));

api.MapPost("/tenants/{tenantId}/logs/flow", (string tenantId, FlowRequest body, CheckService checks, CancellationToken ct) =>
    checks.FlowAsync(tenantId, body.Id, body.Range, ct));

// Server-sent events: "changed" when an account's cards change, "alert" for a new problem.
api.MapGet("/events", async (HttpContext context, EventBus bus, CancellationToken ct) =>
{
    context.Response.Headers.ContentType = "text/event-stream";
    context.Response.Headers.CacheControl = "no-cache";
    context.Response.Headers["X-Accel-Buffering"] = "no";
    var (id, reader) = bus.Subscribe();
    try
    {
        await context.Response.WriteAsync(": connected\n\n", ct);
        await context.Response.Body.FlushAsync(ct);
        while (!ct.IsCancellationRequested)
        {
            using var beat = CancellationTokenSource.CreateLinkedTokenSource(ct);
            beat.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                var message = await reader.ReadAsync(beat.Token);
                await context.Response.WriteAsync(message, ct);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                await context.Response.WriteAsync(": still here\n\n", ct);
            }
            await context.Response.Body.FlushAsync(ct);
        }
    }
    catch (OperationCanceledException)
    {
        // The page closed.
    }
    finally
    {
        bus.Unsubscribe(id);
    }
});

api.MapFallback(() => Results.Json(new ErrorInfo(AppErrorKind.NotFound, "There’s nothing at that address."), J.Options, statusCode: 404));

// Everything else is the single-page app.
app.MapFallbackToFile("index.html");

app.Lifetime.ApplicationStarted.Register(() =>
{
    var address = app.Urls.FirstOrDefault() ?? "http://127.0.0.1:5180";
    var listensBeyondThisComputer = app.Urls.Any(u => Uri.TryCreate(u.Replace("*", "0.0.0.0").Replace("+", "0.0.0.0"), UriKind.Absolute, out var uri)
        && !(IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip) ? IPAddress.IsLoopback(ip) : uri.Host == "localhost"));
    app.Logger.LogInformation("Vigil {Version}{Demo} is at {Address}", version, demoMode ? " (demo data)" : "", address.Replace("127.0.0.1", "localhost"));
    if (listensBeyondThisComputer)
    {
        app.Logger.LogWarning("Vigil is set to listen beyond this computer. It only answers requests addressed to localhost, so other computers will be refused.");
    }
});

app.Run();

public sealed record ActionRequest(string? ResourceId, SiteAction Action);
public sealed record LimitsRequest(Limits? Defaults);
public sealed record ResourceLimitsRequest(string? ResourceId, Overrides? Overrides);
public sealed record LogSearchRequest(string? SourceId, LogQuery? Query);
public sealed record KqlRequest(string? SourceId, string? Query, string? Range);
public sealed record FlowRequest(string? Id, string? Range);
