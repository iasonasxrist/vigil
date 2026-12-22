// Expiry dates for Key Vault secrets, certificates and keys, and for the client secrets and
// certificates on app registrations you own.
//
// Only names and dates are read. Vigil calls the *list* endpoints, which never include secret
// values, and never calls "get secret". Item names are shown on the page but never logged.

using System.Text.Json.Nodes;

namespace Vigil.Api.Azure;

public sealed class VaultScan
{
    public List<Credential> Items { get; } = [];
    /// <summary>Enabled items with no expiry date set.</summary>
    public int Undated { get; set; }
    /// <summary>Every item, enabled or not, for the vault's item list and search.</summary>
    public List<VaultItem> All { get; } = [];
    /// <summary>Pages read across the three lists (Key Vault sends 25 items a page at most).</summary>
    public int Pages { get; set; }
}

/// <summary>A vault's contents, or why they couldn't be listed.</summary>
public sealed record VaultRead(VaultScan? Scan, AzureException? Error);

public sealed record AppRegistration(string AppId, string Name, List<Credential> Credentials, int Secrets, int Certificates);

public static class Secrets
{
    private const string VaultApi = "7.4";
    private const string Graph = "https://graph.microsoft.com/v1.0";
    private const int MaxPages = 200;

    // ---------- Key Vault ----------

    /// <summary>Key Vault object names: letters, digits and dashes, 1 to 127 characters.</summary>
    public static bool ValidItemName(string name) => name.Length is > 0 and <= 127 && Guard.AllOf(name, "-");

    /// <summary>
    /// "https://kv-name.vault.azure.net/" → "https://kv-name.vault.azure.net", if it really is
    /// a vault address. The token is only ever sent to hosts that pass this.
    /// </summary>
    public static string? VaultBase(string? uri)
    {
        var address = (uri ?? "").Trim().TrimEnd('/');
        if (!address.StartsWith("https://", StringComparison.Ordinal)) return null;
        var host = address["https://".Length..];
        const string suffix = ".vault.azure.net";
        var ok = host.Length > suffix.Length && host.EndsWith(suffix, StringComparison.Ordinal) && Guard.AllOf(host, "-.");
        return ok ? address : null;
    }

    /// <summary>The Azure portal page for one secret, key or certificate, for items on a real vault host only.</summary>
    public static string? VaultItemUrl(string tenantId, string kind, string uri)
    {
        var (blade, path) = kind switch
        {
            "secret" => ("Secret", "secrets"),
            "key" => ("Key", "keys"),
            "certificate" => ("Certificate", "certificates"),
            _ => ("", ""),
        };
        if (blade.Length == 0 || tenantId.Length == 0 || !Guard.AllOf(tenantId, "-")) return null;
        var marker = $"/{path}/";
        var at = uri.LastIndexOf(marker, StringComparison.Ordinal);
        if (at < 0) return null;
        var (address, name) = (uri[..at], uri[(at + marker.Length)..]);
        if (VaultBase(address) != address || !ValidItemName(name)) return null;
        return $"https://portal.azure.com/#@{tenantId}/asset/Microsoft_Azure_KeyVault/{blade}/{uri}";
    }

    public static async Task<VaultScan> ScanVaultAsync(IAzureClient client, string vault, string tenantId, CancellationToken ct)
    {
        var scan = new VaultScan();
        foreach (var (path, what) in new[] { ("secrets", "Secret"), ("certificates", "Certificate"), ("keys", "Key") })
        {
            var url = $"{vault}/{path}?api-version={VaultApi}&maxresults=25";
            for (var i = 0; i < MaxPages; i++)
            {
                var page = await client.GetUrlAsync(url, ct);
                scan.Pages++;
                ReadVaultPage(page, vault, what, scan, tenantId, DateTime.UtcNow);
                var next = page.P("nextLink").Str() is { } link ? VaultNextPage(link, vault, path) : null;
                if (next is null) break;
                url = next;
            }
        }
        return scan;
    }

    /// <summary>
    /// Key Vault's link to a list's next page, rebuilt on the vault's own address. Key Vault writes
    /// it with the port ("https://kv.vault.azure.net:443/secrets?…"), so it can't be compared as
    /// text. The token goes with the request, so a link anywhere but the same list on the same
    /// vault, over https on port 443, gets no next page.
    /// </summary>
    public static string? VaultNextPage(string next, string vault, string path)
    {
        if (!Uri.TryCreate(next, UriKind.Absolute, out var url)) return null;
        var host = vault["https://".Length..];
        var sameList = url.Scheme == "https"
            && url.UserInfo.Length == 0
            && url.Host.Equals(host, StringComparison.OrdinalIgnoreCase)
            && url.Port == 443
            && url.AbsolutePath.TrimEnd('/').Equals($"/{path}", StringComparison.OrdinalIgnoreCase)
            && url.Fragment.Length == 0;
        if (!sameList) return null;
        var query = url.Query.TrimStart('?');
        var hasVersion = query.Split('&').Any(p => p.StartsWith("api-version=", StringComparison.OrdinalIgnoreCase));
        if (!hasVersion) query = query.Length == 0 ? $"api-version={VaultApi}" : $"{query}&api-version={VaultApi}";
        return $"{vault}/{path}?{query}";
    }

    public static void ReadVaultPage(JsonNode? page, string vault, string what, VaultScan scan, string tenantId, DateTime now)
    {
        var (path, kind) = what switch
        {
            "Secret" => ("secrets", "secret"),
            "Certificate" => ("certificates", "certificate"),
            _ => ("keys", "key"),
        };
        foreach (var item in page.P("value").Items())
        {
            // A certificate keeps a "managed" secret and key of the same name: count the certificate once.
            if (item.P("managed").Bool() == true) continue;
            var attributes = item.P("attributes");
            var enabled = attributes.P("enabled").Bool() != false;
            var id = item.P("id").Str() ?? item.P("kid").Str() ?? "";
            var name = id.TrimEnd('/');
            name = name[(name.LastIndexOf('/') + 1)..];
            DateTime? expires = attributes.P("exp").Long() is { } exp ? DateTimeOffset.FromUnixTimeSeconds(exp).UtcDateTime : null;

            if (ValidItemName(name))
            {
                var uri = $"{vault}/{path}/{name}";
                DateTime? updated = attributes.P("updated").Long() is { } u ? DateTimeOffset.FromUnixTimeSeconds(u).UtcDateTime : null;
                Level? expiryLevel = expires is { } e
                    ? e <= now ? Level.Error : e - now <= TimeSpan.FromDays(30) ? Level.Warning : Level.Ok
                    : null;
                var tags = item.P("tags") is JsonObject t
                    ? t.Take(20).Select(kv => Clip($"{kv.Key}: {kv.Value.Str() ?? ""}", 100)).ToList()
                    : [];
                scan.All.Add(new VaultItem(
                    name, kind, uri, enabled,
                    expires is null ? null : Fmt.Day(expires.Value), expiryLevel,
                    updated is null ? null : Fmt.Day(updated.Value),
                    item.P("contentType").Str() is { } contentType ? Clip(contentType, 100) : null,
                    tags, VaultItemUrl(tenantId, kind, uri)));
            }
            if (!enabled) continue;
            if (expires is { } date) scan.Items.Add(new Credential(name, what, what, date));
            else scan.Undated++;
        }
    }

    private static string Clip(string s, int max) => s.Length > max ? s[..max] : s;

    /// <summary>Adds a vault's expiry findings to its card (built from Resource Health beforehand).</summary>
    public static void ApplyVault(Resource res, VaultRead read, DateTime now, DayBand days)
    {
        if (read.Scan is { } scan)
        {
            res.VaultItems = scan.All
                .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ThenBy(i => i.Kind, StringComparer.Ordinal).ToList();
            var report = Checks.Expiries(scan.Items, now, false, $"In {res.Name}.", days);
            ApplyReport(res, report, scan.Items.Count + scan.Undated, scan.Undated, "items", now);
            return;
        }
        res.Note = VaultErrorNote(read.Error);
        if (res.Issues.Count == 0) res.StatusText = "Can’t read expiry dates";
    }

    public static string VaultErrorNote(AzureException? e) => e switch
    {
        { Status: 403 } when e.Code.Contains("Firewall", StringComparison.OrdinalIgnoreCase) =>
            "The vault’s firewall doesn’t allow this computer, so its expiry dates weren’t read.",
        { Status: 403 } =>
            "Your account can’t list this vault’s contents, so its expiry dates weren’t read. The Key Vault Reader role is enough, and it can’t see secret values.",
        { Status: 401 } => "Azure didn’t accept the sign-in for this vault. Run “az login” again.",
        { IsNetwork: true } => "Couldn’t reach this vault. It may only be reachable from a private network.",
        _ => "Couldn’t read this vault’s expiry dates.",
    };

    // ---------- App registrations (Microsoft Graph) ----------

    /// <summary>Only the name, date and key id are kept; the rest (including a client secret's "hint") is never copied.</summary>
    private static Credential? ParseCredential(JsonNode? c, string what, string family)
    {
        if (Fmt.ParseUtc(c.P("endDateTime").Str()) is not { } expires) return null;
        var name = c.P("displayName").Str();
        if (name is null)
        {
            var keyId = c.P("keyId").Str() ?? "";
            name = $"unnamed {keyId[..Math.Min(8, keyId.Length)]}".Trim();
        }
        return new Credential(name, what, family, expires);
    }

    public static AppRegistration? ParseApp(JsonNode? app)
    {
        if (app.P("@odata.type").Str() != "#microsoft.graph.application") return null;
        var appId = app.P("appId").Str();
        if (!Guard.IsGuid(appId)) return null;
        var passwords = app.P("passwordCredentials").Items().ToList();
        var keys = app.P("keyCredentials").Items().ToList();
        var credentials = passwords.Select(c => ParseCredential(c, "Client secret", "password"))
            .Concat(keys.Select(c => ParseCredential(c, "Certificate", "key")))
            .Where(c => c is not null).Select(c => c!).ToList();
        if (credentials.Count == 0) return null; // nothing that can expire
        return new AppRegistration(appId!, app.P("displayName").Str() ?? appId!, credentials, passwords.Count, keys.Count);
    }

    /// <summary>App registrations the signed-in person owns. Their own login decides which those are.</summary>
    public static async Task<List<AppRegistration>> OwnedAppsAsync(IAzureClient graph, CancellationToken ct)
    {
        var apps = new List<AppRegistration>();
        var url = $"{Graph}/me/ownedObjects?$top=100";
        for (var i = 0; i < MaxPages; i++)
        {
            var page = await graph.GetUrlAsync(url, ct);
            apps.AddRange(page.P("value").Items().Select(ParseApp).Where(a => a is not null).Select(a => a!));
            if (page.P("@odata.nextLink").Str() is { } next && next.StartsWith("https://graph.microsoft.com/", StringComparison.Ordinal)) url = next;
            else break;
        }
        return apps.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static Resource AppResource(AppRegistration app, string tenantId, DateTime now, DayBand days)
    {
        var report = Checks.Expiries(app.Credentials, now, true,
            "There’s no newer one on this app registration yet. Add one, and update whatever signs in with it.", days);
        static string Count(int n, string one, string many) => n == 1 ? $"1 {one}" : $"{n} {many}";
        var parts = new List<string>();
        if (app.Secrets > 0) parts.Add(Count(app.Secrets, "client secret", "client secrets"));
        if (app.Certificates > 0) parts.Add(Count(app.Certificates, "certificate", "certificates"));
        var id = $"/applications/{app.AppId}";

        var res = new Resource
        {
            Id = id,
            Name = app.Name,
            Kind = ResourceKind.AppRegistration,
            TypeLabel = ResourceKind.AppRegistration.Label(),
            Subtitle = $"App Registration · {string.Join(", ", parts)}",
            Level = Level.Ok,
            Facts =
            [
                new Fact("Application (client) ID", app.AppId),
                new Fact("Credentials", string.Join(", ", parts)),
                new Fact("Directory", "Entra ID"),
            ],
            Links = Links.All(tenantId, id, null, LinkKind.Credentials),
        };
        var nothingValid = report.Next is null && report.Later == 0;
        ApplyReport(res, report, app.Credentials.Count, 0, "credentials", now);
        if (res.Issues.Count == 0 && nothingValid) res.StatusText = "Every credential expired over 30 days ago";
        return res;
    }

    /// <summary>Shared by vaults and app registrations: issues, the expiry list, card numbers and the status line.</summary>
    private static void ApplyReport(Resource res, ExpiryReport report, int total, int undated, string noun, DateTime now)
    {
        res.Issues = Checks.Rank(res.Issues.Concat(report.Issues));
        res.Level = Checks.Overall(res.Issues);

        var nextText = report.Next is { } next ? Fmt.Day(next) : null;
        res.StatusText = Checks.StatusText(res.Issues, nextText is null ? "All good" : $"All good · next expiry {nextText}");

        var nextLevel = report.Next is { } n
            ? (n - now).Days <= 7 ? Level.Error : (n - now).Days <= 30 ? Level.Warning : Level.Ok
            : Level.Ok;
        res.Stats = [new Stat(Fmt.Capitalise(noun), total.ToString(), Level.Ok), new Stat("Next expiry", nextText ?? "—", nextLevel)];

        var summary = new List<string>();
        if (report.Later > 0) summary.Add($"{report.Later} more expire after 90 days");
        if (undated == 1) summary.Add("1 has no expiry date");
        else if (undated > 1) summary.Add($"{undated} have no expiry date");
        res.ExpirySummary = summary.Count == 0 ? null : string.Join(" · ", summary);
        res.Expiries = report.Listed;
    }
}
