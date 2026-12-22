// Every health rule and threshold, with no Azure account needed.

using Vigil.Api;
using Vigil.Api.Azure;

namespace Vigil.Tests;

public static class ChecksTests
{
    private static readonly DayBand Days = Limits.Default.Expiry;

    private static DateTime At(int y, int m, int d) => new(y, m, d, 12, 0, 0, DateTimeKind.Utc);

    public static void CertificateThresholds()
    {
        var now = At(2026, 11, 30);
        Check.Null(Checks.Certificate("*.example.org", 2, At(2027, 1, 15), now, Days));
        var warn = Check.NotNull(Checks.Certificate("*.example.org", 2, At(2026, 12, 9), now, Days));
        Check.Equal(Level.Warning, warn.Level);
        Check.Equal("Certificate expires in 9 days", warn.Title);
        Check.Equal("*.example.org on 2 custom domains, expires 9 Dec 2026.", warn.Detail);
        Check.Equal(Level.Error, Checks.Certificate("x", 1, At(2026, 12, 5), now, Days)!.Level);
        Check.Equal("Certificate expires tomorrow", Checks.Certificate("x", 1, At(2026, 12, 1), now, Days)!.Title);
        var expired = Check.NotNull(Checks.Certificate("x", 0, At(2026, 11, 1), now, Days));
        Check.Equal("Certificate has expired", expired.Title);
        Check.True(expired.Detail.Contains("not bound to any domain"));
    }

    public static void RuntimeEndOfLife()
    {
        var today = new DateOnly(2026, 11, 30);
        Check.Equal(".NET 8 support ended 10 Nov 2026", Checks.Runtime(".NET 8", new DateOnly(2026, 11, 10), today)!.Title);
        Check.Equal("Node 20 LTS support ends 1 Feb 2027", Checks.Runtime("Node 20 LTS", new DateOnly(2027, 2, 1), today)!.Title);
        Check.Null(Checks.Runtime(".NET 10", new DateOnly(2028, 11, 14), today));
        Check.Null(Checks.Runtime("PHP 8.4", null, today));
    }

    public static void SiteSettingsReportIssuesAndPasses()
    {
        var (issues, passed) = Checks.Settings(new SiteSettings(true, "AllAllowed", "1.0", false));
        Check.Equal([IssueKind.FtpOn, IssueKind.OldTls], issues.Select(i => i.Kind));
        Check.Equal("Minimum TLS is 1.0", issues[1].Title);
        Check.Equal(["HTTPS only", "Remote debugging off"], passed);

        (issues, passed) = Checks.Settings(new SiteSettings(false, "FtpsOnly", "1.2", true));
        Check.Equal(2, issues.Count);
        Check.Equal(["FTPS only", "TLS 1.2 or later"], passed);

        // What couldn't be read is neither a pass nor a fail.
        (issues, passed) = Checks.Settings(new SiteSettings());
        Check.True(issues.Count == 0 && passed.Count == 0);
    }

    public static void UsageAndErrors()
    {
        var d = Limits.Default;
        Check.Equal(Level.Ok, Checks.UsageLevel(79.9, d.Cpu));
        Check.Equal(Level.Warning, Checks.UsageLevel(80.0, d.Cpu));
        Check.Equal(Level.Error, Checks.UsageLevel(93.0, d.Cpu));
        Check.Null(Checks.Usage(IssueKind.Memory, "Memory 50%", 50, "", d.Memory));
        Check.Null(Checks.ErrorSpike(99, d.Errors));
        var spike = Check.NotNull(Checks.ErrorSpike(1284, d.Errors));
        Check.Equal("1,284 server errors in 24 h", spike.Title);
        Check.Equal(Level.Warning, spike.Level);
        Check.Equal("0", Fmt.Count(0));
        Check.Equal("999", Fmt.Count(999));
        Check.Equal("1,000,000", Fmt.Count(1_000_000));
    }

    public static void AvailabilityAndPlans()
    {
        Check.Equal(Level.Error, Checks.Availability("Unavailable", "")!.Level);
        Check.Equal("Slow responses", Checks.Availability("Degraded", "Slow responses")!.Detail);
        Check.Null(Checks.Availability("Available", ""));
        Check.NotNull(Checks.EmptyPlan("P1v3", "PremiumV3", 0));
        Check.Null(Checks.EmptyPlan("Y1", "Dynamic", 0));
        Check.Null(Checks.EmptyPlan("P1v3", "PremiumV3", 3));
        Check.Null(Checks.EmptyPlan("P1v3", "PremiumV3", null));
    }

    private static Credential Cred(string name, string family, DateTime expires) => new(name, "Secret", family, expires);

    public static void ExpiryThresholds()
    {
        var now = At(2026, 11, 30);
        var r = Checks.Expiries(
        [
            Cred("soon", "s", At(2026, 12, 4)),     // 4 days: urgent
            Cred("month", "s", At(2026, 12, 20)),   // 20 days: attention
            Cred("quarter", "s", At(2027, 2, 1)),   // 63 days: listed, fine
            Cred("year", "s", At(2027, 11, 30)),    // not listed
            Cred("recent", "s", At(2026, 11, 20)),  // expired 10 days ago: urgent
            Cred("old", "s", At(2026, 6, 1)),       // expired months ago: stale
        ], now, false, "In kv-test.", Days);

        Check.Equal(
            ["Secret “recent” expired 10 days ago|Error", "Secret “soon” expires in 4 days|Error", "Secret “month” expires in 20 days|Warning"],
            r.Issues.Select(i => $"{i.Title}|{i.Level}"));
        Check.Equal("In kv-test. Expiry date: 20 Nov 2026.", r.Issues[0].Detail);
        Check.Equal(["old|Stale", "recent|Expired", "soon|Soon", "month|Soon", "quarter|Later"], r.Listed.Select(e => $"{e.Name}|{e.State}"));
        Check.Equal(1, r.Later);
        Check.Equal(At(2026, 12, 4), r.Next);
    }

    public static void ANewerCredentialMeansRotationNotAProblem()
    {
        var now = At(2026, 11, 30);
        Credential[] items = [Cred("old", "password", At(2026, 12, 5)), Cred("new", "password", At(2028, 1, 1)), Cred("cert", "key", At(2026, 12, 10))];
        var r = Checks.Expiries(items, now, true, "", Days);
        // The expiring secret has a replacement; the certificate (another family) doesn't.
        Check.Equal(1, r.Issues.Count);
        Check.True(r.Issues[0].Title.Contains("“cert”"));
        Check.Equal(ExpiryState.Replaced, r.Listed.First(e => e.Name == "old").State);
        // Without replacement awareness (Key Vault), both expiring items count.
        Check.Equal(2, Checks.Expiries(items, now, false, "", Days).Issues.Count);
    }

    public static void YourOwnLimitsChangeWhatCounts()
    {
        var half = new Band(50, 70);
        Check.Equal(Level.Warning, Checks.UsageLevel(55, half));
        Check.Equal(Level.Error, Checks.UsageLevel(70, half));
        var strict = new ErrorBand(10, 50);
        Check.Null(Checks.ErrorSpike(9, strict));
        Check.Equal(Level.Warning, Checks.ErrorSpike(12, strict)!.Level);
        Check.Equal(Level.Error, Checks.ErrorSpike(50, strict)!.Level);
        var now = At(2026, 11, 30);
        var early = new DayBand(60, 14);
        Check.Equal(Level.Warning, Checks.Certificate("x", 1, At(2027, 1, 20), now, early)!.Level);
        Check.Equal(Level.Error, Checks.Certificate("x", 1, At(2026, 12, 10), now, early)!.Level);
        Check.Equal(1, Checks.Expiries([Cred("in45", "s", At(2027, 1, 14))], now, false, "", early).Issues.Count);
        Check.Equal(0, Checks.Expiries([Cred("in45", "s", At(2027, 1, 14))], now, false, "", Days).Issues.Count);
    }

    public static void RankingAndStatusLine()
    {
        var ranked = Checks.Rank(
        [
            new Issue(IssueKind.FtpOn, Level.Warning, "FTP", ""),
            new Issue(IssueKind.Down, Level.Error, "Down", ""),
            new Issue(IssueKind.CertExpiring, Level.Warning, "Cert", ""),
        ]);
        Check.Equal(["Down", "Cert", "FTP"], ranked.Select(i => i.Title));
        Check.Equal(Level.Error, Checks.Overall(ranked));
        Check.Equal("Down · +2 more", Checks.StatusText(ranked, "All good"));
        Check.Equal("All good", Checks.StatusText([], "All good"));
        Check.Equal(Level.Ok, Checks.Overall([]));
    }
}

public static class LimitsTests
{
    public static void ValuesAreTidiedBeforeTheyAreSaved()
    {
        // Urgent is never easier to reach than needs-attention, and everything stays in range.
        Check.Equal(new Band(70, 90), LimitRules.Clean(new Band(90, 70)));
        Check.Equal(new Band(1, 100), LimitRules.Clean(new Band(-5, 250)));
        Check.Equal(new Band(1, 1), LimitRules.Clean(new Band(double.NaN, double.NaN)));
        Check.Equal(new ErrorBand(50, 200), LimitRules.Clean(new ErrorBand(200, 50)));
        Check.Equal(new ErrorBand(100), LimitRules.Clean(new ErrorBand(100.4)));
        Check.Equal(new DayBand(30, 7), LimitRules.Clean(new DayBand(7, 30)));
        Check.Equal(new DayBand(90, 1), LimitRules.Clean(new DayBand(400, 0)));
    }

    public static void AResourceUsesItsOwnLimitsWhereItHasThem()
    {
        var set = new LimitSet();
        set.Resources["/subscriptions/s/x"] = new Overrides(Cpu: new Band(50, 75));
        var own = set.For("/Subscriptions/S/X");
        Check.Equal(new Band(50, 75), own.Cpu);
        Check.Equal(new Band(80, 90), own.Memory);
        Check.Equal(Limits.Default, set.For("/subscriptions/s/other"));
    }

    public static void TheStoreSavesAndReloads()
    {
        var path = Path.Combine(Path.GetTempPath(), $"vigil-limits-{Guid.NewGuid():N}.json");
        try
        {
            var store = new LimitStore(path);
            store.SetDefaults(Limits.Default with { Cpu = new Band(60, 85) });
            Check.NotNull(store.SetResource("/subscriptions/s/resourceGroups/rg/providers/Microsoft.Web/serverfarms/asp", new Overrides(Memory: new Band(40, 50))));
            Check.Null(store.SetResource("not an id", new Overrides(Cpu: new Band(1, 2))));

            var again = new LimitStore(path).All();
            Check.Equal(new Band(60, 85), again.Defaults.Cpu);
            Check.Equal(new Band(40, 50), again.Resources.Single().Value.Memory);
            // Clearing a resource's limits drops its entry.
            Check.Equal(0, store.SetResource("/subscriptions/s/resourceGroups/rg/providers/Microsoft.Web/serverfarms/asp", null)!.Resources.Count);
        }
        finally
        {
            File.Delete(path);
        }
    }
}

public static class StacksTests
{
    public static void ReadsEndOfLifeDatesWhereverTheyAreNested()
    {
        var table = StackTable.FromJson(J.Parse("""
            { "value": [ { "properties": { "majorVersions": [ { "minorVersions": [ { "stackSettings": {
                "linuxRuntimeSettings": { "runtimeVersion": "DOTNETCORE|8.0", "endOfLifeDate": "2026-11-10T00:00:00Z" },
                "windowsRuntimeSettings": { "runtimeVersion": "v8.0", "endOfLifeDate": "2026-11-10T00:00:00Z" } } } ] } ] } } ] }
            """));
        Check.Equal(new DateOnly(2026, 11, 10), table.EndOfLife("dotnetcore|8.0"));
        Check.Equal(new DateOnly(2026, 11, 10), table.EndOfLife("v8.0"));
        Check.Null(table.EndOfLife("NODE|22-lts"));
        Check.True(StackTable.FromJson(null).IsEmpty);
    }

    public static void NamesRuntimes()
    {
        Check.Equal(".NET 8", StackTable.RuntimeLabel("DOTNETCORE|8.0"));
        Check.Equal("Node 22 LTS", StackTable.RuntimeLabel("NODE|22-lts"));
        Check.Equal("Python 3.12", StackTable.RuntimeLabel("PYTHON|3.12"));
        Check.Equal("Java 17", StackTable.RuntimeLabel("JAVA|17-java17"));
        Check.Equal("Container", StackTable.RuntimeLabel("DOCKER|mcr.microsoft.com/x:1"));
        Check.Equal(".NET 8", StackTable.RuntimeLabel("v8.0"));
        Check.Equal("DOTNETCORE|10.0", StackTable.SiteRuntime(" DOTNETCORE|10.0 ", "v4.0"));
        Check.Equal("v8.0", StackTable.SiteRuntime("", "v8.0"));
        // .NET Framework 4.x is supported for as long as Windows is.
        Check.Null(StackTable.SiteRuntime(null, "v4.0"));
        Check.Null(StackTable.SiteRuntime(null, null));
    }
}

public static class ActionsTests
{
    private const string Site = "/subscriptions/11111111-0000-0000-0000-000000000001/resourceGroups/rg/providers/Microsoft.Web/sites/app";

    public static void OnlySiteAndSlotIdsCanBeActedOn()
    {
        Check.True(SiteActions.IsSiteId(Site));
        Check.True(SiteActions.IsSiteId(Site + "/slots/staging"));
        Check.False(SiteActions.IsSiteId(Site + "/config/web"));
        Check.False(SiteActions.IsSiteId(Site + "/slots/staging/extra"));
        Check.False(SiteActions.IsSiteId(Site + "/slots/.."));
        Check.False(SiteActions.IsSiteId(Site.Replace("Microsoft.Web/sites", "Microsoft.Web/serverfarms")));
        Check.False(SiteActions.IsSiteId(Site + "?api-version=1"));
        Check.False(SiteActions.IsSiteId("https://evil.example.com" + Site));
    }

    public static void AStoppedSiteCanOnlyBeStarted()
    {
        Check.Equal([SiteAction.Start], SiteActions.Available("Stopped"));
        Check.Equal([SiteAction.Restart, SiteAction.Stop], SiteActions.Available("Running"));
        Check.Equal([SiteAction.Restart, SiteAction.Stop], SiteActions.Available(null));
    }
}

public static class LinksTests
{
    private const string Tenant = "00000000-0000-0000-0000-0000000000a1";
    private const string Site = "/subscriptions/11111111-0000-0000-0000-000000000001/resourceGroups/rg-sample/providers/Microsoft.Web/sites/tuition-api";

    public static void BuildsPortalPages()
    {
        Check.Equal($"https://portal.azure.com/#@{Tenant}/resource{Site}/troubleshoot", Links.For(LinkKind.Diagnose, Tenant, Site)!.Url);
        Check.Equal($"https://portal.azure.com/#@{Tenant}/resource{Site}/overview", Links.For(LinkKind.Portal, Tenant, Site)!.Url);
        Check.Equal("https://tuition-api.azurewebsites.net", Links.For(LinkKind.Site, Tenant, Site, "tuition-api.azurewebsites.net")!.Url);
        Check.True(Links.For(LinkKind.Credentials, Tenant, "/applications/0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0")!.Url.EndsWith("/Credentials/appId/0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0"));
    }

    public static void OnlyCheckedIdsAndHostsGetALink()
    {
        Check.Null(Links.For(LinkKind.Portal, Tenant, "/subscriptions/x/../../y"));
        Check.Null(Links.For(LinkKind.Portal, Tenant, "https://evil.example.com/"));
        Check.Null(Links.For(LinkKind.Portal, "x/../y", Site));
        Check.Null(Links.For(LinkKind.Site, Tenant, Site, "evil.example.com/path?x=1"));
        Check.Null(Links.For(LinkKind.Site, Tenant, Site, "javascript:alert(1)"));
        Check.Null(Links.For(LinkKind.Credentials, Tenant, "/applications/not-a-guid"));
    }
}
