# Architecture and host boundaries

## Reuse, not a replacement application

The transport, discovery, evidence, normalizers, momentum qualification, scanner
budget stores and delivery-claim state machine reuse the implemented CMC code.
Namespaces are now `BearTrap.CmcIntegration`. There are no private project
references, Blazor pages, controllers or provider enrichers.

```text
Consuming host / authorization / server-side configuration
  -> DiscoveryService -> cache + single-flight -> DiscoveryClient -> CMC
  -> MarketActivityEvidenceService -> discovery cache, then token detail
  -> CmcEvidenceService -> transactions/holders -> exact normalizers
  -> BuyingMomentumScanner -> qualification + optional custody evidence
  -> AutomaticScanner -> bounded host analysis -> CMC Telegram sender
                            (no private analysis shipped)
```

Market Integrity ends at acquisition and normalization. Consumers can inspect the
original observations, exclusions, known-service classifications, funding groups,
coverage, validation errors and limitations. No four-detector reports, scoring
contribution or private report persistence model are exported.

CMC holder market data is not wallet authentication or holder-access verification.
Supply percentages and funding associations do not prove ownership or wallet age.

## Host contracts

Contracts are in [HostContracts.cs](../src/BearTrap.CmcIntegration/Contracts/HostContracts.cs).

| Contract | Host responsibility | Missing implementation |
|---|---|---|
| `ICmcAdminAccess` | Server-evaluated, revocable authorization, never a browser-controlled flag | Manual Telegram sending rejected |
| `ICmcSavedScores` | Optional existing scores keyed by address; no reanalysis | Explicit warning, nullable score |
| `ICmcAutomaticAnalysis` | Perform the host's actual analysis and make its evidence available | Automatic scans blocked before paid acquisition |
| `ICmcAlertContentProvider` | Return matching token content, actual eligibility, analysis timestamp and image bytes | Sending rejected; never synthesize success |
| `ICmcCustodyRpc` | BNB-only block/call access with physical-attempt accounting | Explicit Unverified custody |

`HostCandidateProcessor` invokes the host analysis, then the sender separately
requires eligible host content. An analysis method returning normally is **not**
an eligibility decision. A custom candidate processor is trusted server code and
must preserve these obligations.

Use scoped host services for per-operation database/analysis work. The core
singletons create scopes and do not capture request-scoped authorization objects.
Authorization is checked again after content preparation and before dispatch.
The library contains no password system and exposes no configuration-write HTTP
endpoint. Hosts must authorize all automatic-configuration writes.

Configure the custody Portal address explicitly. The RPC adapter must call
`RpcRequestBudget.RecordAttempt()` before **every physical call and retry**;
otherwise it violates the contract. The retained guard checks a common block,
exact balance/supply equality, 60-second evidence caching, at most ten uncached
candidates and 21 physical attempts. Unavailable evidence is not exclusion proof.
Automatic host analyses share a 60-attempt budget per scan, with a 60-second
timeout per candidate; adapters must honor cancellation and count their attempts.

## Accounting and restart behavior

- All CMC clients share a configured dispatch-rate limiter in one process.
- Market Integrity has a separate per-credential in-memory daily budget. It is
  not a durable global/account-wide credit total.
- Public manual scans share a persisted rolling 6-scans/minute limit and a
  100-reported-credits/day UTC ledger by default. Cache-hit scans count toward
  rate limits but not credits. In-flight joiners are not charged twice.
- Automatic scans use a separate persisted 600-credit/day UTC ledger.
  Existing automatic shared-request accounting is retained.
- Actual reported costs are used. The last public request may exceed the cap.
  Unknown or interrupted usage blocks further paid requests for the UTC day.
- The raw clients are low-level building blocks, not protected public scan
  endpoints. Hosts must expose the public scanner, not unrestricted client calls.

Persistent leases use SQLite plus exclusive local lock files. Multiple processes
sharing the same local database are serialized by these locks; memory caches and
the general request limiter are not distributed. Do not treat this as a
multi-machine/global-account quota service.

## Persistence

[The fresh migration](../src/BearTrap.CmcIntegration/Data/Migrations/20261209000100_InitialCmcState.cs)
creates only public/automatic scan budget and CMC delivery-state tables. It has
no application migration history, legacy backfill or production records.
Use `Database.MigrateAsync`, not `EnsureCreated`, because budget tables use
migration SQL. Never point this context at an existing BearTrap database.

SQLite updates preserve bounded busy retries, conditional claims and pending
request recovery. A delivery is claimed as Uncertain before transmission. Sent
and uncertain outcomes are not resent automatically. Confirmed rate-limit
failures may be retried when due, independently per destination, up to three
attempts. Automatic sent/uncertain tokens have a global 60-minute cooldown.

Prod routes must match `ProtectedProdChatId`; identical destinations are
normalized/deduplicated. Development test sending additionally requires numeric
test/production IDs and separation from protected destinations.

## Deliberate public-boundary adaptations

- No private analysis, security, verification, renderer or detector implementation.
- No production token/card/UI composition; use the live demo from the README.
- Host options replace the private encrypted secret store and legacy route import.
- Host evidence/content replaces private snapshots; no invented score or pass.
- The standalone offline-mode state uses its own application-data directory.
- Capture is Development-only and explicitly opt-in using `FixtureCapture.Enabled`.
  No fixture files are shipped. Configure an absolute, external capture directory.
- Original metadata provenance remains: a CMC source label/publication time does
  not verify token origin or contract creation. The misleading historical DTO
  field name `BuyingMomentumSignal.CreatedAtUtc` is retained for compatibility;
  it may contain a CMC launch/publication observation, never verified creation.
- `sts[].pc` conversion is unchanged: raw fraction times 100. Raw responses,
  caches and normalized evidence are not rewritten.

The original application's private adapters were not changed and are not linked
into this library.
