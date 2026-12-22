# Vigil

Health checks for your Azure resources, problems first. A local web app: a .NET API on your own
computer and a React single-page app in your browser.

Vigil finds every App Service, Function App, App Service plan, SQL Managed Instance, Logic App,
Data Factory, Key Vault, storage account, database, Redis cache, Service Bus namespace and app registration your Azure account can see, plus anything you add to
its watch list. It checks them when you open it and every 15 minutes, and puts whatever's wrong at
the top. It signs in with your own `az login`, only reads, and keeps no credentials.

## Quick guide

https://github.com/user-attachments/assets/f44da072-0357-454b-a388-ee1645e55c88

[Download the quick guide video](Vigil%20quick%20guide.mp4).

## Run it

You need a [.NET SDK](https://dotnet.microsoft.com/download), version 8 or later (the project targets .NET 8 and rolls forward to a newer runtime when 8 isn't installed), and the
[Azure CLI](https://learn.microsoft.com/cli/azure/install-azure-cli).

```bash
az login
dotnet run --project src/Vigil.Api
```

Then open <http://localhost:5180>. The built page ships in `src/Vigil.Api/wwwroot`, so Node is
only needed to change it.

To look around without an Azure account, use the made-up data:

```bash
dotnet run --project src/Vigil.Api -- --demo
```

## What it checks

| Resource | Checks |
|---|---|
| App Services, Function Apps | Down or degraded (Resource Health), stopped, TLS certificate expiring, HTTPS not enforced, FTP on, minimum TLS below 1.2, remote debugging on, 100+ HTTP 5xx in 24 h. Also requests per hour and average response time. A runtime past or near end of support (dates from Azure's own web-app-stacks list) is shown as a minor note: it never counts as a problem or alerts. |
| App Service plans | CPU and memory (80% needs attention, 90% urgent), and paid plans with no apps. |
| SQL Managed Instance | Storage used against reserved, and CPU. |
| Key Vaults | Expiry of secrets, certificates and keys: urgent if expired in the last 30 days or expiring within 7, needs attention within 30. Names and dates only: values are never read. |
| App registrations you own | Client secret and certificate expiry. An expiring credential isn't raised when a newer one on the same app lasts past 30 days. |
| Azure SQL databases, PostgreSQL and MySQL flexible servers | CPU, memory (PostgreSQL and MySQL) and storage used, against your limits. Also DTU used, active connections and state; a paused database is fine. |
| Azure Cache for Redis | Memory used, and CPU or server load, whichever is higher. Also connected clients and operations per second. |
| Service Bus namespaces | Messages in and out over 24 h (with an hourly chart), messages waiting and dead-lettered, server errors against your error limit, throttled requests, and on Premium CPU and memory against your limits. |
| Storage accounts | Requests in 24 h (with an hourly chart), table-service requests, number of tables and entities, average response time, and availability: below 99% needs attention, below 95% is urgent. |
| Logic Apps, Data Factory | Resource Health. |
| Anything on your watch list | Resource Health, and a link to the portal. |

Beyond the cards:

- **Restart, Stop and Start** for apps and slots, asking first. The only changes Vigil can make in Azure.
- **Log Search** over Application Insights with filters or your own read-only KQL.
- **Find a request by ID**: paste a correlation ID to see the exception, a timing waterfall and every log line in order.
- **Watch List**: add resource groups, types or single resources of any kind.
- **Limits**: your own thresholds, for everything or for one resource. Changing one re-scores the last check without asking Azure.
- **Alerts** when a check finds something new: a browser notification and a message on the page. Nothing alerts twice, on the very first check, or for a change you just made.
- **Problem filters** above the cards: show only what has a CPU, memory, error, storage, expiry or settings problem.
- **Sort by** any number the cards carry (requests, table requests, CPU, memory, messages), highest first.
- **Ctrl+K** to jump to any resource, view or command.

## Your access, nobody else's

- Vigil asks the Azure CLI for short-lived tokens and keeps them in memory. **Reader** is enough for every check; Key Vault dates also need a data-plane role such as **Key Vault Reader**; Restart, Stop and Start need **Website Contributor**.
- The server listens on `127.0.0.1` only, answers only requests addressed to `localhost`, and refuses anything that changes something unless it comes from its own page. Restart, Stop and Start are refused for anything the last check didn't list.
- The page never builds a query or a portal address. It sends choices; the server builds and checks them.
- Log text, queries and Key Vault item names never go into the server's log. Your limits, watch lists, what the last check found (for alerts) and the last cards (for a quick start, without Key Vault item names) are kept in `%LOCALAPPDATA%\Vigil` (`~/.local/share/Vigil` on Linux and macOS). Set `VIGIL_DATA_DIR` to move them.

## Work on it

```bash
dotnet run --project tests/Vigil.Tests      # 75 tests: every health rule, parser and guard rail
dotnet run --project src/Vigil.Api -- --demo # the API, on 5180
cd web && npm install && npm run dev        # the page with hot reload, on http://localhost:5173
cd web && npm run build                     # writes the page into src/Vigil.Api/wwwroot
```

The API uses no NuGet packages: only ASP.NET Core and the Azure REST APIs. The tests are a plain
console program for the same reason (every public static method of a `*Tests` class is a test, and
it exits with 1 on a failure); move them to xUnit if you prefer `dotnet test`.

```
src/Vigil.Api/
  Program.cs            the endpoints, and the guard rails around them
  CheckService.cs       each account's last check, the 15-minute timer, actions, log searches
  Model.cs              the shapes sent to the page (web/src/types.ts mirrors them)
  Alerts.cs             which problems count as new, and the server-sent events the page listens to
  Limits.cs, Watch.cs   your limits and watch lists: checked, saved, and turned into queries
  Azure/AzCli.cs        az account list / get-access-token
  Azure/AzureClient.cs  GET/POST with a token, Resource Graph paging, Azure Monitor metrics
  Azure/Inventory.cs    one Check All: queries, parallel reads, building each card
  Azure/Checks.cs       every health rule, as pure functions
  Azure/Secrets.cs      Key Vault and app registration expiry dates
  Azure/Logs.cs, Kql.cs, Flow.cs   Application Insights: filtered search, your own KQL, request flow
  Azure/SiteActions.cs  restart / stop / start
  Azure/Links.cs        every portal address the page may open
  Demo/DemoAzure.cs     made-up Azure for --demo, in the shapes Azure really sends
web/src/
  App.tsx               accounts, views, the status strip, alerts, the keyboard
  components/           Cards, Detail, LogSearch, FlowView, WatchList, Settings
  api.ts, types.ts      calls to the API, and its shapes
  styles.css            the look: colour tokens at the top, light and dark
```

## Not yet tested against real Azure

Everything above runs against the demo data and the unit tests, which feed the real code the
shapes Azure documents. It has not yet been run against a live subscription. The first real
`az login` run is the one to watch: if a card is missing numbers, the server's console says which
read Azure refused.

## Not included

SSH server management, identity and permissions management (sign-in settings, managed
identities, role assignments, B2C), and custom resource display names.

## Attribution and licensing

See [NOTICE.md](NOTICE.md) for third-party attribution and licensing information.
