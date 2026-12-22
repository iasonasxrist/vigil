// What counts as a new problem. Vigil remembers what each check found, for each Azure account,
// so problems that started while it was closed alert at the next check, and nothing alerts twice.

using System.Threading.Channels;
using System.Collections.Concurrent;
using System.Text.Json;

namespace Vigil.Api;

/// <param name="Down">Something is down (for the "Only when down" choice).</param>
/// <param name="ResourceId">The resource to open, when the alert is about one resource.</param>
public sealed record AlertEvent(string TenantId, string Title, string Body, string? ResourceId, bool Down);

/// <summary>One remembered issue: how bad it was, and when it cleared (null while it's still there).</summary>
public sealed record Remembered(Level Level, DateTime? ClearedAt = null);

public sealed class AlertMemory
{
    /// <summary>A problem that clears and comes back within this long isn't alerted again unless it got worse.</summary>
    private static readonly TimeSpan Flap = TimeSpan.FromHours(1);

    private readonly string? _path;
    private readonly object _lock = new();
    private readonly Dictionary<string, Dictionary<string, Remembered>> _tenants;

    public AlertMemory(string? path)
    {
        _path = path;
        _tenants = (path is null ? null : JsonFile.Load<Dictionary<string, Dictionary<string, Remembered>>>(path)) ?? [];
    }

    private static string Key(Resource r, Issue i) => $"{r.Id.ToLowerInvariant()}|{i.Kind}|{i.Subject ?? ""}";

    /// <summary>
    /// Compares a finished check with what the last one found, remembers it, and returns the alerts
    /// to show. Nothing alerts on an account's very first check, when <paramref name="silent"/>
    /// (a new limit or a watch list change brought the problems in), or for a resource in
    /// <paramref name="muted"/> (you just restarted, stopped or started it).
    /// </summary>
    public List<AlertEvent> Diff(Snapshot snapshot, bool silent, Func<string, bool> muted, IReadOnlyDictionary<string, string> subscriptionNames, DateTime now)
    {
        lock (_lock)
        {
            var first = !_tenants.TryGetValue(snapshot.TenantId, out var before);
            before ??= [];
            var after = new Dictionary<string, Remembered>();
            var fresh = new List<(Resource Resource, List<Issue> Issues)>();

            foreach (var res in snapshot.Resources)
            {
                var prefix = res.Id.ToLowerInvariant() + "|";
                if (res.Level == Level.Unknown && res.Issues.Count == 0)
                {
                    // Couldn't be read this time: it keeps what it had, so it doesn't alert again once it can.
                    foreach (var (key, was) in before.Where(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal))) after[key] = was;
                    continue;
                }
                var mine = new List<Issue>();
                foreach (var issue in res.Issues)
                {
                    var key = Key(res, issue);
                    after[key] = new Remembered(issue.Level);
                    var isNew = !before.TryGetValue(key, out var was)
                        // Cleared more than an hour ago: it's a new problem again.
                        || (was.ClearedAt is { } cleared && now - cleared >= Flap)
                        // Back within the hour: only if it got worse. Still there: only if it went to urgent.
                        || issue.Level > was.Level;
                    if (isNew) mine.Add(issue);
                }
                if (mine.Count > 0 && !muted(res.Id)) fresh.Add((res, mine));
            }

            // What cleared is kept for an hour, so a problem that flaps doesn't alert each time.
            foreach (var (key, was) in before)
            {
                if (after.ContainsKey(key)) continue;
                var clearedAt = was.ClearedAt ?? now;
                if (now - clearedAt < Flap) after[key] = was with { ClearedAt = clearedAt };
            }

            _tenants[snapshot.TenantId] = after;
            Save();
            return first || silent ? [] : Compose(snapshot.TenantId, fresh, subscriptionNames);
        }
    }

    private static List<AlertEvent> Compose(string tenantId, List<(Resource Resource, List<Issue> Issues)> fresh, IReadOnlyDictionary<string, string> subscriptionNames)
    {
        static bool IsDown(IEnumerable<Issue> issues) => issues.Any(i => i.Kind == IssueKind.Down);

        // Several at once share one alert, so a bad morning isn't a wall of notifications.
        if (fresh.Count > 3)
        {
            var firstTwo = fresh.OrderByDescending(f => f.Issues.Max(i => i.Level)).Take(2).Select(f => $"{f.Resource.Name}: {f.Issues[0].Title}");
            return
            [
                new AlertEvent(tenantId, $"{fresh.Count} resources have new problems",
                    $"{string.Join("\n", firstTwo)}\nand {fresh.Count - 2} more", null, fresh.Any(f => IsDown(f.Issues))),
            ];
        }
        return fresh.Select(f =>
        {
            var (res, issues) = f;
            var lines = new List<string> { issues[0].Detail };
            if (issues.Count > 1) lines.Add($"Also: {string.Join(", ", issues.Skip(1).Select(i => i.Title))}");
            lines.Add(subscriptionNames.TryGetValue(res.SubscriptionId.ToLowerInvariant(), out var sub) ? $"{res.TypeLabel} · {sub}" : res.TypeLabel);
            return new AlertEvent(tenantId, $"{res.Name}: {issues[0].Title}", string.Join("\n", lines.Where(l => l.Length > 0)), res.Id, IsDown(issues));
        }).ToList();
    }

    private void Save()
    {
        if (_path is null) return;
        try { JsonFile.Save(_path, _tenants); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* alerts still work for this run */ }
    }
}

/// <summary>Server-sent events for every open page: "changed" when an account's cards change, "alert" for a new problem.</summary>
public sealed class EventBus
{
    private readonly ConcurrentDictionary<Guid, Channel<string>> _clients = new();

    public (Guid Id, ChannelReader<string> Reader) Subscribe()
    {
        var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(200) { FullMode = BoundedChannelFullMode.DropOldest });
        var id = Guid.NewGuid();
        _clients[id] = channel;
        return (id, channel.Reader);
    }

    public void Unsubscribe(Guid id)
    {
        if (_clients.TryRemove(id, out var channel)) channel.Writer.TryComplete();
    }

    public void Publish(string type, object payload)
    {
        var message = $"event: {type}\ndata: {JsonSerializer.Serialize(payload, J.Options)}\n\n";
        foreach (var client in _clients.Values) client.Writer.TryWrite(message);
    }
}
