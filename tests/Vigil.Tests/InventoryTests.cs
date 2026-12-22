// Building cards from what a check read, re-scoring with new limits, the demo data, and
// which problems count as new.

using Vigil.Api;
using Vigil.Api.Azure;
using Vigil.Api.Demo;

namespace Vigil.Tests;

public static class InventoryTests
{
    private const string Sub = "11111111-0000-0000-0000-000000000001";
    private const string Tenant = "00000000-0000-0000-0000-0000000000a1";

    public static void CountsOnlyLiveSslBindings()
    {
        var bound = Inventory.BoundThumbprints(J.Parse("""
            [ { "name": "app.azurewebsites.net", "sslState": "Disabled", "thumbprint": null },
              { "name": "a.example.org", "sslState": "SniEnabled", "thumbprint": "ab12" },
              { "name": "b.example.org", "sslState": "SniEnabled", "thumbprint": "AB12" },
              { "name": "c.example.org", "sslState": "IpBasedEnabled", "thumbprint": "CD34" },
              { "name": "d.example.org", "sslState": "Disabled", "thumbprint": "EF56" },
              "not an object" ]
            """));
        Check.Equal(2, bound["AB12"]);
        Check.Equal(1, bound["CD34"]);
        Check.False(bound.ContainsKey("EF56"));
        Check.Equal(0, Inventory.BoundThumbprints(null).Count);
        Check.Equal(0, Inventory.BoundThumbprints(J.Parse("\"odd\"")).Count);
    }

    public static void MapsHealthStatusIdsBackToResources() =>
        Check.Equal(
            "/subscriptions/s/resourcegroups/rg/providers/microsoft.web/sites/app",
            Inventory.ResourceOfStatus("/subscriptions/S/resourceGroups/RG/providers/Microsoft.Web/sites/app/providers/Microsoft.ResourceHealth/availabilityStatuses/current"));

    public static void NamesRegions()
    {
        Check.Equal("Canada Central", Inventory.Region("canadacentral"));
        Check.Equal("East US 2", Inventory.Region("eastus2"));
        Check.Equal("UK South", Inventory.Region("uksouth"));
        Check.Equal("West Europe", Inventory.Region("westeurope"));
    }

    public static void ReadsResourceGraphRowsWithGaps()
    {
        var row = Check.NotNull(Row.From(J.Parse("""
            { "id": "/subscriptions/s/resourceGroups/rg/providers/Microsoft.Web/sites/app", "name": "app", "type": "Microsoft.Web/sites",
              "kind": "app,linux", "location": "canadacentral", "resourceGroup": "rg", "subscriptionId": "s", "skuName": "", "state": "Running",
              "httpsOnly": 1, "sslStates": [ { "name": "app.azurewebsites.net", "sslState": "Disabled" } ], "thumbprint": "",
              "numberOfSites": null, "vCores": null, "storageSizeInGB": null }
            """)));
        Check.Equal("microsoft.web/sites", row.Type);
        Check.Null(row.SkuName);
        Check.Null(row.Thumbprint);
        // Resource Graph's tobool() comes back as 1/0.
        Check.Equal(true, row.HttpsOnly);
        Check.NotNull(row.SslStates);
        Check.Null(Row.From(J.Parse("""{ "name": "no id" }""")));
    }

    private static Row MakeRow(string name, string type, string group, string provider) => new()
    {
        Id = $"/subscriptions/{Sub}/resourceGroups/{group}/providers/{provider}/{name}",
        Name = name, Type = type, Location = "canadacentral", ResourceGroup = group, SubscriptionId = Sub,
        SkuName = "P1v3", SkuTier = "PremiumV3", NumberOfSites = 2, State = "Running",
    };

    private static Raw MakeRaw(List<Row> rows, List<Row> other, IEnumerable<Row> included, double cpu)
    {
        var extras = new Dictionary<string, Extra>();
        if (rows.FirstOrDefault(r => r.Type == "microsoft.web/serverfarms") is { } plan)
        {
            extras[plan.Key] = new Extra(null, [new Series("CpuPercentage", [new MetricPoint(null, cpu)]), new Series("MemoryPercentage", [new MetricPoint(null, 20)])]);
        }
        return new Raw
        {
            TenantId = Tenant, CheckedAt = DateTime.UtcNow, SubscriptionCount = 1,
            SubscriptionNames = new Dictionary<string, string> { [Sub] = "Sample" },
            Rows = rows, Other = other, Included = included.Select(r => r.Key).ToHashSet(), Extras = extras,
            VaultSignedIn = true, Apps = (new List<AppRegistration>(), null),
        };
    }

    public static void RescoringUsesYourLimitsWithoutReadingAgain()
    {
        var plan = MakeRow("asp", "microsoft.web/serverfarms", "rg", "Microsoft.Web/serverfarms");
        var raw = MakeRaw([plan], [], [plan], 60);
        static Resource Card(Snapshot s) => s.Resources.Single(r => r.Kind == ResourceKind.AppServicePlan);

        // 60% is fine by default…
        var before = Card(Inventory.Build(raw, new LimitSet()));
        Check.Equal(Level.Ok, before.Level);
        Check.Equal(Level.Ok, before.Rings[0].Level);
        Check.Equal("All good · 2 apps", before.StatusText);
        // …but needs attention once this plan's own limit is 50%.
        var own = new LimitSet();
        own.Resources[plan.Key] = new Overrides(Cpu: new Band(50, 75));
        var after = Card(Inventory.Build(raw, own));
        Check.Equal(Level.Warning, after.Level);
        Check.Equal(IssueKind.Cpu, after.Issues[0].Kind);
        Check.Equal("CPU 60% across 2 apps", after.Issues[0].Title);
        Check.Equal(Level.Warning, after.Rings[0].Level);
        // A lower default does the same for every plan.
        var lower = new LimitSet { Defaults = Limits.Default with { Cpu = new Band(40, 55) } };
        Check.Equal(Level.Error, Card(Inventory.Build(raw, lower)).Level);
    }

    public static void OnlyWatchedResourcesGetCardsAndOtherTypesGetABasicOne()
    {
        var watched = MakeRow("asp", "microsoft.web/serverfarms", "rg-watched", "Microsoft.Web/serverfarms");
        var elsewhere = MakeRow("la-elsewhere", "microsoft.logic/workflows", "rg-other", "Microsoft.Logic/workflows");
        var storage = MakeRow("stwatched", "microsoft.storage/storageaccounts", "rg-watched", "Microsoft.Storage/storageAccounts");
        var snapshot = Inventory.Build(MakeRaw([watched, elsewhere], [storage], [watched], 10), new LimitSet());

        Check.Equal(["asp", "stwatched"], snapshot.Resources.Select(r => r.Name));
        var other = snapshot.Resources.Single(r => r.Kind == ResourceKind.Other);
        Check.Equal("Storage account", other.TypeLabel);
        Check.Equal("Storage account · P1v3", other.Subtitle);
        Check.Equal("No Resource Health data from Azure", other.StatusText);
        Check.Equal("microsoft.storage/storageaccounts", other.Facts[0].Value);
        Check.Equal([LinkKind.Portal, LinkKind.Diagnose], other.Links.Select(l => l.Kind));
    }
}

/// <summary>The demo's made-up Azure goes through the real card builder, so it doubles as an end-to-end test.</summary>
public static class DemoTests
{
    private static Snapshot Build(Watch? watch = null, LimitSet? limits = null) =>
        Inventory.Build(new DemoAzure().Read(watch ?? new Watch(), new DateTime(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc)), limits ?? new LimitSet());

    private static Resource Card(Snapshot s, string name) => s.Resources.Single(r => r.Name == name);

    public static void ADownAppShowsItsProblemsWorstFirst()
    {
        var card = Card(Build(), "payment-api");
        Check.Equal(Level.Error, card.Level);
        Check.Equal([IssueKind.Down, IssueKind.ErrorSpike], card.Issues.Select(i => i.Kind));
        Check.Equal("Down · +1 more", card.StatusText);
        Check.Equal("App Service · .NET 8", card.Subtitle);
        Check.Equal(24, card.Hourly.Count);
        Check.Equal([SiteAction.Restart, SiteAction.Stop], card.Actions);
        Check.Equal("payment-api", card.Logs!.Role);
        Check.Equal([LinkKind.Site, LinkKind.LogStream, LinkKind.Portal, LinkKind.Diagnose], card.Links.Select(l => l.Kind));
        Check.Equal("Plan", card.Facts[0].Label);
        Check.Equal("asp-payments-prod · P1v3", card.Facts[0].Value);
    }

    public static void ARuntimePastItsSupportIsAMinorNoteNotAProblem()
    {
        var s = Build();
        Check.Equal([".NET 8 support ended 10 Nov 2026"], Card(s, "payment-api").Notices.Select(n => n.Title));
        // On its own it leaves the card fine, and out of Needs Attention.
        var func = Card(s, "orders-func");
        Check.Equal(Level.Ok, func.Level);
        Check.Equal("All good", func.StatusText);
        Check.Equal(0, func.Issues.Count);
        Check.Equal(1, func.Notices.Count);
        Check.True(func.Notices[0].Title.StartsWith("Node 20 LTS support ends"));
        Check.False(func.Passed.Contains("Supported runtime"));
        Check.Equal(0, Card(s, "tuition-api").Notices.Count);
    }

    public static void RiskySettingsAreFlaggedAndGoodOnesListed()
    {
        var s = Build();
        Check.Equal([IssueKind.HttpsOff, IssueKind.FtpOn, IssueKind.OldTls], Card(s, "docs-web").Issues.Select(i => i.Kind));
        Check.Equal([IssueKind.RemoteDebugging], Card(s, "tuition-api-dev").Issues.Select(i => i.Kind));
        Check.True(Card(s, "tuition-api").Passed.Contains("Supported runtime"));
        Check.True(Card(s, "tuition-api").Passed.Contains("Health check path"));
        Check.Equal(ResourceKind.FunctionApp, Card(s, "orders-func").Kind);
        Check.Equal(ResourceKind.LogicApp, Card(s, "la-claims-standard").Kind);
    }

    public static void ACertificateBelongsToTheSiteThatBindsIt()
    {
        var s = Build();
        var site = Card(s, "tuition-api");
        Check.Equal("Certificate expires in 9 days", site.Issues.Single(i => i.Kind == IssueKind.CertExpiring).Title);
        // The copy left behind after a renewal raises no alarm: it gets a quiet card of its own.
        var old = Card(s, "wildcard-example-org-2025");
        Check.Equal(ResourceKind.Certificate, old.Kind);
        Check.Equal(Level.Ok, old.Level);
        Check.True(old.StatusText.StartsWith("Not in use · expired"));
        Check.False(s.Resources.Any(r => r.Name == "wildcard-example-org"));
        // Its slot is listed inside the site, and inside the site's plan.
        Check.Equal(["staging"], site.Targets.Select(t => t.Slot));
        Check.Equal(["payment-api|", "tuition-api|", "tuition-api|staging"], Card(s, "asp-payments-prod").Targets.Select(t => $"{t.SiteName}|{t.Slot}"));
    }

    public static void PlansAndManagedInstancesAreScoredOnUsage()
    {
        var s = Build();
        var plan = Card(s, "asp-payments-prod");
        Check.Equal("CPU 86% across 2 apps", plan.StatusText);
        Check.Equal(["CPU|86|Warning", "Memory|72|Ok"], plan.Rings.Select(r => $"{r.Label}|{r.Percent}|{r.Level}"));
        Check.Equal("No apps on this plan", Card(s, "asp-legacy-empty").StatusText);
        var sql = Card(s, "sqlmi-prod");
        Check.Equal(Level.Error, sql.Level);
        Check.Equal("Storage 91% of 512 GB", sql.StatusText);
        Check.Equal("466 GB of 512 GB", sql.Rings[0].Detail);
        Check.Equal(["cpu", "storage"], sql.LimitKinds);
    }

    public static void DatabasesAreScoredOnCpuMemoryAndStorage()
    {
        var s = Build();
        var sql = Card(s, "orders-db");
        Check.Equal(ResourceKind.Database, sql.Kind);
        Check.Equal("SQL Database · sql-sample-prod · S3", sql.Subtitle);
        Check.Equal(Level.Error, sql.Level);
        Check.Equal("CPU 92%", sql.StatusText);
        Check.Equal(["CPU|92|Error", "Storage|61|Ok"], sql.Rings.Select(r => $"{r.Label}|{r.Percent}|{r.Level}"));
        Check.Equal("94%", sql.Facts.Single(f => f.Label == "DTU used").Value);
        Check.Equal(["cpu", "storage"], sql.LimitKinds);

        // A paused serverless database is fine, and says so.
        var paused = Card(s, "reporting-db");
        Check.Equal(Level.Ok, paused.Level);
        Check.Equal("Paused", paused.StatusText);
        Check.False(s.Notes.Any(n => n.Contains("couldn’t be read")));

        var postgres = Card(s, "psql-catalogue");
        Check.Equal("PostgreSQL · Standard_D4ds_v5", postgres.Subtitle);
        Check.Equal("Memory 84%", postgres.StatusText);
        Check.Equal(["CPU", "Memory", "Storage"], postgres.Rings.Select(r => r.Label));
        Check.Equal("118", postgres.Facts.Single(f => f.Label == "Active connections").Value);

        // Its own limit decides, as for plans.
        var own = new LimitSet();
        own.Resources[sql.Id.ToLowerInvariant()] = new Overrides(Cpu: new Band(95, 99));
        Check.Equal(Level.Ok, Card(Build(limits: own), "orders-db").Level);
    }

    public static void RedisIsScoredOnMemoryAndOnItsBusiestNumber()
    {
        var redis = Card(Build(), "redis-sessions");
        Check.Equal(ResourceKind.RedisCache, redis.Kind);
        Check.Equal("Redis Cache · Standard", redis.Subtitle);
        // CPU is 41% but server load is 87%: Redis is single-threaded, so load is what counts.
        Check.Equal(Level.Warning, redis.Level);
        Check.Equal("Server load 87%", redis.StatusText);
        Check.Equal(["CPU|41", "Memory|68", "Server load|87"], redis.Rings.Select(r => $"{r.Label}|{r.Percent}"));
        Check.Equal(["342", "5,120"], redis.Stats.Select(x => x.Value));
    }

    public static void ServiceBusShowsItsTrafficAndItsLoad()
    {
        var s = Build();
        var bus = Card(s, "sb-orders");
        Check.Equal(ResourceKind.ServiceBus, bus.Kind);
        Check.Equal("Service Bus · Premium", bus.Subtitle);
        // Memory at 82% and 37 throttled requests both need attention; 2 server errors are under the limit.
        Check.Equal(Level.Warning, bus.Level);
        Check.Equal([IssueKind.Throttled, IssueKind.Memory], bus.Issues.Select(i => i.Kind));
        Check.Equal("37 throttled requests in 24 h · +1 more", bus.StatusText);
        Check.Equal(["CPU|63", "Memory|82"], bus.Rings.Select(r => $"{r.Label}|{r.Percent}"));
        Check.Equal(["Incoming · 24 h", "Outgoing · 24 h", "Waiting now", "Dead-lettered"], bus.Stats.Select(x => x.Label));
        Check.Equal(["1,260", "14"], bus.Stats.Skip(2).Select(x => x.Value));
        Check.Equal(Level.Warning, bus.Stats[3].Level);
        Check.Equal(24, bus.Hourly.Count);
        Check.Equal(2.0, bus.Hourly.Sum(h => h.Errors));
        Check.Equal(["cpu", "memory", "errors"], bus.LimitKinds);

        // Standard namespaces report no CPU or memory: traffic only.
        var dev = Card(s, "sb-dev");
        Check.Equal(Level.Ok, dev.Level);
        Check.Equal(0, dev.Rings.Count);
        Check.Equal(["errors"], dev.LimitKinds);

        // Its own error limit turns two server errors into a problem.
        var own = new LimitSet();
        own.Resources[bus.Id.ToLowerInvariant()] = new Overrides(Errors: new ErrorBand(1, 2));
        Check.True(Card(Build(limits: own), "sb-orders").Issues.Any(i => i.Kind == IssueKind.ErrorSpike && i.Level == Level.Error));
    }

    public static void StorageAccountsShowTheirTrafficAndTheirTables()
    {
        var s = Build();
        var data = Card(s, "stsampledata");
        Check.Equal(ResourceKind.StorageAccount, data.Kind);
        Check.Equal("Storage Account · Standard_GRS", data.Subtitle);
        Check.Equal(Level.Ok, data.Level);
        Check.Equal(["Requests · 24 h", "Table requests · 24 h", "Availability"], data.Stats.Select(x => x.Label));
        Check.Equal("100.0%", data.Stats[2].Value);
        Check.True(double.Parse(data.Stats[0].Value.Replace(",", "")) > double.Parse(data.Stats[1].Value.Replace(",", "")));
        Check.Equal(24, data.Hourly.Count);
        Check.Equal("14", data.Facts.Single(f => f.Label == "Tables").Value);
        Check.Equal("2,840,000", data.Facts.Single(f => f.Label == "Table entities").Value);
        Check.Equal([LinkKind.Metrics, LinkKind.Portal, LinkKind.Diagnose], data.Links.Select(l => l.Kind));

        // Requests that fail pull availability down: below 99% needs attention, below 95% is urgent.
        var backups = Card(s, "stsamplebackups");
        Check.Equal(Level.Warning, backups.Level);
        Check.Equal("Availability 97.4% in 24 h", backups.StatusText);
        Check.Equal(Level.Error, Checks.LowAvailability(94.9)!.Level);
        Check.Null(Checks.LowAvailability(99));
    }

    public static void VaultsListNamesAndDatesAndSayWhenTheyCannotBeRead()
    {
        var s = Build();
        var vault = Card(s, "kv-sample-prod");
        Check.Equal(Level.Error, vault.Level);
        Check.Equal(
            ["Secret “old-api-token” expired 9 days ago", "Secret “payment-gateway-key” expires in 4 days", "Certificate “wildcard-example-org” expires in 9 days", "Secret “smtp-password” expires in 21 days"],
            vault.Issues.Select(i => i.Title));
        Check.Equal("2 more expire after 90 days · 1 has no expiry date", vault.ExpirySummary);
        // Disabled items are listed (marked), but never counted.
        var retired = vault.VaultItems!.Single(i => i.Name == "retired-webhook-secret");
        Check.False(retired.Enabled);
        Check.Equal("https://kv-sample-prod.vault.azure.net/secrets/retired-webhook-secret", retired.Uri);
        Check.True(retired.PortalUrl!.Contains("/Secret/https://kv-sample-prod.vault.azure.net/secrets/"));
        var locked = Card(s, "kv-payments-locked");
        Check.Equal("Can’t read expiry dates", locked.StatusText);
        Check.True(locked.Note!.Contains("firewall"));
        Check.Null(locked.VaultItems);
    }

    public static void AppRegistrationsBelongToTheTenantNotASubscription()
    {
        var s = Build();
        Check.Equal(Level.Warning, Card(s, "Tuition API").Level);
        Check.Equal("", Card(s, "Tuition API").SubscriptionId);
        // An expiring secret with a newer one beside it is a rotation in progress.
        var rotating = Card(s, "Docs Web sign-in");
        Check.Equal(Level.Ok, rotating.Level);
        Check.Equal(ExpiryState.Replaced, rotating.Expiries.Single(e => e.Name == "2025 secret").State);
    }

    public static void TheWatchListAddsOtherTypesAndCanNarrowTheCheck()
    {
        var redis = new WatchRule("type", ResourceType: "microsoft.network/applicationgateways");
        Check.False(Build().Resources.Any(r => r.Name == "agw-public"));
        var plus = Build(new Watch { Rules = [redis] });
        Check.Equal("Application gateway · WAF_v2", Card(plus, "agw-public").Subtitle);
        Check.Equal("Available", Card(plus, "agw-public").StatusText);
        Check.True(plus.Resources.Any(r => r.Name == "payment-api"));

        var only = Build(new Watch { Only = true, Rules = [redis, new WatchRule("group", SubscriptionId: "11111111-0000-0000-0000-000000000002", ResourceGroup: "rg-dev")] });
        Check.Equal(
            ["agw-public", "asp-dev", "ca-preview-api", "kv-sample-dev", "sb-dev", "stsampledev", "tuition-api-dev"],
            only.Resources.Where(r => r.Kind != ResourceKind.AppRegistration).Select(r => r.Name).Order(StringComparer.Ordinal).ToList());
    }

    public static void StoppingAndStartingShowsOnTheNextCheck()
    {
        var demo = new DemoAzure();
        var site = demo.Read(new Watch(), DateTime.UtcNow).Rows.Single(r => r.Name == "docs-web").Id;
        demo.Act(site, SiteAction.Stop);
        var stopped = Inventory.Build(demo.Read(new Watch(), DateTime.UtcNow), new LimitSet()).Resources.Single(r => r.Name == "docs-web");
        Check.True(stopped.Issues.Any(i => i.Kind == IssueKind.Stopped));
        Check.Equal([SiteAction.Start], stopped.Actions);
        demo.Act(site, SiteAction.Start);
        Check.False(Inventory.Build(demo.Read(new Watch(), DateTime.UtcNow), new LimitSet()).Resources.Single(r => r.Name == "docs-web").Issues.Any(i => i.Kind == IssueKind.Stopped));
    }

    public static void TheDemoLogsGoThroughTheRealParsers()
    {
        var demo = new DemoAzure();
        var errors = demo.SearchLogs(new LogQuery { ErrorsOnly = true, Role = "payment-api", Range = "1h" });
        Check.True(errors.Rows.Count > 0 && errors.Rows.All(r => r.Level == Level.Error && r.Role == "payment-api"));
        Check.Equal(10, demo.RunKql("requests | take 100").Columns.Count);
        Check.Equal(["itemType", "app", "count_"], demo.RunKql("union * | summarize count() by itemType").Columns.Select(c => c.Name));
        var flow = demo.Flow("ORD-55231").Flows.Single();
        Check.Equal("System.TimeoutException: The operation has timed out waiting for the card processor.", flow.Title);
        Check.Equal(0, flow.Root);
        Check.Equal(4, flow.Items.Single(i => i.ItemType == "exception").Exception[0].Frames.Count);
        Check.Equal(0, demo.Flow("unknown-id").Flows.Count);
        Check.True(demo.Find("gateway").Types.Any(t => t.ResourceType == "microsoft.network/applicationgateways" && !t.Supported));
        Check.True(demo.Find("service bus").Types.Any(t => t.ResourceType == "microsoft.servicebus/namespaces" && t.Supported));
        Check.True(demo.Find("redis").Types.Any(t => t.ResourceType == "microsoft.cache/redis" && t.Supported));
        Check.True(demo.Find("storage").Types.Any(t => t.ResourceType == "microsoft.storage/storageaccounts" && t.Supported));
        Check.True(demo.Find("rg-data").Groups.Any(g => g.Name == "rg-data"));
    }
}

public static class AlertTests
{
    private const string Tenant = "00000000-0000-0000-0000-0000000000a1";
    private static readonly Dictionary<string, string> Subs = new() { ["s1"] = "Sample Production" };
    private static readonly DateTime Start = new(2026, 12, 7, 9, 0, 0, DateTimeKind.Utc);

    private static Resource Res(string name, params Issue[] issues) => new()
    {
        Id = $"/subscriptions/s1/resourceGroups/rg/providers/Microsoft.Web/sites/{name}", Name = name, Kind = ResourceKind.AppService,
        TypeLabel = "App Service", SubscriptionId = "s1", Issues = [.. issues], Level = issues.Length == 0 ? Level.Ok : issues.Max(i => i.Level),
    };

    private static Snapshot Snap(params Resource[] resources) => new() { TenantId = Tenant, Resources = [.. resources] };

    private static readonly Issue Down = new(IssueKind.Down, Level.Error, "Down", "Your web app is unavailable.");
    private static readonly Issue Errors = new(IssueKind.ErrorSpike, Level.Warning, "1,284 server errors in 24 h", "HTTP 5xx responses.");

    private static List<AlertEvent> Diff(AlertMemory memory, Snapshot s, int minutes, bool silent = false, Func<string, bool>? muted = null) =>
        memory.Diff(s, silent, muted ?? (_ => false), Subs, Start.AddMinutes(minutes));

    public static void TheFirstCheckOnlyRemembers()
    {
        var memory = new AlertMemory(null);
        Check.Equal(0, Diff(memory, Snap(Res("payment-api", Down)), 0).Count);
        // …so what was already wrong doesn't alert at the next check either.
        Check.Equal(0, Diff(memory, Snap(Res("payment-api", Down)), 15).Count);
    }

    public static void ANewProblemAlertsOnceAndSaysWhatAndWhere()
    {
        var memory = new AlertMemory(null);
        Diff(memory, Snap(Res("payment-api")), 0);
        var alert = Diff(memory, Snap(Res("payment-api", Down, Errors)), 15).Single();
        Check.Equal("payment-api: Down", alert.Title);
        Check.Equal("Your web app is unavailable.\nAlso: 1,284 server errors in 24 h\nApp Service · Sample Production", alert.Body);
        Check.True(alert.Down);
        Check.True(alert.ResourceId!.EndsWith("/sites/payment-api"));
        Check.Equal(0, Diff(memory, Snap(Res("payment-api", Down, Errors)), 30).Count);
    }

    public static void AProblemKeepsItsIdentityWhenItsWordingChanges()
    {
        var memory = new AlertMemory(null);
        Diff(memory, Snap(Res("kv")), 0);
        Issue Expiring(int days, Level level) => new(IssueKind.SecretExpiring, level, $"Secret “api-key” expires in {days} days", "", "Secret api-key");
        Check.Equal(1, Diff(memory, Snap(Res("kv", Expiring(9, Level.Warning))), 15).Count);
        Check.Equal(0, Diff(memory, Snap(Res("kv", Expiring(8, Level.Warning))), 30).Count);
        // Going from needs-attention to urgent is news.
        Check.Equal(1, Diff(memory, Snap(Res("kv", Expiring(7, Level.Error))), 45).Count);
        // A second secret is its own issue.
        var other = new Issue(IssueKind.SecretExpiring, Level.Warning, "Secret “smtp” expires in 20 days", "", "Secret smtp");
        Check.Equal("kv: Secret “smtp” expires in 20 days", Diff(memory, Snap(Res("kv", Expiring(7, Level.Error), other)), 60).Single().Title);
    }

    public static void OneThatClearsAndComesBackWithinAnHourIsNotAlertedAgain()
    {
        var memory = new AlertMemory(null);
        Diff(memory, Snap(Res("app")), 0);
        Check.Equal(1, Diff(memory, Snap(Res("app", Errors)), 15).Count);
        Check.Equal(0, Diff(memory, Snap(Res("app")), 30).Count);
        Check.Equal(0, Diff(memory, Snap(Res("app", Errors)), 45).Count);
        // After more than an hour clear, it's a new problem.
        Check.Equal(0, Diff(memory, Snap(Res("app")), 60).Count);
        Check.Equal(1, Diff(memory, Snap(Res("app", Errors)), 150).Count);
    }

    public static void YourOwnChangesAndSilentChecksDoNotAlert()
    {
        var memory = new AlertMemory(null);
        Diff(memory, Snap(Res("app"), Res("other")), 0);
        var stopped = new Issue(IssueKind.Stopped, Level.Warning, "Stopped", "");
        // You just stopped it: remembered, not alerted, and still not alerted once the mute ends.
        Check.Equal(0, Diff(memory, Snap(Res("app", stopped), Res("other")), 15, muted: id => id.EndsWith("/app")).Count);
        Check.Equal(0, Diff(memory, Snap(Res("app", stopped), Res("other")), 30).Count);
        // A new limit or a watch list change brings problems in quietly.
        Check.Equal(0, Diff(memory, Snap(Res("app", stopped), Res("other", Errors)), 45, silent: true).Count);
        Check.Equal(0, Diff(memory, Snap(Res("app", stopped), Res("other", Errors)), 60).Count);
    }

    public static void AResourceThatCouldNotBeReadKeepsWhatItHad()
    {
        var memory = new AlertMemory(null);
        Diff(memory, Snap(Res("app")), 0);
        Check.Equal(1, Diff(memory, Snap(Res("app", Errors)), 15).Count);
        var unread = Res("app");
        unread.Level = Level.Unknown;
        Check.Equal(0, Diff(memory, Snap(unread), 30).Count);
        Check.Equal(0, Diff(memory, Snap(Res("app", Errors)), 45).Count);
    }

    public static void SeveralAtOnceShareOneAlert()
    {
        var memory = new AlertMemory(null);
        Diff(memory, Snap(), 0);
        var alert = Diff(memory, Snap(Res("a", Errors), Res("b", Down), Res("c", Errors), Res("d", Errors)), 15).Single();
        Check.Equal("4 resources have new problems", alert.Title);
        Check.Equal("b: Down\na: 1,284 server errors in 24 h\nand 2 more", alert.Body);
        Check.True(alert.Down);
        Check.Null(alert.ResourceId);
    }

    public static void WhatWasFoundIsRememberedAcrossRuns()
    {
        var path = Path.Combine(Path.GetTempPath(), $"vigil-memory-{Guid.NewGuid():N}.json");
        try
        {
            Diff(new AlertMemory(path), Snap(Res("app")), 0);
            // Vigil was closed; the problem started meanwhile, and alerts at the next check.
            Check.Equal(1, Diff(new AlertMemory(path), Snap(Res("app", Down)), 600).Count);
            Check.Equal(0, Diff(new AlertMemory(path), Snap(Res("app", Down)), 615).Count);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
