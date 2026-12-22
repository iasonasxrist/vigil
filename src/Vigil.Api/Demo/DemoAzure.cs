// Made-up Azure, for `--demo`: try Vigil, or work on the page, without an Azure account.
// It hands the real code the same shapes Azure does (Resource Graph rows, settings, metrics,
// Key Vault list pages, Graph objects, Application Insights tables), so the health rules, the
// card builder and the parsers all run exactly as they do against Azure.

using System.Globalization;
using System.Text.Json.Nodes;
using Vigil.Api.Azure;

namespace Vigil.Api.Demo;

public sealed class DemoAzure
{
    public const string TenantId = "00000000-0000-0000-0000-0000000000a1";
    private const string Prod = "11111111-0000-0000-0000-000000000001";
    private const string Dev = "11111111-0000-0000-0000-000000000002";
    private const string Insights = $"/subscriptions/{Prod}/resourceGroups/rg-shared/providers/microsoft.insights/components/appi-prod";

    private readonly object _lock = new();
    /// <summary>Sites you've stopped in this run of the demo.</summary>
    private readonly HashSet<string> _stopped = new(StringComparer.OrdinalIgnoreCase) { Site(Prod, "rg-legacy", "legacy-portal") };

    private static string Site(string sub, string group, string name) => $"/subscriptions/{sub}/resourceGroups/{group}/providers/Microsoft.Web/sites/{name}";
    private static string Plan(string sub, string group, string name) => $"/subscriptions/{sub}/resourceGroups/{group}/providers/Microsoft.Web/serverfarms/{name}";
    private static string Other(string sub, string group, string type, string name) => $"/subscriptions/{sub}/resourceGroups/{group}/providers/{type}/{name}";

    public List<Tenant> Tenants() =>
    [
        new Tenant(TenantId, "Sample Organisation (demo)", true,
            [new Subscription(Dev, "Sample Development"), new Subscription(Prod, "Sample Production")], "you@example.org", "user"),
    ];

    private static JsonObject Res(string id, string type, string location = "westeurope", string? kind = null, string? sku = null, string? tier = null,
        string? state = null, bool? httpsOnly = null, string? host = null, string? plan = null, long? sites = null, JsonArray? ssl = null)
    {
        var parts = id.Split('/');
        return new JsonObject
        {
            ["id"] = id, ["name"] = parts[^1], ["type"] = type.ToLowerInvariant(), ["kind"] = kind ?? "", ["location"] = location,
            ["resourceGroup"] = parts[4], ["subscriptionId"] = parts[2], ["skuName"] = sku ?? "", ["skuTier"] = tier ?? "",
            ["state"] = state ?? "", ["httpsOnly"] = httpsOnly is null ? null : (httpsOnly.Value ? 1 : 0),
            ["defaultHostName"] = host ?? "", ["sslStates"] = ssl, ["thumbprint"] = "", ["vaultUri"] = "", ["serverFarmId"] = plan ?? "",
            ["numberOfSites"] = sites, ["expirationDate"] = "", ["subjectName"] = "", ["vCores"] = null, ["storageSizeInGB"] = null,
        };
    }

    private static JsonArray Ssl(string host, string? thumbprint) =>
    [
        new JsonObject { ["name"] = $"{host}.azurewebsites.net", ["sslState"] = "Disabled", ["thumbprint"] = null },
        .. thumbprint is null ? Array.Empty<JsonNode>() : [new JsonObject { ["name"] = $"{host}.example.org", ["sslState"] = "SniEnabled", ["thumbprint"] = thumbprint }],
    ];

    private static Extra Config(string? linuxFx, string ftps = "Disabled", string tls = "1.2", bool debugging = false, string? healthPath = "/healthz",
        double requestsPerHour = 900, double errorsPerHour = 0.2, double responseSeconds = 0.18, int seed = 1)
    {
        var config = new JsonObject
        {
            ["properties"] = new JsonObject
            {
                ["linuxFxVersion"] = linuxFx ?? "", ["netFrameworkVersion"] = "v4.0", ["ftpsState"] = ftps, ["minTlsVersion"] = tls,
                ["remoteDebuggingEnabled"] = debugging, ["healthCheckPath"] = healthPath ?? "",
            },
        };
        // A day of traffic with a daytime bump; errors in a burst a few hours ago.
        var requests = new List<MetricPoint>();
        var errors = new List<MetricPoint>();
        var response = new List<MetricPoint>();
        for (var hour = 0; hour < 24; hour++)
        {
            var wave = 0.55 + 0.45 * Math.Sin((hour + seed * 3) / 24.0 * Math.PI * 2);
            var burst = hour is >= 17 and <= 20 ? 4.0 : 0.4;
            requests.Add(new MetricPoint(Math.Round(requestsPerHour * wave), null));
            errors.Add(new MetricPoint(Math.Round(errorsPerHour * burst * (1 + (hour * seed) % 3)), null));
            response.Add(new MetricPoint(null, requestsPerHour > 0 ? responseSeconds * (0.9 + 0.2 * wave) : null));
        }
        return new Extra(config, [new Series("Requests", requests), new Series("Http5xx", errors), new Series("HttpResponseTime", response)]);
    }

    /// <summary>A day of a storage account's traffic, with its table service's share.</summary>
    private static Extra Storage(double perHour, double tablePerHour, double availability, double tables, double entities, int seed)
    {
        List<MetricPoint> Day(double hourly) => Enumerable.Range(0, 24)
            .Select(hour => new MetricPoint(Math.Round(hourly * (0.55 + 0.45 * Math.Sin((hour + seed * 3) / 24.0 * Math.PI * 2))), null)).ToList();
        return new Extra(null,
        [
            new Series("Transactions", Day(perHour)),
            new Series("Availability", [new MetricPoint(null, availability)]),
            new Series("SuccessE2ELatency", [new MetricPoint(null, 18 + seed)]),
            new Series(Inventory.TablePrefix + "Transactions", Day(tablePerHour)),
            new Series(Inventory.TablePrefix + "TableCount", [new MetricPoint(null, tables)]),
            new Series(Inventory.TablePrefix + "TableEntityCount", [new MetricPoint(null, entities)]),
        ]);
    }

    /// <summary>A day of a Service Bus namespace's messages, with what's waiting and (on Premium) its load.</summary>
    private static Extra Bus(double inPerHour, double outPerHour, double errors, double throttled, double active, double deadLettered,
        double connections, double? cpu, double? memory, int seed)
    {
        List<MetricPoint> Day(double hourly) => Enumerable.Range(0, 24)
            .Select(hour => new MetricPoint(Math.Round(hourly * (0.55 + 0.45 * Math.Sin((hour + seed * 3) / 24.0 * Math.PI * 2))), null)).ToList();
        List<MetricPoint> Once(double total) => Enumerable.Range(0, 24).Select(hour => new MetricPoint(hour == 18 ? total : 0, null)).ToList();
        var series = new List<Series>
        {
            new("IncomingMessages", Day(inPerHour)), new("OutgoingMessages", Day(outPerHour)),
            new("ServerErrors", Once(errors)), new("ThrottledRequests", Once(throttled)),
            new("ActiveMessages", [new MetricPoint(null, active)]), new("DeadletteredMessages", [new MetricPoint(null, deadLettered)]),
            new("ActiveConnections", [new MetricPoint(null, connections)]),
        };
        if (cpu is { } c) series.Add(new Series("NamespaceCpuUsage", [new MetricPoint(null, c)]));
        if (memory is { } m) series.Add(new Series("NamespaceMemoryUsage", [new MetricPoint(null, m)]));
        return new Extra(null, series);
    }

    private static Extra Usage(params (string Name, double Value)[] metrics) =>
        new(null, metrics.Select(m => new Series(m.Name, [new MetricPoint(null, m.Value)])).ToList());

    /// <summary>What a check "reads": the same Raw the real check produces.</summary>
    public Raw Read(Watch watch, DateTime now)
    {
        HashSet<string> stopped;
        lock (_lock) stopped = new HashSet<string>(_stopped, StringComparer.OrdinalIgnoreCase);
        string State(string id) => stopped.Contains(id) ? "Stopped" : "Running";

        var planProd = Plan(Prod, "rg-payments", "asp-payments-prod");
        var planWeb = Plan(Prod, "rg-web", "asp-web-prod");
        var planDev = Plan(Dev, "rg-dev", "asp-dev");
        var planEmpty = Plan(Prod, "rg-legacy", "asp-legacy-empty");
        var planFunc = Plan(Prod, "rg-payments", "asp-orders-func");

        var payment = Site(Prod, "rg-payments", "payment-api");
        var tuition = Site(Prod, "rg-payments", "tuition-api");
        var docs = Site(Prod, "rg-web", "docs-web");
        var orders = Site(Prod, "rg-payments", "orders-func");
        var legacy = Site(Prod, "rg-legacy", "legacy-portal");
        var devApi = Site(Dev, "rg-dev", "tuition-api-dev");
        var workflow = Site(Prod, "rg-integration", "la-claims-standard");
        var sqlmi = Other(Prod, "rg-data", "Microsoft.Sql/managedInstances", "sqlmi-prod");
        var kvProd = Other(Prod, "rg-shared", "Microsoft.KeyVault/vaults", "kv-sample-prod");
        var kvDev = Other(Dev, "rg-dev", "Microsoft.KeyVault/vaults", "kv-sample-dev");
        var kvLocked = Other(Prod, "rg-payments", "Microsoft.KeyVault/vaults", "kv-payments-locked");
        var logic = Other(Prod, "rg-integration", "Microsoft.Logic/workflows", "la-invoice-sync");
        var factory = Other(Prod, "rg-data", "Microsoft.DataFactory/factories", "adf-nightly-load");
        var stData = Other(Prod, "rg-data", "Microsoft.Storage/storageAccounts", "stsampledata");
        var stBackups = Other(Prod, "rg-data", "Microsoft.Storage/storageAccounts", "stsamplebackups");
        var stDev = Other(Dev, "rg-dev", "Microsoft.Storage/storageAccounts", "stsampledev");
        var sqlDb = Other(Prod, "rg-data", "Microsoft.Sql/servers/sql-sample-prod/databases", "orders-db");
        var sqlDbIdle = Other(Prod, "rg-data", "Microsoft.Sql/servers/sql-sample-prod/databases", "reporting-db");
        var postgres = Other(Prod, "rg-data", "Microsoft.DBforPostgreSQL/flexibleServers", "psql-catalogue");
        var redis = Other(Prod, "rg-data", "Microsoft.Cache/redis", "redis-sessions");
        var busOrders = Other(Prod, "rg-integration", "Microsoft.ServiceBus/namespaces", "sb-orders");
        var busDev = Other(Dev, "rg-dev", "Microsoft.ServiceBus/namespaces", "sb-dev");
        var certLive = Other(Prod, "rg-payments", "Microsoft.Web/certificates", "wildcard-example-org");
        var certOld = Other(Prod, "rg-payments", "Microsoft.Web/certificates", "wildcard-example-org-2025");

        JsonObject Cert(string id, string thumbprint, DateTime expires)
        {
            var row = Res(id, "microsoft.web/certificates");
            row["thumbprint"] = thumbprint;
            row["subjectName"] = "*.example.org";
            row["expirationDate"] = Fmt.Iso(expires);
            return row;
        }
        JsonObject Vault(string id)
        {
            var row = Res(id, "microsoft.keyvault/vaults", sku: "standard");
            row["vaultUri"] = $"https://{id.Split('/')[^1]}.vault.azure.net/";
            return row;
        }
        var mi = Res(sqlmi, "microsoft.sql/managedinstances", sku: "GP_Gen5", tier: "GeneralPurpose", state: "Ready");
        mi["vCores"] = 8;
        mi["storageSizeInGB"] = 512;

        var rows = new List<JsonObject>
        {
            Res(planProd, "microsoft.web/serverfarms", sku: "P1v3", tier: "PremiumV3", sites: 2),
            Res(planWeb, "microsoft.web/serverfarms", sku: "S1", tier: "Standard", sites: 2),
            Res(planDev, "microsoft.web/serverfarms", "northeurope", sku: "B1", tier: "Basic", sites: 1),
            Res(planEmpty, "microsoft.web/serverfarms", sku: "P1v3", tier: "PremiumV3", sites: 0),
            Res(planFunc, "microsoft.web/serverfarms", sku: "EP1", tier: "ElasticPremium", sites: 1),
            Res(payment, "microsoft.web/sites", kind: "app,linux", state: State(payment), httpsOnly: true, host: "payment-api.azurewebsites.net", plan: planProd, ssl: Ssl("payment-api", null)),
            Res(tuition, "microsoft.web/sites", kind: "app,linux", state: State(tuition), httpsOnly: true, host: "tuition-api.azurewebsites.net", plan: planProd, ssl: Ssl("tuition-api", "AB12CD34EF56")),
            Res(tuition + "/slots/staging", "microsoft.web/sites/slots", kind: "app,linux", state: "Running", httpsOnly: true, host: "tuition-api-staging.azurewebsites.net", plan: planProd),
            Res(docs, "microsoft.web/sites", kind: "app", state: State(docs), httpsOnly: false, host: "docs-web.azurewebsites.net", plan: planWeb, ssl: Ssl("docs-web", null)),
            Res(orders, "microsoft.web/sites", kind: "functionapp,linux", state: State(orders), httpsOnly: true, host: "orders-func.azurewebsites.net", plan: planFunc, ssl: Ssl("orders-func", null)),
            Res(legacy, "microsoft.web/sites", kind: "app", state: State(legacy), httpsOnly: true, host: "legacy-portal.azurewebsites.net", plan: planWeb, ssl: Ssl("legacy-portal", null)),
            Res(devApi, "microsoft.web/sites", "northeurope", kind: "app,linux", state: State(devApi), httpsOnly: true, host: "tuition-api-dev.azurewebsites.net", plan: planDev, ssl: Ssl("tuition-api-dev", null)),
            Res(workflow, "microsoft.web/sites", kind: "functionapp,workflowapp", state: State(workflow), httpsOnly: true, host: "la-claims-standard.azurewebsites.net", plan: planFunc, ssl: Ssl("la-claims-standard", null)),
            mi,
            Vault(kvProd), Vault(kvDev), Vault(kvLocked),
            Res(sqlDb, "microsoft.sql/servers/databases", sku: "S3", tier: "Standard", state: "Online"),
            Res(sqlDbIdle, "microsoft.sql/servers/databases", sku: "GP_S_Gen5_2", tier: "GeneralPurpose", state: "Paused"),
            Res(postgres, "microsoft.dbforpostgresql/flexibleservers", sku: "Standard_D4ds_v5", tier: "GeneralPurpose", state: "Ready"),
            Res(redis, "microsoft.cache/redis", sku: "Standard"),
            Res(busOrders, "microsoft.servicebus/namespaces", sku: "Premium"),
            Res(busDev, "microsoft.servicebus/namespaces", "northeurope", sku: "Standard"),
            Res(stData, "microsoft.storage/storageaccounts", kind: "StorageV2", sku: "Standard_GRS"),
            Res(stBackups, "microsoft.storage/storageaccounts", kind: "StorageV2", sku: "Standard_LRS"),
            Res(stDev, "microsoft.storage/storageaccounts", "northeurope", kind: "StorageV2", sku: "Standard_LRS"),
            Res(logic, "microsoft.logic/workflows", state: "Enabled"),
            Res(factory, "microsoft.datafactory/factories"),
            Cert(certLive, "AB12CD34EF56", now.AddDays(9).AddHours(3)),
            Cert(certOld, "0011223344AA", now.AddDays(-140)),
        };

        var health = new Dictionary<string, Health>();
        foreach (var row in rows.Where(r => r["type"]!.GetValue<string>() is not ("microsoft.web/certificates" or "microsoft.web/serverfarms")))
        {
            health[row["id"]!.GetValue<string>().ToLowerInvariant()] = new Health("Available", "");
        }
        health[payment.ToLowerInvariant()] = new Health("Unavailable", "Your web app is unavailable. Azure is looking into what caused it.");
        health[factory.ToLowerInvariant()] = new Health("Degraded", "Pipeline runs are slower than usual in this region.");
        health.Remove(logic.ToLowerInvariant());

        var stacks = StackTable.FromJson(new JsonArray(
            Stack("DOTNETCORE|8.0", "2026-11-10"), Stack("DOTNETCORE|10.0", "2028-11-14"), Stack("NODE|20-lts", now.AddDays(55).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            Stack("NODE|22-lts", "2027-04-30"), Stack("PYTHON|3.12", "2028-10-31")));

        var extras = new Dictionary<string, Extra>
        {
            [payment.ToLowerInvariant()] = Config("DOTNETCORE|8.0", requestsPerHour: 2400, errorsPerHour: 26, responseSeconds: 0.74, seed: 2),
            [tuition.ToLowerInvariant()] = Config("DOTNETCORE|10.0", requestsPerHour: 1500, seed: 3),
            [docs.ToLowerInvariant()] = Config(null, ftps: "AllAllowed", tls: "1.0", healthPath: null, requestsPerHour: 320, seed: 4),
            [orders.ToLowerInvariant()] = Config("NODE|20-lts", requestsPerHour: 640, errorsPerHour: 1.5, responseSeconds: 0.09, seed: 5),
            [legacy.ToLowerInvariant()] = Config(null, healthPath: null, requestsPerHour: 0, errorsPerHour: 0, seed: 6),
            [devApi.ToLowerInvariant()] = Config("DOTNETCORE|10.0", debugging: true, requestsPerHour: 40, seed: 7),
            [workflow.ToLowerInvariant()] = Config("DOTNETCORE|10.0", requestsPerHour: 120, seed: 8),
            [planProd.ToLowerInvariant()] = Usage(("CpuPercentage", 86.4), ("MemoryPercentage", 71.8)),
            [planWeb.ToLowerInvariant()] = Usage(("CpuPercentage", 23.0), ("MemoryPercentage", 58.2)),
            [planDev.ToLowerInvariant()] = Usage(("CpuPercentage", 6.1), ("MemoryPercentage", 44.0)),
            [planEmpty.ToLowerInvariant()] = Usage(("CpuPercentage", 0.4), ("MemoryPercentage", 12.0)),
            [planFunc.ToLowerInvariant()] = Usage(("CpuPercentage", 31.5), ("MemoryPercentage", 49.3)),
            [stData.ToLowerInvariant()] = Storage(perHour: 5200, tablePerHour: 1900, availability: 99.98, tables: 14, entities: 2_840_000, seed: 2),
            [stBackups.ToLowerInvariant()] = Storage(perHour: 310, tablePerHour: 0, availability: 97.4, tables: 0, entities: 0, seed: 5),
            [stDev.ToLowerInvariant()] = Storage(perHour: 45, tablePerHour: 12, availability: 100, tables: 3, entities: 9_400, seed: 7),
            [sqlDb.ToLowerInvariant()] = Usage(("cpu_percent", 92.3), ("dtu_consumption_percent", 94.0), ("storage_percent", 61.0)),
            [postgres.ToLowerInvariant()] = Usage(("cpu_percent", 34.0), ("memory_percent", 83.6), ("storage_percent", 47.2), ("active_connections", 118)),
            [redis.ToLowerInvariant()] = Usage(("percentProcessorTime", 41.0), ("usedmemorypercentage", 68.0), ("serverLoad", 87.0), ("connectedclients", 342), ("operationsPerSecond", 5120)),
            [busOrders.ToLowerInvariant()] = Bus(inPerHour: 8400, outPerHour: 8100, errors: 2, throttled: 37, active: 1260, deadLettered: 14, connections: 96, cpu: 63, memory: 82, seed: 3),
            [busDev.ToLowerInvariant()] = Bus(inPerHour: 120, outPerHour: 120, errors: 0, throttled: 0, active: 3, deadLettered: 0, connections: 5, cpu: null, memory: null, seed: 6),
            [sqlmi.ToLowerInvariant()] = Usage(("avg_cpu_percent", 47.2), ("storage_space_used_mb", 477_000), ("reserved_storage_mb", 524_288)),
        };

        JsonObject Item(string vault, string path, string name, DateTime? expires, bool enabled = true, string? contentType = null, string? owner = null)
        {
            var attributes = new JsonObject { ["enabled"] = enabled, ["updated"] = new DateTimeOffset(now.AddDays(-80)).ToUnixTimeSeconds() };
            if (expires is { } e) attributes["exp"] = new DateTimeOffset(e).ToUnixTimeSeconds();
            var item = new JsonObject { [path == "keys" ? "kid" : "id"] = $"https://{vault}.vault.azure.net/{path}/{name}", ["attributes"] = attributes };
            if (contentType is not null) item["contentType"] = contentType;
            if (owner is not null) item["tags"] = new JsonObject { ["owner"] = owner };
            return item;
        }
        VaultRead Scan(string vault, JsonArray secrets, JsonArray certificates, JsonArray keys)
        {
            var scan = new VaultScan { Pages = 3 };
            var address = $"https://{vault}.vault.azure.net";
            Secrets.ReadVaultPage(new JsonObject { ["value"] = secrets }, address, "Secret", scan, TenantId, now);
            Secrets.ReadVaultPage(new JsonObject { ["value"] = certificates }, address, "Certificate", scan, TenantId, now);
            Secrets.ReadVaultPage(new JsonObject { ["value"] = keys }, address, "Key", scan, TenantId, now);
            return new VaultRead(scan, null);
        }
        var vaultScans = new Dictionary<string, VaultRead>
        {
            [kvProd.ToLowerInvariant()] = Scan("kv-sample-prod",
                [
                    Item("kv-sample-prod", "secrets", "payment-gateway-key", now.AddDays(4), owner: "payments-team"),
                    Item("kv-sample-prod", "secrets", "smtp-password", now.AddDays(21), owner: "platform-team"),
                    Item("kv-sample-prod", "secrets", "storage-connection", now.AddDays(64), contentType: "text/plain"),
                    Item("kv-sample-prod", "secrets", "sql-admin-password", now.AddDays(300), owner: "data-team"),
                    Item("kv-sample-prod", "secrets", "old-api-token", now.AddDays(-9), owner: "payments-team"),
                    Item("kv-sample-prod", "secrets", "feature-flags", null, contentType: "application/json"),
                    Item("kv-sample-prod", "secrets", "retired-webhook-secret", now.AddDays(-200), enabled: false),
                ],
                [Item("kv-sample-prod", "certificates", "wildcard-example-org", now.AddDays(9), owner: "platform-team")],
                [Item("kv-sample-prod", "keys", "token-signing", now.AddDays(410), owner: "identity-team")]),
            [kvDev.ToLowerInvariant()] = Scan("kv-sample-dev",
                [Item("kv-sample-dev", "secrets", "dev-db-password", now.AddDays(180)), Item("kv-sample-dev", "secrets", "dev-api-key", null)], [], []),
            [kvLocked.ToLowerInvariant()] = new VaultRead(null, new AzureException(403, "Forbidden/ForbiddenByFirewall")),
        };

        JsonObject App(string appId, string name, params (string Name, int Days)[] secrets) => new()
        {
            ["@odata.type"] = "#microsoft.graph.application", ["appId"] = appId, ["displayName"] = name,
            ["passwordCredentials"] = new JsonArray(secrets.Select(s => (JsonNode?)new JsonObject
            {
                ["displayName"] = s.Name, ["endDateTime"] = Fmt.Iso(now.AddDays(s.Days).AddHours(2)), ["keyId"] = Guid.NewGuid().ToString(),
            }).ToArray()),
            ["keyCredentials"] = new JsonArray(),
        };
        var apps = new[]
        {
            App("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0", "Tuition API", ("prod", 13)),
            App("1a2b3c4d-5e6f-7081-92a3-b4c5d6e7f809", "Docs Web sign-in", ("2025 secret", 5), ("2026 secret", 340)),
            App("2b3c4d5e-6f70-8192-a3b4-c5d6e7f8091a", "Orders worker", ("worker", 220)),
        }.Select(a => Secrets.ParseApp(a)!).ToList();

        var parsed = rows.Select(r => Azure.Row.From(r)!).OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var other = OtherPool()
            .Where(o => watch.Rules.Any(rule => WatchRules.Matches(rule, o.Id, o.Type, o.ResourceGroup, o.SubscriptionId)))
            .OrderBy(o => o.Name, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var o in other.Where(o => o.Type != "microsoft.network/virtualnetworks")) health[o.Key] = new Health("Available", "");

        return new Raw
        {
            TenantId = TenantId,
            CheckedAt = now,
            SubscriptionCount = 2,
            SubscriptionNames = new Dictionary<string, string> { [Prod] = "Sample Production", [Dev] = "Sample Development" },
            Rows = parsed,
            Included = parsed.Where(r => watch.Includes(r.Id, r.Type, r.ResourceGroup, r.SubscriptionId)).Select(r => r.Key).ToHashSet(),
            Other = other,
            Health = health,
            Stacks = stacks,
            Extras = extras,
            VaultScans = vaultScans,
            VaultSignedIn = true,
            Apps = (apps, null),
            LogSources =
            [
                new LogSource
                {
                    Id = Insights, Name = "appi-prod", ResourceGroup = "rg-shared", SubscriptionId = Prod, Readable = true,
                    Roles = ["docs-web", "orders-func", "payment-api", "tuition-api"], AppId = "33333333-0000-0000-0000-000000000001",
                },
                new LogSource
                {
                    Id = Insights.Replace("appi-prod", "appi-partner"), Name = "appi-partner", ResourceGroup = "rg-shared", SubscriptionId = Prod,
                    Readable = false, Note = "no access", AppId = "33333333-0000-0000-0000-000000000002",
                },
            ],
        };
    }

    private static JsonObject Stack(string runtime, string endOfLife) => new() { ["runtimeVersion"] = runtime, ["endOfLifeDate"] = $"{endOfLife}T00:00:00Z" };

    /// <summary>Resources of types Vigil has no checks of its own for: what the watch list can add.</summary>
    private static List<Row> OtherPool()
    {
        (string Sub, string Group, string Type, string Name, string? Sku)[] pool =
        [
            (Prod, "rg-data", "Microsoft.DocumentDB/databaseAccounts", "cosmos-catalogue", null),
            (Prod, "rg-integration", "Microsoft.EventGrid/topics", "evgt-claims", null),
            (Prod, "rg-network", "Microsoft.Network/virtualNetworks", "vnet-hub", null),
            (Prod, "rg-network", "Microsoft.Network/applicationGateways", "agw-public", "WAF_v2"),
            (Dev, "rg-dev", "Microsoft.App/containerApps", "ca-preview-api", null),
        ];
        return pool.Select(o => Azure.Row.From(Res(Other(o.Sub, o.Group, o.Type, o.Name), o.Type, sku: o.Sku))!).ToList();
    }

    public Found Find(string text)
    {
        var names = Tenants()[0].Subscriptions.ToDictionary(s => s.Id, s => s.Name);
        var pool = OtherPool().Concat(Read(new Watch(), DateTime.UtcNow).Rows.Where(r => !r.Type.EndsWith("/slots", StringComparison.Ordinal))).ToList();
        bool Has(string s) => s.Contains(text, StringComparison.OrdinalIgnoreCase);
        var matches = pool.Where(r => Has(r.Name) || Has(r.ResourceGroup) || Has(r.Type) || Has(WatchRules.TypeLabel(r.Type))).ToList();
        return new Found(
            pool.Where(r => Has(r.ResourceGroup)).Select(r => (r.SubscriptionId, r.ResourceGroup)).Distinct()
                .Select(g => new FoundGroup(g.SubscriptionId, names[g.SubscriptionId], g.ResourceGroup)).OrderBy(g => g.Name).ToList(),
            pool.Where(r => Has(r.Type) || Has(WatchRules.TypeLabel(r.Type))).GroupBy(r => (r.Type, r.SubscriptionId))
                .Select(g => new FoundType(g.Key.Type, WatchRules.TypeLabel(g.Key.Type), g.Key.SubscriptionId, names[g.Key.SubscriptionId], g.Count(), WatchRules.Supported(g.Key.Type)))
                .OrderByDescending(t => t.Count).ToList(),
            matches.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).Select(r => new FoundResource(
                r.Id, r.Name, r.Type, WatchRules.TypeLabel(r.Type), r.ResourceGroup, r.SubscriptionId, names[r.SubscriptionId], WatchRules.Supported(r.Type))).ToList());
    }

    public void Act(string siteId, SiteAction action)
    {
        lock (_lock)
        {
            if (action == SiteAction.Stop) _stopped.Add(siteId);
            else if (action == SiteAction.Start) _stopped.Remove(siteId);
        }
    }

    // ---------- Logs ----------

    private const string FailedOperation = "4bf92f3577b34da6a3ce929d0e0e4736";

    private sealed record DemoLog(int MinutesAgo, string Kind, int Severity, string Message, string Operation, string Role, string OperationId, string? ResultCode = null, double? Duration = null);

    private static List<DemoLog> DemoLogs() =>
    [
        new(2, "request", 3, "POST /payments → 500 · 30012 ms", "POST /payments", "payment-api", FailedOperation, "500", 30012),
        new(2, "exception", 3, "System.TimeoutException: The operation has timed out waiting for the card processor.", "POST /payments", "payment-api", FailedOperation),
        new(2, "dependency", 3, "HTTP api.cardprocessor.example · POST /v2/charges → 504", "POST /payments", "payment-api", FailedOperation, "504", 30001),
        new(2, "trace", 2, "Retry 3 of 3 for card processor call failed", "POST /payments", "payment-api", FailedOperation),
        new(2, "dependency", 1, "SQL sqlmi-prod · SELECT Orders → 0", "POST /payments", "payment-api", FailedOperation, "0", 6),
        new(4, "request", 1, "GET /payments/8841 → 200 · 41 ms", "GET /payments/{id}", "payment-api", "a1c0f3b2d4e5461798a0b1c2d3e4f501", "200", 41),
        new(5, "request", 3, "POST /payments → 500 · 30007 ms", "POST /payments", "payment-api", "7d9e0f1a2b3c4d5e8f60718293a4b5c6", "500", 30007),
        new(5, "exception", 3, "System.TimeoutException: The operation has timed out waiting for the card processor.", "POST /payments", "payment-api", "7d9e0f1a2b3c4d5e8f60718293a4b5c6"),
        new(7, "trace", 1, "Fee schedule cache refreshed (214 entries)", "", "tuition-api", ""),
        new(9, "request", 1, "GET /tuition/fees?term=2027W → 200 · 88 ms", "GET /tuition/fees", "tuition-api", "0b1c2d3e4f5061728394a5b6c7d8e9f0", "200", 88),
        new(9, "dependency", 1, "SQL sqlmi-prod · sp_GetFees → 0", "GET /tuition/fees", "tuition-api", "0b1c2d3e4f5061728394a5b6c7d8e9f0", "0", 31),
        new(12, "request", 1, "ServiceBus orders-queue → 0 · 212 ms", "ProcessOrder", "orders-func", "c2d3e4f5a6b7489a9b0c1d2e3f405162", "0", 212),
        new(12, "trace", 1, "Order 55231 accepted for fulfilment", "ProcessOrder", "orders-func", "c2d3e4f5a6b7489a9b0c1d2e3f405162"),
        new(15, "trace", 2, "Queue length above 500 for 5 minutes", "", "orders-func", ""),
        new(21, "request", 1, "GET /docs/getting-started → 200 · 19 ms", "GET /docs/{slug}", "docs-web", "d3e4f5a6b7c8499aab1c2d3e4f506172", "200", 19),
        new(26, "request", 2, "GET /docs/old-page → 404 · 4 ms", "GET /docs/{slug}", "docs-web", "e4f5a6b7c8d94aabbc2d3e4f50617283", "404", 4),
        new(33, "exception", 3, "Microsoft.Data.SqlClient.SqlException: Execution Timeout Expired.", "GET /tuition/statements", "tuition-api", "f5a6b7c8d9ea4bbccd3e4f5061728394"),
        new(33, "request", 3, "GET /tuition/statements → 500 · 30120 ms", "GET /tuition/statements", "tuition-api", "f5a6b7c8d9ea4bbccd3e4f5061728394", "500", 30120),
        new(48, "trace", 0, "Health probe OK", "GET /healthz", "payment-api", ""),
        new(51, "dependency", 1, "Azure blob stsampledata · PUT receipts/8840.pdf → 201", "POST /payments", "payment-api", "a6b7c8d9eafb4ccdde4f506172839405", "201", 57),
    ];

    private static JsonArray Columns(params (string Name, string Type)[] columns) =>
        new(columns.Select(c => (JsonNode?)new JsonObject { ["name"] = c.Name, ["type"] = c.Type }).ToArray());

    private static JsonObject Tables(JsonArray columns, IEnumerable<JsonArray> rows) =>
        new() { ["tables"] = new JsonArray(new JsonObject { ["name"] = "PrimaryResult", ["columns"] = columns, ["rows"] = new JsonArray(rows.ToArray<JsonNode?>()) }) };

    public LogResult SearchLogs(LogQuery q)
    {
        var now = DateTime.UtcNow;
        var minutes = q.Range switch { "24h" => 1440, "7d" => 10080, _ => 60 };
        var found = DemoLogs()
            .Where(l => l.MinutesAgo <= minutes)
            .Where(l => q.Kinds.Count == 0 || q.Kinds.Contains(l.Kind))
            .Where(l => !q.ErrorsOnly || l.Severity >= 3)
            .Where(l => string.IsNullOrWhiteSpace(q.Role) || l.Role.Equals(q.Role.Trim(), StringComparison.OrdinalIgnoreCase))
            .Where(l => string.IsNullOrWhiteSpace(q.OperationId) || l.OperationId == q.OperationId.Trim())
            .Where(l => string.IsNullOrWhiteSpace(q.Text) || l.Message.Contains(q.Text.Trim(), StringComparison.OrdinalIgnoreCase) || l.Operation.Contains(q.Text.Trim(), StringComparison.OrdinalIgnoreCase));
        var answer = Tables(
            Columns(("timestamp", "datetime"), ("logType", "string"), ("severity", "int"), ("message", "string"), ("operation", "string"), ("role", "string"), ("operationId", "string")),
            found.Select(l => new JsonArray(Fmt.Iso(now.AddMinutes(-l.MinutesAgo)), l.Kind, l.Severity, l.Message, l.Operation, l.Role, l.OperationId)));
        return Logs.Parse(answer)!;
    }

    public KqlResult RunKql(string query)
    {
        var now = DateTime.UtcNow;
        if (query.Contains("summarize", StringComparison.OrdinalIgnoreCase))
        {
            var counts = DemoLogs().GroupBy(l => (l.Kind, l.Role)).OrderByDescending(g => g.Count());
            return Kql.Parse(Tables(Columns(("itemType", "string"), ("app", "string"), ("count_", "long")),
                counts.Select(g => new JsonArray(g.Key.Kind, g.Key.Role, g.Count()))));
        }
        return Kql.Parse(Tables(
            Columns(("timestamp", "datetime"), ("itemType", "string"), ("app", "string"), ("operation_Name", "string"), ("message", "string"),
                ("severityLevel", "int"), ("resultCode", "string"), ("duration", "real"), ("operation_Id", "string"), ("customDimensions", "dynamic")),
            DemoLogs().Select(l => new JsonArray(Fmt.Iso(now.AddMinutes(-l.MinutesAgo)), l.Kind, l.Role, l.Operation, l.Message, l.Severity, l.ResultCode,
                l.Duration, l.OperationId, new JsonObject { ["Environment"] = "Production", ["Application"] = l.Role }.ToJsonString()))));
    }

    /// <summary>One failed payment, as Application Insights would return it for the request-flow query.</summary>
    public FlowResult Flow(string id)
    {
        var known = DemoLogs().Any(l => l.OperationId == id) || id.Equals("demo", StringComparison.OrdinalIgnoreCase) || id == "ORD-55231";
        if (!known) return new FlowResult([], 1, 0);

        var start = DateTime.UtcNow.AddMinutes(-2);
        var columns = Columns(("timestamp", "datetime"), ("itemType", "string"), ("name", "string"), ("detail", "string"), ("resultCode", "string"),
            ("success", "bool"), ("duration", "real"), ("severity", "int"), ("depType", "string"), ("target", "string"), ("stack", "dynamic"),
            ("method", "string"), ("assembly", "string"), ("id", "string"), ("parentId", "string"), ("operationId", "string"), ("role", "string"),
            ("instance", "string"), ("operation", "string"), ("props", "dynamic"), ("sdk", "string"), ("appVersion", "string"));
        var props = new JsonObject { ["CorrelationId"] = "ORD-55231", ["Environment"] = "Production", ["TenantCode"] = "north" }.ToJsonString();
        var stack = new JsonArray(new JsonObject
        {
            ["type"] = "System.TimeoutException",
            ["message"] = "The operation has timed out waiting for the card processor.",
            ["parsedStack"] = new JsonArray(
                new JsonObject { ["method"] = "Sample.Payments.CardProcessorClient.ChargeAsync", ["fileName"] = "CardProcessorClient.cs", ["line"] = 88, ["assembly"] = "Sample.Payments" },
                new JsonObject { ["method"] = "Sample.Payments.PaymentService.TakePaymentAsync", ["fileName"] = "PaymentService.cs", ["line"] = 142, ["assembly"] = "Sample.Payments" },
                new JsonObject { ["method"] = "Sample.Payments.Api.PaymentsController.Post", ["fileName"] = "PaymentsController.cs", ["line"] = 37, ["assembly"] = "Sample.Payments.Api" },
                new JsonObject { ["method"] = "Microsoft.AspNetCore.Mvc.Infrastructure.ControllerActionInvoker.InvokeActionMethodAsync", ["fileName"] = "", ["line"] = 0, ["assembly"] = "Microsoft.AspNetCore.Mvc.Core" }),
        }).ToJsonString();

        JsonArray Line(double offsetMs, string type, string name, string detail, string code, bool? success, double? duration, int severity,
            string depType, string target, string? stackJson, string itemId, string parent) =>
            new(Fmt.Iso(start.AddMilliseconds(offsetMs)), type, name, detail, code, success, duration, severity, depType, target, stackJson,
                type == "exception" ? "Sample.Payments.CardProcessorClient.ChargeAsync" : "", type == "exception" ? "Sample.Payments" : "",
                itemId, parent, FailedOperation, "payment-api", "payment-api-7c9f", "POST /payments", props, "dotnet:2.22.0", "2026.12.1");

        var answer = Tables(columns,
        [
            Line(0, "request", "POST /payments", "https://payment-api.example.org/payments", "500", false, 30012, 3, "", "", null, "req1", "ext0"),
            Line(4, "trace", "Taking payment for order 55231", "", "", null, null, 1, "", "", null, "", "req1"),
            Line(9, "dependency", "SELECT Orders", "SELECT * FROM Orders WHERE Id = @id", "0", true, 6, 1, "SQL", "sqlmi-prod | payments", null, "dep1", "req1"),
            Line(21, "dependency", "POST /v2/charges", "https://api.cardprocessor.example/v2/charges", "504", false, 10002, 3, "HTTP", "api.cardprocessor.example", null, "dep2", "req1"),
            Line(10030, "trace", "Retry 1 of 3 for card processor call failed", "", "", null, null, 2, "", "", null, "", "req1"),
            Line(10041, "dependency", "POST /v2/charges", "https://api.cardprocessor.example/v2/charges", "504", false, 10001, 3, "HTTP", "api.cardprocessor.example", null, "dep3", "req1"),
            Line(20050, "dependency", "POST /v2/charges", "https://api.cardprocessor.example/v2/charges", "504", false, 9950, 3, "HTTP", "api.cardprocessor.example", null, "dep4", "req1"),
            Line(30004, "trace", "Retry 3 of 3 for card processor call failed", "", "", null, null, 2, "", "", null, "", "req1"),
            Line(30006, "exception", "The operation has timed out waiting for the card processor.", "System.TimeoutException", "", null, null, 3, "", "", stack, "", "req1"),
            Line(30010, "event", "PaymentFailed", "", "", null, null, 1, "", "", null, "", "req1"),
        ]);
        return new FlowResult(Azure.Flow.Parse(answer, "appi-prod") ?? [], 1, 0);
    }
}
