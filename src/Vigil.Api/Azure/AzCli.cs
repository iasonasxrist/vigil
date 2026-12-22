// Sign-in goes through the Azure CLI, so each person's own `az login` (their Entra ID account)
// decides what they can see. Vigil stores no credentials: it asks the CLI for a short-lived
// token, keeps it in memory, and forgets it when the process stops.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace Vigil.Api.Azure;

/// <summary>Which service a token is for. Each gets its own short-lived token from the CLI.</summary>
public enum Audience
{
    /// <summary>Azure Resource Manager: resources, settings, metrics.</summary>
    Arm,
    /// <summary>Key Vault data plane: listing secret, certificate and key names and dates.</summary>
    KeyVault,
    /// <summary>Microsoft Graph: the app registrations you own.</summary>
    Graph,
    /// <summary>Application Insights: log search.</summary>
    AppInsights,
}

public enum AppErrorKind { AzureCliMissing, NotSignedIn, InvalidRequest, NotFound, Azure, Unexpected }

/// <summary>An error the page can show: a kind it can react to, and a message in plain words.</summary>
public sealed class AppException(AppErrorKind kind, string message, string? detail = null) : Exception(message)
{
    public AppErrorKind Kind { get; } = kind;
    /// <summary>For the server's log only; never sent to the page.</summary>
    public string? Detail { get; } = detail;
}

public interface IAzCli
{
    Task<List<Tenant>> TenantsAsync(CancellationToken ct);
    Task<string> TokenAsync(string tenantId, Audience audience, CancellationToken ct);
    void Forget(string tenantId);
}

public sealed class AzCli(ILogger<AzCli> log) : IAzCli
{
    private sealed record Token(string Value, DateTimeOffset ExpiresOn);

    private readonly ConcurrentDictionary<(string Tenant, Audience Audience), Token> _tokens = new();

    private static string Resource(Audience a) => a switch
    {
        Audience.Arm => "https://management.azure.com/",
        Audience.KeyVault => "https://vault.azure.net",
        Audience.Graph => "https://graph.microsoft.com/",
        _ => "https://api.applicationinsights.io",
    };

    public async Task<List<Tenant>> TenantsAsync(CancellationToken ct)
    {
        var output = await RunAsync(["account", "list", "--all", "--output", "json"], ct);
        var tenants = GroupAccounts(J.Parse(output));
        if (tenants.Count == 0)
        {
            throw new AppException(AppErrorKind.NotSignedIn, "The Azure CLI isn’t signed in to any enabled subscription. Run “az login”.");
        }
        return tenants;
    }

    /// <summary>Groups `az account list` output by tenant, keeping only enabled subscriptions.</summary>
    public static List<Tenant> GroupAccounts(JsonNode? accounts)
    {
        var tenants = new List<Tenant>();
        foreach (var a in accounts.Items())
        {
            if (!string.Equals(a.P("state").Str(), "Enabled", StringComparison.OrdinalIgnoreCase)) continue;
            var tenantId = a.P("tenantId").Str();
            var id = a.P("id").Str();
            if (tenantId is null || id is null || !Guard.IsGuid(tenantId) || !Guard.IsGuid(id)) continue;
            var name = a.P("tenantDisplayName").Str() ?? a.P("tenantDefaultDomain").Str() ?? tenantId;
            var account = a.P("user").P("name").Str();
            var accountType = a.P("user").P("type").Str();
            var isDefault = a.P("isDefault").Bool() == true;
            var sub = new Subscription(id.ToLowerInvariant(), a.P("name").Str() ?? id);

            var at = tenants.FindIndex(t => t.Id == tenantId);
            if (at < 0)
            {
                tenants.Add(new Tenant(tenantId, name, isDefault, [sub], account, accountType));
            }
            else
            {
                var t = tenants[at];
                t.Subscriptions.Add(sub);
                tenants[at] = t with { IsDefault = t.IsDefault || isDefault, Account = t.Account ?? account, AccountType = t.AccountType ?? accountType };
            }
        }
        foreach (var t in tenants)
        {
            t.Subscriptions.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        }
        return tenants;
    }

    /// <summary>A token for the tenant and audience, fetched again five minutes before it expires.</summary>
    public async Task<string> TokenAsync(string tenantId, Audience audience, CancellationToken ct)
    {
        if (!Guard.IsGuid(tenantId)) throw new AppException(AppErrorKind.InvalidRequest, "That isn’t a tenant id.");
        var key = (tenantId, audience);
        if (_tokens.TryGetValue(key, out var cached) && cached.ExpiresOn - TimeSpan.FromMinutes(5) > DateTimeOffset.UtcNow)
        {
            return cached.Value;
        }
        var output = await RunAsync(["account", "get-access-token", "--resource", Resource(audience), "--tenant", tenantId, "--output", "json"], ct);
        var json = J.Parse(output);
        var value = json.P("accessToken").Str()
            ?? throw new AppException(AppErrorKind.Unexpected, "The Azure CLI didn’t return a token.");
        var expires = json.P("expires_on").Long() is { } epoch
            ? DateTimeOffset.FromUnixTimeSeconds(epoch)
            : DateTimeOffset.UtcNow.AddMinutes(30);
        _tokens[key] = new Token(value, expires);
        return value;
    }

    /// <summary>Drops every token for the tenant, so the next check asks the CLI again.</summary>
    public void Forget(string tenantId)
    {
        foreach (var key in _tokens.Keys.Where(k => k.Tenant == tenantId)) _tokens.TryRemove(key, out _);
    }

    /// <summary>
    /// What az itself said, for the page: its error text never holds a token, and without it
    /// "couldn't run" leaves nothing to act on.
    /// </summary>
    public static string Said(string errors, int exitCode)
    {
        var lines = System.Text.RegularExpressions.Regex.Replace(errors, @"\x1b\[[0-9;]*[A-Za-z]", "").Split('\n').Select(l => new string(l.Where(c => !char.IsControl(c)).ToArray()).Trim()).Where(l => l.Length > 0).ToList();
        if (lines.Count == 0) return $"It stopped with exit code {exitCode} and no message.";
        var text = string.Join(" ", lines);
        return $"It said: {(text.Length > 600 ? text[..600] + " …" : text)}";
    }

    /// <summary>
    /// The full path of az.cmd. It has to be the full path: az.cmd finds its Python through its own
    /// folder (%~dp0), and when Windows starts a script by bare name that folder comes out as the
    /// current one, so az stops with "Failed to load python executable" and exit code 1.
    /// </summary>
    public static string WindowsAz(string? path = null, Func<string, bool>? exists = null)
    {
        exists ??= File.Exists;
        var folders = (path ?? Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(f => f.Trim('"'))
            .Concat(new[] { "ProgramFiles", "ProgramFiles(x86)" }
                .Select(Environment.GetEnvironmentVariable)
                .Where(f => !string.IsNullOrEmpty(f))
                .Select(f => $@"{f}\Microsoft SDKs\Azure\CLI2\wbin"));
        foreach (var folder in folders)
        {
            if (folder.Length == 0) continue;
            var candidate = folder.TrimEnd('\\') + @"\az.cmd";
            if (exists(candidate)) return candidate;
        }
        return "az.cmd";
    }

    /// <summary>Runs the Azure CLI without a shell; every argument is passed as it is.</summary>
    private async Task<string> RunAsync(string[] args, CancellationToken ct)
    {
        var start = new ProcessStartInfo
        {
            FileName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? WindowsAz() : "az",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) start.ArgumentList.Add(a);
        start.ArgumentList.Add("--only-show-errors");
        start.Environment["AZURE_CORE_NO_COLOR"] = "1";
        start.Environment["AZURE_CORE_COLLECT_TELEMETRY"] = "0";
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            // Apps started outside a terminal get a bare PATH; add the places Homebrew puts az.
            start.Environment["PATH"] = $"{Environment.GetEnvironmentVariable("PATH")}:/opt/homebrew/bin:/usr/local/bin";
        }

        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or FileNotFoundException)
        {
            throw new AppException(AppErrorKind.AzureCliMissing,
                "The Azure CLI (“az”) wasn’t found. Install it, run “az login”, then try again.", e.Message);
        }
        process.StandardInput.Close();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var (output, errors) = (await stdout, await stderr);
            if (process.ExitCode != 0)
            {
                var notSignedIn = errors.Contains("az login", StringComparison.OrdinalIgnoreCase) || errors.Contains("AADSTS");
                log.LogWarning("az {Command} {Sub} failed with exit code {Code}: {Errors}", args[0], args[1], process.ExitCode, errors.Trim());
                throw notSignedIn
                    ? new AppException(AppErrorKind.NotSignedIn, $"The Azure CLI needs you to sign in again. Run “az login”. {Said(errors, process.ExitCode)}")
                    : new AppException(AppErrorKind.Unexpected,
                        // A failed "get-access-token" can't have printed a token, but its output is left out all the same.
                        $"The Azure CLI couldn’t run “az {args[0]} {args[1]}”. {Said(string.IsNullOrWhiteSpace(errors) && args[1] != "get-access-token" ? output : errors, process.ExitCode)}");
            }
            return output;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw new AppException(AppErrorKind.Unexpected, $"The Azure CLI took more than a minute to answer “az {args[0]}”.");
        }
    }
}
