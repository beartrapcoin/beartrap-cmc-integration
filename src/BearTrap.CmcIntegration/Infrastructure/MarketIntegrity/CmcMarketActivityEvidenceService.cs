using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BearTrap.CmcIntegration.Infrastructure.Cmc;
using BearTrap.CmcIntegration.Infrastructure.CmcDiscovery;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace BearTrap.CmcIntegration.Infrastructure.MarketIntegrity;

public sealed record CmcMarketActivityEvidence(
    CmcDiscoveryToken Token, string? LastUpdateTime, string? ResponseTimestamp,
    DateTimeOffset AcquiredAtUtc, CmcEvidenceSource Source)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? FixtureLoadedAtUtc { get; init; }
    [JsonIgnore] public DateTimeOffset FreshnessAtUtc => FixtureLoadedAtUtc ?? AcquiredAtUtc;
}

public sealed record CmcMarketActivityAcquisition(CmcMarketActivityEvidence? Evidence, string? Error);

public interface ICmcMarketActivityEvidenceService
{
    Task<CmcMarketActivityAcquisition> AcquireAsync(string platform, string tokenAddress,
        CmcAcquisitionObservation observation, CancellationToken ct = default);
    CmcMarketActivityEvidence? GetCached(string platform, string tokenAddress);
}

public sealed class CmcMarketActivityEvidenceService(
    ICmcDiscoveryActivityCache discovery, CmcTokenDetailClient client, IMemoryCache cache,
    IOptionsMonitor<MarketIntegrityOptions> options, IOptionsMonitor<CmcApiOptions> apiOptions,
    ILogger<CmcMarketActivityEvidenceService> logger, TimeProvider? timeProvider = null,
    MarketIntegrityOfflineFixtureService? offlineFixtures = null,
    CmcFixtureCaptureService? fixtureCapture = null) : ICmcMarketActivityEvidenceService
{
    private static readonly string[] RequiredIntervals = ["1m", "5m", "1h", "4h", "24h"];
    private readonly ConcurrentDictionary<CacheKey, SharedAcquisition> _inFlight = new();
    private TimeProvider Clock => timeProvider ?? TimeProvider.System;

    public async Task<CmcMarketActivityAcquisition> AcquireAsync(string platform, string tokenAddress,
        CmcAcquisitionObservation observation, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(observation);
        observation.Usage = UnavailableUsage;
        var address = CmcEvidenceInput.Address(platform, tokenAddress);
        if (offlineFixtures?.IsRequested == true)
        {
            observation.Usage = OfflineFixtureUsage;
            try { return new(offlineFixtures.LoadTokenDetail(platform, address), null); }
            catch (Exception ex) when (Expected(ex))
            {
                logger.LogWarning("CMC Market Activity fixture unavailable: {FailureType}.", ex.GetType().Name);
                return new(null, ex.Message);
            }
        }
        var key = GetKey(address);
        var discovered = FromDiscovery(discovery.GetCachedActivity(address));
        if (HasAllIntervals(discovered))
        {
            observation.Usage = CacheUsage;
            return new(discovered!, null);
        }

        var cached = ReadDetailCache(key);
        var fallback = Prefer(cached, discovered);
        if (cached is not null && HasAllIntervals(cached))
        {
            observation.Usage = CacheUsage;
            return new(cached with { Source = CmcEvidenceSource.Cache }, null);
        }

        ct.ThrowIfCancellationRequested();
        var settings = MarketIntegrityOptionsValidator.GetValidated(options);
        var apiKey = CmcEvidenceInput.Key(apiOptions);
        var cacheKey = key;
        var captureRawResponse = observation.CaptureRawResponse || fixtureCapture?.IsEnabled == true;
        var candidate = new SharedAcquisition(current =>
            FetchAndCacheAsync(cacheKey, apiKey, settings.TransactionCacheMinutes, address, current,
                captureRawResponse));
        var pending = _inFlight.GetOrAdd(cacheKey, candidate);
        var owner = ReferenceEquals(pending, candidate);
        try
        {
            var bytes = await pending.Work.WaitAsync(ct);
            EnsureUnchanged(cacheKey, apiKey);
            var detail = Deserialize(bytes);
            return new(Prefer(detail, fallback), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (Expected(ex))
        {
            logger.LogWarning("CMC Market Activity acquisition failed: {FailureType}.", ex.GetType().Name);
            return new(fallback, "failed");
        }
        finally
        {
            var (requests, credits) = pending.Tracker.Snapshot();
            observation.Usage = requests > 0
                ? new(CmcEvidenceSource.LiveApi, !owner, owner ? requests : 0, owner ? credits : 0,
                    owner ? 0 : requests, owner ? 0 : credits)
                : pending.ReusedCache ? CacheUsage : UnavailableUsage;
        }
    }

    public CmcMarketActivityEvidence? GetCached(string platform, string tokenAddress)
    {
        var address = CmcEvidenceInput.Address(platform, tokenAddress);
        if (offlineFixtures?.IsRequested == true)
            return offlineFixtures.LoadTokenDetail(platform, address);
        return Prefer(ReadDetailCache(GetKey(address)), FromDiscovery(discovery.GetCachedActivity(address)));
    }

    private async Task<byte[]> FetchAndCacheAsync(CacheKey key, string apiKey, int ttlMinutes,
        string address, SharedAcquisition acquisition, bool captureRawResponse)
    {
        try
        {
            if (ReadDetailCache(key) is { } cached && HasAllIntervals(cached))
            {
                acquisition.ReusedCache = true;
                return JsonSerializer.SerializeToUtf8Bytes(cached with { Source = CmcEvidenceSource.Cache });
            }
            var captureRequest = captureRawResponse
                ? new CmcFixtureCaptureRequest(CmcFixtureCaptureKind.TokenDetail, address)
                : null;
            var response = await client.GetAsync(
                "bsc", address, CancellationToken.None, acquisition.Tracker, captureRequest);
            EnsureUnchanged(key, apiKey);
            var token = response.Data!;
            var evidence = new CmcMarketActivityEvidence(token, ReadLastUpdateTime(token),
                response.Status?.Timestamp?.ToUniversalTime().ToString("O"), Clock.GetUtcNow(), CmcEvidenceSource.LiveApi);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(evidence);
            cache.Set(key, bytes, TimeSpan.FromMinutes(ttlMinutes));
            return bytes;
        }
        catch (Exception ex) when (Expected(ex))
        {
            logger.LogWarning("CMC Market Activity request failed: {FailureType}.", ex.GetType().Name);
            throw;
        }
        finally { _inFlight.TryRemove(key, out _); }
    }

    private CmcMarketActivityEvidence? ReadDetailCache(CacheKey key)
    {
        var ttl = MarketIntegrityOptionsValidator.GetValidated(options).TransactionCacheMinutes;
        if (cache.TryGetValue(key, out byte[]? bytes) && bytes is not null)
        {
            var evidence = Deserialize(bytes);
            return Clock.GetUtcNow() - evidence.AcquiredAtUtc < TimeSpan.FromMinutes(ttl)
                ? evidence with { Source = CmcEvidenceSource.Cache } : null;
        }
        return null;
    }

    private CmcMarketActivityEvidence? FromDiscovery(CmcDiscoveryActivitySnapshot? snapshot) =>
        snapshot is null ? null : new(snapshot.Token, snapshot.LastUpdateTime, snapshot.ResponseTimestamp,
            snapshot.CachedAtUtc, CmcEvidenceSource.Cache);

    private static CmcMarketActivityEvidence? Prefer(CmcMarketActivityEvidence? first, CmcMarketActivityEvidence? second)
    {
        if (first is null) return second;
        if (second is null) return first;
        if (HasAllIntervals(first) != HasAllIntervals(second))
            return HasAllIntervals(first) ? first : second;
        return first.AcquiredAtUtc >= second.AcquiredAtUtc ? first : second;
    }

    private static bool HasAllIntervals(CmcMarketActivityEvidence? evidence)
    {
        if (evidence?.Token.AdditionalFields is not { } fields ||
            !fields.TryGetValue("sts", out var stats) || stats.ValueKind != JsonValueKind.Array)
            return false;
        var available = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in stats.EnumerateArray())
            if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("tp", out var interval) &&
                interval.ValueKind == JsonValueKind.String && interval.GetString() is { } value)
                available.Add(value);
        return RequiredIntervals.All(available.Contains);
    }

    internal static string? ReadLastUpdateTime(CmcDiscoveryToken token)
    {
        if (token.AdditionalFields is not { } fields) return null;
        foreach (var name in new[] { "lastUpdateTime", "lastUpdated", "tlu" })
        {
            if (fields.TryGetValue(name, out var value) &&
                value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                return value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
        }
        return null;
    }

    private CacheKey GetKey(string address)
    {
        var apiKey = CmcEvidenceInput.Key(apiOptions);
        return new(address, CmcBudgetCoordinator.Fingerprint(apiKey));
    }

    private void EnsureUnchanged(CacheKey key, string apiKey)
    {
        if (CmcEvidenceInput.Key(apiOptions) != apiKey || GetKey(key.Address) != key)
            throw new InvalidOperationException("CMC credentials changed during Market Activity acquisition.");
    }

    private static CmcMarketActivityEvidence Deserialize(byte[] bytes) =>
        JsonSerializer.Deserialize<CmcMarketActivityEvidence>(bytes)
        ?? throw new InvalidDataException("Cached CMC Market Activity evidence is invalid.");

    private static readonly CmcAcquisitionUsage UnavailableUsage =
        new(CmcEvidenceSource.Unavailable, false, 0, 0, 0, 0);
    private static readonly CmcAcquisitionUsage CacheUsage =
        new(CmcEvidenceSource.Cache, false, 0, 0, 0, 0);
    private static readonly CmcAcquisitionUsage OfflineFixtureUsage =
        new(CmcEvidenceSource.OfflineFixture, false, 0, 0, 0, 0);

    private static bool Expected(Exception ex) => ex is HttpRequestException or InvalidOperationException or
        ArgumentException or IOException or InvalidDataException or OptionsValidationException or JsonException or OperationCanceledException;

    private sealed record CacheKey(string Address, string CredentialFingerprint);

    private sealed class SharedAcquisition
    {
        public readonly CmcRequestUsageTracker Tracker = new();
        public bool ReusedCache;
        private readonly Lazy<Task<byte[]>> _work;

        public SharedAcquisition(Func<SharedAcquisition, Task<byte[]>> fetch) =>
            _work = new(() => fetch(this), LazyThreadSafetyMode.ExecutionAndPublication);

        public Task<byte[]> Work => _work.Value;
    }
}
