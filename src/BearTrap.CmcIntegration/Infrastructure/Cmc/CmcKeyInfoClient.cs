using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace BearTrap.CmcIntegration.Infrastructure.Cmc;

public sealed record CmcKeyInfoResult(
    bool Success, int? HttpStatus, int? ApiErrorCode, long? MonthlyCreditLimit,
    long? RateLimitPerMinute, long? CreditsUsed, long? CreditsRemaining,
    DateTimeOffset? ResetAt, long ElapsedMilliseconds, string? Error);

public sealed class CmcKeyInfoClient(
    HttpClient http,
    IOptionsMonitor<CmcApiOptions> options,
    ILogger<CmcKeyInfoClient> logger,
    CmcOfflineMode? offlineMode = null,
    CmcRequestRateLimiter? requestRateLimiter = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    public async Task<CmcKeyInfoResult> TestConnectionAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var stopwatch = Stopwatch.StartNew();
        int? httpStatus = null;
        var key = options.CurrentValue.ApiKey;
        if (string.IsNullOrWhiteSpace(key) || key.Any(char.IsControl))
            return Failure("CMC API key is missing or invalid.");

        using var request = new HttpRequestMessage(HttpMethod.Get, "v1/key/info");
        request.Headers.Add("X-CMC_PRO_API_KEY", key);
        try
        {
            using var requestLease = offlineMode?.BeginRequest();
            requestRateLimiter?.Acquire(ct);
            using var response = await http.SendAsync(request, ct);
            httpStatus = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("CMC key info returned HTTP {StatusCode}.", httpStatus);
                return Failure($"CMC key info request failed (HTTP {httpStatus}).");
            }

            var envelope = await response.Content.ReadFromJsonAsync<KeyInfoEnvelope>(JsonOptions, ct);
            if (envelope?.Status?.ErrorCode is not 0)
                return Failure("CMC key info returned an unsuccessful or invalid status.", envelope?.Status?.ErrorCode);
            if (envelope.Data is null)
                return Failure("CMC key info returned no data.", envelope.Status.ErrorCode);
            return new(true, httpStatus, envelope.Status.ErrorCode,
                envelope.Data.Plan?.MonthlyCreditLimit, envelope.Data.Plan?.RateLimitPerMinute,
                envelope.Data.Usage?.CurrentMonth?.CreditsUsed, envelope.Data.Usage?.CurrentMonth?.CreditsRemaining,
                envelope.Data.Plan?.ResetAt, stopwatch.ElapsedMilliseconds, null);
        }
        catch (CmcRequestRateLimitException ex)
        {
            logger.LogWarning("CMC key info request blocked by the shared request limit.");
            return Failure(ex.Message);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("CMC key info request timed out.");
            return Failure("CMC key info request timed out.");
        }
        catch (CmcOfflineException)
        {
            return Failure("CMC key info is unavailable in Offline Mode.");
        }
        catch (HttpRequestException)
        {
            logger.LogWarning("CMC key info connection failed.");
            return Failure("CMC key info connection failed.");
        }
        catch (JsonException)
        {
            logger.LogWarning("CMC key info returned invalid JSON.");
            return Failure("CMC key info returned invalid JSON.");
        }

        CmcKeyInfoResult Failure(string error, int? apiErrorCode = null)
            => new(false, httpStatus, apiErrorCode, null, null, null, null, null, stopwatch.ElapsedMilliseconds, error);
    }

    private sealed class KeyInfoEnvelope
    {
        public KeyInfoData? Data { get; init; }
        public KeyInfoStatus? Status { get; init; }
    }

    private sealed class KeyInfoStatus
    {
        [JsonPropertyName("error_code")] public int? ErrorCode { get; init; }
    }

    private sealed class KeyInfoData
    {
        public KeyInfoPlan? Plan { get; init; }
        public KeyInfoUsage? Usage { get; init; }
    }

    private sealed class KeyInfoPlan
    {
        [JsonPropertyName("credit_limit_monthly")] public long? MonthlyCreditLimit { get; init; }
        [JsonPropertyName("rate_limit_minute")] public long? RateLimitPerMinute { get; init; }
        [JsonPropertyName("credit_limit_monthly_reset_timestamp")] public DateTimeOffset? ResetAt { get; init; }
    }

    private sealed class KeyInfoUsage
    {
        [JsonPropertyName("current_month")] public KeyInfoMonth? CurrentMonth { get; init; }
    }

    private sealed class KeyInfoMonth
    {
        [JsonPropertyName("credits_used")] public long? CreditsUsed { get; init; }
        [JsonPropertyName("credits_left")] public long? CreditsRemaining { get; init; }
    }
}
