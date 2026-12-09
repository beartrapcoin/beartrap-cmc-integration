using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BearTrap.CmcIntegration.Infrastructure.Cmc;
using BearTrap.CmcIntegration.Infrastructure.MarketIntegrity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace BearTrap.CmcIntegration.Infrastructure.CmcDiscovery;

public enum CmcDiscoveryCategory { New, Trending, Boosted }
public enum CmcTokenSource { FourMeme, Flap, Unknown }

public sealed class CmcDiscoveryCooldownException(DateTimeOffset retryAtUtc)
    : InvalidOperationException($"CMC request is cooling down until {retryAtUtc:O}.")
{
    public DateTimeOffset RetryAtUtc { get; } = retryAtUtc;
}

public sealed class CmcDiscoveryLocalFilter
{
    public string? Name { get; init; }
    public string? Symbol { get; init; }
    public string? Address { get; init; }
    public bool Website { get; init; }
    public bool Twitter { get; init; }
    public bool Telegram { get; init; }
    public bool AnySocial { get; init; }
    public bool HasImage { get; init; }
    public CmcTokenSource? Source { get; init; }
}

public sealed class CmcDiscoveryService(
    IMemoryCache cache,
    IServiceScopeFactory scopeFactory,
    IOptionsMonitor<CmcDiscoveryOptions> options,
    IOptionsMonitor<CmcApiOptions> apiOptions,
    ILogger<CmcDiscoveryService> logger,
    TimeProvider? timeProvider = null,
    CmcOfflineMode? offlineMode = null) : ICmcDiscoveryActivityCache
{
    private readonly ConcurrentDictionary<CacheKey, SharedAcquisition> _inFlight = new();
    private readonly object _cooldownLock = new();
    private static readonly TimeSpan FailureCooldown = TimeSpan.FromSeconds(5);
    private const int BnbPlatformId = 14;
    private TimeProvider Clock => timeProvider ?? TimeProvider.System;

    public async Task<CmcDiscoveryResult> GetAsync(
        CmcDiscoveryCategory category, CmcDiscoveryQuery query, int? pageNumber = null,
        CmcDiscoveryLocalFilter? localFilter = null, CancellationToken ct = default,
        CmcAcquisitionObservation? observation = null, CmcPublicScanLease? publicScan = null)
    {
        if (observation is not null)
            observation.Usage = new(CmcEvidenceSource.Unavailable, false, 0, 0, 0, 0);
        ArgumentNullException.ThrowIfNull(query);
        ct.ThrowIfCancellationRequested();
        using var operation = offlineMode?.BeginOperation();
        if (offlineMode?.IsOffline == true)
            throw new CmcOfflineException();
        if (!Enum.IsDefined(category))
            throw new ArgumentOutOfRangeException(nameof(category));
        if (localFilter?.Source is not null && !Enum.IsDefined(localFilter.Source.Value))
            throw new ArgumentOutOfRangeException(nameof(localFilter), "Invalid token source.");
        if (pageNumber is <= 0 || (pageNumber is not null && query.NextPageIndex is not null))
            throw new ArgumentException("Specify a positive page number or a cursor, not both.", nameof(pageNumber));
        CmcDiscoveryClient.ValidateQuery(query);
        var (apiKey, ttl) = Configuration();
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(apiKey)));
        var key = new CacheKey(category, fingerprint, query.NextPageIndex, query.PageSize,
            query.MinMarketCap, query.MaxMarketCap, query.MinLiquidity, query.MaxLiquidity, query.MinVolume5M);

        if (pageNumber is > 1)
        {
            key = key with { Cursor = null };
            var seenCursors = new HashSet<string?> { null };
            for (var page = 1; page < pageNumber; page++)
            {
                if (!cache.TryGetValue(key, out string? previous) || previous is null)
                    throw new InvalidOperationException("The requested page cursor is not known or has expired.");
                var previousPage = Deserialize(previous).Data!;
                if (previousPage.HasNextPage == false || string.IsNullOrWhiteSpace(previousPage.NextPageIndex))
                    throw new InvalidOperationException("The requested page cursor is not available.");
                if (!seenCursors.Add(previousPage.NextPageIndex))
                    throw new InvalidOperationException("CMC returned a repeated page cursor.");
                key = key with { Cursor = previousPage.NextPageIndex };
            }
        }

        if (!cache.TryGetValue(key, out string? json) || json is null)
        {
            var requestKey = key;
            var candidate = new SharedAcquisition(usage => FetchAsync(requestKey, apiKey, ttl, usage, publicScan));
            var pending = _inFlight.GetOrAdd(requestKey, candidate);
            var owner = ReferenceEquals(pending, candidate);
            try
            {
                json = await pending.Work.WaitAsync(ct);
            }
            finally
            {
                if (observation is not null)
                {
                    var (requests, credits) = pending.Tracker.Snapshot();
                    observation.Usage = requests > 0
                        ? new(CmcEvidenceSource.LiveApi, !owner, owner ? requests : 0, owner ? credits : 0,
                            owner ? 0 : requests, owner ? 0 : credits)
                        : new(CmcEvidenceSource.Cache, !owner, 0, 0, 0, 0);
                }
            }
        }
        else if (observation is not null)
            observation.Usage = new(CmcEvidenceSource.Cache, false, 0, 0, 0, 0);
        if (Configuration().ApiKey != apiKey)
            throw new InvalidOperationException("CMC token discovery configuration changed during the request.");
        return ApplyLocalFilters(Deserialize(json), localFilter);
    }

    public static CmcDiscoveryResult ApplyLocalFilters(CmcDiscoveryResult result, CmcDiscoveryLocalFilter? filter)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (filter?.Source is not null && !Enum.IsDefined(filter.Source.Value))
            throw new ArgumentOutOfRangeException(nameof(filter), "Invalid token source.");
        if (filter is null || !result.IsSuccess || result.Data?.LeaderboardList is null)
            return result;

        var page = result.Data;
        var tokens = page.LeaderboardList.Where(token =>
            Matches(token.Name, filter.Name) && Matches(token.Symbol, filter.Symbol) &&
            Matches(token.Address, filter.Address) &&
            (!filter.Website || Present(token.Website)) &&
            (!filter.Twitter || Present(token.Twitter)) &&
            (!filter.Telegram || Present(token.Telegram)) &&
            (!filter.AnySocial || Present(token.Twitter) || Present(token.Telegram)) &&
            (!filter.HasImage || Present(token.Logo)) &&
            (filter.Source is null || GetSource(token) == filter.Source)).ToList();
        return result with { Data = new CmcDiscoveryPage
        {
            LeaderboardList = tokens, Total = page.Total, CurrentPage = page.CurrentPage,
            PageSize = page.PageSize, HasNextPage = page.HasNextPage,
            LastUpdateTime = page.LastUpdateTime, NextPageIndex = page.NextPageIndex,
            Version = page.Version, AdditionalFields = page.AdditionalFields
        } };
    }

    public static CmcTokenSource GetSource(CmcDiscoveryToken token)
    {
        ArgumentNullException.ThrowIfNull(token);
        if (token.AdditionalFields is null ||
            !token.AdditionalFields.TryGetValue("tsrc", out var value) || value.ValueKind != JsonValueKind.String)
            return CmcTokenSource.Unknown;
        var source = value.GetString();
        if (string.Equals(source, "four.meme", StringComparison.OrdinalIgnoreCase))
            return CmcTokenSource.FourMeme;
        if (string.Equals(source, "flap", StringComparison.OrdinalIgnoreCase))
            return CmcTokenSource.Flap;
        return CmcTokenSource.Unknown;
    }

    private async Task<string> FetchAsync(CacheKey key, string apiKey, int ttl, CmcRequestUsageTracker usage,
        CmcPublicScanLease? publicScan)
    {
        try
        {
            if (cache.TryGetValue(key, out string? cached) && cached is not null)
                return cached;
            ThrowIfCoolingDown(key);
            using var scope = scopeFactory.CreateScope();
            var client = scope.ServiceProvider.GetRequiredService<CmcDiscoveryClient>();
            var query = new CmcDiscoveryQuery
            {
                NextPageIndex = key.Cursor, PageSize = key.PageSize,
                MinMarketCap = key.MinMarketCap, MaxMarketCap = key.MaxMarketCap,
                MinLiquidity = key.MinLiquidity, MaxLiquidity = key.MaxLiquidity,
                MinVolume5M = key.MinVolume5M
            };
            Task<CmcDiscoveryResult> Send() =>
                client.SendWithKeyAsync(key.Category, query, apiKey, CancellationToken.None, usage);
            var result = publicScan is null ? await Send() : await publicScan.ExecuteRequestAsync(usage, Send);
            if (!result.IsSuccess)
            {
                var until = StartCooldown(key, result.RetryAfterUtc, result.HttpStatus == HttpStatusCode.TooManyRequests);
                result = result with { RetryAvailableAtUtc = until };
            }
            var json = JsonSerializer.Serialize(result);
            if (result.IsSuccess)
            {
                cache.Set(key, json, TimeSpan.FromSeconds(ttl));
                CacheActivity(result, apiKey, ttl);
            }
            return json;
        }
        catch (CmcRequestRateLimitException ex)
        {
            logger.LogWarning("CMC token discovery request blocked by the shared request limit.");
            throw new CmcDiscoveryCooldownException(ex.RetryAtUtc);
        }
        catch (CmcDiscoveryCooldownException)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            StartCooldown(key, null, credentialWide: false);
            logger.LogWarning(ex, "CMC token discovery request failed.");
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "CMC token discovery request failed.");
            throw;
        }
        finally
        {
            _inFlight.TryRemove(key, out _);
        }
    }

    private void ThrowIfCoolingDown(CacheKey key)
    {
        var now = Clock.GetUtcNow();
        lock (_cooldownLock)
        {
            cache.TryGetValue(new CooldownKey(key, null), out DateTimeOffset requestUntil);
            cache.TryGetValue(new CooldownKey(null, key.CredentialFingerprint), out DateTimeOffset credentialUntil);
            var until = requestUntil > credentialUntil ? requestUntil : credentialUntil;
            if (until > now)
                throw new CmcDiscoveryCooldownException(until);
        }
    }

    private DateTimeOffset StartCooldown(CacheKey key, DateTimeOffset? retryAfterUtc, bool credentialWide)
    {
        var until = Clock.GetUtcNow() + FailureCooldown;
        if (retryAfterUtc > until)
            until = retryAfterUtc.Value;
        var cooldownKey = credentialWide
            ? new CooldownKey(null, key.CredentialFingerprint)
            : new CooldownKey(key, null);
        lock (_cooldownLock)
        {
            if (cache.TryGetValue(cooldownKey, out DateTimeOffset existing) && existing > until)
                return existing;
            cache.Set(cooldownKey, until, new MemoryCacheEntryOptions { AbsoluteExpiration = until });
            return until;
        }
    }

    private (string ApiKey, int Ttl) Configuration()
    {
        var settings = options.CurrentValue;
        if (!settings.Enabled)
            throw new InvalidOperationException("CMC token discovery is disabled.");
        var apiKey = apiOptions.CurrentValue.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Any(char.IsControl))
            throw new InvalidOperationException("CMC token discovery API key is missing or invalid.");
        if (settings.CacheTtlSeconds <= 0)
            throw new InvalidOperationException("CMC token discovery cache TTL must be positive.");
        return (apiKey, settings.CacheTtlSeconds);
    }

    private static CmcDiscoveryResult Deserialize(string json) =>
        JsonSerializer.Deserialize<CmcDiscoveryResult>(json)
        ?? throw new InvalidOperationException("Invalid cached CMC token discovery response.");

    private static bool Present(string? value) => !string.IsNullOrWhiteSpace(value);
    public CmcDiscoveryActivitySnapshot? GetCachedActivity(string tokenAddress)
    {
        var address = (tokenAddress ?? string.Empty).Trim().ToLowerInvariant();
        if (!IsBnbAddress(address))
            throw new ArgumentException("A valid BNB token address is required.", nameof(tokenAddress));
        var apiKey = apiOptions.CurrentValue.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Any(char.IsControl))
            return null;
        var key = new ActivityCacheKey(address,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(apiKey))));
        return cache.TryGetValue(key, out CmcDiscoveryActivitySnapshot? snapshot) ? snapshot : null;
    }

    private void CacheActivity(CmcDiscoveryResult result, string apiKey, int ttl)
    {
        if (result.Data?.LeaderboardList is not { } tokens) return;
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(apiKey)));
        var now = Clock.GetUtcNow();
        foreach (var token in tokens)
        {
            var address = token.Address?.Trim().ToLowerInvariant();
            if (token.PlatformId != BnbPlatformId || !IsBnbAddress(address)) continue;
            cache.Set(new ActivityCacheKey(address!, fingerprint),
                new CmcDiscoveryActivitySnapshot(token, result.Data.LastUpdateTime, result.Status?.Timestamp, now),
                TimeSpan.FromSeconds(ttl));
        }
    }

    private static bool IsBnbAddress(string? address) =>
        address is { Length: 42 } && address.StartsWith("0x", StringComparison.Ordinal) &&
        address.AsSpan(2).ToString().All(Uri.IsHexDigit);

    private static bool Matches(string? value, string? filter) =>
        string.IsNullOrWhiteSpace(filter) || (value?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false);

    private sealed record ActivityCacheKey(string Address, string CredentialFingerprint);
    private sealed record CacheKey(CmcDiscoveryCategory Category, string CredentialFingerprint, string? Cursor,
        int? PageSize, decimal? MinMarketCap, decimal? MaxMarketCap, decimal? MinLiquidity, decimal? MaxLiquidity,
        decimal? MinVolume5M);
    private sealed record CooldownKey(CacheKey? Request, string? CredentialFingerprint);

    private sealed class SharedAcquisition
    {
        public CmcRequestUsageTracker Tracker { get; } = new();
        private readonly Lazy<Task<string>> _work;
        public SharedAcquisition(Func<CmcRequestUsageTracker, Task<string>> fetch) =>
            _work = new(() => fetch(Tracker), LazyThreadSafetyMode.ExecutionAndPublication);
        public Task<string> Work => _work.Value;
    }
}
