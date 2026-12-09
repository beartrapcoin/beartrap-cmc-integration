using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using BearTrap.CmcIntegration.Infrastructure.Cmc;
using BearTrap.CmcIntegration.Infrastructure.MarketIntegrity;
using Microsoft.Extensions.Options;

namespace BearTrap.CmcIntegration.Infrastructure.CmcDiscovery;

public sealed class CmcDiscoveryClient(
    HttpClient http,
    IOptionsMonitor<CmcDiscoveryOptions> options,
    IOptionsMonitor<CmcApiOptions> apiOptions,
    ILogger<CmcDiscoveryClient> logger,
    TimeProvider? timeProvider = null,
    CmcOfflineMode? offlineMode = null,
    CmcRequestRateLimiter? requestRateLimiter = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    public Task<CmcDiscoveryResult> GetNewTokensAsync(CmcDiscoveryQuery query, CancellationToken ct = default)
        => SendAsync("v1/dex/new/list", query, null, ct);

    public Task<CmcDiscoveryResult> GetTrendingTokensAsync(CmcDiscoveryQuery query, CancellationToken ct = default)
        => SendAsync("v1/dex/tokens/trending/list", query, "all", ct);

    public Task<CmcDiscoveryResult> GetBoostedTokensAsync(CmcDiscoveryQuery query, CancellationToken ct = default)
        => SendAsync("v1/dex/tokens/trending/list", query, "onlyBoost", ct);

    internal Task<CmcDiscoveryResult> SendWithKeyAsync(
        CmcDiscoveryCategory category, CmcDiscoveryQuery query, string apiKey, CancellationToken ct,
        CmcRequestUsageTracker? usage = null)
        => category switch
        {
            CmcDiscoveryCategory.New => SendAsync("v1/dex/new/list", query, null, ct, apiKey, usage),
            CmcDiscoveryCategory.Trending => SendAsync("v1/dex/tokens/trending/list", query, "all", ct, apiKey, usage),
            CmcDiscoveryCategory.Boosted => SendAsync("v1/dex/tokens/trending/list", query, "onlyBoost", ct, apiKey, usage),
            _ => throw new ArgumentOutOfRangeException(nameof(category))
        };

    private async Task<HttpResponseMessage> SendRequestAsync(
        HttpRequestMessage request, CmcRequestUsageTracker? usage, CancellationToken ct)
    {
        try
        {
            return await http.SendAsync(request, ct);
        }
        catch (HttpRequestException ex) when (CmcRequestUsageTracker.IsConfirmedPreRequestDnsFailure(ex))
        {
            usage?.Complete(0);
            throw;
        }
    }

    private async Task<CmcDiscoveryResult> SendAsync(
        string path, CmcDiscoveryQuery query, string? boostType, CancellationToken ct, string? capturedApiKey = null,
        CmcRequestUsageTracker? usage = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        ct.ThrowIfCancellationRequested();
        using var requestLease = offlineMode?.BeginRequest();
        var settings = options.CurrentValue;
        if (!settings.Enabled)
            throw new InvalidOperationException("CMC token discovery is disabled.");
        var apiKey = capturedApiKey ?? apiOptions.CurrentValue.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Any(char.IsControl))
            throw new InvalidOperationException("CMC token discovery API key is missing or invalid.");
        ValidateQuery(query);

        RequestRange[]? volume = query.MinVolume5M is { } minVolume
            ? [new(minVolume.ToString(CultureInfo.InvariantCulture), "5m")] : null;
        var filter = new RequestFilter(query.MinMarketCap, query.MaxMarketCap,
            query.MinLiquidity, query.MaxLiquidity, boostType, volume);
        var body = new RequestBody("14", boostType is null ? null : "24h",
            query.NextPageIndex, query.PageSize, filter);
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(body, options: JsonOptions)
        };
        request.Headers.Add("X-CMC_PRO_API_KEY", apiKey);
        var stopwatch = Stopwatch.StartNew();
        requestRateLimiter?.Acquire(ct);
        usage?.Start();
        using var response = await SendRequestAsync(request, usage, ct);
        var retryAfterUtc = GetRetryAfterUtc(response);
        var tokenConverter = new TokenListConverter();
        var responseOptions = new JsonSerializerOptions(JsonOptions);
        responseOptions.Converters.Add(tokenConverter);
        ResponseEnvelope? envelope;
        try
        {
            envelope = await response.Content.ReadFromJsonAsync<ResponseEnvelope>(responseOptions, ct);
        }
        catch (JsonException) when (!response.IsSuccessStatusCode)
        {
            usage?.Complete(null);
            logger.LogWarning("CMC token discovery returned HTTP {StatusCode} with an invalid response.", (int)response.StatusCode);
            return new(response.StatusCode, stopwatch.Elapsed, null, null, "CMC returned an invalid error response.")
            {
                RetryAfterUtc = retryAfterUtc
            };
        }
        usage?.Complete(envelope?.Status?.CreditCount);

        string? error = null;
        if (!response.IsSuccessStatusCode)
            error = $"CMC request failed with HTTP {(int)response.StatusCode}.";
        else if (envelope?.Status?.ErrorCode is null)
            error = "CMC response did not contain a valid API status.";
        else if (envelope.Status.ErrorCode != 0)
            error = $"CMC returned API error {envelope.Status.ErrorCode}.";
        else if (envelope.Data?.LeaderboardList is null)
            error = "CMC response did not contain a token list.";

        if (error is not null)
            logger.LogWarning("CMC token discovery failed: {Error}", error);
        else if (tokenConverter.RejectedCount > 0)
            logger.LogWarning(
                "CMC token discovery rejected {RejectedCount} tokens: {MissingPlatform} missing or null pid, {NonBnbPlatform} non-BNB pid, {MalformedPlatform} malformed pid, {MalformedToken} malformed token.",
                tokenConverter.RejectedCount, tokenConverter.MissingPlatform, tokenConverter.NonBnbPlatform,
                tokenConverter.MalformedPlatform, tokenConverter.MalformedToken);
        return new(response.StatusCode, stopwatch.Elapsed, envelope?.Status,
            error is null ? envelope?.Data : null, error)
        {
            RejectedTokenCount = error is null ? tokenConverter.RejectedCount : 0,
            RetryAfterUtc = error is null ? null : retryAfterUtc
        };
    }

    private DateTimeOffset? GetRetryAfterUtc(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is not { } delta)
            return retryAfter?.Date;
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        return delta > DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + delta;
    }

    internal static void ValidateQuery(CmcDiscoveryQuery query)
    {
        if (query.PageSize is <= 0 ||
            query.MinMarketCap is < 0 || query.MaxMarketCap is < 0 ||
            query.MinLiquidity is < 0 || query.MaxLiquidity is < 0 ||
            query.MinVolume5M is < 0 ||
            query.MinMarketCap > query.MaxMarketCap || query.MinLiquidity > query.MaxLiquidity)
            throw new ArgumentOutOfRangeException(nameof(query), "Pagination and filter values are invalid.");
    }

    private sealed record RequestBody(string PlatformIds, string? Interval, string? NextPageIndex,
        int? PageSize, RequestFilter Filter);
    private sealed record RequestFilter(decimal? MinMarketCap, decimal? MaxMarketCap,
        decimal? MinLiquidity, decimal? MaxLiquidity, string? BoostType, RequestRange[]? Volume);
    private sealed record RequestRange(string Min, string Type);

    private sealed class TokenListConverter : JsonConverter<List<CmcDiscoveryToken>>
    {
        public int MissingPlatform { get; private set; }
        public int NonBnbPlatform { get; private set; }
        public int MalformedPlatform { get; private set; }
        public int MalformedToken { get; private set; }
        public int RejectedCount => MissingPlatform + NonBnbPlatform + MalformedPlatform + MalformedToken;

        public override List<CmcDiscoveryToken> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.StartArray)
                throw new JsonException("CMC token list must be an array.");
            using var document = JsonDocument.ParseValue(ref reader);
            var tokens = new List<CmcDiscoveryToken>();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    MalformedToken++;
                    continue;
                }

                JsonElement? pid = null;
                var duplicatePid = false;
                foreach (var property in item.EnumerateObject())
                {
                    if (!string.Equals(property.Name, "pid", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (pid.HasValue)
                    {
                        duplicatePid = true;
                        break;
                    }
                    pid = property.Value;
                }

                if (duplicatePid)
                {
                    MalformedPlatform++;
                    continue;
                }
                if (pid is null || pid.Value.ValueKind == JsonValueKind.Null)
                {
                    MissingPlatform++;
                    continue;
                }

                int? platform;
                try
                {
                    platform = pid.Value.Deserialize<int?>(options);
                }
                catch (JsonException)
                {
                    MalformedPlatform++;
                    continue;
                }
                if (platform != 14)
                {
                    NonBnbPlatform++;
                    continue;
                }

                try
                {
                    var token = item.Deserialize<CmcDiscoveryToken>(options);
                    if (token is null)
                        MalformedToken++;
                    else
                        tokens.Add(token);
                }
                catch (JsonException)
                {
                    MalformedToken++;
                }
            }
            return tokens;
        }

        public override void Write(Utf8JsonWriter writer, List<CmcDiscoveryToken> value, JsonSerializerOptions options) =>
            throw new NotSupportedException();
    }

    private sealed class ResponseEnvelope
    {
        public CmcDiscoveryPage? Data { get; init; }
        public CmcDiscoveryStatus? Status { get; init; }
    }
}
