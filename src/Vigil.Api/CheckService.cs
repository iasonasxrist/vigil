// Holds each Azure account's last check, runs "Check All" (on open, every 15 minutes, and on
// demand), and is the one place the endpoints go through to reach Azure.

using System.Collections.Concurrent;
using Vigil.Api.Azure;
using Vigil.Api.Demo;

namespace Vigil.Api;

public sealed record ErrorInfo(AppErrorKind Kind, string Message);

/// <summary>What the page is sent for one account.</summary>
/// <param name="Pending">Ids whose cards are still being read in the check that's running.</param>
/// <param name="FromCache">The cards are from the last run of Vigil, shown while a fresh check runs.</param>
public sealed record TenantView(Snapshot? Snapshot, bool Checking, List<string> Pending, bool FromCache, ErrorInfo? Error, string? NextCheckAt);

public sealed class VigilOptions
{
    public bool Demo { get; init; }
    public string DataDir { get; init; } = "";
    public TimeSpan Interval { get; init; } = TimeSpan.FromMinutes(15);
}

public sealed class CheckService(
    IAzCli az, LimitStore limits, WatchStore watches, AlertMemory memory, EventBus bus, VigilOptions options, DemoAzure demo,
    ILogger<CheckService> log)
{
    private sealed class State
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public readonly object Sync = new();
        public Snapshot? Snapshot;
        public Raw? Raw;
        public bool Checking;
        public bool FromCache;
        public HashSet<string> Pending = new(StringComparer.OrdinalIgnoreCase);
        public ErrorInfo? Error;
        public DateTime? NextCheck;
        /// <summary>Sites and slots this run's last check listed. Actions are refused for anything else.</summary>
        public HashSet<string> KnownSites = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Resources you just changed: their new issues don't alert for ten minutes.</summary>
        public readonly ConcurrentDictionary<string, DateTime> Muted = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>The next check only remembers what it finds (a watch list change brought it in).</summary>
        public bool SilentNext;
        public bool Rerun;
    }

    private static readonly TimeSpan TenantTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan MuteFor = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, State> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _tenantGate = new(1, 1);
    private List<Tenant>? _tenants;
    private DateTime _tenantsReadAt;

    public bool IsDemo => options.Demo;

    // ---------- Accounts ----------

    /// <summary>The accounts `az` is signed in to. Reused for ten minutes; <paramref name="fresh"/> reads them again.</summary>
    public async Task<List<Tenant>> TenantsAsync(bool fresh, CancellationToken ct)
    {
        if (options.Demo) return demo.Tenants();
        await _tenantGate.WaitAsync(ct);
        try
        {
            if (_tenants is null || fresh || DateTime.UtcNow - _tenantsReadAt > TenantTtl)
            {
                _tenants = await az.TenantsAsync(ct);
                _tenantsReadAt = DateTime.UtcNow;
            }
            return _tenants;
        }
        finally
        {
            _tenantGate.Release();
        }
    }

    private async Task<Tenant> TenantAsync(string tenantId, CancellationToken ct)
    {
        var tenants = await TenantsAsync(false, ct);
        return tenants.FirstOrDefault(t => t.Id.Equals(tenantId, StringComparison.OrdinalIgnoreCase))
            ?? throw new AppException(AppErrorKind.NotFound, "The Azure CLI isn’t signed in to that account.");
    }

    private async Task<IAzureClient> ClientAsync(string tenantId, Audience audience, CancellationToken ct, TimeSpan? timeout = null) =>
        new AzureClient(await az.TokenAsync(tenantId, audience, ct), timeout);

    private async Task<IAzureClient?> OptionalClientAsync(string tenantId, Audience audience, CancellationToken ct)
    {
        try
        {
            return await ClientAsync(tenantId, audience, ct);
        }
        catch (AppException e)
        {
            log.LogInformation("No {Audience} sign-in from the Azure CLI: {Message}", audience, e.Message);
            return null;
        }
    }

    // ---------- State ----------

    private State StateFor(string tenantId) => _states.GetOrAdd(tenantId, id =>
    {
        var state = new State();
        // Last run's cards, for a quick start. Nothing can be acted on until a fresh check lists it.
        if (!options.Demo && JsonFile.Load<Snapshot>(CachePath(id)) is { } cached && cached.TenantId.Equals(id, StringComparison.OrdinalIgnoreCase))
        {
            state.Snapshot = cached;
            state.FromCache = true;
        }
        return state;
    });

    private string CachePath(string tenantId) => Path.Combine(options.DataDir, "cache", $"{tenantId.ToLowerInvariant()}.json");

    public IEnumerable<string> ActiveTenants => _states.Keys;

    /// <summary>The account's cards as they stand. Starts the first check if there hasn't been one in this run.</summary>
    public TenantView View(string tenantId)
    {
        RequireTenantId(tenantId);
        var state = StateFor(tenantId);
        bool start;
        TenantView view;
        lock (state.Sync)
        {
            start = !state.Checking && state.Raw is null && state.Error is null;
            view = new TenantView(state.Snapshot, state.Checking || start, [.. state.Pending], state.FromCache, state.Error,
                state.NextCheck is { } next ? Fmt.Iso(next) : null);
        }
        if (start) StartCheck(tenantId);
        return view;
    }

    private static void RequireTenantId(string tenantId)
    {
        if (!Guard.IsGuid(tenantId)) throw new AppException(AppErrorKind.InvalidRequest, "That isn’t a tenant id.");
    }

    private void Changed(string tenantId) => bus.Publish("changed", new { tenantId });

    // ---------- Checking ----------

    /// <summary>Runs a check in the background. One at a time per account: a request during a check runs another right after.</summary>
    public void StartCheck(string tenantId, bool silent = false, bool freshAccounts = false)
    {
        RequireTenantId(tenantId);
        var state = StateFor(tenantId);
        lock (state.Sync)
        {
            if (silent) state.SilentNext = true;
            if (state.Checking)
            {
                state.Rerun = true;
                return;
            }
            state.Checking = true;
            state.Error = null;
        }
        Changed(tenantId);
        _ = Task.Run(() => RunAsync(tenantId, state, freshAccounts));
    }

    private async Task RunAsync(string tenantId, State state, bool freshAccounts)
    {
        await state.Gate.WaitAsync();
        try
        {
            while (true)
            {
                bool silent;
                lock (state.Sync)
                {
                    silent = state.SilentNext;
                    state.SilentNext = false;
                    state.Rerun = false;
                }
                await CheckOnceAsync(tenantId, state, silent, freshAccounts);
                lock (state.Sync)
                {
                    if (state.Rerun) continue;
                    state.Checking = false;
                    state.Pending.Clear();
                    state.NextCheck = DateTime.UtcNow + options.Interval;
                    break;
                }
            }
        }
        finally
        {
            state.Gate.Release();
            Changed(tenantId);
        }
    }

    private async Task CheckOnceAsync(string tenantId, State state, bool silent, bool freshAccounts)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = deadline.Token;
        try
        {
            var limitSet = limits.All();
            var watch = watches.Get(tenantId);
            Snapshot snapshot;
            Raw raw;
            Dictionary<string, string> subNames;

            if (options.Demo)
            {
                await Task.Delay(700, ct);
                raw = demo.Read(watch, DateTime.UtcNow);
                snapshot = Inventory.Build(raw, limitSet);
                subNames = raw.SubscriptionNames;
            }
            else
            {
                if (freshAccounts) await TenantsAsync(true, ct);
                var tenant = await TenantAsync(tenantId, ct);
                var arm = await ClientAsync(tenantId, Audience.Arm, ct);
                // The other sign-ins are fetched while Resource Graph answers, so neither waits for the other.
                var extras = SignInsAsync(tenantId, ct);
                (snapshot, raw) = await Inventory.CheckAsync(arm, extras, tenantId, tenant.Subscriptions, watch, limitSet,
                    progress => Apply(tenantId, state, progress), log, ct);
                subNames = raw.SubscriptionNames;
            }

            lock (state.Sync)
            {
                state.Snapshot = snapshot;
                state.Raw = raw;
                state.FromCache = false;
                state.Error = null;
                state.Pending.Clear();
                state.KnownSites = Actionable(snapshot);
            }
            var now = DateTime.UtcNow;
            foreach (var (id, until) in state.Muted)
            {
                if (until < now) state.Muted.TryRemove(id, out _);
            }
            foreach (var alert in memory.Diff(snapshot, silent, id => state.Muted.ContainsKey(id), subNames, now)) bus.Publish("alert", alert);
            SaveCache(tenantId, snapshot);
            log.LogInformation("Checked {Count} resources: {Problems} need attention",
                snapshot.Resources.Count, snapshot.Resources.Count(r => r.Level >= Level.Warning));
        }
        catch (Exception e)
        {
            var info = e switch
            {
                AppException app => new ErrorInfo(app.Kind, app.Message),
                AzureException { Status: 401 } => new ErrorInfo(AppErrorKind.NotSignedIn, "Azure didn’t accept the sign-in. Run “az login” again."),
                AzureException { IsNetwork: true } => new ErrorInfo(AppErrorKind.Azure, "Azure couldn’t be reached. Check the network connection, then Check All."),
                AzureException az => new ErrorInfo(AppErrorKind.Azure, $"Azure refused the check (HTTP {az.Status} {az.Code}).".Replace(" )", ")")),
                OperationCanceledException => new ErrorInfo(AppErrorKind.Azure, "The check took more than five minutes, so Vigil stopped it."),
                _ => new ErrorInfo(AppErrorKind.Unexpected, "The check stopped unexpectedly. The server’s log has the details."),
            };
            if (e is AppException { Kind: AppErrorKind.NotSignedIn } or AzureException { Status: 401 }) az.Forget(tenantId);
            log.LogWarning("Check failed: {Error}", e is AppException or AzureException ? e.Message : e.ToString());
            lock (state.Sync) state.Error = info;
        }
    }

    private async Task<Extras> SignInsAsync(string tenantId, CancellationToken ct)
    {
        var vault = OptionalClientAsync(tenantId, Audience.KeyVault, ct);
        var graph = OptionalClientAsync(tenantId, Audience.Graph, ct);
        var insights = OptionalClientAsync(tenantId, Audience.AppInsights, ct);
        return new Extras(await vault, await graph, await insights);
    }

    /// <summary>A running check's progress: first the whole list, then each card as its reads finish.</summary>
    private void Apply(string tenantId, State state, Progress progress)
    {
        lock (state.Sync)
        {
            if (progress.Listed is { } listed)
            {
                // Cards still being read keep last time's numbers until their fresh copy arrives.
                var before = (state.Snapshot?.Resources ?? []).GroupBy(r => r.Id, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
                var pending = new HashSet<string>(progress.Pending ?? [], StringComparer.OrdinalIgnoreCase);
                var cards = listed.Select(r => pending.Contains(r.Id) && before.TryGetValue(r.Id, out var old) ? old : r).ToList();
                if (progress.AppsLater)
                {
                    var apps = before.Values.Where(r => r.Kind == ResourceKind.AppRegistration).ToList();
                    cards.AddRange(apps);
                    foreach (var app in apps) pending.Add(app.Id);
                }
                state.Snapshot = new Snapshot
                {
                    TenantId = tenantId,
                    CheckedAt = state.Snapshot?.CheckedAt ?? Fmt.Iso(DateTime.UtcNow),
                    SubscriptionCount = state.Snapshot?.SubscriptionCount ?? 0,
                    Resources = cards,
                    LogSources = state.Snapshot?.LogSources ?? [],
                    Notes = [],
                };
                state.Pending = pending;
            }
            else if (progress.One is { } one && state.Snapshot is { } current)
            {
                var at = current.Resources.FindIndex(r => r.Id.Equals(one.Id, StringComparison.OrdinalIgnoreCase));
                if (at >= 0)
                {
                    // Vault scans and settings arrive separately; a later card never loses the earlier one's findings.
                    current.Resources[at] = one;
                    state.Pending.Remove(one.Id);
                }
            }
        }
        Changed(tenantId);
    }

    private static HashSet<string> Actionable(Snapshot snapshot)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in snapshot.Resources)
        {
            if (r.Actions.Count > 0) ids.Add(r.Id);
            foreach (var t in r.Targets.Where(t => t.Actions.Count > 0)) ids.Add(t.Id);
        }
        return ids;
    }

    /// <summary>Keeps the cards for the next start. Key Vault item names are left out of the file.</summary>
    private void SaveCache(string tenantId, Snapshot snapshot)
    {
        if (options.Demo) return;
        try
        {
            var copy = System.Text.Json.JsonSerializer.Deserialize<Snapshot>(System.Text.Json.JsonSerializer.Serialize(snapshot, J.Options), J.Options)!;
            foreach (var r in copy.Resources) r.VaultItems = null;
            JsonFile.Save(CachePath(tenantId), copy);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.LogInformation("The last check couldn't be saved for a quick start: {Error}", e.Message);
        }
    }

    /// <summary>Every active account's check, on the timer.</summary>
    public void CheckAllDue()
    {
        foreach (var (tenantId, state) in _states)
        {
            bool due;
            lock (state.Sync) due = !state.Checking && state.NextCheck is { } next && next <= DateTime.UtcNow;
            if (due) StartCheck(tenantId);
        }
    }

    // ---------- Limits and the watch list ----------

    /// <summary>
    /// Scores every account's last check again with new limits, without asking Azure. What a new
    /// limit flags is remembered, not alerted, so lowering a limit doesn't set off a round of alerts.
    /// </summary>
    public void Rescore()
    {
        var limitSet = limits.All();
        foreach (var (tenantId, state) in _states)
        {
            Snapshot? rescored = null;
            lock (state.Sync)
            {
                if (state.Raw is { } raw && !state.Checking)
                {
                    state.Snapshot = rescored = Inventory.Build(raw, limitSet);
                }
                else if (state.Checking)
                {
                    state.SilentNext = true;
                    state.Rerun = true;
                }
            }
            if (rescored is null) continue;
            memory.Diff(rescored, silent: true, _ => true, new Dictionary<string, string>(), DateTime.UtcNow);
            Changed(tenantId);
        }
    }

    public Watch GetWatch(string tenantId)
    {
        RequireTenantId(tenantId);
        return watches.Get(tenantId);
    }

    /// <summary>Saves the list and checks again. Resources the change brings in remember their problems rather than alerting.</summary>
    public Watch SetWatch(string tenantId, Watch? watch)
    {
        RequireTenantId(tenantId);
        var saved = watches.Set(tenantId, watch);
        StartCheck(tenantId, silent: true);
        return saved;
    }

    public async Task<Found> FindAsync(string tenantId, string? text, CancellationToken ct)
    {
        RequireTenantId(tenantId);
        var clean = WatchRules.CleanSearch(text)
            ?? throw new AppException(AppErrorKind.InvalidRequest, "Type 2 to 80 letters, digits, spaces or - _ . ( ) / to search.");
        if (options.Demo) return demo.Find(clean);
        var tenant = await TenantAsync(tenantId, ct);
        return await Azure(async () => await WatchRules.FindAsync(await ClientAsync(tenantId, Audience.Arm, ct), tenant.Subscriptions, clean, ct));
    }

    // ---------- Restart, stop, start ----------

    public async Task ActAsync(string tenantId, string? siteId, SiteAction action, CancellationToken ct)
    {
        RequireTenantId(tenantId);
        var state = StateFor(tenantId);
        bool known;
        lock (state.Sync) known = siteId is not null && state.KnownSites.Contains(siteId);
        // Only a site or slot that this run's last check listed, never anything else the page sends.
        if (siteId is null || !known || !SiteActions.IsSiteId(siteId))
        {
            throw new AppException(AppErrorKind.InvalidRequest, "That app isn’t in the last check, so Vigil won’t change it. Check All, then try again.");
        }
        log.LogInformation("{Action} requested for {Site}", action, siteId);
        if (options.Demo) demo.Act(siteId, action);
        else
        {
            var arm = await ClientAsync(tenantId, Audience.Arm, ct);
            try
            {
                await SiteActions.RunAsync(arm, siteId, action, ct);
            }
            catch (AzureException e) when (e.Status == 403)
            {
                log.LogInformation("{Action} refused for {Site}: {Error}", action, siteId, e.Message);
                throw new AppException(AppErrorKind.Azure,
                    "Azure refused: your account can’t do that to this app. Website Contributor on the app or its resource group is enough.");
            }
            catch (AzureException e)
            {
                throw new AppException(AppErrorKind.Azure, $"Azure didn’t accept the {SiteActions.Verb(action)} ({e.Message}).");
            }
        }
        log.LogInformation("{Action} accepted for {Site}", action, siteId);

        // Its new issues are your own doing: don't alert for them. The site (not just a slot) is muted.
        var until = DateTime.UtcNow + MuteFor;
        state.Muted[siteId] = until;
        state.Muted[string.Join("/", siteId.Split('/').Take(9))] = until;

        // Azure answers as soon as it accepts the request; look again once the site has had a moment.
        _ = Task.Run(async () =>
        {
            await Task.Delay(options.Demo ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(15));
            StartCheck(tenantId);
        });
    }

    // ---------- Logs ----------

    private LogSource Source(string tenantId, string? sourceId)
    {
        var state = StateFor(tenantId);
        lock (state.Sync)
        {
            // Application Insights ids come only from this run's last check.
            return state.Raw?.LogSources.FirstOrDefault(s => s.Id.Equals(sourceId, StringComparison.OrdinalIgnoreCase) && s.Readable)
                ?? throw new AppException(AppErrorKind.InvalidRequest, "Pick an Application Insights resource from the last check.");
        }
    }

    public async Task<LogResult> SearchLogsAsync(string tenantId, string? sourceId, LogQuery query, CancellationToken ct)
    {
        RequireTenantId(tenantId);
        var source = Source(tenantId, sourceId);
        if (options.Demo)
        {
            var (kql, _, why) = Logs.Build(query);
            return kql is null ? throw new AppException(AppErrorKind.InvalidRequest, $"That search isn’t allowed ({why}).") : demo.SearchLogs(query);
        }
        var client = await ClientAsync(tenantId, Audience.AppInsights, ct);
        var (result, refused) = await Azure(() => Logs.SearchAsync(client, source.AppId, query, ct));
        return result ?? throw new AppException(AppErrorKind.InvalidRequest, $"That search isn’t allowed ({refused}).");
    }

    public async Task<KqlResult> RunKqlAsync(string tenantId, string? sourceId, string? query, string? range, CancellationToken ct)
    {
        RequireTenantId(tenantId);
        var source = Source(tenantId, sourceId);
        var timespan = Kql.Timespan(range ?? "") ?? throw new AppException(AppErrorKind.InvalidRequest, "That time range isn’t one of the choices.");
        var started = DateTime.UtcNow;
        KqlResult result;
        if (options.Demo) result = Kql.Refuse(query ?? "") is { } why ? KqlResult.Failed(new KqlProblem(why)) : demo.RunKql(query ?? "");
        else
        {
            var client = await ClientAsync(tenantId, Audience.AppInsights, ct, Kql.Wait);
            result = await Azure(() => Kql.RunAsync(client, source.AppId, query ?? "", timespan, ct));
        }
        // Counts and timing only: neither the query nor what it found goes into the log.
        log.LogInformation("KQL query returned {Rows} rows, {Columns} columns in {Seconds:0.0}s", result.Total, result.Columns.Count, (DateTime.UtcNow - started).TotalSeconds);
        return result;
    }

    public async Task<FlowResult> FlowAsync(string tenantId, string? id, string? range, CancellationToken ct)
    {
        RequireTenantId(tenantId);
        var state = StateFor(tenantId);
        List<(string Name, string AppId)> sources;
        lock (state.Sync) sources = (state.Raw?.LogSources ?? []).Where(s => s.Readable).Select(s => (s.Name, s.AppId)).ToList();
        if (sources.Count == 0)
        {
            throw new AppException(AppErrorKind.InvalidRequest, "The last check found no Application Insights resource your account can read.");
        }
        if (options.Demo)
        {
            return Flow.ValidId(id) ? demo.Flow(id!.Trim()) : throw new AppException(AppErrorKind.InvalidRequest, "IDs can use letters, digits and - _ . | : (128 at most).");
        }
        var client = await ClientAsync(tenantId, Audience.AppInsights, ct, TimeSpan.FromSeconds(60));
        var (result, refused) = await Azure(() => Flow.SearchAsync(client, sources, id, range ?? "", ct));
        if (result is null)
        {
            throw new AppException(AppErrorKind.InvalidRequest, refused == "bad correlation id"
                ? "IDs can use letters, digits and - _ . | : (128 at most)."
                : "That time range isn’t one of the choices.");
        }
        log.LogInformation("Request flow search: {Flows} flows from {Searched} resources ({Failed} failed)", result.Flows.Count, result.Searched, result.Failed);
        return result;
    }

    /// <summary>Azure's refusals in plain words, for calls the page waits on.</summary>
    private static async Task<T> Azure<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (AzureException e)
        {
            throw new AppException(AppErrorKind.Azure, e switch
            {
                { Status: 401 } => "Azure didn’t accept the sign-in. Run “az login” again.",
                { Status: 403 } => "Azure refused: your account can’t read that.",
                { IsNetwork: true } => "Azure couldn’t be reached. Check the network connection and try again.",
                _ => $"Azure couldn’t answer (HTTP {e.Status}).",
            }, e.Message);
        }
    }
}

/// <summary>Runs each open account's check every 15 minutes.</summary>
public sealed class CheckTimer(CheckService checks) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(20));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            checks.CheckAllDue();
        }
    }
}
