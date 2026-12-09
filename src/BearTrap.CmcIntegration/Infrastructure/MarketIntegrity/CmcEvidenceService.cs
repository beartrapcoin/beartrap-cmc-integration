using System.Collections.Concurrent;
using System.Text.Json;
using BearTrap.CmcIntegration.Infrastructure.Cmc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace BearTrap.CmcIntegration.Infrastructure.MarketIntegrity;

public sealed class CmcEvidenceService(
    CmcTransactionsClient transactions,
    CmcHoldersClient holders,
    IMemoryCache cache,
    IOptionsMonitor<MarketIntegrityOptions> options,
    IOptionsMonitor<CmcApiOptions> apiOptions,
    ILogger<CmcEvidenceService> logger,
    TimeProvider? timeProvider = null,
    MarketIntegrityOfflineFixtureService? offlineFixtures = null,
    CmcFixtureCaptureService? fixtureCapture = null)
{
    internal const string ParserVersion = "1";
    private const int HolderLimit = 100;
    private readonly ConcurrentDictionary<CacheKey, SharedAcquisition> _inFlight = new();
    private TimeProvider Clock => timeProvider ?? TimeProvider.System;

    public Task<CmcEvidence<CmcSwap>> GetTransactionsAsync(
        string platform, string tokenAddress, int? count = null, CancellationToken ct = default) =>
        GetTransactionsCore(platform, tokenAddress, count, null, ct);

    public Task<CmcEvidence<CmcSwap>> GetTransactionsWithUsageAsync(
        string platform, string tokenAddress, int? count, CmcAcquisitionObservation observation,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(observation);
        observation.Usage = new(CmcEvidenceSource.Unavailable, false, 0, 0, 0, 0);
        return GetTransactionsCore(platform, tokenAddress, count, observation, ct);
    }

    private Task<CmcEvidence<CmcSwap>> GetTransactionsCore(
        string platform, string tokenAddress, int? count, CmcAcquisitionObservation? observation, CancellationToken ct)
    {
        var settings = Settings();
        var address = CmcEvidenceInput.Address(platform, tokenAddress);
        var requested = count ?? settings.DefaultTransactionCount;
        if (requested < 1 || requested > settings.MaxTransactionEvents)
            throw new ArgumentOutOfRangeException(nameof(count));
        if (offlineFixtures?.IsRequested == true)
        {
            if (observation is not null) observation.Usage = OfflineFixtureUsage;
            return Task.FromResult(offlineFixtures.LoadTransactions(platform, address, requested));
        }
        var key = CmcEvidenceInput.Key(apiOptions);
        var cacheKey = new CacheKey("transactions", address, requested, CmcBudgetCoordinator.Fingerprint(key));
        var captureRawResponse = observation?.CaptureRawResponse == true || fixtureCapture?.IsEnabled == true;
        return GetAsync(cacheKey, key, settings.TransactionCacheMinutes,
            usage => FetchTransactionsAsync(address, requested, key, usage, captureRawResponse), observation, ct);
    }

    public Task<CmcEvidence<CmcHolder>> GetHoldersAsync(
        string platform, string tokenAddress, CancellationToken ct = default) =>
        GetHoldersCore(platform, tokenAddress, null, ct);

    public Task<CmcEvidence<CmcHolder>> GetHoldersWithUsageAsync(
        string platform, string tokenAddress, CmcAcquisitionObservation observation, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(observation);
        observation.Usage = new(CmcEvidenceSource.Unavailable, false, 0, 0, 0, 0);
        return GetHoldersCore(platform, tokenAddress, observation, ct);
    }

    private Task<CmcEvidence<CmcHolder>> GetHoldersCore(
        string platform, string tokenAddress, CmcAcquisitionObservation? observation, CancellationToken ct)
    {
        var settings = Settings();
        var address = CmcEvidenceInput.Address(platform, tokenAddress);
        if (offlineFixtures?.IsRequested == true)
        {
            if (observation is not null) observation.Usage = OfflineFixtureUsage;
            return Task.FromResult(offlineFixtures.LoadHolders(platform, address));
        }
        var key = CmcEvidenceInput.Key(apiOptions);
        var cacheKey = new CacheKey("holders", address, HolderLimit, CmcBudgetCoordinator.Fingerprint(key));
        var captureRawResponse = observation?.CaptureRawResponse == true || fixtureCapture?.IsEnabled == true;
        return GetAsync(cacheKey, key, settings.HolderCacheMinutes,
            usage => FetchHoldersAsync(address, key, usage, captureRawResponse), observation, ct);
    }

    public CmcEvidence<CmcSwap>? GetCachedTransactions(string platform, string tokenAddress, int? count = null)
    {
        var settings = Settings();
        var address = CmcEvidenceInput.Address(platform, tokenAddress);
        var requested = count ?? settings.DefaultTransactionCount;
        if (requested < 1 || requested > settings.MaxTransactionEvents)
            throw new ArgumentOutOfRangeException(nameof(count));
        if (offlineFixtures?.IsRequested == true)
            return offlineFixtures.LoadTransactions(platform, address, requested);
        var key = CmcEvidenceInput.Key(apiOptions);
        return ReadCache<CmcSwap>(new("transactions", address, requested, CmcBudgetCoordinator.Fingerprint(key)),
            settings.TransactionCacheMinutes);
    }

    public CmcEvidence<CmcHolder>? GetCachedHolders(string platform, string tokenAddress)
    {
        var settings = Settings();
        var address = CmcEvidenceInput.Address(platform, tokenAddress);
        if (offlineFixtures?.IsRequested == true)
            return offlineFixtures.LoadHolders(platform, address);
        var key = CmcEvidenceInput.Key(apiOptions);
        return ReadCache<CmcHolder>(new("holders", address, HolderLimit, CmcBudgetCoordinator.Fingerprint(key)),
            settings.HolderCacheMinutes);
    }

    private async Task<CmcEvidence<T>> GetAsync<T>(
        CacheKey cacheKey, string apiKey, int ttlMinutes, Func<CmcRequestUsageTracker, Task<CmcEvidence<T>>> fetch,
        CmcAcquisitionObservation? observation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ReadCache<T>(cacheKey, ttlMinutes) is { } cached)
        {
            if (observation is not null)
                observation.Usage = new(CmcEvidenceSource.Cache, false, 0, 0, 0, 0);
            return cached;
        }
        var candidate = new SharedAcquisition(current => FetchAndCacheAsync(cacheKey, apiKey, ttlMinutes, fetch, current));
        var pending = _inFlight.GetOrAdd(cacheKey, candidate);
        var owner = ReferenceEquals(pending, candidate);
        try
        {
            var bytes = await pending.Work.Value.WaitAsync(ct);
            EnsureUnchanged(cacheKey, apiKey);
            return Deserialize<T>(bytes);
        }
        finally
        {
            if (observation is not null)
            {
                var (requests, credits) = pending.Tracker.Snapshot();
                var source = requests > 0 ? CmcEvidenceSource.LiveApi :
                    pending.ReusedCache ? CmcEvidenceSource.Cache : CmcEvidenceSource.Unavailable;
                observation.Usage = new(source, !owner && source != CmcEvidenceSource.Cache,
                    owner ? requests : 0, owner ? credits : 0,
                    owner ? 0 : requests, owner ? 0 : credits);
            }
        }
    }

    private async Task<byte[]> FetchAndCacheAsync<T>(
        CacheKey cacheKey, string apiKey, int ttlMinutes, Func<CmcRequestUsageTracker, Task<CmcEvidence<T>>> fetch,
        SharedAcquisition acquisition)
    {
        try
        {
            if (ReadCache<T>(cacheKey, ttlMinutes) is { } cached)
            {
                acquisition.ReusedCache = true;
                return JsonSerializer.SerializeToUtf8Bytes(cached);
            }
            var evidence = await fetch(acquisition.Tracker);
            EnsureUnchanged(cacheKey, apiKey);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(evidence);
            cache.Set(cacheKey, bytes, TimeSpan.FromMinutes(ttlMinutes));
            return bytes;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or InvalidDataException or InvalidOperationException or OperationCanceledException)
        {
            logger.LogWarning("CMC Market Integrity acquisition failed for {Kind}: {FailureType}.",
                cacheKey.Kind, ex.GetType().Name);
            throw;
        }
        finally { _inFlight.TryRemove(cacheKey, out _); }
    }

    private async Task<CmcEvidence<CmcSwap>> FetchTransactionsAsync(
        string address, int count, string apiKey, CmcRequestUsageTracker usage, bool captureRawResponse)
    {
        var rows = new List<CmcSwap>();
        var pages = new List<CmcEvidencePage>();
        var errors = new List<string>();
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var captureId = captureRawResponse ? Guid.NewGuid() : (Guid?)null;
        string? cursor = null;
        var completeness = "Unknown";
        var maxPages = (count + 99) / 100;
        while (rows.Count < count && pages.Count < maxPages)
        {
            EnsureUnchanged(new("transactions", address, count, CmcBudgetCoordinator.Fingerprint(apiKey)), apiKey);
            var limit = Math.Min(100, count - rows.Count);
            var captureRequest = captureRawResponse
                ? new CmcFixtureCaptureRequest(CmcFixtureCaptureKind.TransactionPage, address, pages.Count + 1,
                    limit, captureId, cursor)
                : null;
            var response = await transactions.GetPageAsync(
                new("bsc", address, limit, cursor), apiKey, CancellationToken.None, usage, captureRequest);
            var data = response.Data!;
            var items = data.Swaps ?? throw new InvalidDataException("CMC transaction response has no swap list.");
            if (items.Count > limit)
                throw new InvalidDataException("CMC transaction response exceeded the requested page size.");
            rows.AddRange(items);
            var observed = Clock.GetUtcNow();
            cursor = data.LastId;
            pages.Add(new(observed, response.Status?.Timestamp, response.Status?.CreditCount, items.Count, cursor,
                response.Status?.TotalCount));
            if (string.IsNullOrWhiteSpace(cursor))
            {
                cursor = null;
                completeness = "CursorExhausted";
                break;
            }
            if (cursor.Length > 2048 || cursor.Any(char.IsControl) || !cursors.Add(cursor))
            {
                errors.Add("CMC returned an invalid or repeated transaction cursor.");
                completeness = "InvalidPagination";
                break;
            }
            if (items.Count == 0)
            {
                errors.Add("CMC returned an empty page with a continuation cursor.");
                completeness = "InvalidPagination";
                break;
            }
            if (rows.Count >= count)
                completeness = "RequestedLimitReached";
            else if (pages.Count >= maxPages)
                completeness = "PageLimitReached";
        }
        var identities = new HashSet<(string Hash, string LogId)>();
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row is null)
            {
                errors.Add($"Swap {i} is null.");
                continue;
            }
            if (!ulong.TryParse(row.Timestamp, out _) || string.IsNullOrWhiteSpace(row.Type) ||
                !CmcEvidenceInput.IsAddress(row.Maker) || !IsTransactionHash(row.TransactionHash) ||
                string.IsNullOrWhiteSpace(row.LogId))
                errors.Add($"Swap {i} has invalid or missing identity or activity fields.");
            else if (!identities.Add((row.TransactionHash!.ToLowerInvariant(), row.LogId)))
                errors.Add($"Swap {i} repeats a transaction and log identity.");
            if (!string.Equals(row.Token0Address, address, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(row.Token1Address, address, StringComparison.OrdinalIgnoreCase))
                errors.Add($"Swap {i} does not identify the requested token.");
        }
        return new(new(ParserVersion, "bsc", address, Clock.GetUtcNow(), count, rows.Count,
            completeness, cursor, pages, errors), rows);
    }

    private async Task<CmcEvidence<CmcHolder>> FetchHoldersAsync(
        string address, string apiKey, CmcRequestUsageTracker usage, bool captureRawResponse)
    {
        var captureRequest = captureRawResponse
            ? new CmcFixtureCaptureRequest(CmcFixtureCaptureKind.Holders, address)
            : null;
        var response = await holders.GetAsync(new("bsc", address), apiKey, CancellationToken.None, usage, captureRequest);
        var all = response.Data!.Holders ?? throw new InvalidDataException("CMC holder response has no holder list.");
        var rows = all.Take(HolderLimit).ToArray();
        var errors = new List<string>();
        var addresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            if (row is null || !CmcEvidenceInput.IsAddress(row.WalletAddress) ||
                !string.Equals(row.TokenAddress, address, StringComparison.OrdinalIgnoreCase) ||
                row.PlatformId != 14)
                errors.Add($"Holder {i} is missing or does not identify the requested BNB token.");
            else if (!addresses.Add(row.WalletAddress!))
                errors.Add($"Holder {i} repeats a wallet address.");
        }
        var now = Clock.GetUtcNow();
        var page = new CmcEvidencePage(now, response.Status?.Timestamp, response.Status?.CreditCount, all.Count, null,
            response.Status?.TotalCount);
        return new(new(ParserVersion, "bsc", address, now, HolderLimit, rows.Length,
            all.Count > HolderLimit ? "LocallyTruncated" : "Unknown", null, [page], errors), rows);
    }

    private MarketIntegrityOptions Settings()
    {
        var current = MarketIntegrityOptionsValidator.GetValidated(options);
        if (!current.Enabled) throw new InvalidOperationException("Market Integrity is disabled.");
        return current;
    }

    private void EnsureUnchanged(CacheKey key, string apiKey)
    {
        var settings = Settings();
        if (CmcEvidenceInput.Key(apiOptions) != apiKey ||
            key.Kind == "transactions" && key.Count > settings.MaxTransactionEvents)
            throw new InvalidOperationException("Market Integrity configuration changed during acquisition.");
    }

    private CmcEvidence<T>? ReadCache<T>(CacheKey key, int ttlMinutes)
    {
        if (!cache.TryGetValue(key, out byte[]? bytes) || bytes is null) return null;
        var result = Deserialize<T>(bytes);
        return Clock.GetUtcNow() - result.Metadata.AcquiredAtUtc < TimeSpan.FromMinutes(ttlMinutes) ? result : null;
    }

    private static CmcEvidence<T> Deserialize<T>(byte[] bytes) =>
        JsonSerializer.Deserialize<CmcEvidence<T>>(bytes)
        ?? throw new InvalidDataException("Cached Market Integrity evidence is invalid.");

    private static bool IsTransactionHash(string? value) =>
        value is { Length: 66 } && value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
        value.AsSpan(2).ToString().All(Uri.IsHexDigit);

    private static readonly CmcAcquisitionUsage OfflineFixtureUsage =
        new(CmcEvidenceSource.OfflineFixture, false, 0, 0, 0, 0);

    private sealed record CacheKey(string Kind, string Address, int Count, string CredentialFingerprint);

    private sealed class SharedAcquisition
    {
        public CmcRequestUsageTracker Tracker { get; } = new();
        public volatile bool ReusedCache;
        public Lazy<Task<byte[]>> Work { get; }
        public SharedAcquisition(Func<SharedAcquisition, Task<byte[]>> fetch) =>
            Work = new(() => fetch(this), LazyThreadSafetyMode.ExecutionAndPublication);
    }
}
