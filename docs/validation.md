# Extraction validation

## Executed locally

- Standalone solution, Release build: **0 warnings, 0 errors**.
- Exported xUnit offline suite: **69 passed, 0 failed, 0 skipped**.
- Fresh CMC-only migration applied to temporary SQLite databases by the tests.
- Dependency injection validated with scope/build validation enabled.
- Local public-content scan: **62 files checked, no matched violations**;
  a synthetic nonempty-credential negative control was correctly rejected.
- Complete inventory: **62 links checked**, all target files present.
- All provider HTTP requests intercepted by synthetic handlers.
- No live API/RPC requests, Telegram dispatches or production database operations.

## Covered boundaries

- Discovery requests, validation, Boosted mode, filtering, cursor/cache keys,
  configuration changes and concurrent request sharing.
- Transaction normalization using synthetic data, not saved/private fixtures.
- Public rate-window persistence, exact 60-second release, daily reset,
  last-request budget overrun, exclusive leases and unknown-cost blocking.
- Separate automatic accounting, interrupted acquisition recovery, scheduling
  gates, cooldown, deduplication and missing-host preflight.
- Explicit unavailable scores, unknown source/provenance and custody RPC limits.
- Telegram authorization/revocation, host eligibility, per-destination claims,
  uncertain-result suppression and capped confirmed-429 retry.
- Holder acquisition/cache/exact percentage normalization, Market Activity cache
  reuse and the shared CMC dispatch limiter.
- Capture requires explicit Development opt-in and is disabled in offline mode.

## Content review and limitations

The deliverable is an explicit CMC-only file selection, not a repository clone.
The inventory includes every exported file. Project references stay inside this
directory; no proprietary project, detector, production schema migration, fixture
or asset is needed to compile.

The local review script scans every deliverable text file for common credentials
and private paths, checks implementation/project boundaries and rejects runtime
or build output. Synthetic credential exceptions are exact literals allowed only
in test source. It prints paths/rule names, never candidate secret values.
This pattern scan is **not proof that no secret or vulnerability can exist**.

No live provider compatibility, actual Telegram delivery, real BNB RPC adapter,
host risk algorithm, image renderer or deployed UI was validated. These depend
on the consuming host. No security certification or current package-vulnerability
database check is claimed. Final ownership/license approval and CMC data-use
review are required before publication.
