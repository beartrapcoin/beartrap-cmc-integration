using System.Net;
using System.Text.Json;
using BearTrap.CmcIntegration.Infrastructure.Cmc;
using Microsoft.Extensions.Options;

namespace BearTrap.CmcIntegration.Infrastructure.MarketIntegrity;

public sealed class CmcIntegrityTransport(
    IHttpClientFactory clients,
    CmcBudgetCoordinator budget,
    IOptionsMonitor<MarketIntegrityOptions> options,
    IOptionsMonitor<CmcApiOptions> apiOptions,
    ILogger<CmcIntegrityTransport> logger,
    TimeProvider? timeProvider = null,
    CmcFixtureCaptureService? fixtureCapture = null,
    CmcOfflineMode? offlineMode = null,
    CmcRequestRateLimiter? requestRateLimiter = null)
{
    public const string ClientName = "CmcMarketIntegrity";
    private TimeProvider Clock => timeProvider ?? TimeProvider.System;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal async Task<CmcResponse<T>> SendAsync<T>(
        HttpRequestMessage request, string apiKey, CancellationToken ct,
        CmcRequestUsageTracker? usage = null, CmcFixtureCaptureRequest? capture = null)
    {
        using var requestLease = offlineMode?.BeginRequest();
        using var lease = await budget.AcquireAsync(apiKey, ct);
        ct.ThrowIfCancellationRequested();
        var settings = MarketIntegrityOptionsValidator.GetValidated(options);
        if (!settings.Enabled || CmcEvidenceInput.Key(apiOptions) != apiKey)
            throw new InvalidOperationException("Market Integrity configuration changed before the request.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(settings.RequestTimeoutSeconds));
        request.Headers.Add("X-CMC_PRO_API_KEY", apiKey);
        using var client = clients.CreateClient(ClientName);
        requestRateLimiter?.Acquire(ct);
        lease.MarkStarted();
        usage?.Start();
        int? credits = null;
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var now = Clock.GetUtcNow();
                var fallback = now.AddSeconds(settings.RateLimitCooldownSeconds);
                var retry = response.Headers.RetryAfter;
                var requested = retry?.Date ?? (retry?.Delta is { } delta && delta <= DateTimeOffset.MaxValue - now
                    ? now + delta : fallback);
                lease.SetCooldown(requested > fallback ? requested : fallback);
            }

            var bytes = await ReadBoundedAsync(response, settings.MaxResponseBytes, timeout.Token);
            JsonDocument parsedDocument;
            try { parsedDocument = JsonDocument.Parse(bytes); }
            catch (JsonException)
            {
                LogCaptureRejection(capture, "response is malformed JSON");
                throw;
            }
            using var document = parsedDocument;
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Object &&
                status.TryGetProperty("credit_count", out var count) && count.ValueKind == JsonValueKind.Number &&
                count.TryGetInt32(out var parsed))
                credits = parsed;
            lease.RecordCredits(credits);

            if (!response.IsSuccessStatusCode)
            {
                LogCaptureRejection(capture, $"HTTP status {(int)response.StatusCode}");
                logger.LogWarning("CMC Market Integrity request failed with HTTP {StatusCode}.", (int)response.StatusCode);
                throw new HttpRequestException($"CMC Market Integrity request failed with HTTP {(int)response.StatusCode}.",
                    null, response.StatusCode);
            }
            CmcResponse<T>? envelope;
            try { envelope = JsonSerializer.Deserialize<CmcResponse<T>>(bytes, JsonOptions); }
            catch (JsonException)
            {
                LogCaptureRejection(capture, "response is incompatible with the endpoint DTO");
                throw;
            }
            if (envelope?.Status?.ErrorCode != 0 || envelope.Data is null)
            {
                var reason = envelope?.Status?.ErrorCode switch
                {
                    null => "response status or error code is missing",
                    not 0 => $"CMC error code {envelope.Status.ErrorCode}",
                    _ => "response data is missing"
                };
                LogCaptureRejection(capture, reason);
                throw new InvalidDataException("CMC Market Integrity returned an invalid or unsuccessful response.");
            }
            if (credits is null or < 0)
            {
                LogCaptureRejection(capture, "response has no valid credit count");
                throw new InvalidDataException("CMC Market Integrity response did not contain a valid credit count.");
            }
            if (capture is not null && fixtureCapture?.IsEnabled == true)
            {
                try
                {
                    var reason = await fixtureCapture.TryCaptureAsync(capture, envelope, bytes, document.RootElement, apiKey);
                    if (reason is not null)
                        LogCaptureRejection(capture, reason);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                    ArgumentException or JsonException or InvalidOperationException or System.Security.SecurityException)
                {
                    var reason = ex is CmcOfflineFixtureException ? ex.Message : ex.GetType().Name;
                    logger.LogWarning("CMC fixture capture failed for {Endpoint}, token {TokenAddress}: {Reason}.",
                        Endpoint(capture.Kind), capture.TokenAddress, reason);
                }

            }
            return envelope;
        }
        finally { usage?.Complete(credits); }
    }

    private void LogCaptureRejection(CmcFixtureCaptureRequest? capture, string reason)
    {
        if (capture is not null && fixtureCapture?.IsEnabled == true)
            logger.LogWarning("CMC fixture capture rejected {Endpoint} for token {TokenAddress}: {Reason}.",
                Endpoint(capture.Kind), capture.TokenAddress, reason);
    }

    private static string Endpoint(CmcFixtureCaptureKind kind) => kind switch
    {
        CmcFixtureCaptureKind.TransactionPage => "/v1/dex/tokens/transactions",
        CmcFixtureCaptureKind.Holders => "/v1/dex/holders/list",
        CmcFixtureCaptureKind.TokenDetail => "/v1/dex/token",
        _ => "unknown"
    };

    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, int maximum, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > maximum)
            throw new InvalidDataException("CMC Market Integrity response exceeded the size limit.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) != 0)
        {
            if (buffer.Length + read > maximum)
                throw new InvalidDataException("CMC Market Integrity response exceeded the size limit.");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }
}
