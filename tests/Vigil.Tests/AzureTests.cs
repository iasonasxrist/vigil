// Reading Azure's answers, and what Vigil is willing to send: Key Vault, Graph, Resource Graph,
// Application Insights, the watch list and the Azure CLI's output.

using System.Net;
using System.Text.Json.Nodes;
using Vigil.Api;
using Vigil.Api.Azure;

namespace Vigil.Tests;

public static class SecretsTests
{
    private const string Tenant = "00000000-0000-0000-0000-0000000000a1";

    public static void OnlyRealVaultAddressesGetAToken()
    {
        Check.Equal("https://kv-prod.vault.azure.net", Secrets.VaultBase("https://kv-prod.vault.azure.net/"));
        Check.Null(Secrets.VaultBase("http://kv-prod.vault.azure.net/"));
        Check.Null(Secrets.VaultBase("https://evil.example.com/"));
        Check.Null(Secrets.VaultBase("https://kv.vault.azure.net.evil.com"));
        Check.Null(Secrets.VaultBase("https://.vault.azure.net"));
        Check.Null(Secrets.VaultBase("https://kv.vault.azure.net/path"));
        Check.Null(Secrets.VaultBase(null));
    }

    public static void FollowsKeyVaultsNextPageOnTheSameVaultOnly()
    {
        const string vault = "https://kv-prod.vault.azure.net";
        // Key Vault's own form, with the port.
        Check.Equal(
            "https://kv-prod.vault.azure.net/secrets?api-version=7.4&$skiptoken=eyJOZXh0IjoiMiJ9&maxresults=25",
            Secrets.VaultNextPage("https://kv-prod.vault.azure.net:443/secrets?api-version=7.4&$skiptoken=eyJOZXh0IjoiMiJ9&maxresults=25", vault, "secrets"));
        Check.Equal(
            "https://kv-prod.vault.azure.net/certificates?api-version=7.4&$skiptoken=abc",
            Secrets.VaultNextPage("https://KV-Prod.vault.azure.net/certificates?api-version=7.4&$skiptoken=abc", vault, "certificates"));
        // Without an api-version, Vigil's own is added.
        Check.Equal(
            "https://kv-prod.vault.azure.net/keys?$skiptoken=abc&api-version=7.4",
            Secrets.VaultNextPage("https://kv-prod.vault.azure.net:443/keys?$skiptoken=abc", vault, "keys"));
        string[] bad =
        [
            "https://kv-other.vault.azure.net:443/secrets?$skiptoken=abc",
            "https://kv-prod.vault.azure.net.evil.com/secrets?$skiptoken=abc",
            "https://kv-prod.vault.azure.net:443@evil.com/secrets?$skiptoken=abc",
            "https://user@kv-prod.vault.azure.net/secrets?$skiptoken=abc",
            "http://kv-prod.vault.azure.net/secrets?$skiptoken=abc",
            "https://kv-prod.vault.azure.net:8443/secrets?$skiptoken=abc",
            "https://kv-prod.vault.azure.net:443/keys?$skiptoken=abc",
            "https://kv-prod.vault.azure.net:443/secrets/name/versions?$skiptoken=abc",
            "not a link",
        ];
        foreach (var link in bad) Check.Null(Secrets.VaultNextPage(link, vault, "secrets"), link);
    }

    public static void ReadsVaultPagesWithoutManagedOrDisabledItems()
    {
        var page = J.Parse("""
            { "value": [
                { "id": "https://kv.vault.azure.net/secrets/api-key", "attributes": { "enabled": true, "exp": 1796000000 } },
                { "id": "https://kv.vault.azure.net/secrets/no-date", "attributes": { "enabled": true } },
                { "id": "https://kv.vault.azure.net/secrets/off", "attributes": { "enabled": false, "exp": 1796000000 } },
                { "id": "https://kv.vault.azure.net/secrets/tls", "managed": true, "attributes": { "enabled": true, "exp": 1796000000 } },
                { "kid": "https://kv.vault.azure.net/keys/signing", "attributes": { "enabled": true, "exp": 1796000000 } }
            ] }
            """);
        var scan = new VaultScan();
        Secrets.ReadVaultPage(page, "https://kv.vault.azure.net", "Secret", scan, Tenant, DateTime.UtcNow);
        Check.Equal(["api-key", "signing"], scan.Items.Select(c => c.Name));
        Check.Equal(1, scan.Undated);
        // The item list keeps disabled items (marked) but still skips a certificate's managed secret.
        Check.Equal(["api-key|True", "no-date|True", "off|False", "signing|True"], scan.All.Select(i => $"{i.Name}|{i.Enabled}"));
        Check.Equal("https://kv.vault.azure.net/secrets/api-key", scan.All[0].Uri);
        Check.Null(scan.All[1].Expires);
    }

    public static void ListsItemMetadataButNeverValues()
    {
        var page = J.Parse("""
            { "value": [
                { "id": "https://kv.vault.azure.net/secrets/db-conn", "contentType": "text/plain", "tags": { "owner": "platform" },
                  "value": "must-not-be-kept", "attributes": { "enabled": true, "updated": 1793000000 } },
                { "id": "https://kv.vault.azure.net/secrets/bad name!", "attributes": { "enabled": true } }
            ] }
            """);
        var scan = new VaultScan();
        Secrets.ReadVaultPage(page, "https://kv.vault.azure.net", "Secret", scan, Tenant, DateTime.UtcNow);
        Check.Equal(1, scan.All.Count); // names Key Vault wouldn't allow are dropped
        Check.Equal("text/plain", scan.All[0].ContentType);
        Check.Equal(["owner: platform"], scan.All[0].Tags);
        Check.False(System.Text.Json.JsonSerializer.Serialize(scan, J.Options).Contains("must-not-be-kept"));
    }

    public static void PortalLinksOnlyForRealVaultItems()
    {
        Check.Equal(
            $"https://portal.azure.com/#@{Tenant}/asset/Microsoft_Azure_KeyVault/Secret/https://kv-prod.vault.azure.net/secrets/api-key",
            Secrets.VaultItemUrl(Tenant, "secret", "https://kv-prod.vault.azure.net/secrets/api-key"));
        Check.True(Secrets.VaultItemUrl(Tenant, "key", "https://kv-prod.vault.azure.net/keys/signing")!.Contains("/Key/https://"));
        Check.Null(Secrets.VaultItemUrl(Tenant, "secret", "https://evil.example.com/secrets/api-key"));
        Check.Null(Secrets.VaultItemUrl(Tenant, "secret", "https://kv-prod.vault.azure.net/keys/api-key"));
        Check.Null(Secrets.VaultItemUrl(Tenant, "secret", "https://kv-prod.vault.azure.net/secrets/a/b"));
        Check.Null(Secrets.VaultItemUrl(Tenant, "password", "https://kv-prod.vault.azure.net/secrets/api-key"));
        Check.Null(Secrets.VaultItemUrl("x/../y", "secret", "https://kv-prod.vault.azure.net/secrets/api-key"));
    }

    public static void ParsesOwnedAppRegistrationsAndSkipsEverythingElse()
    {
        var app = Check.NotNull(Secrets.ParseApp(J.Parse("""
            { "@odata.type": "#microsoft.graph.application", "appId": "0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0", "displayName": "Tuition API",
              "passwordCredentials": [
                { "displayName": "prod", "endDateTime": "2026-12-09T15:00:00.123Z", "keyId": "aaaaaaaa-1111", "hint": "abc" },
                { "displayName": null, "endDateTime": "2027-06-01T00:00:00Z", "keyId": "bbbbbbbb-2222" } ],
              "keyCredentials": [] }
            """)));
        Check.Equal("Tuition API", app.Name);
        Check.Equal(2, app.Credentials.Count);
        Check.Equal("unnamed bbbbbbbb", app.Credentials[1].Name);
        Check.Equal(2, app.Secrets);
        // A client secret's hint is never copied.
        Check.False(System.Text.Json.JsonSerializer.Serialize(app, J.Options).Contains("abc"));

        Check.Null(Secrets.ParseApp(J.Parse("""{ "@odata.type": "#microsoft.graph.group", "appId": "0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0" }""")));
        Check.Null(Secrets.ParseApp(J.Parse("""{ "@odata.type": "#microsoft.graph.application", "appId": "not-a-guid", "passwordCredentials": [{ "endDateTime": "2027-01-01T00:00:00Z" }] }""")));
        Check.Null(Secrets.ParseApp(J.Parse("""{ "@odata.type": "#microsoft.graph.application", "appId": "0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0", "passwordCredentials": null, "keyCredentials": null }""")));
    }

    public static void AppCardFlagsAnExpiringSecretWithNoReplacement()
    {
        var now = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
        var app = new AppRegistration("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0", "Tuition API", [new Credential("prod", "Client secret", "password", now.AddDays(13))], 1, 0);
        var card = Secrets.AppResource(app, Tenant, now, Limits.Default.Expiry);
        Check.Equal(Level.Warning, card.Level);
        Check.Equal("Client secret “prod” expires in 13 days", card.StatusText);
        Check.Equal("13 Dec 2026", card.Stats[1].Value);
        Check.Equal([LinkKind.Credentials], card.Links.Select(l => l.Kind));
        Check.Equal("/applications/0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0", card.Id);
    }
}

public static class WatchTests
{
    private const string Sub = "11111111-0000-0000-0000-000000000001";
    private const string Storage = $"/subscriptions/{Sub}/resourceGroups/rg-data/providers/Microsoft.Storage/storageAccounts/stdata";

    public static void RulesAreCheckedAndTidied()
    {
        var clean = WatchRules.Clean(new Watch
        {
            Rules =
            [
                new WatchRule("group", SubscriptionId: Sub.ToUpperInvariant(), ResourceGroup: "rg-data"),
                new WatchRule("group", SubscriptionId: Sub, ResourceGroup: "RG-DATA"),              // the same group again
                new WatchRule("group", SubscriptionId: Sub, ResourceGroup: "rg\" or 1==1"),         // not a group name
                new WatchRule("type", ResourceType: "Microsoft.Storage/storageAccounts"),
                new WatchRule("type", ResourceType: "storage"),                                     // not a type
                new WatchRule("resource", Id: Storage, Name: "stdata\u0007", ResourceType: "Microsoft.Storage/storageAccounts"),
                new WatchRule("resource", Id: "/subscriptions/x"),                                  // not an id
                new WatchRule("everything"),
            ],
        });
        Check.Equal(["group", "type", "resource"], clean.Rules.Select(r => r.Kind));
        Check.Equal(Sub, clean.Rules[0].SubscriptionId);
        Check.Equal("microsoft.storage/storageaccounts", clean.Rules[1].ResourceType);
        Check.Equal("stdata", clean.Rules[2].Name);
    }

    public static void RulesMatchResourcesAndTheirSlots()
    {
        var site = $"/subscriptions/{Sub}/resourceGroups/rg/providers/Microsoft.Web/sites/app";
        var byType = new WatchRule("type", ResourceType: "microsoft.web/sites");
        Check.True(WatchRules.Matches(byType, site, "microsoft.web/sites", "rg", Sub));
        Check.True(WatchRules.Matches(byType, site + "/slots/staging", "microsoft.web/sites/slots", "rg", Sub));
        Check.False(WatchRules.Matches(byType, Storage, "microsoft.storage/storageaccounts", "rg-data", Sub));
        var byId = new WatchRule("resource", Id: site.ToUpperInvariant());
        Check.True(WatchRules.Matches(byId, site + "/slots/staging", "microsoft.web/sites/slots", "rg", Sub));
        Check.False(WatchRules.Matches(byId, site + "-2", "microsoft.web/sites", "rg", Sub));
        Check.True(WatchRules.Matches(new WatchRule("group", SubscriptionId: Sub, ResourceGroup: "RG"), site, "microsoft.web/sites", "rg", Sub));

        // "Only this list" checks just what's on it; otherwise everything Vigil knows is checked.
        Check.True(new Watch().Includes(site, "microsoft.web/sites", "rg", Sub));
        Check.False(new Watch { Only = true }.Includes(site, "microsoft.web/sites", "rg", Sub));
        Check.True(new Watch { Only = true, Rules = [byType] }.Includes(site, "microsoft.web/sites", "rg", Sub));
    }

    public static void TheQueryForOtherTypesQuotesEveryValue()
    {
        Check.Null(WatchRules.OtherQuery(new Watch()));
        var query = Check.NotNull(WatchRules.OtherQuery(new Watch
        {
            Rules = [new WatchRule("group", SubscriptionId: Sub, ResourceGroup: "rg-data"), new WatchRule("type", ResourceType: "microsoft.cache/redis"), new WatchRule("resource", Id: Storage)],
        }));
        Check.True(query.Contains($"(subscriptionId =~ \"{Sub}\" and resourceGroup =~ \"rg-data\" and not(type in~ ("));
        Check.True(query.Contains("(type =~ \"microsoft.cache/redis\")"));
        Check.True(query.Contains($"(id =~ \"{Storage}\")"));
        Check.True(query.Contains("| where not(type in~ (\"microsoft.web/sites\""));
        Check.True(query.EndsWith("| take 501"));
        Check.Equal("\"a\\\"b\\\\c\"", WatchRules.KqlString("a\"b\\c\n"));
    }

    public static void SearchTextIsChecked()
    {
        Check.Equal("rg-data", WatchRules.CleanSearch("  rg-data "));
        Check.Equal("storage account", WatchRules.CleanSearch("storage account"));
        Check.Null(WatchRules.CleanSearch("x"));
        Check.Null(WatchRules.CleanSearch("a\" or 1==1"));
        Check.Null(WatchRules.CleanSearch(new string('a', 81)));
        var (resources, _, types) = WatchRules.SearchQueries("storage account");
        Check.True(resources.Contains("type in~ (\"microsoft.storage/storageaccounts\")"));
        Check.True(types.Contains("summarize n = count() by type"));
        Check.Equal("Storage account", WatchRules.TypeLabel("Microsoft.Storage/storageAccounts"));
        Check.Equal("widgets", WatchRules.TypeLabel("microsoft.foo/widgets"));
    }
}

public static class LogsTests
{
    public static void TheQueryIsBuiltFromChoicesAndTypedTextIsOnlyEverText()
    {
        var (kql, span, refused) = Logs.Build(new LogQuery
        {
            Kinds = ["request", "exception"], ErrorsOnly = true, Range = "24h", Role = "payment-api", Text = "time\"out\\ | drop",
        });
        Check.Null(refused);
        Check.Equal("P1D", span);
        kql = Check.NotNull(kql);
        Check.True(kql.StartsWith("union isfuzzy=true\n  (requests | where timestamp > ago(24h)"));
        Check.False(kql.Contains("traces"));
        Check.True(kql.Contains("| where severity >= 3"));
        Check.True(kql.Contains("| where role =~ \"payment-api\""));
        Check.True(kql.Contains("| where message contains \"time\\\"out\\\\ | drop\" or operation contains \"time\\\"out\\\\ | drop\""));
        Check.True(kql.EndsWith("| order by timestamp desc\n| take 201"));
    }

    public static void ChoicesOutsideTheListAreRefused()
    {
        Check.Equal("unknown time range", Logs.Build(new LogQuery { Range = "90d" }).Refused);
        Check.Equal("unknown log type", Logs.Build(new LogQuery { Kinds = ["requests | drop"] }).Refused);
        Check.Equal("bad operation id", Logs.Build(new LogQuery { OperationId = "abc\" or true" }).Refused);
        Check.Equal("unknown log type", Logs.Starter(new LogQuery { Kinds = ["x"] }).Refused);
        Check.True(Logs.Starter(new LogQuery { Kinds = ["trace"], Role = "docs-web" }).Kql!.StartsWith("traces\n| extend app = "));
    }

    public static void ReadsResultsByColumnName()
    {
        var result = Check.NotNull(Logs.Parse(J.Parse("""
            { "tables": [ { "columns": [ { "name": "timestamp" }, { "name": "logType" }, { "name": "severity" }, { "name": "message" },
                { "name": "operation" }, { "name": "role" }, { "name": "operationId" } ],
              "rows": [ [ "2026-12-07T10:00:00Z", "exception", 3, "Boom", "GET /x", "payment-api", "op1" ],
                        [ "2026-12-07T09:59:00Z", "trace", null, "Hello", "", "payment-api", "" ] ] } ] }
            """)));
        Check.Equal(2, result.Rows.Count);
        Check.Equal(Level.Error, result.Rows[0].Level);
        Check.Equal("op1", result.Rows[0].OperationId);
        Check.Equal(1, result.Rows[1].Severity);
        Check.False(result.Truncated);
        Check.Null(Logs.Parse(J.Parse("""{ "tables": [ { "columns": [ { "name": "other" } ], "rows": [] } ] }""")));
    }

    public static void LinksASiteToItsTelemetryName()
    {
        string[] roles = ["payment-api-staging", "Payment-API", "orders_worker"];
        Check.Equal("Payment-API", Logs.RoleForSite(roles, "payment-api"));
        Check.Equal("orders_worker", Logs.RoleForSite(roles, "orders"));
        Check.Null(Logs.RoleForSite(roles, "pay"));
    }
}

public static class KqlTests
{
    public static void RefusesWhatCannotRun()
    {
        Check.Equal("Write a query first.", Kql.Refuse("  \n// just a comment\n"));
        Check.True(Kql.Refuse("// note\n.drop table requests")!.StartsWith("Control commands"));
        Check.True(Kql.Refuse(new string('x', Kql.MaxQuery + 1))!.Contains("too long"));
        Check.Null(Kql.Refuse("requests | take 5"));
        Check.Equal("P30D", Kql.Timespan("30d"));
        Check.Null(Kql.Timespan("1y"));
    }

    public static void ReadsAnyColumnsAsText()
    {
        var result = Kql.Parse(J.Parse("""
            { "tables": [ { "columns": [ { "name": "name", "type": "string" }, { "name": "n", "type": "long" }, { "name": "ok", "type": "bool" }, { "name": "d", "type": "dynamic" } ],
              "rows": [ [ "GET /", 42, true, { "a": 1 } ], [ null, 1.5, false, null ] ] } ] }
            """));
        Check.Equal(["name", "n", "ok", "d"], result.Columns.Select(c => c.Name));
        Check.Equal(["GET /", "42", "true", "{\"a\":1}"], result.Rows[0]);
        Check.Equal([null, "1.5", "false", null], result.Rows[1]);
        Check.Equal(2, result.Total);
        Check.Null(result.Problem);
    }

    public static void FindsTheMostSpecificMessageAndWhereItIs()
    {
        var problem = Kql.ProblemIn(J.Parse("""
            { "message": "The request had some invalid properties", "code": "BadArgumentError",
              "innererror": { "code": "SyntaxError", "message": "A recognition error occurred in the query.",
                "innererror": { "code": "SYN0002", "message": "Query could not be parsed at 'x' on line [2,14]", "line": 2, "pos": 14 } } }
            """));
        Check.Equal("Query could not be parsed at 'x' on line [2,14]", problem.Message);
        Check.Equal(2L, problem.Line);
        Check.Equal(14L, problem.Column);
        Check.Equal("Application Insights couldn’t run that query.", Kql.ProblemIn(null).Message);
    }
}

public static class FlowTests
{
    public static void OnlyIdShapedTextIsSearchedFor()
    {
        Check.True(Flow.ValidId("4bf92f3577b34da6a3ce929d0e0e4736"));
        Check.True(Flow.ValidId(" |abc.def_1:2- "));
        Check.False(Flow.ValidId(""));
        Check.False(Flow.ValidId("abc\" or true"));
        Check.False(Flow.ValidId(new string('a', 129)));
        Check.Equal("bad correlation id", Flow.Build("a b", "7d").Refused);
        Check.Equal("unknown time range", Flow.Build("abc", "1y").Refused);
        var (kql, span, _) = Flow.Build("ORD-55231", "30d");
        Check.Equal("P30D", span);
        Check.True(kql!.StartsWith("let needle = \"ORD-55231\";\n"));
        Check.True(kql.Contains("| top 5 by start desc"));
        Check.True(kql.EndsWith("| take 501"));
    }

    public static void BuildsAFlowWithDepthRootTitleAndStatus()
    {
        var flows = Check.NotNull(Flow.Parse(J.Parse("""
            { "tables": [ { "columns": [ { "name": "timestamp" }, { "name": "itemType" }, { "name": "name" }, { "name": "detail" }, { "name": "success" },
                { "name": "duration" }, { "name": "severity" }, { "name": "stack" }, { "name": "id" }, { "name": "parentId" }, { "name": "operationId" },
                { "name": "role" }, { "name": "props" }, { "name": "sdk" } ],
              "rows": [
                [ "2026-12-07T10:00:00.000Z", "request", "POST /pay", "https://x/pay", false, 1200, 3, null, "r1", "outside", "op1", "payment-api", "{\"CorrelationId\":\"ORD-1\"}", "dotnet:2" ],
                [ "2026-12-07T10:00:00.100Z", "dependency", "POST /charge", "https://p/charge", false, 900, 3, null, "d1", "r1", "op1", "payment-api", null, "dotnet:2" ],
                [ "2026-12-07T10:00:01.050Z", "exception", "Timed out", "System.TimeoutException", null, null, 3,
                  "[{\"type\":\"System.TimeoutException\",\"message\":\"Timed out\\nmore\",\"parsedStack\":[{\"method\":\"A.B\",\"fileName\":\"B.cs\",\"line\":7,\"assembly\":\"A\"}]}]",
                  "", "d1", "op1", "payment-api", null, "dotnet:2" ],
                [ "2026-12-07T09:00:00.000Z", "trace", "Earlier retry", "", null, null, 1, null, "", "", "op0", "payment-api", null, "dotnet:2" ]
              ] } ] }
            """), "appi-prod"));
        // Newest first.
        Check.Equal(["op1", "op0"], flows.Select(f => f.OperationId));
        var flow = flows[0];
        Check.Equal(0, flow.Root);
        Check.Equal(1200.0, flow.DurationMs);
        Check.Equal(Level.Error, flow.Status);
        Check.Equal("System.TimeoutException: Timed out", flow.Title);
        Check.Equal([0, 1, 2], flow.Items.Select(i => i.Depth));
        Check.Equal(1050.0, flow.Items[2].OffsetMs);
        Check.Equal("A.B", flow.Items[2].Exception[0].Frames[0].Method);
        Check.Equal(7L, flow.Items[2].Exception[0].Frames[0].Line);
        Check.Equal("ORD-1", flow.Items[0].Props.Single().Value);
        Check.Equal(["payment-api"], flow.Apps);
        Check.Equal("Earlier retry", flows[1].Title);
        Check.Null(flows[1].Root);
    }
}

public static class AzureClientTests
{
    public static void ParsesMetricSeriesAndSummarisesThem()
    {
        var series = AzureClient.ParseMetrics(J.Parse("""
            { "value": [
                { "name": { "value": "Http5xx" }, "timeseries": [ { "data": [ { "timeStamp": "t1", "total": 3.0 }, { "timeStamp": "t2" }, { "timeStamp": "t3", "total": 9.0 } ] } ] },
                { "name": { "value": "HttpResponseTime" }, "timeseries": [ { "data": [ { "timeStamp": "t1", "average": 0.2 }, { "timeStamp": "t2", "average": 0.4 } ] } ] },
                { "name": { "value": "Requests" }, "timeseries": [] } ] }
            """));
        Check.Equal(3, series.Count);
        Check.Equal(12.0, series.Find("http5xx")!.SumTotal());
        Check.True(Math.Abs(series.Find("HttpResponseTime")!.MeanAverage()!.Value - 0.3) < 1e-9);
        Check.Equal(0.4, series.Find("HttpResponseTime")!.LastAverage());
        Check.Null(series.Find("Requests")!.SumTotal());
        // A metric asked for by its maximum is read like an average.
        var max = AzureClient.ParseMetrics(J.Parse("""{ "value": [ { "name": { "value": "storage_percent" }, "timeseries": [ { "data": [ { "maximum": 61.5 } ] } ] } ] }"""));
        Check.Equal(61.5, max.Find("storage_percent")!.LastAverage());
        Check.Equal(0, AzureClient.ParseMetrics(null).Count);
        Check.Equal(0, AzureClient.ParseMetrics(J.Parse("{}")).Count);
    }

    /// <summary>Answers each request from a script, and keeps what was asked.</summary>
    private sealed class Script(params (HttpStatusCode Status, string Body)[] answers) : HttpMessageHandler
    {
        public List<(string Url, string? Authorization, string Body)> Asked { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Add((request.RequestUri!.ToString(), request.Headers.Authorization?.ToString(), request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            var (status, body) = answers[Math.Min(Asked.Count - 1, answers.Length - 1)];
            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        }
    }

    public static async Task ResourceGraphFollowsPageTokens()
    {
        var script = new Script(
            (HttpStatusCode.OK, """{ "data": [ { "id": "a" }, { "id": "b" } ], "$skipToken": "next-page" }"""),
            (HttpStatusCode.OK, """{ "data": [ { "id": "c" } ] }"""));
        var client = new AzureClient("token-123", http: new HttpMessageInvoker(script));
        var rows = await client.GraphAsync(["sub-1"], "resources | take 3", CancellationToken.None);

        Check.Equal(["a", "b", "c"], rows.Select(r => r.P("id").Str()));
        Check.Equal(2, script.Asked.Count);
        Check.True(script.Asked[0].Url.StartsWith("https://management.azure.com/providers/Microsoft.ResourceGraph/resources?api-version="));
        Check.Equal("Bearer token-123", script.Asked[0].Authorization);
        Check.False(script.Asked[0].Body.Contains("$skipToken"));
        Check.Equal("next-page", J.Parse(script.Asked[1].Body).P("options").P("$skipToken").Str());
        Check.Equal("sub-1", J.Parse(script.Asked[1].Body).P("subscriptions").Items().Single().Str());
    }

    public static async Task AzuresRefusalsCarryItsErrorCode()
    {
        var script = new Script((HttpStatusCode.Forbidden, """{ "error": { "code": "Forbidden", "innererror": { "code": "ForbiddenByFirewall" } } }"""));
        var client = new AzureClient("t", http: new HttpMessageInvoker(script));
        try
        {
            await client.GetUrlAsync("https://kv.vault.azure.net/secrets?api-version=7.4", CancellationToken.None);
            Check.True(false, "a 403 should throw");
        }
        catch (AzureException e)
        {
            Check.Equal(403, e.Status);
            Check.Equal("Forbidden/ForbiddenByFirewall", e.Code);
            Check.True(Secrets.VaultErrorNote(e).Contains("firewall"));
        }
    }

    public static async Task AQuerysMistakeComesBackAsAProblemNotAnError()
    {
        var script = new Script((HttpStatusCode.BadRequest, """{ "error": { "message": "bad", "innererror": { "message": "Unknown table 'requets'", "line": 1, "pos": 1 } } }"""));
        var result = await Kql.RunAsync(new AzureClient("t", http: new HttpMessageInvoker(script)), "33333333-0000-0000-0000-000000000001", "requets | take 1", "P1D", CancellationToken.None);
        Check.Equal("Unknown table 'requets'", result.Problem!.Message);
        Check.Equal(1L, result.Problem.Line);
        Check.True(script.Asked[0].Url.EndsWith("/v1/apps/33333333-0000-0000-0000-000000000001/query"));
        // A control command never reaches Azure.
        var refused = await Kql.RunAsync(new AzureClient("t", http: new HttpMessageInvoker(script)), "x", ".show tables", "P1D", CancellationToken.None);
        Check.True(refused.Problem!.Message.StartsWith("Control commands"));
        Check.Equal(1, script.Asked.Count);
    }

    public static async Task AMetricsRequestAsksForOneMetricOverTheLastHours()
    {
        var script = new Script((HttpStatusCode.OK, """{ "value": [ { "name": { "value": "CpuPercentage" }, "timeseries": [ { "data": [ { "average": 12.5 } ] } ] } ] }"""));
        var client = new AzureClient("t", http: new HttpMessageInvoker(script));
        var series = await client.MetricsAsync("/subscriptions/s/resourceGroups/rg/providers/Microsoft.Web/serverfarms/asp", "CpuPercentage", "Average", "PT5M", 1, CancellationToken.None);
        Check.Equal(12.5, series.Find("CpuPercentage")!.LastAverage());
        var url = script.Asked[0].Url;
        Check.True(url.StartsWith("https://management.azure.com/subscriptions/s/resourceGroups/rg/providers/Microsoft.Web/serverfarms/asp/providers/Microsoft.Insights/metrics?api-version=2018-01-01&metricnames=CpuPercentage&aggregation=Average&interval=PT5M&timespan="));
    }
}

public static class AzCliTests
{
    public static void GroupsSubscriptionsByTenantAndSkipsDisabledOnes()
    {
        var tenants = AzCli.GroupAccounts(J.Parse("""
            [
              { "id": "11111111-0000-0000-0000-000000000002", "name": "Zeta", "state": "Enabled", "tenantId": "00000000-0000-0000-0000-0000000000a1",
                "tenantDisplayName": "Contoso", "isDefault": false, "user": { "name": "me@example.org", "type": "user" } },
              { "id": "11111111-0000-0000-0000-000000000001", "name": "alpha", "state": "Enabled", "tenantId": "00000000-0000-0000-0000-0000000000a1",
                "isDefault": true, "user": { "name": "me@example.org", "type": "user" } },
              { "id": "11111111-0000-0000-0000-000000000003", "name": "Old", "state": "Disabled", "tenantId": "00000000-0000-0000-0000-0000000000a1" },
              { "id": "11111111-0000-0000-0000-000000000004", "name": "Other", "state": "Enabled", "tenantId": "00000000-0000-0000-0000-0000000000b2",
                "tenantDefaultDomain": "fabrikam.onmicrosoft.com" }
            ]
            """));
        Check.Equal(2, tenants.Count);
        Check.Equal("Contoso", tenants[0].Name);
        Check.True(tenants[0].IsDefault);
        Check.Equal(["alpha", "Zeta"], tenants[0].Subscriptions.Select(s => s.Name));
        Check.Equal("me@example.org", tenants[0].Account);
        Check.Equal("fabrikam.onmicrosoft.com", tenants[1].Name);
        Check.Equal(0, AzCli.GroupAccounts(null).Count);
    }
}

public static class AzCliErrorTests
{
    public static void ThePageIsToldWhatAzSaid()
    {
        Check.Equal("It said: ERROR: The command failed. Run az upgrade.", AzCli.Said("\u001b[91mERROR: The command failed.\r\n\r\nRun az upgrade.\n", 1));
        Check.Equal("It stopped with exit code 3 and no message.", AzCli.Said("  \n", 3));
        Check.True(AzCli.Said(new string('x', 900), 1).Length < 620);
    }
}

public static class AzCliPathTests
{
    public static void AzIsStartedByItsFullPathOnWindows()
    {
        const string wbin = @"C:\Program Files\Microsoft SDKs\Azure\CLI2\wbin";
        bool Installed(string file) => file == wbin + @"\az.cmd";
        Check.Equal(wbin + @"\az.cmd", AzCli.WindowsAz($@"C:\Windows\system32;""{wbin}\"";C:\tools", Installed));
        // Not on PATH anywhere: the bare name, so Windows reports it as missing.
        Check.Equal("az.cmd", AzCli.WindowsAz(@"C:\Windows\system32;;C:\tools", _ => false));
    }
}

public static class JsonTests
{
    public static void ReadsAzuresLooseValues()
    {
        var v = J.Parse("""{ "a": " text ", "empty": "", "n": 7, "one": 1, "zero": 0, "yes": "TRUE", "obj": { "x": [1, 2] } }""");
        Check.Equal("text", v.P("a").Str());
        Check.Null(v.P("empty").Str());
        Check.Null(v.P("missing").P("deeper").Str());
        Check.Equal(7L, v.P("n").Long());
        Check.Equal(true, v.P("one").Bool());
        Check.Equal(false, v.P("zero").Bool());
        Check.Equal(true, v.P("yes").Bool());
        Check.Null(v.P("a").Bool());
        Check.Equal(2, v.P("obj").P("x").Items().Count());
        Check.Equal(0, v.P("a").Items().Count());
        // Values built in code read the same as values parsed from Azure.
        JsonNode built = new JsonObject { ["n"] = 5L, ["flag"] = 1, ["d"] = 2.5 };
        Check.Equal(5L, built.P("n").Long());
        Check.Equal(true, built.P("flag").Bool());
        Check.Equal(2.5, built.P("d").Num());
        Check.True(Guard.IsGuid("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0"));
        Check.False(Guard.IsGuid("0f1e2d3c4b5a69788796a5b4c3d2e1f0"));
    }
}
