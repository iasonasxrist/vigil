// One "Check All": list resources with Resource Graph, read Resource Health, then fetch site
// settings and metrics in parallel, and build a card for each resource. Everything here only
// reads; nothing changes in Azure.

using System.Text.Json.Nodes;

namespace Vigil.Api.Azure;

/// <summary>One Resource Graph row, read loosely so an odd value can't drop the row.</summary>
public sealed class Row
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Type { get; init; } = "";
    public string? Kind { get; init; }
    public string Location { get; init; } = "";
    public string ResourceGroup { get; init; } = "";
    public string SubscriptionId { get; init; } = "";
    public string? SkuName { get; init; }
    public string? SkuTier { get; init; }
    public string? State { get; set; }
    public bool? HttpsOnly { get; init; }
    public string? DefaultHostName { get; init; }
    /// <summary>A site's SSL bindings: [{ name, sslState, thumbprint }].</summary>
    public JsonNode? SslStates { get; init; }
    public string? Thumbprint { get; init; }
    public string? VaultUri { get; init; }
    public string? ServerFarmId { get; init; }
    public long? NumberOfSites { get; init; }
    public string? ExpirationDate { get; init; }
    public string? SubjectName { get; init; }
    public long? VCores { get; init; }
    public long? StorageSizeGb { get; init; }

    public string Key => Id.ToLowerInvariant();

    public static Row? From(JsonNode? v)
    {
        if (v is not JsonObject || v.P("id").Str() is not { } id) return null;
        return new Row
        {
            Id = id,
            Name = v.P("name").Str() ?? "",
            Type = (v.P("type").Str() ?? "").ToLowerInvariant(),
            Kind = v.P("kind").Str(),
            Location = v.P("location").Str() ?? "",
            ResourceGroup = v.P("resourceGroup").Str() ?? "",
            SubscriptionId = v.P("subscriptionId").Str() ?? "",
            SkuName = v.P("skuName").Str(),
            SkuTier = v.P("skuTier").Str(),
            State = v.P("state").Str(),
            HttpsOnly = v.P("httpsOnly").Bool(),
            DefaultHostName = v.P("defaultHostName").Str(),
            SslStates = v.P("sslStates")?.DeepClone(),
            Thumbprint = v.P("thumbprint").Str(),
            VaultUri = v.P("vaultUri").Str(),
            ServerFarmId = v.P("serverFarmId").Str(),
            NumberOfSites = v.P("numberOfSites").Long(),
            ExpirationDate = v.P("expirationDate").Str(),
            SubjectName = v.P("subjectName").Str(),
            VCores = v.P("vCores").Long(),
            StorageSizeGb = v.P("storageSizeInGB").Long(),
        };
    }
}

public sealed record Health(string State, string Summary);

/// <summary>A resource's own reads: its settings, and its metrics.</summary>
public sealed record Extra(JsonNode? Config, List<Series>? Metrics);

/// <summary>Sign-ins for the parts beyond Resource Manager. Any of them can be missing.</summary>
public sealed record Extras(IAzureClient? Vault, IAzureClient? Graph, IAzureClient? Insights);

/// <summary>What a check reports while it runs, so cards appear before every read has finished.</summary>
/// <param name="Listed">Every card this check will show, as far as Resource Graph and Resource Health tell (once, first).</param>
/// <param name="Pending">Ids whose cards get fuller once their settings, metrics or vault contents are read.</param>
/// <param name="AppsLater">App registrations are still being read from Microsoft Graph.</param>
/// <param name="One">One resource, now read in full.</param>
public sealed record Progress(List<Resource>? Listed = null, List<string>? Pending = null, bool AppsLater = false, Resource? One = null);

/// <summary>
/// Everything one check read from Azure. Kept after the check, so changing your limits can
/// re-score every resource straight away, without asking Azure again.
/// </summary>
public sealed class Raw
{
    public string TenantId { get; init; } = "";
    public DateTime CheckedAt { get; init; }
    public int SubscriptionCount { get; init; }
    public Dictionary<string, string> SubscriptionNames { get; init; } = new();
    /// <summary>Every resource of the types Vigil knows, watched or not (plans and certificates are needed by the sites that use them).</summary>
    public List<Row> Rows { get; init; } = [];
    /// <summary>Lower-cased ids of the rows that get a card.</summary>
    public HashSet<string> Included { get; init; } = [];
    /// <summary>Resources of other types from the watch list.</summary>
    public List<Row> Other { get; init; } = [];
    public bool OtherTruncated { get; init; }
    public Dictionary<string, Health> Health { get; init; } = new();
    public StackTable Stacks { get; init; } = new();
    public Dictionary<string, Extra> Extras { get; init; } = new();
    public Dictionary<string, VaultRead> VaultScans { get; init; } = new();
    public bool VaultSignedIn { get; init; }
    /// <summary>Null: no Microsoft Graph sign-in. Otherwise the apps, or why they couldn't be read.</summary>
    public (List<AppRegistration>? Apps, AzureException? Error)? Apps { get; init; }
    public List<LogSource> LogSources { get; init; } = [];
    public List<string> Notes { get; init; } = [];
}

public static class Inventory
{
    private const string SiteApi = "2023-12-01";
    /// <summary>How many resources to fetch settings and metrics for at once.</summary>
    private const int Parallel = 10;
    /// <summary>Marks a storage account's table-service metrics, which share names with the account's own.</summary>
    public const string TablePrefix = "Table.";

    public const string ResourceQuery = """
        resources
        | where type in~ ('microsoft.web/sites', 'microsoft.web/sites/slots', 'microsoft.web/serverfarms', 'microsoft.web/certificates',
            'microsoft.sql/managedinstances', 'microsoft.logic/workflows', 'microsoft.datafactory/factories',
            'microsoft.keyvault/vaults', 'microsoft.storage/storageaccounts',
            'microsoft.sql/servers/databases', 'microsoft.dbforpostgresql/flexibleservers', 'microsoft.dbformysql/flexibleservers',
            'microsoft.cache/redis', 'microsoft.servicebus/namespaces')
        | where not(type =~ 'microsoft.sql/servers/databases' and name =~ 'master')
        | project id, name, type = tolower(type), kind, location, resourceGroup, subscriptionId,
            skuName = coalesce(tostring(sku.name), tostring(properties.sku)), skuTier = tostring(sku.tier),
            state = iff(isnotempty(tostring(properties.state)), tostring(properties.state), tostring(properties.status)),
            httpsOnly = tobool(properties.httpsOnly),
            defaultHostName = tostring(properties.defaultHostName),
            sslStates = properties.hostNameSslStates,
            thumbprint = tostring(properties.thumbprint),
            vaultUri = tostring(properties.vaultUri),
            serverFarmId = tostring(properties.serverFarmId),
            numberOfSites = toint(properties.numberOfSites),
            expirationDate = tostring(properties.expirationDate),
            subjectName = tostring(properties.subjectName),
            vCores = toint(properties.vCores),
            storageSizeInGB = toint(properties.storageSizeInGB)
        | order by name asc
        """;

    public const string HealthQuery = """
        healthresources
        | where type =~ 'microsoft.resourcehealth/availabilitystatuses'
        | project id = tolower(id), availabilityState = tostring(properties.availabilityState),
            summary = tostring(properties.summary)
        """;

    /// <summary>
    /// Application Insights resources. Only the AppId is read from properties: the
    /// instrumentation key and connection string never leave Azure.
    /// </summary>
    public const string ComponentQuery = """
        resources
        | where type =~ 'microsoft.insights/components'
        | project id, name, resourceGroup, subscriptionId, appId = tostring(properties.AppId)
        | order by name asc
        """;

    // ---------- Reading ----------

    /// <summary>
    /// One "Check All". <paramref name="extras"/> resolves to the Key Vault, Graph and Application
    /// Insights sign-ins: they're fetched while Resource Graph answers. <paramref name="emit"/> gets
    /// the card list as soon as Resource Graph has answered, then each resource as its own reads finish.
    /// </summary>
    public static async Task<(Snapshot Snapshot, Raw Raw)> CheckAsync(
        IAzureClient arm, Task<Extras> extras, string tenantId, IReadOnlyList<Subscription> subscriptions,
        Watch watch, LimitSet limits, Action<Progress> emit, ILogger log, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        var ids = subscriptions.Select(s => s.Id).ToList();
        var subNames = subscriptions.ToDictionary(s => s.Id.ToLowerInvariant(), s => s.Name);
        var notes = new List<string>();
        var otherQuery = WatchRules.OtherQuery(watch);

        // Everything that only needs Resource Manager, at once, while the other sign-ins arrive.
        var rowsTask = arm.GraphAsync(ids, ResourceQuery, ct);
        var healthTask = Try(arm.GraphAsync(ids, HealthQuery, ct));
        var stacksTask = Try(arm.GetAsync(StackTable.Path, ct));
        var componentsTask = Try(arm.GraphAsync(ids, ComponentQuery, ct));
        var otherTask = otherQuery is null ? null : Try(arm.GraphAsync(ids, otherQuery, ct));

        var rows = ReadRows(await rowsTask, notes);
        var signIns = await extras;

        var health = new Dictionary<string, Health>();
        var (healthRows, healthError) = await healthTask;
        if (healthRows is not null)
        {
            foreach (var h in healthRows)
            {
                if (h.P("id").Str() is { } id) health[ResourceOfStatus(id)] = new Health(h.P("availabilityState").Str() ?? "", h.P("summary").Str() ?? "");
            }
        }
        else
        {
            log.LogWarning("Resource Health query failed: {Error}", healthError?.Message);
            notes.Add("Resource Health couldn’t be read, so “Down” may be missed.");
        }

        var (stacksJson, stacksError) = await stacksTask;
        var stacks = StackTable.FromJson(stacksJson);
        if (stacksError is not null) log.LogWarning("Web app stacks couldn't be read: {Error}", stacksError.Message);
        if (stacks.IsEmpty) notes.Add("Runtime support dates couldn’t be read, so end-of-life runtimes aren’t flagged.");

        var other = new List<Row>();
        if (otherTask is not null)
        {
            var (otherRows, otherError) = await otherTask;
            if (otherRows is not null) other = ReadRows(otherRows, notes);
            else
            {
                log.LogWarning("Watch list query failed: {Error}", otherError?.Message);
                notes.Add("Resources of other types on your watch list couldn’t be listed.");
            }
        }
        var otherTruncated = other.Count > WatchRules.MaxOther;
        if (otherTruncated) other = other.Take(WatchRules.MaxOther).ToList();

        var included = rows.Where(r => watch.Includes(r.Id, r.Type, r.ResourceGroup, r.SubscriptionId)).Select(r => r.Key).ToHashSet();
        var shown = rows.Where(r => included.Contains(r.Key)).ToList();
        var now = DateTime.UtcNow;
        log.LogInformation("Listed {Rows} resources ({Shown} shown, {Other} of other types) in {Seconds:0.0}s",
            rows.Count, shown.Count, other.Count, (DateTime.UtcNow - started).TotalSeconds);

        var prepared = new Prepared(rows, health, stacks, subNames, limits, now, tenantId);

        // The cards as far as Resource Graph tells, straight away.
        var listed = new List<Resource>();
        var pending = new List<string>();
        foreach (var r in shown)
        {
            var isVault = r.Type == "microsoft.keyvault/vaults";
            var vault = !isVault ? VaultInfo.Pending
                : signIns.Vault is null ? VaultInfo.NoSignIn
                : Secrets.VaultBase(r.VaultUri) is null ? VaultInfo.BadAddress
                : VaultInfo.Pending;
            if (NeedsExtra(r) || (isVault && vault == VaultInfo.Pending)) pending.Add(r.Id);
            if (BuildRow(prepared, r, null, vault, null) is { } card) listed.Add(card);
        }
        listed.AddRange(prepared.LoneCertificates(included));
        listed.AddRange(other.Select(r => OtherCard(r, prepared)));
        emit(new Progress(Listed: listed, Pending: pending, AppsLater: signIns.Graph is not null));

        using var gate = new SemaphoreSlim(Parallel);
        async Task<T> Limited<T>(Func<Task<T>> work)
        {
            await gate.WaitAsync(ct);
            try { return await work(); }
            finally { gate.Release(); }
        }

        var extrasRead = new Dictionary<string, Extra>();
        var fetchExtras = Task.WhenAll(shown.Where(NeedsExtra).Select(r => Limited(async () =>
        {
            var extra = await FetchExtraAsync(arm, r, log, ct);
            lock (extrasRead) extrasRead[r.Key] = extra;
            if (BuildRow(prepared, r, extra, VaultInfo.Pending, null) is { } card) emit(new Progress(One: card));
            return true;
        })));

        var vaultScans = new Dictionary<string, VaultRead>();
        var scanVaults = signIns.Vault is null
            ? Task.CompletedTask
            : Task.WhenAll(shown.Where(r => r.Type == "microsoft.keyvault/vaults" && Secrets.VaultBase(r.VaultUri) is not null).Select(r => Limited(async () =>
            {
                VaultRead read;
                try
                {
                    read = new VaultRead(await Secrets.ScanVaultAsync(signIns.Vault, Secrets.VaultBase(r.VaultUri)!, tenantId, ct), null);
                }
                catch (AzureException e)
                {
                    // The vault's name is fine to log; its item names never are.
                    log.LogInformation("Key Vault {Vault} couldn't be listed: {Error}", r.Name, e.Message);
                    read = new VaultRead(null, e);
                }
                lock (vaultScans) vaultScans[r.Key] = read;
                if (BuildRow(prepared, r, null, VaultInfo.Read, read) is { } card) emit(new Progress(One: card));
                return true;
            })));

        var readApps = signIns.Graph is null ? Task.FromResult<(List<AppRegistration>?, AzureException?)>((null, null)) : Try(Secrets.OwnedAppsAsync(signIns.Graph, ct));
        var components = await componentsTask;
        var logSourcesTask = LogSourcesAsync(signIns.Insights, components.Value, components.Error, Limited<bool>, log, ct);

        await Task.WhenAll(fetchExtras, scanVaults, readApps, logSourcesTask);
        var (logSources, logNote) = logSourcesTask.Result;
        if (logNote is not null) notes.Add(logNote);
        log.LogInformation("Key Vaults: {Read} of {Total} read, {Items} items", vaultScans.Values.Count(v => v.Scan is not null), vaultScans.Count,
            vaultScans.Values.Sum(v => v.Scan?.All.Count ?? 0));
        log.LogInformation("Check finished in {Seconds:0.0}s", (DateTime.UtcNow - started).TotalSeconds);

        var raw = new Raw
        {
            TenantId = tenantId,
            CheckedAt = now,
            SubscriptionCount = subscriptions.Count,
            SubscriptionNames = subNames,
            Rows = rows,
            Included = included,
            Other = other,
            OtherTruncated = otherTruncated,
            Health = health,
            Stacks = stacks,
            Extras = extrasRead,
            VaultScans = vaultScans,
            VaultSignedIn = signIns.Vault is not null,
            Apps = signIns.Graph is null ? null : readApps.Result,
            LogSources = logSources,
            Notes = notes,
        };
        return (Build(raw, limits), raw);
    }

    private static async Task<(T? Value, AzureException? Error)> Try<T>(Task<T> task) where T : class?
    {
        try { return (await task, null); }
        catch (AzureException e) { return (null, e); }
    }

    private static List<Row> ReadRows(List<JsonNode> result, List<string> notes)
    {
        var rows = result.Select(Row.From).Where(r => r is not null).Select(r => r!).ToList();
        var unreadable = result.Count - rows.Count;
        if (unreadable > 0) notes.Add($"{unreadable} resource(s) couldn’t be read and aren’t shown.");
        return rows;
    }

    private static bool NeedsExtra(Row r) =>
        r.Type is "microsoft.web/sites" or "microsoft.web/serverfarms" or "microsoft.sql/managedinstances" or "microsoft.storage/storageaccounts"
        || IsDatabase(r) || r.Type is "microsoft.cache/redis" or "microsoft.servicebus/namespaces";

    private static bool IsDatabase(Row r) =>
        r.Type is "microsoft.sql/servers/databases" or "microsoft.dbforpostgresql/flexibleservers" or "microsoft.dbformysql/flexibleservers";

    private static async Task<Extra> FetchExtraAsync(IAzureClient arm, Row r, ILogger log, CancellationToken ct)
    {
        switch (r.Type)
        {
            case "microsoft.web/sites":
                var config = Try(arm.GetAsync($"{r.Id}/config/web?api-version={SiteApi}", ct));
                // Flex Consumption function apps don't publish HTTP metrics at all.
                var flex = string.Equals(r.SkuName, "FlexConsumption", StringComparison.OrdinalIgnoreCase);
                var metrics = flex
                    ? Task.FromResult<List<Series>?>(null)
                    : MetricsEachAsync(arm, r.Id, r.Name, ["Requests", "Http5xx", "HttpResponseTime"], "Total,Average", "PT1H", 24, log, ct);
                await Task.WhenAll(config, metrics);
                if (config.Result.Error is { } e) log.LogInformation("Settings for {Name}: {Error}", r.Name, e.Message);
                return new Extra(config.Result.Value, metrics.Result);
            case "microsoft.web/serverfarms":
                return new Extra(null, await MetricsEachAsync(arm, r.Id, r.Name, ["CpuPercentage", "MemoryPercentage"], "Average", "PT5M", 1, log, ct));
            case "microsoft.sql/managedinstances":
                return new Extra(null, await MetricsEachAsync(arm, r.Id, r.Name, ["avg_cpu_percent", "storage_space_used_mb", "reserved_storage_mb"], "Average", "PT15M", 2, log, ct));
            case "microsoft.sql/servers/databases":
            {
                // Azure SQL reports storage used only as a maximum, so it's asked for on its own.
                var usage = MetricsEachAsync(arm, r.Id, r.Name, ["cpu_percent", "dtu_consumption_percent"], "Average", "PT5M", 1, log, ct);
                var space = MetricsEachAsync(arm, r.Id, r.Name, ["storage_percent"], "Maximum", "PT5M", 1, log, ct);
                await Task.WhenAll(usage, space);
                return new Extra(null, usage.Result is null && space.Result is null ? null : [.. usage.Result ?? [], .. space.Result ?? []]);
            }
            case "microsoft.dbforpostgresql/flexibleservers" or "microsoft.dbformysql/flexibleservers":
                return new Extra(null, await MetricsEachAsync(arm, r.Id, r.Name, ["cpu_percent", "memory_percent", "storage_percent", "active_connections"], "Average", "PT5M", 1, log, ct));
            case "microsoft.cache/redis":
                return new Extra(null, await MetricsEachAsync(arm, r.Id, r.Name,
                    ["percentProcessorTime", "usedmemorypercentage", "serverLoad", "connectedclients", "operationsPerSecond"], "Maximum", "PT5M", 1, log, ct));
            case "microsoft.servicebus/namespaces":
            {
                // A day of traffic by the hour, what's waiting now, and (Premium only) how loaded the namespace is.
                var traffic = MetricsEachAsync(arm, r.Id, r.Name, ["IncomingMessages", "OutgoingMessages", "ServerErrors", "ThrottledRequests"], "Total", "PT1H", 24, log, ct);
                var waiting = MetricsEachAsync(arm, r.Id, r.Name, ["ActiveMessages", "DeadletteredMessages", "ActiveConnections"], "Average", "PT5M", 1, log, ct);
                var load = MetricsEachAsync(arm, r.Id, r.Name, ["NamespaceCpuUsage", "NamespaceMemoryUsage"], "Maximum", "PT5M", 1, log, ct);
                await Task.WhenAll(traffic, waiting, load);
                var none = traffic.Result is null && waiting.Result is null && load.Result is null;
                return new Extra(null, none ? null : [.. traffic.Result ?? [], .. waiting.Result ?? [], .. load.Result ?? []]);
            }
            case "microsoft.storage/storageaccounts":
                // The account's own traffic, and its table service's (which has its own metrics, under its own id).
                var account = MetricsEachAsync(arm, r.Id, r.Name, ["Transactions", "Availability", "SuccessE2ELatency"], "Total,Average", "PT1H", 24, log, ct);
                var tables = MetricsEachAsync(arm, $"{r.Id}/tableServices/default", r.Name, ["Transactions", "TableCount", "TableEntityCount"], "Total,Average", "PT1H", 24, log, ct);
                await Task.WhenAll(account, tables);
                if (account.Result is null && tables.Result is null) return new Extra(null, null);
                // Accounts without a table service (premium block blob, file storage) just have no table numbers.
                return new Extra(null, [.. account.Result ?? [], .. (tables.Result ?? []).Select(s => s with { Name = TablePrefix + s.Name })]);
            default:
                return new Extra(null, null);
        }
    }

    /// <summary>
    /// One request per metric: a resource that lacks one metric (Logic App Standard sites, some
    /// plan types) answers 400 for the whole request otherwise. Null only when every metric failed.
    /// </summary>
    private static async Task<List<Series>?> MetricsEachAsync(
        IAzureClient arm, string resourceId, string resourceName, string[] names, string aggregation, string interval, int hours, ILogger log, CancellationToken ct)
    {
        var results = await Task.WhenAll(names.Select(n => Try(arm.MetricsAsync(resourceId, n, aggregation, interval, hours, ct))));
        var series = new List<Series>();
        var failed = 0;
        for (var i = 0; i < names.Length; i++)
        {
            if (results[i].Value is { } found) series.AddRange(found);
            else
            {
                failed++;
                log.LogDebug("Metric {Metric} for {Name}: {Error}", names[i], resourceName, results[i].Error?.Message);
            }
        }
        return failed < names.Length ? series : null;
    }

    /// <summary>Application Insights resources, each with the app names its telemetry reports.</summary>
    private static async Task<(List<LogSource> Sources, string? Note)> LogSourcesAsync(
        IAzureClient? insights, List<JsonNode>? components, AzureException? error,
        Func<Func<Task<bool>>, Task<bool>> limited, ILogger log, CancellationToken ct)
    {
        if (components is null)
        {
            log.LogWarning("Application Insights resources couldn't be listed: {Error}", error?.Message);
            return ([], "Application Insights resources couldn’t be listed, so log search isn’t available.");
        }
        var sources = components
            .Where(c => Guard.IsGuid(c.P("appId").Str()) && c.P("id").Str() is not null)
            .Select(c => new LogSource
            {
                Id = c.P("id").Str()!,
                Name = c.P("name").Str() ?? "",
                ResourceGroup = c.P("resourceGroup").Str() ?? "",
                SubscriptionId = c.P("subscriptionId").Str() ?? "",
                AppId = c.P("appId").Str()!,
            }).ToList();
        if (insights is null)
        {
            return (sources, sources.Count > 0 ? "No Application Insights sign-in from the Azure CLI, so log search isn’t available." : null);
        }
        await Task.WhenAll(sources.Select(s => limited(async () =>
        {
            try
            {
                s.Roles = await Logs.RolesAsync(insights, s.AppId, ct);
                s.Readable = true;
            }
            catch (AzureException e)
            {
                log.LogInformation("Application Insights {Name} isn't readable: {Error}", s.Name, e.Message);
                // Private Link refusals are a network limit, not a permission one.
                s.Note = e.Code.Contains("PrivateLink", StringComparison.OrdinalIgnoreCase) ? "private network only"
                    : e.Status is 401 or 403 ? "no access"
                    : "couldn’t be reached";
            }
            return true;
        })));
        return (sources, null);
    }

    // ---------- Building cards (pure: no Azure calls) ----------

    private enum VaultInfo { Pending, Read, NoSignIn, BadAddress }

    private sealed record Cert(string Subject, string Thumbprint, DateTime Expires, Row Row);

    /// <summary>Built once Resource Graph has answered: what every card needs to know about the others.</summary>
    private sealed class Prepared
    {
        public DateTime Now { get; }
        public string TenantId { get; }
        public Dictionary<string, Health> Health { get; }
        public StackTable Stacks { get; }
        public Dictionary<string, Row> Plans { get; }
        public Dictionary<string, string> Subscriptions { get; }
        public LimitSet Limits { get; }
        public List<Cert> Certs { get; }
        /// <summary>Which certificates a site binds (any site, watched or not).</summary>
        public HashSet<string> BoundThumbprints { get; } = [];
        /// <summary>Deployment slots, grouped under their site's lower-cased id.</summary>
        public Dictionary<string, List<Target>> Slots { get; } = new();

        public Prepared(List<Row> rows, Dictionary<string, Health> health, StackTable stacks, Dictionary<string, string> subscriptions,
            LimitSet limits, DateTime now, string tenantId)
        {
            (Now, TenantId, Health, Stacks, Subscriptions, Limits) = (now, tenantId, health, stacks, subscriptions, limits);
            Plans = new Dictionary<string, Row>();
            foreach (var r in rows.Where(r => r.Type == "microsoft.web/serverfarms")) Plans[r.Key] = r;

            Certs = rows.Where(r => r.Type == "microsoft.web/certificates")
                .Select(r => Fmt.ParseUtc(r.ExpirationDate) is { } expires && r.Thumbprint is { } thumb
                    ? new Cert(r.SubjectName ?? r.Name, thumb.ToUpperInvariant(), expires, r)
                    : null)
                .Where(c => c is not null).Select(c => c!).ToList();

            // A certificate belongs to a site only if one of the site's SSL bindings uses its
            // thumbprint; older copies left behind after a renewal don't count.
            foreach (var r in rows.Where(r => r.Type == "microsoft.web/sites"))
            {
                foreach (var thumb in Inventory.BoundThumbprints(r.SslStates).Keys) BoundThumbprints.Add(thumb);
            }
            foreach (var r in rows.Where(r => r.Type == "microsoft.web/sites/slots"))
            {
                var t = SlotTarget(r, this);
                if (!Slots.TryGetValue(t.SiteId.ToLowerInvariant(), out var list)) Slots[t.SiteId.ToLowerInvariant()] = list = [];
                list.Add(t);
            }
            foreach (var list in Slots.Values) list.Sort((a, b) => string.CompareOrdinal(a.Slot, b.Slot));
        }

        /// <summary>Certificates no app uses get a quiet card of their own, as a clean-up list.</summary>
        public IEnumerable<Resource> LoneCertificates(HashSet<string> included) =>
            Certs.Where(c => !BoundThumbprints.Contains(c.Thumbprint) && included.Contains(c.Row.Key)).Select(c => LoneCertificate(c, this));
    }

    /// <summary>
    /// Thumbprint (upper case) → how many of the site's host names are bound with it.
    /// Only live bindings count; "Disabled" entries are host names without TLS.
    /// </summary>
    public static Dictionary<string, int> BoundThumbprints(JsonNode? sslStates)
    {
        var bound = new Dictionary<string, int>();
        foreach (var binding in sslStates.Items())
        {
            var state = binding.P("sslState").Str() ?? "";
            var thumb = binding.P("thumbprint").Str();
            if (thumb is null || state.Equals("Disabled", StringComparison.OrdinalIgnoreCase)) continue;
            var key = thumb.ToUpperInvariant();
            bound[key] = bound.GetValueOrDefault(key) + 1;
        }
        return bound;
    }

    /// <summary>Every card from what a check read, scored against the limits.</summary>
    public static Snapshot Build(Raw raw, LimitSet limits)
    {
        var p = new Prepared(raw.Rows, raw.Health, raw.Stacks, raw.SubscriptionNames, limits, raw.CheckedAt, raw.TenantId);
        var notes = new List<string>(raw.Notes);
        var resources = new List<Resource>();
        var missing = 0;

        foreach (var r in raw.Rows.Where(r => raw.Included.Contains(r.Key)))
        {
            raw.Extras.TryGetValue(r.Key, out var extra);
            // A paused or stopped database has no numbers to read; that isn't a failed read.
            var resting = IsDatabase(r) && r.State is "Paused" or "Stopped";
            if (NeedsExtra(r) && !resting && (extra is null || (extra.Config is null && extra.Metrics is null))) missing++;
            raw.VaultScans.TryGetValue(r.Key, out var read);
            var vault = read is not null ? VaultInfo.Read : raw.VaultSignedIn ? VaultInfo.BadAddress : VaultInfo.NoSignIn;
            if (BuildRow(p, r, extra, vault, read) is { } card) resources.Add(card);
        }
        if (missing > 0) notes.Add($"Settings and metrics couldn’t be read for {missing} resource(s).");

        // Each plan lists its apps and their slots, so any of them can be restarted from the plan.
        var sitePlan = raw.Rows.Where(r => r.Type == "microsoft.web/sites" && r.ServerFarmId is not null)
            .GroupBy(r => r.Key).ToDictionary(g => g.Key, g => g.First().ServerFarmId!.ToLowerInvariant());
        var planTargets = new Dictionary<string, List<Target>>();
        foreach (var res in resources)
        {
            if (!sitePlan.TryGetValue(res.Id.ToLowerInvariant(), out var planId)) continue;
            if (!planTargets.TryGetValue(planId, out var list)) planTargets[planId] = list = [];
            list.Add(new Target(res.Id, res.Id, res.Name, null, res.Level, res.StatusText, res.Address, res.Actions));
            list.AddRange(res.Targets);
        }
        foreach (var res in resources.Where(r => r.Kind == ResourceKind.AppServicePlan))
        {
            if (planTargets.TryGetValue(res.Id.ToLowerInvariant(), out var targets)) res.Targets = targets;
        }

        // Each app links to the Application Insights resource whose telemetry carries its name.
        var readable = raw.LogSources.Where(s => s.Readable).ToList();
        foreach (var res in resources.Where(r => r.Id.Contains("/providers/microsoft.web/sites/", StringComparison.OrdinalIgnoreCase)))
        {
            res.Logs = readable.Select(s => Logs.RoleForSite(s.Roles, res.Name) is { } role ? new LogLink(s.Id, role) : null).FirstOrDefault(l => l is not null)
                ?? readable.Where(s => s.Name.Equals(res.Name, StringComparison.OrdinalIgnoreCase)).Select(s => new LogLink(s.Id, res.Name)).FirstOrDefault();
        }

        resources.AddRange(p.LoneCertificates(raw.Included));
        resources.AddRange(raw.Other.Select(r => OtherCard(r, p)));
        if (raw.OtherTruncated)
        {
            notes.Add($"Your watch list adds more than {WatchRules.MaxOther} resources of other types, so only the first {WatchRules.MaxOther} are shown.");
        }
        if (raw.Apps is not { } appsRead)
        {
            notes.Add("No Microsoft Graph sign-in from the Azure CLI, so app registration secrets weren’t checked.");
        }
        else if (appsRead.Apps is { } apps)
        {
            resources.AddRange(apps.Select(a => Secrets.AppResource(a, raw.TenantId, p.Now, limits.Defaults.Expiry)));
        }
        else
        {
            notes.Add("App registrations couldn’t be read from Microsoft Graph, so their secrets weren’t checked.");
        }

        return new Snapshot
        {
            TenantId = raw.TenantId,
            CheckedAt = Fmt.Iso(raw.CheckedAt),
            SubscriptionCount = raw.SubscriptionCount,
            Resources = resources,
            LogSources = raw.LogSources,
            Notes = notes,
        };
    }

    /// <summary>
    /// One card from one Resource Graph row. Null for rows that don't get a card of their own
    /// (slots and certificates, which show inside the sites that use them).
    /// </summary>
    private static Resource? BuildRow(Prepared p, Row r, Extra? extra, VaultInfo vault, VaultRead? read)
    {
        switch (r.Type)
        {
            case "microsoft.web/sites":
                var bindings = BoundThumbprints(r.SslStates);
                var mine = p.Certs.Where(c => bindings.ContainsKey(c.Thumbprint)).Select(c => (c, bindings[c.Thumbprint])).ToList();
                return Site(r, extra, mine, p.Slots.GetValueOrDefault(r.Key) ?? [], p);
            case "microsoft.web/serverfarms": return Plan(r, extra, p);
            case "microsoft.sql/managedinstances": return ManagedInstance(r, extra, p);
            case "microsoft.storage/storageaccounts": return StorageAccount(r, extra, p);
            case "microsoft.sql/servers/databases" or "microsoft.dbforpostgresql/flexibleservers" or "microsoft.dbformysql/flexibleservers":
                return Database(r, extra, p);
            case "microsoft.cache/redis": return Redis(r, extra, p);
            case "microsoft.servicebus/namespaces": return ServiceBus(r, extra, p);
            case "microsoft.logic/workflows": return Simple(r, ResourceKind.LogicApp, p);
            case "microsoft.datafactory/factories": return Simple(r, ResourceKind.DataFactory, p);
            case "microsoft.keyvault/vaults":
                var res = Simple(r, ResourceKind.KeyVault, p);
                res.Links = Links.All(p.TenantId, r.Id, null, LinkKind.Secrets, LinkKind.Portal, LinkKind.Diagnose);
                switch (vault)
                {
                    case VaultInfo.Read when read is not null:
                        Secrets.ApplyVault(res, read, p.Now, p.Limits.Defaults.Expiry);
                        break;
                    case VaultInfo.NoSignIn:
                        res.Note = "Vigil couldn’t get a Key Vault sign-in from the Azure CLI, so expiry dates weren’t read.";
                        break;
                    case VaultInfo.BadAddress:
                        res.Note = "This vault’s address wasn’t recognised, so its expiry dates weren’t read.";
                        break;
                }
                return res;
            default:
                return null;
        }
    }

    /// <summary>".../providers/Microsoft.ResourceHealth/availabilityStatuses/current" → the resource's id.</summary>
    public static string ResourceOfStatus(string statusId)
    {
        var id = statusId.ToLowerInvariant();
        var at = id.IndexOf("/providers/microsoft.resourcehealth/", StringComparison.Ordinal);
        return at >= 0 ? id[..at] : id;
    }

    /// <summary>"canadacentral" → "Canada Central".</summary>
    public static string Region(string location)
    {
        string[] words =
        [
            "canada", "central", "east", "west", "north", "south", "us", "europe", "uk", "asia", "pacific", "australia",
            "france", "germany", "sweden", "switzerland", "norway", "italy", "spain", "poland", "japan", "korea", "india",
            "brazil", "uae", "qatar", "israel", "mexico", "africa",
        ];
        var rest = location.ToLowerInvariant();
        var parts = new List<string>();
        while (rest.Length > 0)
        {
            var word = words.FirstOrDefault(w => rest.StartsWith(w, StringComparison.Ordinal));
            if (word is null)
            {
                parts.Add(rest);
                break;
            }
            parts.Add(word is "us" or "uk" or "uae" ? word.ToUpperInvariant() : Fmt.Capitalise(word));
            rest = rest[word.Length..];
        }
        return string.Join(" ", parts);
    }

    private static string LastSegment(string id) => id[(id.LastIndexOf('/') + 1)..];

    private static List<Fact> BaseFacts(Row r, Prepared p)
    {
        var facts = new List<Fact> { new("Region", Region(r.Location)), new("Resource group", r.ResourceGroup) };
        if (p.Subscriptions.TryGetValue(r.SubscriptionId.ToLowerInvariant(), out var name)) facts.Add(new Fact("Subscription", name));
        return facts;
    }

    private static (Issue? Issue, bool Available) HealthIssue(Row r, Prepared p) =>
        p.Health.TryGetValue(r.Key, out var h) ? (Checks.Availability(h.State, h.Summary), h.State == "Available") : (null, false);

    private static Resource Finish(Row r, ResourceKind kind, string subtitle, IEnumerable<Issue> found, bool known, string allGood, Prepared p)
    {
        var issues = Checks.Rank(found);
        var level = issues.Count == 0 && !known ? Level.Unknown : Checks.Overall(issues);
        return new Resource
        {
            Id = r.Id,
            Name = r.Name,
            Kind = kind,
            TypeLabel = kind.Label(),
            Subtitle = subtitle,
            SubscriptionId = r.SubscriptionId.ToLowerInvariant(),
            ResourceGroup = r.ResourceGroup,
            Location = r.Location,
            Level = level,
            StatusText = level == Level.Unknown ? "Not checked yet" : Checks.StatusText(issues, allGood),
            Issues = issues,
            // Certificates have no Diagnose and solve problems in the portal.
            Links = kind == ResourceKind.Certificate
                ? Links.All(p.TenantId, r.Id, null, LinkKind.Portal)
                : Links.All(p.TenantId, r.Id, null, LinkKind.Portal, LinkKind.Diagnose),
        };
    }

    /// <summary>A deployment slot as a row in its site's (and plan's) detail panel.</summary>
    private static Target SlotTarget(Row r, Prepared p)
    {
        var parts = r.Id.Split('/');
        var siteId = string.Join("/", parts.Take(9));
        var siteName = parts.Length > 8 ? parts[8] : "";
        var (level, status) = (p.Health.GetValueOrDefault(r.Key)?.State, r.State) switch
        {
            ("Unavailable", _) => (Level.Error, "Down"),
            ("Degraded", _) => (Level.Warning, "Degraded"),
            // A stopped slot is usually an idle staging slot, not a problem.
            (_, "Stopped") => (Level.Unknown, "Stopped"),
            (_, { } s) => (Level.Ok, s),
            _ => (Level.Unknown, "State unknown"),
        };
        return new Target(r.Id, siteId, siteName, parts[^1], level, status, r.DefaultHostName, SiteActions.Available(r.State));
    }

    private static Resource Site(Row r, Extra? extra, List<(Cert Cert, int Domains)> certs, List<Target> slots, Prepared p)
    {
        var kindText = (r.Kind ?? "").ToLowerInvariant();
        var kind = kindText.Contains("workflowapp") ? ResourceKind.LogicApp
            : kindText.Contains("functionapp") ? ResourceKind.FunctionApp
            : ResourceKind.AppService;
        var cfg = extra?.Config.P("properties");
        var metrics = extra?.Metrics;
        var limits = p.Limits.For(r.Id);
        var stopped = r.State == "Stopped";

        var issues = new List<Issue>();
        if (HealthIssue(r, p).Issue is { } down) issues.Add(down);
        if (stopped)
        {
            issues.Add(new Issue(IssueKind.Stopped, Level.Warning, "Stopped", "The app is stopped in Azure. Start it if it should be serving."));
        }
        foreach (var (cert, domains) in certs)
        {
            if (Checks.Certificate(cert.Subject, domains, cert.Expires, p.Now, limits.Expiry) is { } expiring) issues.Add(expiring);
        }

        var runtime = cfg is null ? null : StackTable.SiteRuntime(cfg.P("linuxFxVersion").Str(), cfg.P("netFrameworkVersion").Str());
        var runtimeText = runtime is null ? null : StackTable.RuntimeLabel(runtime);
        var runtimeIssue = runtime is null ? null : Checks.Runtime(runtimeText!, p.Stacks.EndOfLife(runtime), DateOnly.FromDateTime(p.Now));
        // A minor note for every app, not a problem: it never puts the card in Needs Attention.

        var (settingIssues, passed) = Checks.Settings(new SiteSettings(
            r.HttpsOnly, cfg.P("ftpsState").Str(), cfg.P("minTlsVersion").Str(), cfg.P("remoteDebuggingEnabled").Bool()));
        issues.AddRange(settingIssues);
        if (runtime is not null && runtimeIssue is null && !p.Stacks.IsEmpty) passed.Add("Supported runtime");
        if (cfg.P("healthCheckPath").Str() is not null) passed.Add("Health check path");

        var errors = metrics.Find("Http5xx")?.SumTotal();
        var response = metrics.Find("HttpResponseTime")?.MeanAverage();
        if (errors is { } e5 && Checks.ErrorSpike(e5, limits.Errors) is { } spike) issues.Add(spike);

        var subtitle = runtimeText is null ? kind.Label() : $"{kind.Label()} · {runtimeText}";
        var known = cfg is not null || metrics is not null || p.Health.ContainsKey(r.Key);
        var res = Finish(r, kind, subtitle, issues, known, stopped ? "Stopped" : "All good", p);

        res.Address = r.DefaultHostName;
        res.Passed = passed;
        if (runtimeIssue is not null) res.Notices = [runtimeIssue with { Level = Level.Ok }];
        res.LimitKinds = ["errors"];
        res.Stats =
        [
            new Stat("5xx · 24 h", errors is { } n ? Fmt.Count(n) : "—",
                errors is { } a && limits.Errors.Urgent is { } u && a >= u ? Level.Error
                : errors is { } b && b >= limits.Errors.Warning ? Level.Warning
                : Level.Ok),
            new Stat("Response", response is { } s ? $"{Fmt.Whole(s * 1000)} ms" : "—", Level.Ok),
        ];
        if (metrics is not null)
        {
            var requests = metrics.Find("Requests")?.Points ?? [];
            var fives = metrics.Find("Http5xx")?.Points ?? [];
            res.Hourly = requests.Select((pt, i) => new HourPoint(pt.Total ?? 0, i < fives.Count ? fives[i].Total ?? 0 : 0)).ToList();
        }
        var facts = new List<Fact>();
        if (r.ServerFarmId is { } planId)
        {
            var sku = p.Plans.GetValueOrDefault(planId.ToLowerInvariant())?.SkuName;
            facts.Add(new Fact("Plan", sku is null ? LastSegment(planId) : $"{LastSegment(planId)} · {sku}"));
        }
        facts.AddRange(BaseFacts(r, p));
        res.Facts = facts;
        res.Links = res.Address is null
            ? Links.All(p.TenantId, r.Id, null, LinkKind.LogStream, LinkKind.Portal, LinkKind.Diagnose)
            : Links.All(p.TenantId, r.Id, res.Address, LinkKind.Site, LinkKind.LogStream, LinkKind.Portal, LinkKind.Diagnose);
        res.Actions = SiteActions.Available(r.State);
        if (slots.Count > 0)
        {
            res.Facts.Add(new Fact("Deployment slots", string.Join(", ", slots.Select(s => s.Slot))));
            res.Targets = [.. slots];
        }
        return res;
    }

    private static Resource Plan(Row r, Extra? extra, Prepared p)
    {
        var metrics = extra?.Metrics;
        var sku = r.SkuName ?? "—";
        var apps = r.NumberOfSites;
        var cpu = metrics.Find("CpuPercentage")?.LastAverage();
        var memory = metrics.Find("MemoryPercentage")?.LastAverage();
        var appsText = apps switch { 1 => "1 app", null => "apps unknown", _ => $"{apps} apps" };
        var limits = p.Limits.For(r.Id);

        var issues = new List<Issue>();
        if (HealthIssue(r, p).Issue is { } down) issues.Add(down);
        if (memory is { } m && Checks.Usage(IssueKind.Memory, $"Memory {Fmt.Whole(m)}% across {appsText}", m,
                "Apps on this plan may slow down or restart. Scale up, or move an app to another plan.", limits.Memory) is { } memoryIssue)
        {
            issues.Add(memoryIssue);
        }
        if (cpu is { } c && Checks.Usage(IssueKind.Cpu, $"CPU {Fmt.Whole(c)}% across {appsText}", c,
                "Sustained high CPU slows every app on the plan. Scale up or out.", limits.Cpu) is { } cpuIssue)
        {
            issues.Add(cpuIssue);
        }
        if (Checks.EmptyPlan(sku, r.SkuTier ?? "", apps) is { } empty) issues.Add(empty);

        var known = metrics is not null || p.Health.ContainsKey(r.Key);
        var res = Finish(r, ResourceKind.AppServicePlan, $"App Service Plan · {sku} · {appsText}", issues, known, $"All good · {appsText}", p);
        if (cpu is { } cpuNow) res.Rings.Add(MakeRing("CPU", cpuNow, "average, last 5 min", limits.Cpu));
        if (memory is { } memoryNow) res.Rings.Add(MakeRing("Memory", memoryNow, "average, last 5 min", limits.Memory));
        res.Facts = [new Fact("Pricing tier", sku), .. BaseFacts(r, p)];
        res.Links = Links.All(p.TenantId, r.Id, null, LinkKind.Metrics, LinkKind.Portal, LinkKind.Diagnose);
        res.LimitKinds = ["cpu", "memory"];
        return res;
    }

    private static Resource ManagedInstance(Row r, Extra? extra, Prepared p)
    {
        var metrics = extra?.Metrics;
        var cpu = metrics.Find("avg_cpu_percent")?.LastAverage();
        var usedMb = metrics.Find("storage_space_used_mb")?.LastAverage();
        var reservedMb = metrics.Find("reserved_storage_mb")?.LastAverage() ?? (r.StorageSizeGb is { } g ? g * 1024.0 : null);
        if (reservedMb is <= 0) reservedMb = null;
        (double Percent, double Used, double Total)? storage = usedMb is { } used && reservedMb is { } total ? (used / total * 100, used, total) : null;
        static string Size(double mb) => mb >= 1024.0 * 1024.0 ? $"{mb / 1024 / 1024:0.0} TB" : $"{Fmt.Whole(mb / 1024)} GB";
        var limits = p.Limits.For(r.Id);

        var issues = new List<Issue>();
        if (HealthIssue(r, p).Issue is { } down) issues.Add(down);
        if (storage is { } st && Checks.Usage(IssueKind.Storage, $"Storage {Fmt.Whole(st.Percent)}% of {Size(st.Total)}", st.Percent,
                "Writes fail once it’s full. Raise the reserved storage or clean up first.", limits.Storage) is { } storageIssue)
        {
            issues.Add(storageIssue);
        }
        if (cpu is { } c && Checks.Usage(IssueKind.Cpu, $"CPU {Fmt.Whole(c)}%", c,
                "Sustained high CPU slows every database on the instance.", limits.Cpu) is { } cpuIssue)
        {
            issues.Add(cpuIssue);
        }

        var vcores = r.VCores is { } v ? $" · {v} vCores" : "";
        var known = metrics is not null || p.Health.ContainsKey(r.Key);
        var allGood = r.State is null or "Ready" ? "All good" : r.State;
        var res = Finish(r, ResourceKind.SqlManagedInstance, $"SQL Managed Instance{vcores}", issues, known, allGood, p);
        if (storage is { } s) res.Rings.Add(MakeRing("Storage", s.Percent, $"{Size(s.Used)} of {Size(s.Total)}", limits.Storage));
        if (cpu is { } cpuNow) res.Rings.Add(MakeRing("CPU", cpuNow, "average, last 15 min", limits.Cpu));
        res.Facts = [new Fact("Tier", $"{r.SkuTier ?? "—"}{vcores}"), .. BaseFacts(r, p)];
        res.Links = Links.All(p.TenantId, r.Id, null, LinkKind.Metrics, LinkKind.Portal, LinkKind.Diagnose);
        res.LimitKinds = ["cpu", "storage"];
        return res;
    }

    /// <summary>An Azure SQL database, or a PostgreSQL or MySQL flexible server: CPU, memory where Azure reports it, and storage.</summary>
    private static Resource Database(Row r, Extra? extra, Prepared p)
    {
        var metrics = extra?.Metrics;
        var limits = p.Limits.For(r.Id);
        var sql = r.Type == "microsoft.sql/servers/databases";
        var engine = sql ? "SQL Database" : r.Type.Contains("postgresql", StringComparison.Ordinal) ? "PostgreSQL" : "MySQL";
        var cpu = metrics.Find("cpu_percent")?.LastAverage();
        var memory = metrics.Find("memory_percent")?.LastAverage();
        var storage = metrics.Find("storage_percent")?.LastAverage();
        var dtu = metrics.Find("dtu_consumption_percent")?.LastAverage();
        var connections = metrics.Find("active_connections")?.LastAverage();

        var issues = new List<Issue>();
        var (down, available) = HealthIssue(r, p);
        if (down is not null) issues.Add(down);
        if (storage is { } st && Checks.Usage(IssueKind.Storage, $"Storage {Fmt.Whole(st)}% used", st,
                "Writes fail once it’s full. Raise the maximum size, or clean up first.", limits.Storage) is { } storageIssue)
        {
            issues.Add(storageIssue);
        }
        if (memory is { } m && Checks.Usage(IssueKind.Memory, $"Memory {Fmt.Whole(m)}%", m,
                "Queries slow down as the server runs out of memory. Scale up, or look for the queries using it.", limits.Memory) is { } memoryIssue)
        {
            issues.Add(memoryIssue);
        }
        if (cpu is { } c && Checks.Usage(IssueKind.Cpu, $"CPU {Fmt.Whole(c)}%", c,
                "Sustained high CPU slows every query. Scale up, or find the queries behind it in Query Performance Insight.", limits.Cpu) is { } cpuIssue)
        {
            issues.Add(cpuIssue);
        }

        // An Azure SQL database's id ends ".../servers/{server}/databases/{name}".
        var parts = r.Id.Split('/');
        var server = sql && parts.Length > 8 ? parts[8] : null;
        var subtitle = string.Join(" · ", new[] { engine, server, r.SkuName }.Where(s => s is not null));
        var paused = r.State is "Paused" or "Stopped";
        var known = metrics is not null || down is not null || available;
        var allGood = r.State is null or "Online" or "Ready" ? "All good" : r.State;
        var res = Finish(r, ResourceKind.Database, subtitle, issues, known || paused, allGood, p);
        if (cpu is { } cpuNow) res.Rings.Add(MakeRing("CPU", cpuNow, "average, last 5 min", limits.Cpu));
        if (memory is { } memoryNow) res.Rings.Add(MakeRing("Memory", memoryNow, "average, last 5 min", limits.Memory));
        if (storage is { } storageNow) res.Rings.Add(MakeRing("Storage", storageNow, "of its maximum size", limits.Storage));
        var facts = new List<Fact> { new("Engine", engine) };
        if (server is not null) facts.Add(new Fact("Server", server));
        if (r.SkuName is not null) facts.Add(new Fact("Size", r.SkuTier is null || r.SkuTier == r.SkuName ? r.SkuName : $"{r.SkuName} · {r.SkuTier}"));
        if (dtu is { } d) facts.Add(new Fact("DTU used", $"{Fmt.Whole(d)}%"));
        if (connections is { } n) facts.Add(new Fact("Active connections", Fmt.Count(n)));
        if (r.State is not null) facts.Add(new Fact("State", r.State));
        facts.AddRange(BaseFacts(r, p));
        res.Facts = facts;
        res.Links = Links.All(p.TenantId, r.Id, null, LinkKind.Metrics, LinkKind.Portal, LinkKind.Diagnose);
        res.LimitKinds = memory is not null || !sql ? ["cpu", "memory", "storage"] : ["cpu", "storage"];
        return res;
    }

    /// <summary>Azure Cache for Redis: CPU, memory used, and server load (the busiest of the last five minutes).</summary>
    private static Resource Redis(Row r, Extra? extra, Prepared p)
    {
        var metrics = extra?.Metrics;
        var limits = p.Limits.For(r.Id);
        var cpu = metrics.Find("percentProcessorTime")?.LastAverage();
        var memory = metrics.Find("usedmemorypercentage")?.LastAverage();
        var load = metrics.Find("serverLoad")?.LastAverage();
        var clients = metrics.Find("connectedclients")?.LastAverage();
        var operations = metrics.Find("operationsPerSecond")?.LastAverage();

        var issues = new List<Issue>();
        var (down, available) = HealthIssue(r, p);
        if (down is not null) issues.Add(down);
        if (memory is { } m && Checks.Usage(IssueKind.Memory, $"Memory {Fmt.Whole(m)}% used", m,
                "Redis starts evicting keys, or refusing writes, once memory is full. Scale up, or shorten how long keys live.", limits.Memory) is { } memoryIssue)
        {
            issues.Add(memoryIssue);
        }
        // Redis runs commands on one thread, so server load is the number that says it can't keep up.
        var busiest = cpu is null ? load : load is null ? cpu : Math.Max(cpu.Value, load.Value);
        if (busiest is { } b && Checks.Usage(IssueKind.Cpu, b == load ? $"Server load {Fmt.Whole(b)}%" : $"CPU {Fmt.Whole(b)}%", b,
                "Commands queue up and clients time out when Redis is this busy. Scale up, or look for slow commands.", limits.Cpu) is { } cpuIssue)
        {
            issues.Add(cpuIssue);
        }

        var known = metrics is not null || down is not null || available;
        var res = Finish(r, ResourceKind.RedisCache, r.SkuName is null ? "Redis Cache" : $"Redis Cache · {r.SkuName}", issues, known, "All good", p);
        if (cpu is { } cpuNow) res.Rings.Add(MakeRing("CPU", cpuNow, "highest, last 5 min", limits.Cpu));
        if (memory is { } memoryNow) res.Rings.Add(MakeRing("Memory", memoryNow, "highest, last 5 min", limits.Memory));
        if (load is { } loadNow) res.Rings.Add(MakeRing("Server load", loadNow, "highest, last 5 min", limits.Cpu));
        res.Stats =
        [
            new Stat("Clients", clients is { } c ? Fmt.Count(c) : "—", Level.Ok),
            new Stat("Operations / s", operations is { } o ? Fmt.Count(o) : "—", Level.Ok),
        ];
        res.Facts = [.. r.SkuName is null ? Array.Empty<Fact>() : [new Fact("Tier", r.SkuName)], .. BaseFacts(r, p)];
        res.Links = Links.All(p.TenantId, r.Id, null, LinkKind.Metrics, LinkKind.Portal, LinkKind.Diagnose);
        res.LimitKinds = ["cpu", "memory"];
        return res;
    }

    /// <summary>A Service Bus namespace: messages in and out over a day, what's waiting, and its CPU and memory on Premium.</summary>
    private static Resource ServiceBus(Row r, Extra? extra, Prepared p)
    {
        var metrics = extra?.Metrics;
        var limits = p.Limits.For(r.Id);
        var incoming = metrics.Find("IncomingMessages")?.SumTotal();
        var outgoing = metrics.Find("OutgoingMessages")?.SumTotal();
        var serverErrors = metrics.Find("ServerErrors")?.SumTotal();
        var throttled = metrics.Find("ThrottledRequests")?.SumTotal();
        var active = metrics.Find("ActiveMessages")?.LastAverage();
        var deadLettered = metrics.Find("DeadletteredMessages")?.LastAverage();
        var connections = metrics.Find("ActiveConnections")?.LastAverage();
        var cpu = metrics.Find("NamespaceCpuUsage")?.LastAverage();
        var memory = metrics.Find("NamespaceMemoryUsage")?.LastAverage();

        var issues = new List<Issue>();
        var (down, available) = HealthIssue(r, p);
        if (down is not null) issues.Add(down);
        if (serverErrors is { } e && Checks.ErrorSpike(e, limits.Errors) is { } spike)
        {
            issues.Add(spike with { Detail = "Requests the namespace itself failed in the last 24 hours. Its Metrics page in the portal shows when." });
        }
        if (throttled is { } t && Checks.Throttled(t) is { } slowed) issues.Add(slowed);
        if (memory is { } m && Checks.Usage(IssueKind.Memory, $"Memory {Fmt.Whole(m)}%", m,
                "A namespace this full of messages starts throttling. Add messaging units, or drain the queues that are backing up.", limits.Memory) is { } memoryIssue)
        {
            issues.Add(memoryIssue);
        }
        if (cpu is { } c && Checks.Usage(IssueKind.Cpu, $"CPU {Fmt.Whole(c)}%", c,
                "A namespace this busy starts throttling. Add messaging units, or spread the load.", limits.Cpu) is { } cpuIssue)
        {
            issues.Add(cpuIssue);
        }

        var known = metrics is not null || down is not null || available;
        var res = Finish(r, ResourceKind.ServiceBus, r.SkuName is null ? "Service Bus" : $"Service Bus · {r.SkuName}", issues, known, "All good", p);
        if (cpu is { } cpuNow) res.Rings.Add(MakeRing("CPU", cpuNow, "highest, last 5 min", limits.Cpu));
        if (memory is { } memoryNow) res.Rings.Add(MakeRing("Memory", memoryNow, "highest, last 5 min", limits.Memory));
        res.Stats =
        [
            new Stat("Incoming · 24 h", incoming is { } i ? Fmt.Count(i) : "—", Level.Ok),
            new Stat("Outgoing · 24 h", outgoing is { } o ? Fmt.Count(o) : "—", Level.Ok),
            new Stat("Waiting now", active is { } a ? Fmt.Count(a) : "—", Level.Ok),
            // Dead-lettered messages are worth a look, but only you know whether they're a problem.
            new Stat("Dead-lettered", deadLettered is { } d ? Fmt.Count(d) : "—", deadLettered is > 0 ? Level.Warning : Level.Ok),
        ];
        var errorsByHour = metrics.Find("ServerErrors")?.Points ?? [];
        res.Hourly = (metrics.Find("IncomingMessages")?.Points ?? [])
            .Select((pt, n) => new HourPoint(pt.Total ?? 0, n < errorsByHour.Count ? errorsByHour[n].Total ?? 0 : 0)).ToList();
        var facts = new List<Fact>();
        if (r.SkuName is not null) facts.Add(new Fact("Tier", r.SkuName));
        if (connections is { } n2) facts.Add(new Fact("Active connections", Fmt.Count(n2)));
        if (serverErrors is { } se) facts.Add(new Fact("Server errors · 24 h", Fmt.Count(se)));
        if (throttled is { } th) facts.Add(new Fact("Throttled requests · 24 h", Fmt.Count(th)));
        facts.AddRange(BaseFacts(r, p));
        res.Facts = facts;
        res.Links = Links.All(p.TenantId, r.Id, null, LinkKind.Metrics, LinkKind.Portal, LinkKind.Diagnose);
        // CPU and memory are only reported for Premium namespaces.
        res.LimitKinds = cpu is not null || memory is not null ? ["cpu", "memory", "errors"] : ["errors"];
        return res;
    }

    /// <summary>A storage account: its traffic over a day, how much of it succeeded, and what its table service holds.</summary>
    private static Resource StorageAccount(Row r, Extra? extra, Prepared p)
    {
        var metrics = extra?.Metrics;
        var requests = metrics.Find("Transactions")?.SumTotal();
        var tableRequests = metrics.Find(TablePrefix + "Transactions")?.SumTotal();
        var availability = metrics.Find("Availability")?.MeanAverage();
        var latency = metrics.Find("SuccessE2ELatency")?.MeanAverage();
        var tableCount = metrics.Find(TablePrefix + "TableCount")?.LastAverage();
        var entities = metrics.Find(TablePrefix + "TableEntityCount")?.LastAverage();

        var issues = new List<Issue>();
        var (down, available) = HealthIssue(r, p);
        if (down is not null) issues.Add(down);
        if (availability is { } a && Checks.LowAvailability(a) is { } low) issues.Add(low);

        var known = metrics is not null || down is not null || available;
        var res = Finish(r, ResourceKind.StorageAccount, r.SkuName is null ? "Storage Account" : $"Storage Account · {r.SkuName}", issues, known, "All good", p);
        res.Stats =
        [
            new Stat("Requests · 24 h", requests is { } n ? Fmt.Count(n) : "—", Level.Ok),
            new Stat("Table requests · 24 h", tableRequests is { } t ? Fmt.Count(t) : "—", Level.Ok),
            new Stat("Availability", availability is { } v ? $"{v:0.0}%" : "—", availability is { } s ? (s < 95 ? Level.Error : s < 99 ? Level.Warning : Level.Ok) : Level.Ok),
        ];
        res.Hourly = (metrics.Find("Transactions")?.Points ?? []).Select(pt => new HourPoint(pt.Total ?? 0, 0)).ToList();
        var facts = new List<Fact>();
        if (tableCount is { } tc) facts.Add(new Fact("Tables", Fmt.Count(tc)));
        if (entities is { } e) facts.Add(new Fact("Table entities", Fmt.Count(e)));
        if (latency is { } ms) facts.Add(new Fact("Response time", $"{Fmt.Whole(ms)} ms on average, end to end"));
        if (r.Kind is not null) facts.Add(new Fact("Account kind", r.Kind));
        facts.AddRange(BaseFacts(r, p));
        res.Facts = facts;
        res.Links = Links.All(p.TenantId, r.Id, null, LinkKind.Metrics, LinkKind.Portal, LinkKind.Diagnose);
        return res;
    }

    /// <summary>Logic Apps, Data Factory and Key Vaults: listed, with Resource Health.</summary>
    private static Resource Simple(Row r, ResourceKind kind, Prepared p)
    {
        var (down, available) = HealthIssue(r, p);
        var subtitle = kind == ResourceKind.LogicApp && r.State is not null ? $"{kind.Label()} · {r.State}" : kind.Label();
        var allGood = kind == ResourceKind.LogicApp && r.State == "Disabled" ? "Disabled" : "Available";
        var res = Finish(r, kind, subtitle, down is null ? [] : [down], down is not null || available, allGood, p);
        if (res.Level == Level.Unknown) res.StatusText = "No Resource Health data from Azure";
        res.Facts = BaseFacts(r, p);
        return res;
    }

    /// <summary>
    /// A certificate no app is using. Its expiry affects nobody, so it isn't an issue; the card says
    /// "not in use" so old copies left behind after renewals are easy to find and delete.
    /// </summary>
    private static Resource LoneCertificate(Cert c, Prepared p)
    {
        var date = Fmt.Day(c.Expires);
        var status = c.Expires <= p.Now ? $"Not in use · expired {date}" : $"Not in use · expires {date}";
        var res = Finish(c.Row, ResourceKind.Certificate, $"Certificate · {c.Subject}", [], true, status, p);
        res.Facts = [new Fact("Expires", date), .. BaseFacts(c.Row, p)];
        return res;
    }

    private static Ring MakeRing(string label, double percent, string detail, Band band) =>
        new(label, (int)Math.Round(Math.Clamp(percent, 0, 100)), Checks.UsageLevel(percent, band), detail);

    /// <summary>A resource of another type, from your watch list: Resource Health, and where it is.</summary>
    private static Resource OtherCard(Row r, Prepared p)
    {
        var label = Fmt.Capitalise(WatchRules.TypeLabel(r.Type));
        var (down, available) = HealthIssue(r, p);
        var res = Finish(r, ResourceKind.Other, r.SkuName is null ? label : $"{label} · {r.SkuName}", down is null ? [] : [down],
            down is not null || available, "Available", p);
        res.TypeLabel = label;
        if (res.Level == Level.Unknown) res.StatusText = "No Resource Health data from Azure";
        res.Facts = [new Fact("Type", r.Type), .. BaseFacts(r, p)];
        return res;
    }
}
