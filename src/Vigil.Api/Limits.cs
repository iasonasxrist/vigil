// Your own limits: when CPU, memory, storage, server errors and expiry dates count as
// "needs attention" or "urgent". Defaults for everything, plus overrides for one resource
// (a production plan at 50% CPU, say). Every value is checked here; the page only proposes them.

namespace Vigil.Api;

/// <summary>A percentage band: at Warning it needs attention, at Urgent it's urgent.</summary>
public sealed record Band(double Warning, double Urgent);

/// <summary>Server errors in 24 hours. Without Urgent, errors only ever need attention.</summary>
public sealed record ErrorBand(double Warning, double? Urgent = null);

/// <summary>Days before an expiry date.</summary>
public sealed record DayBand(int Warning, int Urgent);

public sealed record Limits(Band Cpu, Band Memory, Band Storage, ErrorBand Errors, DayBand Expiry)
{
    public static Limits Default => new(new(80, 90), new(80, 90), new(80, 90), new(100), new(30, 7));
}

/// <summary>One resource's own limits. Anything left out uses the defaults.</summary>
public sealed record Overrides(Band? Cpu = null, Band? Memory = null, Band? Storage = null, ErrorBand? Errors = null)
{
    public bool IsEmpty => Cpu is null && Memory is null && Storage is null && Errors is null;
}

/// <summary>What's saved and what the page is sent: the defaults, and overrides keyed by lower-cased resource id.</summary>
public sealed class LimitSet
{
    public Limits Defaults { get; set; } = Limits.Default;
    public SortedDictionary<string, Overrides> Resources { get; set; } = new(StringComparer.Ordinal);

    public Limits For(string resourceId)
    {
        var l = Defaults;
        if (Resources.TryGetValue(resourceId.ToLowerInvariant(), out var o))
        {
            l = l with { Cpu = o.Cpu ?? l.Cpu, Memory = o.Memory ?? l.Memory, Storage = o.Storage ?? l.Storage, Errors = o.Errors ?? l.Errors };
        }
        return l;
    }

    public LimitSet Copy() => new() { Defaults = Defaults, Resources = new(Resources, StringComparer.Ordinal) };
}

public static class LimitRules
{
    /// <summary>The most resources that can have their own limits, so the file can't grow without end.</summary>
    public const int MaxOverrides = 2000;

    private static double Whole(double v, double low, double high) =>
        double.IsFinite(v) ? Math.Clamp(Math.Round(v), low, high) : low;

    /// <summary>Whole percentages from 1 to 100, with urgent never below warning.</summary>
    public static Band Clean(Band? b)
    {
        b ??= new Band(80, 90);
        double w = Whole(b.Warning, 1, 100), u = Whole(b.Urgent, 1, 100);
        return new Band(Math.Min(w, u), Math.Max(w, u));
    }

    /// <summary>At least one error; urgent, when set, never below warning.</summary>
    public static ErrorBand Clean(ErrorBand? b)
    {
        b ??= new ErrorBand(100);
        var w = Whole(b.Warning, 1, 1_000_000);
        if (b.Urgent is not { } raw) return new ErrorBand(w);
        var u = Whole(raw, 1, 1_000_000);
        return new ErrorBand(Math.Min(w, u), Math.Max(w, u));
    }

    /// <summary>From 1 to 90 days (expiry dates are listed 90 days ahead), with urgent never above warning.</summary>
    public static DayBand Clean(DayBand? b)
    {
        b ??= new DayBand(30, 7);
        int w = Math.Clamp(b.Warning, 1, 90), u = Math.Clamp(b.Urgent, 1, 90);
        return new DayBand(Math.Max(w, u), Math.Min(w, u));
    }

    public static Limits Clean(Limits? l)
    {
        l ??= Limits.Default;
        return new Limits(Clean(l.Cpu), Clean(l.Memory), Clean(l.Storage), Clean(l.Errors), Clean(l.Expiry));
    }

    public static Overrides Clean(Overrides o) => new(
        o.Cpu is null ? null : Clean(o.Cpu),
        o.Memory is null ? null : Clean(o.Memory),
        o.Storage is null ? null : Clean(o.Storage),
        o.Errors is null ? null : Clean(o.Errors));

    /// <summary>A resource id, or "/applications/&lt;guid&gt;": what an override can be keyed by.</summary>
    public static bool ValidKey(string id) =>
        id.Length is > 0 and <= 600 && id.StartsWith('/') && Guard.AllOf(id, "/-_.()");
}

public sealed class LimitStore
{
    private readonly string _path;
    private readonly object _lock = new();
    private LimitSet _set;

    public LimitStore(string path)
    {
        _path = path;
        var saved = JsonFile.Load<LimitSet>(path) ?? new LimitSet();
        _set = new LimitSet { Defaults = LimitRules.Clean(saved.Defaults) };
        foreach (var (key, o) in saved.Resources.Take(LimitRules.MaxOverrides))
        {
            if (o is null || !LimitRules.ValidKey(key)) continue;
            var clean = LimitRules.Clean(o);
            if (!clean.IsEmpty) _set.Resources[key.ToLowerInvariant()] = clean;
        }
    }

    public LimitSet All()
    {
        lock (_lock) return _set.Copy();
    }

    /// <summary>New defaults (null goes back to Vigil's own). Returns everything, as saved.</summary>
    public LimitSet SetDefaults(Limits? defaults)
    {
        lock (_lock)
        {
            _set.Defaults = LimitRules.Clean(defaults);
            JsonFile.Save(_path, _set);
            return _set.Copy();
        }
    }

    /// <summary>One resource's own limits; null (or nothing set) goes back to the defaults. Null result: the id isn't allowed.</summary>
    public LimitSet? SetResource(string id, Overrides? overrides)
    {
        if (!LimitRules.ValidKey(id)) return null;
        lock (_lock)
        {
            var key = id.ToLowerInvariant();
            var clean = overrides is null ? null : LimitRules.Clean(overrides);
            if (clean is null || clean.IsEmpty)
            {
                _set.Resources.Remove(key);
            }
            else
            {
                if (!_set.Resources.ContainsKey(key) && _set.Resources.Count >= LimitRules.MaxOverrides) return null;
                _set.Resources[key] = clean;
            }
            JsonFile.Save(_path, _set);
            return _set.Copy();
        }
    }
}
