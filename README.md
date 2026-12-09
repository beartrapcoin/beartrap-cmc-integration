# BearTrap CMC Integration

**Scan before you buy.**

BearTrap helps users investigate BNB Chain tokens before making a purchase.
Its mission is to make token discovery, market context and risk information
easier to examine together.

This standalone .NET 10 library contains the CoinMarketCap integration developed
within BearTrap for the **CoinMarketCap API Hackathon**. It connects CMC market
data to the existing application's analytics, web experience and alert workflow.
This is **not the complete BearTrap application**.

## Explore BearTrap

- **[Live BearTrap application](https://app.beartrapcoin.xyz/)** - explore the CMC
  integration in the existing BearTrap UI.
- **[Public Telegram alerts](https://t.me/BearTrapPublicAlerts)** - view the public
  alert channel; alerts are not buy recommendations.
- [Official website](https://beartrapcoin.xyz/) |
  [X](https://x.com/BearTrap_Coin) |
  [Telegram community](https://t.me/BearTrapCommunity)

## CMC features and practical value

| Feature | Practical value |
|---|---|
| **API clients and response models** | Provide typed access to CMC endpoints, response status and reported credit usage, including key information for connection diagnostics. |
| **Token Discovery: New, Trending and Boosted** | Help users explore newly listed, trending and boosted BNB Chain tokens using filters and cursor pagination. These categories provide discovery context, not verification or endorsement. |
| **Market Activity** | Bring price changes, trading volume and buyer/seller activity into the token-review workflow. Complete cached discovery data is reused before requesting token detail. |
| **Market Integrity evidence** | Acquire transaction and holder observations, normalize exact values and retain provenance and data limitations. This supplies an evidence layer for analytics; the private detectors are not included. |
| **Manual Buying Momentum** | Let users screen candidates against configurable market-cap, volume, buyer-count, buy-pressure and price-change thresholds. Results are derived heuristics, not investment recommendations. |
| **Automatic Buying Momentum** | Optionally schedule the same qualification pipeline and hand candidates to host-provided analysis, with budget, timeout, restart and cooldown safeguards. |
| **Credit accounting, caching and rate limiting** | Reduce repeated acquisition through caching and request sharing, attribute reported costs and enforce separate persistent public/automatic scanner budgets. Market Integrity's separate budget is in-memory. |
| **CMC Telegram routing** | Deliver eligible host-generated alerts to configured destinations using authorization checks, persistent delivery claims and duplicate safeguards. Uncertain delivery outcomes are not automatically resent. |

## Architecture

```mermaid
flowchart LR
    CMC["CoinMarketCap API"]

    subgraph Library["This repository: CMC integration library"]
        Integration["Clients, discovery, market evidence<br/>and Buying Momentum"]
        Safeguards["Caching, credit budgets<br/>and rate limiting"]
        Routing["CMC Telegram routing<br/>and delivery safeguards"]
        Safeguards --- Integration
    end

    subgraph Host["Existing BearTrap application: not included"]
        Analytics["BearTrap analytics<br/>via host adapters"]
        Web["Web application"]
    end

    Telegram["Telegram alerts"]
    CMC --> Integration
    Integration -->|"Market data and scan results"| Web
    Web -->|"Manual scan requests"| Integration
    Integration -->|"Evidence and qualified candidates"| Analytics
    Analytics -->|"Analysis results"| Web
    Analytics -->|"Eligible alert content via host adapters"| Routing
    Routing --> Telegram
```

The diagram shows the integration boundary, not a bundled application.
The host supplies actual analysis, eligibility decisions and alert images;
the library does not replace them with simulated results.

## Repository Scope

Includes the CMC library, minimal host contracts, fresh CMC-only SQLite migrations
and synthetic offline tests. BearTrap's application and existing Git history are
not included.

Private implementations remain excluded: risk scoring, contract-security analysis,
holder verification, wallet authentication and all four Market Integrity
detectors (Artificial Volume, Hidden Supply Control, Hidden Developer Network
and Fresh Wallet Cluster), including their thresholds. No unrelated provider
clients, credentials, production configuration, databases, captured fixtures or
graphic assets are included.

## Validation

The extracted solution was validated with:

- **69 passed offline tests**, with no failures or skipped tests.
- **0 build errors and 0 warnings** in the Release build.
- Synthetic HTTP/RPC responses and temporary SQLite databases, without live
  API/RPC calls, CMC credit consumption or Telegram messages.

These checks do not establish live provider compatibility or validate the private
BearTrap analytics. See [the validation report](docs/validation.md).

## Build and offline tests

Requires the .NET 10 SDK and ASP.NET Core shared framework.

```powershell
dotnet restore .\BearTrap.CmcIntegration.sln
dotnet build .\BearTrap.CmcIntegration.sln --configuration Release --no-restore
dotnet test .\BearTrap.CmcIntegration.sln --configuration Release --no-build --no-restore
```

Only ordinary NuGet package restore needs package-feed access. Tests use synthetic
responses, temporary databases and a fake RPC interface; no API credentials are
required. See [the file inventory](docs/FILE-LIST.md) for all deliverable files.

## Host integration

This is a library, not a second application or a public scanning server.
The consuming host owns authorization, protected configuration and database
initialization.

Host interfaces replace private services. Missing analysis/content blocks
automatic processing and sending; missing saved scores remain unavailable.
Missing custody evidence is explicitly Unverified, never a successful check.
There is no production host implementation or fabricated eligibility fallback.

```csharp
using BearTrap.CmcIntegration.Data;
using BearTrap.CmcIntegration.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);
Directory.CreateDirectory("state");
builder.Services.AddCmcIntegration(
    builder.Configuration, "Data Source=state/cmc.sqlite");

// Optional, explicitly opt-in. Default configuration keeps automatic scanning off.
// builder.Services.AddCmcAutomaticWorker();

using var host = builder.Build();
await using (var scope = host.Services.CreateAsyncScope())
{
    await scope.ServiceProvider.GetRequiredService<CmcDbContext>()
        .Database.MigrateAsync();
}
```

Migrate **only a fresh dedicated database**, never a BearTrap database.
The library does not automatically initialize or migrate any database.

Use [the example configuration](appsettings.example.json) as a schema reference,
not production configuration. The library does not load it automatically.
Enable features explicitly and supply secrets server-side using the host's
environment/configuration provider:

- `CmcDiscovery__ApiKey`
- `CmcTelegram__BotToken`

Never put real values in the repository or return them to browsers.
Manual scans use `BuyingMomentumScanner.ScanAsync`; callers do not need admin
access. `SendRoutedAsync` and `SendTestAsync` require an `ICmcAdminAccess` supplied
by trusted server code. The latter is also Development-only.

See [architecture and contracts](docs/architecture.md) and
[endpoints and limits](docs/endpoints.md).

## Security and licensing

**No open-source license is granted by this extraction.** Public availability
does not itself grant permission to reuse or redistribute the code.
Review the applicable code license, CMC API/data-use conditions and dependency
licenses before reuse or redistribution of code or API data.

Run [the offline content scanner](tools/Review-PublicContent.ps1) after removing
build output. It is a bounded local check, not a guarantee that secrets or
vulnerabilities are absent:

```powershell
powershell -NoProfile -File .\tools\Review-PublicContent.ps1
```
