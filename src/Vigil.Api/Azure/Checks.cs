// The health rules. Pure functions over values already read from Azure, so every
// threshold is unit-tested without an Azure account.

namespace Vigil.Api.Azure;

/// <summary>The site settings Vigil checks. Null means "couldn't read it", which is neither a pass nor a fail.</summary>
public sealed record SiteSettings(bool? HttpsOnly = null, string? FtpsState = null, string? MinTls = null, bool? RemoteDebugging = null);

/// <summary>A dated secret, certificate or key: its name and expiry, never its value.</summary>
/// <param name="What">"Secret", "Certificate", "Key", "Client secret".</param>
/// <param name="Family">Credentials in the same family can replace each other (an app's client secrets, say).</param>
public sealed record Credential(string Name, string What, string Family, DateTime Expires);

public sealed class ExpiryReport
{
    public List<Issue> Issues { get; } = [];
    /// <summary>Expired, expiring within 90 days, stale or replaced; soonest first.</summary>
    public List<Expiry> Listed { get; } = [];
    /// <summary>Valid for more than 90 days, so not listed.</summary>
    public int Later { get; set; }
    /// <summary>The soonest expiry still in the future.</summary>
    public DateTime? Next { get; set; }
}

public static class Checks
{
    /// <summary>Worst level among the issues; Ok when there are none.</summary>
    public static Level Overall(IReadOnlyCollection<Issue> issues) => issues.Count == 0 ? Level.Ok : issues.Max(i => i.Level);

    /// <summary>Most severe first, then in IssueKind priority order.</summary>
    public static List<Issue> Rank(IEnumerable<Issue> issues) =>
        issues.OrderByDescending(i => i.Level).ThenBy(i => i.Kind).ToList();

    /// <summary>The one-line status under a card's name.</summary>
    public static string StatusText(IReadOnlyList<Issue> issues, string allGood) => issues.Count switch
    {
        0 => allGood,
        1 => issues[0].Title,
        _ => $"{issues[0].Title} · +{issues.Count - 1} more",
    };

    /// <summary>Usage against a band: by default 80% needs attention and 90% is urgent.</summary>
    public static Level UsageLevel(double percent, Band band) =>
        percent >= band.Urgent ? Level.Error : percent >= band.Warning ? Level.Warning : Level.Ok;

    public static Issue? Usage(IssueKind kind, string title, double percent, string detail, Band band)
    {
        var level = UsageLevel(percent, band);
        return level > Level.Ok ? new Issue(kind, level, title, detail) : null;
    }

    /// <summary>Azure Resource Health's verdict.</summary>
    public static Issue? Availability(string state, string summary)
    {
        summary = summary.Trim();
        return state switch
        {
            "Unavailable" => new Issue(IssueKind.Down, Level.Error, "Down",
                summary.Length == 0 ? "Azure Resource Health reports this resource as unavailable." : summary),
            "Degraded" => new Issue(IssueKind.Degraded, Level.Warning, "Degraded",
                summary.Length == 0 ? "Azure Resource Health reports reduced performance." : summary),
            _ => null,
        };
    }

    /// <summary>A TLS certificate on App Service: by default urgent inside a week, a warning inside 30 days.</summary>
    public static Issue? Certificate(string subject, int domains, DateTime expires, DateTime now, DayBand daysLeft)
    {
        var date = Fmt.Day(expires);
        subject = string.IsNullOrWhiteSpace(subject) ? "Certificate" : subject.Trim();
        var bound = domains switch
        {
            0 => "not bound to any domain",
            1 => "on 1 custom domain",
            _ => $"on {domains} custom domains",
        };
        if (expires <= now)
        {
            return new Issue(IssueKind.CertExpiring, Level.Error, "Certificate has expired", $"{subject} {bound} expired {date}.", subject);
        }
        var days = (expires - now).Days;
        Level level;
        if (days <= daysLeft.Urgent) level = Level.Error;
        else if (days <= daysLeft.Warning) level = Level.Warning;
        else return null;
        var title = days switch
        {
            0 => "Certificate expires today",
            1 => "Certificate expires tomorrow",
            _ => $"Certificate expires in {days} days",
        };
        return new Issue(IssueKind.CertExpiring, level, title, $"{subject} {bound}, expires {date}.", subject);
    }

    /// <summary>A runtime past, or within 90 days of, its end of support.</summary>
    public static Issue? Runtime(string label, DateOnly? endOfLife, DateOnly today)
    {
        if (endOfLife is not { } eol) return null;
        var date = Fmt.Day(eol);
        if (eol <= today)
        {
            return new Issue(IssueKind.UnsupportedRuntime, Level.Warning, $"{label} support ended {date}",
                "Microsoft no longer patches this runtime. Move the app to a supported version.");
        }
        if (eol.DayNumber - today.DayNumber <= 90)
        {
            return new Issue(IssueKind.UnsupportedRuntime, Level.Warning, $"{label} support ends {date}",
                "Plan the upgrade to a supported version before then.");
        }
        return null;
    }

    /// <summary>Issues for risky settings, plus the names of the checks that passed.</summary>
    public static (List<Issue> Issues, List<string> Passed) Settings(SiteSettings s)
    {
        var issues = new List<Issue>();
        var passed = new List<string>();

        if (s.HttpsOnly == false)
        {
            issues.Add(new Issue(IssueKind.HttpsOff, Level.Warning, "HTTPS isn’t enforced",
                "Visitors can still reach the app over plain HTTP. Turn on HTTPS Only."));
        }
        else if (s.HttpsOnly == true) passed.Add("HTTPS only");

        switch (s.FtpsState)
        {
            case "AllAllowed":
                issues.Add(new Issue(IssueKind.FtpOn, Level.Warning, "FTP is turned on",
                    "FTPS state is “All allowed”. Turn it off unless a deploy still uses FTP."));
                break;
            case "FtpsOnly": passed.Add("FTPS only"); break;
            case "Disabled": passed.Add("FTP off"); break;
        }

        if (s.MinTls is "1.0" or "1.1")
        {
            issues.Add(new Issue(IssueKind.OldTls, Level.Warning, $"Minimum TLS is {s.MinTls}",
                "Clients can still connect with outdated TLS. Set the minimum to 1.2."));
        }
        else if (s.MinTls is not null) passed.Add("TLS 1.2 or later");

        if (s.RemoteDebugging == true)
        {
            issues.Add(new Issue(IssueKind.RemoteDebugging, Level.Warning, "Remote debugging is on",
                "Turn it off when you’re done; it opens extra ports on the app."));
        }
        else if (s.RemoteDebugging == false) passed.Add("Remote debugging off");

        return (issues, passed);
    }

    /// <summary>HTTP 5xx responses in a day: by default 100 or more need attention, and none are urgent.</summary>
    public static Issue? ErrorSpike(double total5xx, ErrorBand band)
    {
        if (total5xx < band.Warning) return null;
        var level = band.Urgent is { } u && total5xx >= u ? Level.Error : Level.Warning;
        return new Issue(IssueKind.ErrorSpike, level, $"{Fmt.Count(total5xx)} server errors in 24 h",
            "HTTP 5xx responses in the last 24 hours. The log stream usually shows why.");
    }

    /// <summary>
    /// A storage account's availability over a day: the share of requests that succeeded.
    /// Below 99% needs attention; below 95% is urgent.
    /// </summary>
    public static Issue? LowAvailability(double percent)
    {
        if (percent >= 99) return null;
        return new Issue(IssueKind.LowAvailability, percent < 95 ? Level.Error : Level.Warning, $"Availability {percent:0.0}% in 24 h",
            "Some requests to this storage account failed or timed out. Its Metrics page in the portal shows which service, and the response types.");
    }

    /// <summary>Requests a Service Bus namespace turned away in a day because it was over its limits.</summary>
    public static Issue? Throttled(double requests) =>
        requests < 1 ? null : new Issue(IssueKind.Throttled, Level.Warning, $"{Fmt.Count(requests)} throttled requests in 24 h",
            "The namespace turned requests away because it was over its limits. Senders retry, so messages arrive late. Scale up, or spread the load.");

    /// <summary>A paid plan with no apps on it.</summary>
    public static Issue? EmptyPlan(string sku, string tier, long? apps)
    {
        var free = tier.ToLowerInvariant() is "free" or "shared" or "dynamic" or "flexconsumption";
        if (apps != 0 || free) return null;
        return new Issue(IssueKind.EmptyPlan, Level.Warning, "No apps on this plan",
            $"You’re still paying for its {sku} instances. Delete the plan if nothing will move onto it.");
    }

    public static string Relative(DateTime expires, DateTime now)
    {
        if (expires <= now)
        {
            return (now - expires).Days switch
            {
                0 => "expired today",
                1 => "expired yesterday",
                var d => $"expired {d} days ago",
            };
        }
        return (expires - now).Days switch
        {
            0 => "expires today",
            1 => "expires tomorrow",
            var d => $"expires in {d} days",
        };
    }

    /// <summary>
    /// Expiry rules shared by Key Vault and app registrations, with the default days (30 and 7):
    /// expired in the last 30 days, or expiring within 7: urgent; expiring within 30: needs attention;
    /// expired more than 30 days ago: listed as stale, not an issue. With <paramref name="replacements"/>,
    /// an expiring credential is fine if another in its family lasts past the warning window:
    /// that's a rotation in progress. <paramref name="advice"/> starts each issue's detail.
    /// </summary>
    public static ExpiryReport Expiries(IReadOnlyList<Credential> items, DateTime now, bool replacements, string advice, DayBand days)
    {
        var report = new ExpiryReport();
        var safeUntil = now.AddDays(days.Warning);

        foreach (var c in items.OrderBy(c => c.Expires))
        {
            var replaced = replacements && items.Any(o => o.Family == c.Family && o.Expires > safeUntil && o.Expires > c.Expires);
            var date = Fmt.Day(c.Expires);
            var rel = Relative(c.Expires, now);
            Level level;
            ExpiryState state;

            if (c.Expires <= now)
            {
                (level, state) = (now - c.Expires).Days > 30 ? (Level.Unknown, ExpiryState.Stale) : (Level.Error, ExpiryState.Expired);
            }
            else
            {
                report.Next = report.Next is { } n && n < c.Expires ? n : c.Expires;
                var d = (c.Expires - now).Days;
                if (d <= days.Urgent) (level, state) = (Level.Error, ExpiryState.Soon);
                else if (d <= days.Warning) (level, state) = (Level.Warning, ExpiryState.Soon);
                else if (d <= 90) (level, state) = (Level.Ok, ExpiryState.Later);
                else
                {
                    report.Later++;
                    continue;
                }
            }

            var actionable = state is ExpiryState.Expired or ExpiryState.Soon;
            if (replaced && actionable)
            {
                report.Listed.Add(new Expiry(c.Name, c.What, date, rel, Level.Ok, ExpiryState.Replaced));
                continue;
            }
            if (actionable)
            {
                report.Issues.Add(new Issue(IssueKind.SecretExpiring, level, $"{c.What} “{c.Name}” {rel}",
                    $"{advice} Expiry date: {date}.".Trim(), $"{c.What} {c.Name}"));
            }
            report.Listed.Add(new Expiry(c.Name, c.What, date, rel, level, state));
        }
        return report;
    }
}
