using BearTrap.CmcIntegration.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace BearTrap.CmcIntegration.Infrastructure.CmcDiscovery;

public sealed record CmcAutomaticScanLease(string UtcDay, string Id, FileStream Lock) : IDisposable
{
    public void Dispose() => Lock.Dispose();
}

public sealed record CmcAutomaticBudgetStatus(
    string UtcDay, long CreditsUsed, bool UsageUnknown, bool HasLease, bool HasPendingRequest,
    long NextScanUnix, string? LastError, long? LastErrorUnix)
{
    public string? BlockingReason(DateTimeOffset now)
    {
        if (HasPendingRequest) return "A CMC request is still pending credit accounting.";
        if (HasLease) return "Another automatic scan holds the persisted lease.";
        if (UsageUnknown) return $"Unknown CMC credit usage blocks UTC day {UtcDay}.";
        if (CreditsUsed >= CmcAutomaticScanBudgetStore.DailyCreditLimit)
            return $"The 600-credit daily budget is exhausted for UTC day {UtcDay}.";
        if (NextScanUnix > now.ToUnixTimeSeconds())
            return $"Scan interval: next scheduled scan is {DateTimeOffset.FromUnixTimeSeconds(NextScanUnix):u}.";
        return null;
    }

    public DateTimeOffset? NextEligibleUtc(DateTimeOffset now)
    {
        if (HasLease || HasPendingRequest) return null;
        var next = now;
        if (UsageUnknown || CreditsUsed >= CmcAutomaticScanBudgetStore.DailyCreditLimit)
            next = new DateTimeOffset(now.UtcDateTime.Date.AddDays(1), TimeSpan.Zero);
        var scheduled = DateTimeOffset.FromUnixTimeSeconds(NextScanUnix);
        return scheduled > next ? scheduled : next;
    }
}

public sealed class CmcAutomaticScanBudgetStore(
    IServiceScopeFactory scopes, ILogger<CmcAutomaticScanBudgetStore> logger,
    CmcAutomaticScannerDiagnostics? diagnostics = null) : IDisposable
{
    public const int DailyCreditLimit = 600;
    private readonly SemaphoreSlim _enableSignal = new(0, 1);

    internal void NotifyEnabled(DateTimeOffset requestedAt)
    {
        diagnostics?.RequestImmediateScan(requestedAt);
        lock (_enableSignal)
        {
            if (_enableSignal.CurrentCount == 0) _enableSignal.Release();
        }
    }

    internal Task WaitForEnableAsync(CancellationToken ct) => _enableSignal.WaitAsync(ct);

    public void Dispose() => _enableSignal.Dispose();

    public async Task<CmcAutomaticScanLease?> TryAcquireAsync(DateTimeOffset now, TimeSpan interval, CancellationToken ct)
        => (await TryAcquireWithReasonAsync(now, interval, ct)).Lease;

    public Task<CmcAutomaticBudgetStatus> GetStatusAsync(DateTimeOffset now, CancellationToken ct)
    {
        var day = now.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        return ExecuteAsync(db => db.Database.SqlQuery<CmcAutomaticBudgetStatus>($"""
            SELECT {day} AS "UtcDay",
                COALESCE((SELECT "CreditsUsed" FROM "CmcAutomaticScanBudgets" WHERE "UtcDay" = {day}), 0) AS "CreditsUsed",
                COALESCE((SELECT "UsageUnknown" FROM "CmcAutomaticScanBudgets" WHERE "UtcDay" = {day}), 0) AS "UsageUnknown",
                EXISTS(SELECT 1 FROM "CmcAutomaticScanBudgets" WHERE "LeaseId" IS NOT NULL) AS "HasLease",
                EXISTS(SELECT 1 FROM "CmcAutomaticScanBudgets" WHERE "PendingStartedUnix" IS NOT NULL) AS "HasPendingRequest",
                COALESCE((SELECT MAX("NextScanUnix") FROM "CmcAutomaticScanBudgets"), 0) AS "NextScanUnix",
                (SELECT "LastError" FROM "CmcAutomaticScanBudgets" WHERE "LastError" IS NOT NULL ORDER BY "LastErrorUnix" DESC LIMIT 1) AS "LastError",
                (SELECT "LastErrorUnix" FROM "CmcAutomaticScanBudgets" WHERE "LastError" IS NOT NULL ORDER BY "LastErrorUnix" DESC LIMIT 1) AS "LastErrorUnix"
            """).SingleAsync(ct), ct);
    }

    public Task RecordErrorAsync(CmcAutomaticScanLease lease, DateTimeOffset now, string error, CancellationToken ct)
        => UpdateAsync(lease, db => db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "CmcAutomaticScanBudgets"
            SET "LastError" = {error}, "LastErrorUnix" = {now.ToUnixTimeSeconds()}
            WHERE "UtcDay" = {lease.UtcDay} AND "LeaseId" = {lease.Id}
            """, ct), ct);

    public async Task<(CmcAutomaticScanLease? Lease, string? BlockReason)> TryAcquireWithReasonAsync(
        DateTimeOffset now, TimeSpan interval, CancellationToken ct)
    {
        var day = now.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var id = Guid.NewGuid().ToString("N");
        FileStream? scanLock = null;
        try
        {
            await using (var scope = scopes.CreateAsyncScope())
            {
                var connection = scope.ServiceProvider.GetRequiredService<CmcDbContext>().Database.GetDbConnection();
                var source = new SqliteConnectionStringBuilder(connection.ConnectionString).DataSource;
                if (string.IsNullOrWhiteSpace(source) || source == ":memory:")
                    throw new InvalidOperationException("The CMC scanner requires a file-backed SQLite database.");
                try
                {
                    scanLock = new FileStream(Path.GetFullPath(source) + ".cmc-auto.lock",
                        FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException ex)
                {
                    logger.LogWarning(ex, "CMC automatic scanner lock is unavailable.");
                    var errorCode = ex.HResult & 0xffff;
                    return (null, errorCode is 32 or 33
                        ? "Another scanner holds the automatic scan file lock."
                        : $"Automatic scan file lock acquisition failed (I/O error {errorCode}).");
                }
            }

            var acquired = await ExecuteAsync(async db =>
            {
                await db.Database.ExecuteSqlRawAsync("""
                    UPDATE "CmcAutomaticScanBudgets"
                    SET "UsageUnknown" = CASE WHEN "PendingStartedUnix" IS NOT NULL THEN 1 ELSE "UsageUnknown" END,
                        "LastError" = CASE WHEN "PendingStartedUnix" IS NOT NULL THEN 'Interrupted CMC request; credit usage is unknown.' ELSE "LastError" END,
                        "LastErrorUnix" = CASE WHEN "PendingStartedUnix" IS NOT NULL THEN "PendingStartedUnix" ELSE "LastErrorUnix" END,
                        "LeaseId" = NULL, "PendingStartedUnix" = NULL, "PendingUtcDay" = NULL
                    WHERE "LeaseId" IS NOT NULL
                    """, ct);
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "CmcAutomaticScanBudgets" ("UtcDay", "CreditsUsed", "UsageUnknown", "LeaseId", "NextScanUnix")
                    VALUES ({day}, 0, 0, NULL, 0) ON CONFLICT ("UtcDay") DO NOTHING
                    """, ct);
                var nowUnix = now.ToUnixTimeSeconds();
                var nextUnix = now.Add(interval).ToUnixTimeSeconds();
                return await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE "CmcAutomaticScanBudgets" SET "LeaseId" = {id}, "NextScanUnix" = {nextUnix}
                    WHERE "UtcDay" = {day} AND "LeaseId" IS NULL AND "UsageUnknown" = 0
                      AND "CreditsUsed" < {DailyCreditLimit}
                      AND "NextScanUnix" <= {nowUnix}
                      AND NOT EXISTS (SELECT 1 FROM "CmcAutomaticScanBudgets" WHERE "LeaseId" IS NOT NULL)
                      AND NOT EXISTS (SELECT 1 FROM "CmcAutomaticScanBudgets" WHERE "NextScanUnix" > {nowUnix})
                    """, ct) == 1;
            }, ct);
            if (!acquired)
            {
                var state = await GetStatusAsync(now, ct);
                return (null, state.BlockingReason(now) ?? "The scan lease changed concurrently; waiting for the next scheduler tick.");
            }
            var lease = new CmcAutomaticScanLease(day, id, scanLock);
            scanLock = null;
            return (lease, null);
        }
        finally
        {
            scanLock?.Dispose();
        }
    }

    public Task BeginRequestAsync(CmcAutomaticScanLease lease, DateTimeOffset startedAt, CancellationToken ct)
        => UpdateAsync(lease, async db => await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "CmcAutomaticScanBudgets"
            SET "UsageUnknown" = 1, "PendingStartedUnix" = {startedAt.ToUnixTimeSeconds()}, "PendingUtcDay" = {lease.UtcDay}
            WHERE "UtcDay" = {lease.UtcDay} AND "LeaseId" = {lease.Id} AND "UsageUnknown" = 0
              AND "CreditsUsed" < {DailyCreditLimit}
            """, ct), ct);

    public async Task<long?> CompleteRequestAsync(CmcAutomaticScanLease lease, long? credits, CancellationToken ct,
        string? error = null, DateTimeOffset? failedAt = null)
    {
        if (credits < 0) credits = null;
        if (credits is null) error ??= "CMC request completed without reliable credit accounting.";
        long? errorUnix = error is null ? null : (failedAt ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        return await ExecuteAsync(async db =>
        {
            var updated = await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "CmcAutomaticScanBudgets"
                SET "CreditsUsed" = "CreditsUsed" + COALESCE({credits}, 0),
                    "UsageUnknown" = CASE WHEN {credits} IS NULL THEN 1 ELSE 0 END,
                    "LastError" = COALESCE({error}, "LastError"),
                    "LastErrorUnix" = CASE WHEN {error} IS NOT NULL THEN {errorUnix} ELSE "LastErrorUnix" END,
                    "PendingStartedUnix" = NULL, "PendingUtcDay" = NULL
                WHERE "UtcDay" = {lease.UtcDay} AND "LeaseId" = {lease.Id} AND "UsageUnknown" = 1
                  AND "PendingUtcDay" = {lease.UtcDay} AND "PendingStartedUnix" IS NOT NULL
                """, ct);
            if (updated != 1) throw new InvalidOperationException("The CMC scanner budget lease is no longer active.");
            if (credits is null) return null;
            return (long?)await db.Database.SqlQuery<long>($"""
                SELECT "CreditsUsed" AS "Value" FROM "CmcAutomaticScanBudgets"
                WHERE "UtcDay" = {lease.UtcDay} AND "LeaseId" = {lease.Id}
                """).SingleAsync(ct);
        }, ct);
    }

    public async Task ReleaseAsync(CmcAutomaticScanLease lease, CancellationToken ct)
    {
        try
        {
            await UpdateAsync(lease, async db => await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "CmcAutomaticScanBudgets" SET "LeaseId" = NULL
                WHERE "UtcDay" = {lease.UtcDay} AND "LeaseId" = {lease.Id}
                """, ct), ct);
        }
        finally
        {
            lease.Dispose();
        }
    }

    private async Task UpdateAsync(CmcAutomaticScanLease lease, Func<CmcDbContext, Task<int>> action, CancellationToken ct)
    {
        if (await ExecuteAsync(action, ct) != 1)
            throw new InvalidOperationException("The CMC scanner budget lease is no longer active or the budget is exhausted.");
    }

    private async Task<T> ExecuteAsync<T>(Func<CmcDbContext, Task<T>> action, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                return await action(scope.ServiceProvider.GetRequiredService<CmcDbContext>());
            }
            catch (Exception ex) when (attempt < 3 && IsBusy(ex))
            {
                logger.LogWarning("CMC scanner budget database is busy; retrying attempt {Attempt}.", attempt + 1);
                await Task.Delay(TimeSpan.FromMilliseconds(150 * attempt), ct);
            }
        }
    }

    private static bool IsBusy(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
            if (current is SqliteException sqlite && sqlite.SqliteErrorCode is 5 or 6) return true;
        return false;
    }
}
