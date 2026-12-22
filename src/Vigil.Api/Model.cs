// The shapes sent to the React app. Everything is serialised as camelCase JSON, enums as
// camelCase strings; web/src/types.ts holds the same shapes.

using System.Text.Json.Serialization;

namespace Vigil.Api;

/// <summary>Grey, green, orange, red. Declared in order of severity so levels can be compared.</summary>
public enum Level { Unknown, Ok, Warning, Error }

/// <summary>Declared in priority order: what people notice first comes first.</summary>
public enum IssueKind
{
    Down, CertExpiring, SecretExpiring, Degraded, Stopped, ErrorSpike, LowAvailability, Throttled, Storage, Memory, Cpu,
    UnsupportedRuntime, HttpsOff, FtpOn, OldTls, RemoteDebugging, EmptyPlan,
}

/// <param name="Subject">
/// What the issue is about when a resource can have several of one kind (each expiring secret).
/// With <paramref name="Kind"/> it names the issue from one check to the next, however the
/// title's wording changes ("expires in 5 days", then "in 4 days").
/// </param>
public sealed record Issue(IssueKind Kind, Level Level, string Title, string Detail, string? Subject = null);

public enum ResourceKind
{
    AppService, FunctionApp, AppServicePlan, SqlManagedInstance, LogicApp, DataFactory, KeyVault,
    StorageAccount, Database, RedisCache, ServiceBus, Certificate, AppRegistration, Other,
}

public static class ResourceKindExtensions
{
    public static string Label(this ResourceKind kind) => kind switch
    {
        ResourceKind.AppService => "App Service",
        ResourceKind.FunctionApp => "Function App",
        ResourceKind.AppServicePlan => "App Service Plan",
        ResourceKind.SqlManagedInstance => "SQL Managed Instance",
        ResourceKind.LogicApp => "Logic App",
        ResourceKind.DataFactory => "Data Factory",
        ResourceKind.KeyVault => "Key Vault",
        ResourceKind.StorageAccount => "Storage Account",
        ResourceKind.Database => "Database",
        ResourceKind.RedisCache => "Redis Cache",
        ResourceKind.ServiceBus => "Service Bus",
        ResourceKind.Certificate => "Certificate",
        ResourceKind.AppRegistration => "App Registration",
        _ => "Other resource",
    };
}

/// <summary>A number on a card: "5xx · 24 h  12".</summary>
public sealed record Stat(string Label, string Value, Level Level);

/// <summary>A usage ring: a percentage with a caption such as "7 of 8 GB".</summary>
public sealed record Ring(string Label, int Percent, Level Level, string Detail);

public sealed record Fact(string Label, string Value);

/// <summary>One hour of traffic for the requests chart.</summary>
public sealed record HourPoint(double Requests, double Errors);

public enum LinkKind { Site, LogStream, Metrics, Portal, Secrets, Credentials, Diagnose }

/// <summary>A link the page may open. The address is built and checked on the server.</summary>
public sealed record LinkRef(LinkKind Kind, string Url);

/// <summary>The only changes Vigil can make in Azure.</summary>
public enum SiteAction { Restart, Stop, Start }

/// <summary>A site or deployment slot listed inside another card: an app's slots, or a plan's apps.</summary>
public sealed record Target(
    string Id, string SiteId, string SiteName, string? Slot, Level Level, string StatusText,
    string? Address, List<SiteAction> Actions);

public enum ExpiryState
{
    /// <summary>Expired in the last 30 days.</summary>
    Expired,
    /// <summary>Expires within the warning window.</summary>
    Soon,
    /// <summary>Expires later, but within 90 days.</summary>
    Later,
    /// <summary>Expired more than 30 days ago: whatever used it has moved on or broken already.</summary>
    Stale,
    /// <summary>Expiring, but a newer one on the same app registration lasts past the warning window.</summary>
    Replaced,
}

/// <summary>One dated secret, certificate or key, by name only. Values are never read.</summary>
public sealed record Expiry(string Name, string What, string Date, string Relative, Level Level, ExpiryState State);

/// <summary>One item in a Key Vault, from the list endpoints: never a value.</summary>
public sealed record VaultItem(
    string Name, string Kind, string Uri, bool Enabled, string? Expires, Level? ExpiryLevel,
    string? Updated, string? ContentType, List<string> Tags, string? PortalUrl);

public sealed record LogLink(string SourceId, string Role);

public sealed class Resource
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public ResourceKind Kind { get; set; }
    public string TypeLabel { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public string? Address { get; set; }
    public string SubscriptionId { get; set; } = "";
    public string ResourceGroup { get; set; } = "";
    public string Location { get; set; } = "";
    public Level Level { get; set; }
    public string StatusText { get; set; } = "";
    public List<Issue> Issues { get; set; } = [];
    /// <summary>
    /// Worth knowing, but not a problem: a runtime past its end of support. Notes never change
    /// the card's level, count as needing attention, or alert.
    /// </summary>
    public List<Issue> Notices { get; set; } = [];
    public List<string> Passed { get; set; } = [];
    public List<Stat> Stats { get; set; } = [];
    public List<Ring> Rings { get; set; } = [];
    public List<Fact> Facts { get; set; } = [];
    public List<HourPoint> Hourly { get; set; } = [];
    public List<LinkRef> Links { get; set; } = [];
    public List<SiteAction> Actions { get; set; } = [];
    public List<Target> Targets { get; set; } = [];
    public List<Expiry> Expiries { get; set; } = [];
    public string? ExpirySummary { get; set; }
    /// <summary>Something Vigil couldn't read for this resource, in plain words.</summary>
    public string? Note { get; set; }
    public LogLink? Logs { get; set; }
    public List<VaultItem>? VaultItems { get; set; }
    /// <summary>Which limits this kind of resource can have of its own: "cpu", "memory", "storage", "errors".</summary>
    public List<string> LimitKinds { get; set; } = [];
}

/// <summary>An Application Insights resource the person can see.</summary>
public sealed class LogSource
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string ResourceGroup { get; set; } = "";
    public string SubscriptionId { get; set; } = "";
    /// <summary>App names in its telemetry over the last 7 days.</summary>
    public List<string> Roles { get; set; } = [];
    public bool Readable { get; set; }
    /// <summary>"no access", "private network only", "couldn’t be reached".</summary>
    public string? Note { get; set; }
    /// <summary>Kept on the server: searches look it up by Id, so the page never supplies it.</summary>
    [JsonIgnore] public string AppId { get; set; } = "";
}

public sealed class Snapshot
{
    public string TenantId { get; set; } = "";
    public string CheckedAt { get; set; } = "";
    public int SubscriptionCount { get; set; }
    public List<Resource> Resources { get; set; } = [];
    public List<LogSource> LogSources { get; set; } = [];
    /// <summary>Parts of the check that couldn't run (a metric the account can't read, say).</summary>
    public List<string> Notes { get; set; } = [];
}

public sealed record Subscription(string Id, string Name);

/// <summary>One Entra ID tenant the signed-in account can use, with its enabled subscriptions.</summary>
public sealed record Tenant(
    string Id, string Name, bool IsDefault, List<Subscription> Subscriptions, string? Account, string? AccountType);
