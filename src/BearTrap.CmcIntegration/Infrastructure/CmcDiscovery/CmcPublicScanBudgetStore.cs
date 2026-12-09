using System.Globalization;
using System.Text.Json;
using BearTrap.CmcIntegration.Data;
using BearTrap.CmcIntegration.Infrastructure.MarketIntegrity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace BearTrap.CmcIntegration.Infrastructure.CmcDiscovery;

public sealed class CmcPublicScanOptions
{
    public const string SectionName = "CmcBuyingMomentumPublic";
    public int DailyCreditLimit { get; set; } = 100;
    public int ScansPerMinute { get; set; } = 6;

    public bool IsValid => DailyCreditLimit > 0 && ScansPerMinute is > 0 and <= 600;
}

public sealed class CmcPublicScanLimitException(string message, DateTimeOffset retryAtUtc)
    : InvalidOperationException(message)
{
    public DateTimeOffset RetryAtUtc { get; } = retryAtUtc;
}

public sealed class CmcPublicScanLease : IDisposable
{
    private readonly CmcPublicScanBudgetStore _store;
    private readonly FileStream _scanLock;
    private bool _disposed;
    internal string Day { get; }

    internal CmcPublicScanLease(CmcPublicScanBudgetStore store, string day, FileStream scanLock)
    {
        _store = store;
        Day = day;
        _scanLock = scanLock;
    }

    internal Task<CmcDiscoveryResult> ExecuteRequestAsync(
        CmcRequestUsageTracker usage, Func<Task<CmcDiscoveryResult>> send)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _store.ExecuteRequestAsync(this, usage, send);
    }

    public void Dispose()
    {
        _disposed = true;
        _scanLock.Dispose();
    }
}

public sealed class CmcPublicScanBudgetStore(
    IServiceScopeFactory scopes, IOptionsMonitor<CmcPublicScanOptions> options,
    ILogger<CmcPublicScanBudgetStore> logger, TimeProvider? timeProvider = null)
{
    private TimeProvider Clock => timeProvider ?? TimeProvider.System;
    private static string Day(DateTimeOffset now) => now.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private CmcPublicScanOptions Settings()
    {
        var settings = options.CurrentValue;
        if (!settings.IsValid)
            throw new OptionsValidationException(Options.DefaultName, typeof(CmcPublicScanOptions),
                ["Public CMC scan limits must be positive; ScansPerMinute must not exceed 600."]);
        return settings;
    }

    public async Task<CmcPublicScanLease> AcquireAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var settings = Settings();
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CmcDbContext>();
        var connection = new SqliteConnectionStringBuilder(db.Database.GetDbConnection().ConnectionString);
        var source = connection.DataSource;
        if (string.IsNullOrWhiteSpace(source) || source == ":memory:" || connection.Mode == SqliteOpenMode.Memory)
            throw new InvalidOperationException("Public CMC scans require a file-backed SQLite database.");
        FileStream scanLock;
        try
        {
            scanLock = new FileStream(Path.GetFullPath(source) + ".cmc-public.lock",
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 or 11)
        {
            throw new CmcPublicScanLimitException("Another public CMC scan is running.", Clock.GetUtcNow().AddSeconds(10));
        }
        try
        {
            var now = Clock.GetUtcNow();
            var day = Day(now);
            await ExecuteAsync(async context =>
            {
                await context.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT OR IGNORE INTO "CmcPublicScanBudget"
                        ("Id", "UtcDay", "CreditsUsed", "UsageUnknown", "RecentScansJson")
                    VALUES (1, {day}, 0, 0, '[]')
                    """, ct);
                var state = await ReadAsync(context, ct);
                var recent = JsonSerializer.Deserialize<List<long>>(state.RecentScansJson)
                    ?? throw new InvalidDataException("Public CMC rate-limit history is invalid.");
                var cutoff = now.AddMinutes(-1).ToUnixTimeMilliseconds();
                recent.RemoveAll(start => start <= cutoff);
                if (recent.Count >= settings.ScansPerMinute)
                    throw new CmcPublicScanLimitException("The shared public CMC scan rate limit was reached.",
                        DateTimeOffset.FromUnixTimeMilliseconds(recent[recent.Count - settings.ScansPerMinute]).AddMinutes(1));
                recent.Add(now.ToUnixTimeMilliseconds());
                var history = JsonSerializer.Serialize(recent);
                // Pending requests remain unknown after a crash until their UTC budget day ends.
                await context.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE "CmcPublicScanBudget" SET
                        "CreditsUsed" = CASE WHEN "UtcDay" = {day} THEN "CreditsUsed" ELSE 0 END,
                        "UsageUnknown" = CASE WHEN "UtcDay" = {day} THEN "UsageUnknown" ELSE 0 END,
                        "UtcDay" = {day}, "RecentScansJson" = {history}
                    WHERE "Id" = 1
                    """, ct);
                return 0;
            }, ct);
            return new(this, day, scanLock);
        }
        catch
        {
            scanLock.Dispose();
            throw;
        }
    }

    internal async Task<CmcDiscoveryResult> ExecuteRequestAsync(
        CmcPublicScanLease lease, CmcRequestUsageTracker usage, Func<Task<CmcDiscoveryResult>> send)
    {
        var now = Clock.GetUtcNow();
        var nextDay = new DateTimeOffset(now.UtcDateTime.Date.AddDays(1), TimeSpan.Zero);
        if (Day(now) != lease.Day)
            throw new CmcPublicScanLimitException("The public CMC budget day changed. Start another scan.", now);
        var settings = Settings();
        await ExecuteAsync(async db =>
        {
            var state = await ReadAsync(db, CancellationToken.None);
            if (state.UtcDay != lease.Day || state.UsageUnknown || state.CreditsUsed >= settings.DailyCreditLimit)
                throw new CmcPublicScanLimitException("The public CMC credit budget is exhausted or usage is unknown.", nextDay);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "CmcPublicScanBudget" SET "UsageUnknown" = 1 WHERE "Id" = 1
                """);
            return 0;
        }, CancellationToken.None);
        try
        {
            return await send();
        }
        finally
        {
            var (_, credits) = usage.Snapshot();
            await ExecuteAsync(async db =>
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE "CmcPublicScanBudget" SET
                        "CreditsUsed" = "CreditsUsed" + {credits ?? 0},
                        "UsageUnknown" = {credits is null}
                    WHERE "Id" = 1 AND "UtcDay" = {lease.Day}
                    """);
                return 0;
            }, CancellationToken.None);
        }
    }

    private static Task<BudgetState> ReadAsync(CmcDbContext db, CancellationToken ct)
        => db.Database.SqlQueryRaw<BudgetState>("""
            SELECT "UtcDay", "CreditsUsed", "UsageUnknown", "RecentScansJson"
            FROM "CmcPublicScanBudget" WHERE "Id" = 1
            """).SingleAsync(ct);

    private async Task<T> ExecuteAsync<T>(Func<CmcDbContext, Task<T>> action, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                return await action(scope.ServiceProvider.GetRequiredService<CmcDbContext>());
            }
            catch (SqliteException ex) when (attempt < 3 && ex.SqliteErrorCode is 5 or 6)
            {
                logger.LogWarning("Public CMC budget database is busy; retrying attempt {Attempt}.", attempt + 1);
                await Task.Delay(TimeSpan.FromMilliseconds(150 * attempt), ct);
            }
        }
    }

    private sealed record BudgetState(string UtcDay, long CreditsUsed, bool UsageUnknown, string RecentScansJson);
}
