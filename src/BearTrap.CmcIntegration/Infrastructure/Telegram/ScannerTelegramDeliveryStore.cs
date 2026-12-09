using System.Globalization;
using BearTrap.CmcIntegration.Data;
using BearTrap.CmcIntegration.Data.Entities;
using BearTrap.CmcIntegration.Domain;
using BearTrap.CmcIntegration.Infrastructure.Telegram;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace BearTrap.CmcIntegration.Infrastructure.Telegram;

public sealed record ScannerTelegramDeliveryKey(string Source, string AlertIdentity, string ChatId);

public sealed class ScannerTelegramDeliveryStore(
    IServiceScopeFactory scopeFactory,
    ILogger<ScannerTelegramDeliveryStore> logger)
{
    private const int MaxAttempts = 3;
    private const int MaxSqliteAttempts = 3;
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(15);

    public async Task<bool> TryEnqueueAsync(ScannerTelegramDeliveryKey key, DateTimeOffset now, CancellationToken ct)
    {
        var (source, identity, chat) = Normalize(key);
        ct.ThrowIfCancellationRequested();
        return await ExecuteAsync(async db =>
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "ScannerTelegramDeliveries"
                    ("AlertSource", "AlertIdentity", "DestinationChatId", "State", "AttemptCount",
                     "CreatedAtUtc", "UpdatedAtUtc")
                SELECT {source}, {identity}, {chat}, {ScannerTelegramDeliveryState.Pending}, 0, {now}, {now}
                WHERE NOT EXISTS (
                    SELECT 1 FROM "ScannerTelegramDeliveries"
                    WHERE "AlertSource" = {source} AND "AlertIdentity" = {identity}
                      AND "DestinationChatId" = ''
                )
                ON CONFLICT ("AlertSource", "AlertIdentity", "DestinationChatId") DO NOTHING
                """, ct) == 1, ct);
    }

    public async Task<string?> TryClaimAsync(ScannerTelegramDeliveryKey key, DateTimeOffset now, CancellationToken ct)
    {
        var (source, identity, chat) = Normalize(key);
        var claim = Guid.NewGuid().ToString("N");
        var updated = await ExecuteAsync(async db =>
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "ScannerTelegramDeliveries"
                SET "State" = {ScannerTelegramDeliveryState.Uncertain},
                    "AttemptCount" = "AttemptCount" + 1,
                    "UpdatedAtUtc" = {now}, "NextAttemptAtUtc" = NULL, "ClaimId" = {claim}
                WHERE "AlertSource" = {source} AND "AlertIdentity" = {identity}
                  AND "DestinationChatId" = {chat} AND "AttemptCount" < {MaxAttempts}
                  AND ("State" = {ScannerTelegramDeliveryState.Pending}
                       OR ("State" = {ScannerTelegramDeliveryState.Failed}
                           AND "NextAttemptAtUtc" IS NOT NULL
                           AND julianday("NextAttemptAtUtc") <= julianday({now})))
                  AND NOT EXISTS (
                      SELECT 1 FROM "ScannerTelegramDeliveries" AS legacy
                      WHERE legacy."AlertSource" = {source} AND legacy."AlertIdentity" = {identity}
                        AND legacy."DestinationChatId" = ''
                  )
                """, ct), ct);
        return updated == 1 ? claim : null;
    }

    public Task MarkSentAsync(ScannerTelegramDeliveryKey key, string claim, long? messageId, DateTimeOffset now, CancellationToken ct)
    {
        if (messageId is <= 0)
            throw new ArgumentOutOfRangeException(nameof(messageId));
        return CompleteAsync(key, claim, ScannerTelegramDeliveryState.Sent, messageId, null, null, now, ct);
    }

    public Task MarkFailedAsync(ScannerTelegramDeliveryKey key, string claim, string error,
        TimeSpan? retryDelay, DateTimeOffset now, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(error))
            throw new ArgumentException("A failure reason is required.", nameof(error));
        if (retryDelay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(retryDelay));
        var next = retryDelay.HasValue
            ? now + (retryDelay.Value > MaxRetryDelay ? MaxRetryDelay : retryDelay.Value)
            : (DateTimeOffset?)null;
        return CompleteAsync(key, claim, ScannerTelegramDeliveryState.Failed, null, error.Trim(), next, now, ct);
    }

    public Task MarkUncertainAsync(ScannerTelegramDeliveryKey key, string claim, string error, DateTimeOffset now, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(error))
            throw new ArgumentException("An uncertainty reason is required.", nameof(error));
        return CompleteAsync(key, claim, ScannerTelegramDeliveryState.Uncertain, null, error.Trim(), null, now, ct);
    }

    public Task<ScannerTelegramDeliveryEntity?> GetAsync(ScannerTelegramDeliveryKey key, CancellationToken ct)
    {
        var (source, identity, chat) = Normalize(key);
        return ExecuteAsync(async db =>
        {
            var result = await db.ScannerTelegramDeliveries.AsNoTracking().SingleOrDefaultAsync(
                x => x.AlertSource == source && x.AlertIdentity == identity && x.DestinationChatId == chat, ct);
            return result;
        }, ct);
    }

    public Task<bool> HasRecentAutomaticCmcDeliveryAsync(string tokenAddress, DateTimeOffset since, CancellationToken ct)
    {
        var address = TokenAddressNormalizer.NormalizeAddress(tokenAddress);
        if (address.Length != 42 || !address.StartsWith("0x", StringComparison.Ordinal) ||
            address.AsSpan(2).ToString().Any(character => !Uri.IsHexDigit(character)))
            throw new ArgumentException("A valid token address is required.", nameof(tokenAddress));
        var identityPattern = address + ":%";
        return ExecuteAsync(async db => await db.Database.SqlQuery<int>($"""
            SELECT COUNT(*) AS "Value" FROM "ScannerTelegramDeliveries"
            WHERE "AlertSource" = 'cmc-auto' AND "AlertIdentity" LIKE {identityPattern}
              AND "State" IN ({ScannerTelegramDeliveryState.Sent}, {ScannerTelegramDeliveryState.Uncertain})
              AND julianday("CreatedAtUtc") >= julianday({since})
            """).SingleAsync(ct) > 0, ct);
    }

    private async Task CompleteAsync(ScannerTelegramDeliveryKey key, string claim, string state, long? messageId,
        string? error, DateTimeOffset? next, DateTimeOffset now, CancellationToken ct)
    {
        var (source, identity, chat) = Normalize(key);
        if (string.IsNullOrWhiteSpace(claim))
            throw new ArgumentException("A delivery claim is required.", nameof(claim));
        var updated = await ExecuteAsync(async db =>
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "ScannerTelegramDeliveries"
                SET "State" = {state}, "MessageId" = {messageId}, "LastError" = {error},
                    "NextAttemptAtUtc" = CASE WHEN "AttemptCount" < {MaxAttempts} THEN {next} ELSE NULL END,
                    "ClaimId" = NULL, "UpdatedAtUtc" = {now}
                WHERE "AlertSource" = {source} AND "AlertIdentity" = {identity}
                  AND "DestinationChatId" = {chat} AND "State" = {ScannerTelegramDeliveryState.Uncertain}
                  AND "ClaimId" = {claim}
                """, ct), ct);
        if (updated != 1)
            throw new InvalidOperationException("The delivery claim is no longer active.");
    }

    private async Task<T> ExecuteAsync<T>(Func<CmcDbContext, Task<T>> action, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                return await action(scope.ServiceProvider.GetRequiredService<CmcDbContext>());
            }
            catch (Exception ex) when (attempt < MaxSqliteAttempts && IsSqliteBusy(ex))
            {
                logger.LogWarning("Scanner Telegram delivery database is busy; retrying attempt {Attempt}.", attempt + 1);
                await Task.Delay(TimeSpan.FromMilliseconds(150 * attempt), ct);
            }
        }
    }

    private static bool IsSqliteBusy(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
            if (current is SqliteException sqlite && sqlite.SqliteErrorCode is 5 or 6)
                return true;
        return false;
    }

    private static (string Source, string Identity, string Chat) Normalize(ScannerTelegramDeliveryKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (string.IsNullOrWhiteSpace(key.Source) || key.Source.Any(char.IsControl))
            throw new ArgumentException("An alert source is required.", nameof(key));
        if (string.IsNullOrWhiteSpace(key.AlertIdentity) || key.AlertIdentity.Any(char.IsControl))
            throw new ArgumentException("An alert identity is required.", nameof(key));
        if (!CmcTelegramSender.IsValidChatId(key.ChatId))
            throw new ArgumentException("A valid Telegram ChatId is required.", nameof(key));
        var source = key.Source.Trim().ToLowerInvariant();
        var identity = key.AlertIdentity.Trim();
        return (source, identity, NormalizeChat(key.ChatId));
    }

    private static string NormalizeChat(string chatId)
    {
        var chat = chatId.Trim();
        return long.TryParse(chat, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var numeric)
            ? numeric.ToString(CultureInfo.InvariantCulture)
            : chat.ToLowerInvariant();
    }
}
