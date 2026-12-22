// Your watch list: resource groups, resource types and single resources you've added, for each
// Azure account. By default Vigil checks everything of the types it knows, plus whatever is on
// the list (any type, with Resource Health). With "only this list" on, it checks just the list.
// Every rule is checked here before it's saved or put into a query.

using System.Text;
using System.Text.Json.Nodes;
using Vigil.Api.Azure;

namespace Vigil.Api;

/// <summary>
/// One entry. Kind is "group" (SubscriptionId + ResourceGroup), "type" (ResourceType, in one
/// subscription or all of them) or "resource" (Id; Name and ResourceType are kept so the list
/// reads well even when the resource has gone).
/// </summary>
public sealed record WatchRule(
    string Kind, string? SubscriptionId = null, string? ResourceGroup = null, string? ResourceType = null,
    string? Id = null, string? Name = null);

public sealed class Watch
{
    /// <summary>Check only what's on the list (true), or everything Vigil knows plus the list (false).</summary>
    public bool Only { get; set; }
    public List<WatchRule> Rules { get; set; } = [];

    public bool IsEmpty => !Only && Rules.Count == 0;

    /// <summary>Whether a resource of a type Vigil knows is checked.</summary>
    public bool Includes(string id, string type, string group, string subscription) =>
        !Only || Rules.Any(r => WatchRules.Matches(r, id, type, group, subscription));
}

public sealed record FoundGroup(string SubscriptionId, string SubscriptionName, string Name);
public sealed record FoundType(string ResourceType, string Label, string SubscriptionId, string SubscriptionName, long Count, bool Supported);
public sealed record FoundResource(
    string Id, string Name, string ResourceType, string TypeLabel, string ResourceGroup,
    string SubscriptionId, string SubscriptionName, bool Supported);
public sealed record Found(List<FoundGroup> Groups, List<FoundType> Types, List<FoundResource> Resources);

public static class WatchRules
{
    /// <summary>The most rules one account's list can hold.</summary>
    public const int MaxRules = 200;
    /// <summary>The most resources of other types one check adds, so a big resource group can't swamp the page.</summary>
    public const int MaxOther = 500;

    /// <summary>The types Vigil has its own checks for. Resource Graph reports types in lower case.</summary>
    public static readonly string[] SupportedTypes =
    [
        "microsoft.web/sites", "microsoft.web/sites/slots", "microsoft.web/serverfarms", "microsoft.web/certificates",
        "microsoft.sql/managedinstances", "microsoft.logic/workflows", "microsoft.datafactory/factories",
        "microsoft.keyvault/vaults", "microsoft.storage/storageaccounts",
        "microsoft.sql/servers/databases", "microsoft.dbforpostgresql/flexibleservers", "microsoft.dbformysql/flexibleservers",
        "microsoft.cache/redis", "microsoft.servicebus/namespaces",
    ];

    /// <summary>
    /// Types a whole resource group doesn't bring along: alert rules, dashboards and the like have
    /// no health of their own. Adding the type, or the resource itself, still works.
    /// </summary>
    private static readonly string[] QuietTypes =
    [
        "microsoft.insights/actiongroups", "microsoft.insights/metricalerts", "microsoft.insights/scheduledqueryrules",
        "microsoft.insights/activitylogalerts", "microsoft.insights/autoscalesettings", "microsoft.insights/workbooks",
        "microsoft.insights/webtests", "microsoft.insights/datacollectionrules",
        "microsoft.alertsmanagement/smartdetectoralertrules", "microsoft.portal/dashboards",
        "microsoft.network/networkwatchers", "microsoft.security/automations",
    ];

    /// <summary>Common types in words. Anything else is described from its own name ("storageaccounts").</summary>
    public static readonly (string Type, string Label)[] TypeNames =
    [
        ("microsoft.web/sites", "App Service"),
        ("microsoft.web/sites/slots", "Deployment slot"),
        ("microsoft.web/serverfarms", "App Service plan"),
        ("microsoft.web/certificates", "App Service certificate"),
        ("microsoft.web/staticsites", "Static Web App"),
        ("microsoft.web/connections", "API connection"),
        ("microsoft.sql/managedinstances", "SQL Managed Instance"),
        ("microsoft.sql/servers", "SQL server"),
        ("microsoft.sql/servers/databases", "SQL database"),
        ("microsoft.sql/servers/elasticpools", "SQL elastic pool"),
        ("microsoft.logic/workflows", "Logic App"),
        ("microsoft.datafactory/factories", "Data Factory"),
        ("microsoft.keyvault/vaults", "Key Vault"),
        ("microsoft.storage/storageaccounts", "Storage account"),
        ("microsoft.documentdb/databaseaccounts", "Cosmos DB account"),
        ("microsoft.dbforpostgresql/flexibleservers", "PostgreSQL flexible server"),
        ("microsoft.dbformysql/flexibleservers", "MySQL flexible server"),
        ("microsoft.cache/redis", "Azure Cache for Redis"),
        ("microsoft.servicebus/namespaces", "Service Bus namespace"),
        ("microsoft.eventhub/namespaces", "Event Hubs namespace"),
        ("microsoft.eventgrid/topics", "Event Grid topic"),
        ("microsoft.eventgrid/systemtopics", "Event Grid system topic"),
        ("microsoft.app/containerapps", "Container App"),
        ("microsoft.app/managedenvironments", "Container Apps environment"),
        ("microsoft.containerregistry/registries", "Container registry"),
        ("microsoft.containerinstance/containergroups", "Container instance"),
        ("microsoft.containerservice/managedclusters", "Kubernetes cluster (AKS)"),
        ("microsoft.compute/virtualmachines", "Virtual machine"),
        ("microsoft.compute/virtualmachinescalesets", "VM scale set"),
        ("microsoft.compute/disks", "Disk"),
        ("microsoft.network/virtualnetworks", "Virtual network"),
        ("microsoft.network/applicationgateways", "Application gateway"),
        ("microsoft.network/frontdoors", "Front Door (classic)"),
        ("microsoft.cdn/profiles", "Front Door or CDN profile"),
        ("microsoft.network/loadbalancers", "Load balancer"),
        ("microsoft.network/publicipaddresses", "Public IP address"),
        ("microsoft.network/privateendpoints", "Private endpoint"),
        ("microsoft.network/networksecuritygroups", "Network security group"),
        ("microsoft.network/dnszones", "DNS zone"),
        ("microsoft.network/privatednszones", "Private DNS zone"),
        ("microsoft.apimanagement/service", "API Management"),
        ("microsoft.insights/components", "Application Insights"),
        ("microsoft.operationalinsights/workspaces", "Log Analytics workspace"),
        ("microsoft.search/searchservices", "AI Search service"),
        ("microsoft.cognitiveservices/accounts", "Azure AI services account"),
        ("microsoft.signalrservice/signalr", "SignalR Service"),
        ("microsoft.automation/automationaccounts", "Automation account"),
        ("microsoft.recoveryservices/vaults", "Recovery Services vault"),
        ("microsoft.managedidentity/userassignedidentities", "Managed identity"),
    ];

    /// <summary>Resource group names: letters, digits, and - _ . ( ), up to 90 characters (Azure's own rule).</summary>
    public static bool ValidGroup(string? name) => name is { Length: > 0 and <= 90 } && Guard.AllOf(name, "-_.()");

    /// <summary>"microsoft.storage/storageaccounts": a provider and at least one type segment.</summary>
    public static bool ValidType(string? t)
    {
        if (t is null || t.Length > 150 || !Guard.AllOf(t, "./")) return false;
        var parts = t.Split('/');
        return parts.Length >= 2 && parts[0].Contains('.') && parts.All(p => p.Length > 0);
    }

    /// <summary>A resource id under a subscription: "/subscriptions/&lt;guid&gt;/resourceGroups/&lt;group&gt;/providers/…".</summary>
    public static bool ValidId(string? id)
    {
        if (id is null || id.Length > 600 || !Guard.AllOf(id, "/-_.()")) return false;
        var parts = id.Split('/');
        return parts.Length >= 9
            && parts[0].Length == 0
            && parts[1].Equals("subscriptions", StringComparison.OrdinalIgnoreCase)
            && Guard.IsGuid(parts[2])
            && parts[3].Equals("resourceGroups", StringComparison.OrdinalIgnoreCase)
            && ValidGroup(parts[4])
            && parts[5].Equals("providers", StringComparison.OrdinalIgnoreCase)
            && parts.Skip(1).All(p => p.Length > 0);
    }

    private static string CleanName(string? s) =>
        new string((s ?? "").Where(c => !char.IsControl(c)).Take(120).ToArray()).Trim();

    /// <summary>Checks a rule, lower-casing what Azure treats as case-insensitive. Null if it isn't valid.</summary>
    public static WatchRule? Clean(WatchRule? rule)
    {
        switch (rule?.Kind)
        {
            case "group":
                return Guard.IsGuid(rule.SubscriptionId) && ValidGroup(rule.ResourceGroup)
                    ? new WatchRule("group", SubscriptionId: rule.SubscriptionId!.ToLowerInvariant(), ResourceGroup: rule.ResourceGroup)
                    : null;
            case "type":
                var type = rule.ResourceType?.ToLowerInvariant();
                var subOk = rule.SubscriptionId is null || Guard.IsGuid(rule.SubscriptionId);
                return ValidType(type) && subOk
                    ? new WatchRule("type", SubscriptionId: rule.SubscriptionId?.ToLowerInvariant(), ResourceType: type)
                    : null;
            case "resource":
                var t = (rule.ResourceType ?? "").ToLowerInvariant();
                return ValidId(rule.Id) && (t.Length == 0 || ValidType(t))
                    ? new WatchRule("resource", Id: rule.Id, Name: CleanName(rule.Name), ResourceType: t)
                    : null;
            default:
                return null;
        }
    }

    private static bool Same(WatchRule a, WatchRule b) => a.Kind == b.Kind && a.Kind switch
    {
        "group" => a.SubscriptionId == b.SubscriptionId && string.Equals(a.ResourceGroup, b.ResourceGroup, StringComparison.OrdinalIgnoreCase),
        "type" => a.SubscriptionId == b.SubscriptionId && a.ResourceType == b.ResourceType,
        _ => string.Equals(a.Id, b.Id, StringComparison.OrdinalIgnoreCase),
    };

    /// <summary>Valid rules only, without repeats, at most MaxRules.</summary>
    public static Watch Clean(Watch? w)
    {
        var clean = new Watch { Only = w?.Only ?? false };
        foreach (var rule in (w?.Rules ?? []).Select(Clean))
        {
            if (rule is null || clean.Rules.Any(x => Same(x, rule))) continue;
            clean.Rules.Add(rule);
            if (clean.Rules.Count >= MaxRules) break;
        }
        return clean;
    }

    public static bool Matches(WatchRule rule, string id, string type, string group, string subscription)
    {
        switch (rule.Kind)
        {
            case "group":
                return subscription.Equals(rule.SubscriptionId, StringComparison.OrdinalIgnoreCase)
                    && group.Equals(rule.ResourceGroup, StringComparison.OrdinalIgnoreCase);
            case "type":
                // A site's deployment slots come with it.
                var t = type.ToLowerInvariant();
                var typeMatches = t == rule.ResourceType || (t.EndsWith("/slots", StringComparison.Ordinal) && t[..^6] == rule.ResourceType);
                return typeMatches && (rule.SubscriptionId is null || subscription.Equals(rule.SubscriptionId, StringComparison.OrdinalIgnoreCase));
            case "resource":
                // So does a site's slot, whose id is the site's plus "/slots/<name>".
                var (lower, want) = (id.ToLowerInvariant(), (rule.Id ?? "").ToLowerInvariant());
                return lower == want || lower.StartsWith(want + "/slots/", StringComparison.Ordinal);
            default:
                return false;
        }
    }

    /// <summary>A KQL string literal: backslashes and quotes escaped, control characters dropped.</summary>
    public static string KqlString(string s, int max = int.MaxValue)
    {
        var sb = new StringBuilder("\"");
        foreach (var c in s.Take(max))
        {
            if (c == '\\') sb.Append("\\\\");
            else if (c == '"') sb.Append("\\\"");
            else if (!char.IsControl(c)) sb.Append(c);
        }
        return sb.Append('"').ToString();
    }

    private static string Quoted(IEnumerable<string> list) => string.Join(", ", list.Select(t => KqlString(t)));

    /// <summary>
    /// The Resource Graph query for resources of other types the list adds, or null when it adds
    /// none. Every value comes from a checked rule and is quoted with KqlString.
    /// </summary>
    public static string? OtherQuery(Watch watch)
    {
        var terms = new List<string>();
        foreach (var r in watch.Rules)
        {
            switch (r.Kind)
            {
                case "group":
                    terms.Add($"(subscriptionId =~ {KqlString(r.SubscriptionId!)} and resourceGroup =~ {KqlString(r.ResourceGroup!)} and not(type in~ ({Quoted(QuietTypes)})))");
                    break;
                case "type":
                    terms.Add(r.SubscriptionId is null
                        ? $"(type =~ {KqlString(r.ResourceType!)})"
                        : $"(type =~ {KqlString(r.ResourceType!)} and subscriptionId =~ {KqlString(r.SubscriptionId)})");
                    break;
                case "resource":
                    terms.Add($"(id =~ {KqlString(r.Id!)})");
                    break;
            }
        }
        if (terms.Count == 0) return null;
        return $"resources\n| where not(type in~ ({Quoted(SupportedTypes)}))\n| where {string.Join(" or ", terms)}\n"
            + "| project id, name, type = tolower(type), kind, location, resourceGroup, subscriptionId, skuName = tostring(sku.name), skuTier = tostring(sku.tier)\n"
            + $"| order by name asc\n| take {MaxOther + 1}";
    }

    /// <summary>Search text for finding resources: 2 to 80 characters of letters, digits, spaces and - _ . ( ) /.</summary>
    public static string? CleanSearch(string? text)
    {
        var t = (text ?? "").Trim();
        return t.Length is >= 2 and <= 80 && t.All(c => char.IsLetterOrDigit(c) || " -_.()/".Contains(c)) ? t : null;
    }

    /// <summary>The three Resource Graph queries behind a search: resources, resource groups and types.</summary>
    public static (string Resources, string Groups, string Types) SearchQueries(string text)
    {
        var q = KqlString(text);
        // Types whose name in words matches ("storage account") as well as their Azure name.
        var named = TypeNames.Where(t => t.Label.Contains(text, StringComparison.OrdinalIgnoreCase)).Select(t => t.Type).ToList();
        var byName = named.Count == 0 ? "" : $" or type in~ ({Quoted(named)})";
        return (
            $"resources\n| where name contains {q} or resourceGroup contains {q} or type contains {q}{byName}\n| project id, name, type = tolower(type), resourceGroup, subscriptionId, location\n| order by name asc\n| take 60",
            $"resourcecontainers\n| where type =~ 'microsoft.resources/subscriptions/resourcegroups'\n| where name contains {q}\n| project name, subscriptionId, location\n| order by name asc\n| take 30",
            $"resources\n| where type contains {q}{byName}\n| summarize n = count() by type = tolower(type), subscriptionId\n| order by n desc\n| take 60");
    }

    /// <summary>"Storage account" for a type Vigil knows, or the type's last segment otherwise.</summary>
    public static string TypeLabel(string type)
    {
        var lower = type.ToLowerInvariant();
        foreach (var (t, label) in TypeNames)
        {
            if (t == lower) return label;
        }
        return lower[(lower.LastIndexOf('/') + 1)..];
    }

    public static bool Supported(string type) => SupportedTypes.Contains(type.ToLowerInvariant());

    /// <summary>Searches every subscription in the account by name, resource group and type, with the signed-in person's own access.</summary>
    public static async Task<Found> FindAsync(IAzureClient arm, IReadOnlyList<Subscription> subscriptions, string text, CancellationToken ct)
    {
        var ids = subscriptions.Select(s => s.Id).ToList();
        string NameOf(string id) =>
            subscriptions.FirstOrDefault(s => s.Id.Equals(id, StringComparison.OrdinalIgnoreCase))?.Name
            ?? $"Subscription {id[..Math.Min(8, id.Length)]}…";

        var (resourcesQ, groupsQ, typesQ) = SearchQueries(text);
        var resources = arm.GraphAsync(ids, resourcesQ, ct);
        var groups = arm.GraphAsync(ids, groupsQ, ct);
        var types = arm.GraphAsync(ids, typesQ, ct);
        await Task.WhenAll(resources, groups, types);

        var found = new Found([], [], []);
        foreach (var v in groups.Result)
        {
            var sub = v.P("subscriptionId").Str() ?? "";
            var name = v.P("name").Str();
            if (name is not null && Guard.IsGuid(sub)) found.Groups.Add(new FoundGroup(sub.ToLowerInvariant(), NameOf(sub), name));
        }
        foreach (var v in types.Result)
        {
            var (t, sub) = (v.P("type").Str() ?? "", v.P("subscriptionId").Str() ?? "");
            if (!ValidType(t) || t.EndsWith("/slots", StringComparison.Ordinal)) continue;
            found.Types.Add(new FoundType(t, TypeLabel(t), sub.ToLowerInvariant(), NameOf(sub), v.P("n").Long() ?? 0, Supported(t)));
        }
        foreach (var v in resources.Result)
        {
            var (id, t, sub) = (v.P("id").Str() ?? "", v.P("type").Str() ?? "", v.P("subscriptionId").Str() ?? "");
            if (!ValidId(id) || t.EndsWith("/slots", StringComparison.Ordinal)) continue;
            found.Resources.Add(new FoundResource(id, v.P("name").Str() ?? "", t, TypeLabel(t), v.P("resourceGroup").Str() ?? "",
                sub.ToLowerInvariant(), NameOf(sub), Supported(t)));
        }
        return found;
    }
}

public sealed class WatchStore
{
    private readonly string _path;
    private readonly object _lock = new();
    private readonly SortedDictionary<string, Watch> _lists = new(StringComparer.Ordinal);

    public WatchStore(string path)
    {
        _path = path;
        foreach (var (tenant, watch) in JsonFile.Load<Dictionary<string, Watch>>(path) ?? [])
        {
            var clean = WatchRules.Clean(watch);
            if (Guard.IsGuid(tenant) && !clean.IsEmpty) _lists[tenant.ToLowerInvariant()] = clean;
        }
    }

    public Watch Get(string tenantId)
    {
        lock (_lock)
        {
            return _lists.TryGetValue(tenantId.ToLowerInvariant(), out var w) ? new Watch { Only = w.Only, Rules = [.. w.Rules] } : new Watch();
        }
    }

    /// <summary>Saves one account's list, checked and tidied, and returns it as saved.</summary>
    public Watch Set(string tenantId, Watch? watch)
    {
        var clean = WatchRules.Clean(watch);
        lock (_lock)
        {
            if (clean.IsEmpty) _lists.Remove(tenantId.ToLowerInvariant());
            else _lists[tenantId.ToLowerInvariant()] = clean;
            JsonFile.Save(_path, _lists);
        }
        return clean;
    }
}
