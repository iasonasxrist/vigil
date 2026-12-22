// Every address the page may open is built here, from values a check read, and checked
// before it's handed over. The page never builds a portal address of its own.

namespace Vigil.Api.Azure;

public static class Links
{
    private static bool SafeTenant(string tenantId) => tenantId.Length > 0 && Guard.AllOf(tenantId, "-");

    private static bool SafeResourceId(string id) =>
        id.Length is > 0 and <= 800
        && id.StartsWith("/subscriptions/", StringComparison.OrdinalIgnoreCase)
        && Guard.AllOf(id, "/-_.()")
        && id.Split('/').Skip(1).All(part => part.Length > 0 && part != "." && part != "..");

    private static bool SafeHost(string host) =>
        host.Length is > 0 and <= 253 && host.Contains('.') && Guard.AllOf(host, "-.") && !host.StartsWith('.') && !host.StartsWith('-');

    /// <summary>The portal page (or the site itself) for a resource, or null when anything about it looks wrong.</summary>
    public static LinkRef? For(LinkKind kind, string tenantId, string resourceId, string? address = null)
    {
        if (!SafeTenant(tenantId)) return null;
        string? url;
        switch (kind)
        {
            case LinkKind.Site:
                url = address is not null && SafeHost(address) ? $"https://{address}" : null;
                break;
            case LinkKind.Credentials:
                var appId = resourceId.StartsWith("/applications/", StringComparison.Ordinal) ? resourceId["/applications/".Length..] : "";
                url = Guard.IsGuid(appId)
                    ? $"https://portal.azure.com/#@{tenantId}/view/Microsoft_AAD_RegisteredApps/ApplicationMenuBlade/~/Credentials/appId/{appId}"
                    : null;
                break;
            default:
                var page = kind switch
                {
                    LinkKind.LogStream => "logStream",
                    LinkKind.Metrics => "metrics",
                    LinkKind.Secrets => "secrets",
                    LinkKind.Diagnose => "troubleshoot",
                    _ => "overview",
                };
                url = SafeResourceId(resourceId) ? $"https://portal.azure.com/#@{tenantId}/resource{resourceId}/{page}" : null;
                break;
        }
        return url is null ? null : new LinkRef(kind, url);
    }

    public static List<LinkRef> All(string tenantId, string resourceId, string? address, params LinkKind[] kinds) =>
        kinds.Select(k => For(k, tenantId, resourceId, address)).Where(l => l is not null).Select(l => l!).ToList();
}
