// Restart, stop and start for App Services, Function Apps and Standard Logic Apps. The only
// things Vigil changes in Azure, so they're kept narrow: one site at a time, only sites the
// last check listed, and the page asks before Restart and Stop.

namespace Vigil.Api.Azure;

public static class SiteActions
{
    private const string SiteApi = "2023-12-01";

    public static string Verb(SiteAction action) => action switch
    {
        SiteAction.Restart => "restart",
        SiteAction.Stop => "stop",
        _ => "start",
    };

    /// <summary>What a site's buttons offer: a stopped site can only be started.</summary>
    public static List<SiteAction> Available(string? state) =>
        string.Equals(state, "Stopped", StringComparison.OrdinalIgnoreCase) ? [SiteAction.Start] : [SiteAction.Restart, SiteAction.Stop];

    /// <summary>
    /// "/subscriptions/{id}/resourceGroups/{rg}/providers/Microsoft.Web/sites/{name}",
    /// optionally followed by "/slots/{slot}", and nothing more.
    /// </summary>
    public static bool IsSiteId(string id)
    {
        var parts = id.Split('/');
        static bool Safe(string s) => s.Length > 0 && s != "." && s != ".." && Guard.AllOf(s, "-_.()");
        var slotOk = parts.Length == 9 || (parts.Length == 11 && parts[9].Equals("slots", StringComparison.OrdinalIgnoreCase) && Safe(parts[10]));
        return slotOk
            && parts[0].Length == 0
            && parts[1].Equals("subscriptions", StringComparison.OrdinalIgnoreCase) && Safe(parts[2])
            && parts[3].Equals("resourceGroups", StringComparison.OrdinalIgnoreCase) && Safe(parts[4])
            && parts[5].Equals("providers", StringComparison.OrdinalIgnoreCase)
            && parts[6].Equals("Microsoft.Web", StringComparison.OrdinalIgnoreCase)
            && parts[7].Equals("sites", StringComparison.OrdinalIgnoreCase) && Safe(parts[8]);
    }

    /// <summary>
    /// Sends the action. Azure answers as soon as it has accepted it; the site takes a little
    /// longer to come back, which the next check shows.
    /// </summary>
    public static Task RunAsync(IAzureClient arm, string siteId, SiteAction action, CancellationToken ct) =>
        arm.PostEmptyAsync($"{siteId}/{Verb(action)}?api-version={SiteApi}", ct);
}
