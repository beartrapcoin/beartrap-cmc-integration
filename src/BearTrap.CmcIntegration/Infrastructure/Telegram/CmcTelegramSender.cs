using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using BearTrap.CmcIntegration.Data.Entities;
using BearTrap.CmcIntegration.Domain;
using BearTrap.CmcIntegration.Infrastructure.Cmc;
using BearTrap.CmcIntegration.Infrastructure.MarketIntegrity;
using Microsoft.Extensions.Options;

namespace BearTrap.CmcIntegration.Infrastructure.Telegram;

public sealed class CmcTelegramSender(
    HttpClient httpClient, IOptionsMonitor<CmcTelegramOptions> optionsMonitor,
    ScannerTelegramDeliveryStore deliveryStore, IServiceProvider services,
    IHostEnvironment environment, CmcOfflineMode offlineMode, ILogger<CmcTelegramSender> logger)
{
    private static readonly SemaphoreSlim SendGate = new(1, 1);
    private static DateTimeOffset _testRetryAtUtc;

    internal bool HasCmcDestination() => GetCmcDestinationBlockReason() is null;

    internal string? GetCmcDestinationBlockReason()
    {
        var options = optionsMonitor.CurrentValue;
        if (!options.Enabled) return "CMC Telegram routing is disabled.";
        if (!ValidBotToken(options.BotToken)) return "The CMC Telegram bot token is missing or invalid.";
        return ResolveDestinations(options).Count == 0 ? "No valid enabled CMC destination." : null;
    }

    internal Task<CmcRoutedTelegramResult> SendCmcRoutedPhotoAsync(
        string identity, string tokenAddress, string message, CancellationToken ct, string source = "cmc",
        Func<bool>? allowSend = null, Action<string>? onDestinationResult = null)
        => SendCoreAsync(identity, tokenAddress, message, ct, source, allowSend, onDestinationResult);

    internal async Task<CmcTelegramSendResult> SendDevelopmentTestPhotoAsync(
        string tokenAddress, string message, Action requestAttempted, CancellationToken ct)
    {
        if (!environment.IsDevelopment())
            throw new InvalidOperationException("CMC test sending is development-only.");
        var result = await SendCoreAsync(Guid.NewGuid().ToString("N"), tokenAddress, message, ct,
            "cmc-test", () => environment.IsDevelopment(), null, requestAttempted);
        return result.Destinations.Any(value => value.EndsWith(": sent", StringComparison.Ordinal))
            ? new("sent") : new("delivery-unconfirmed", Error: string.Join("; ", result.Destinations));
    }

    private async Task<CmcRoutedTelegramResult> SendCoreAsync(
        string identity, string tokenAddress, string message, CancellationToken ct, string source,
        Func<bool>? allowSend, Action<string>? onDestinationResult, Action? requestAttempted = null)
    {
        if (allowSend is null || !allowSend())
            throw new UnauthorizedAccessException("CMC delivery requires host authorization.");
        var address = CmcEvidenceInput.Address("bsc", tokenAddress);
        using var operation = offlineMode.BeginOperation();
        if (offlineMode.IsOffline) throw new CmcOfflineException();
        await SendGate.WaitAsync(ct);
        try
        {
            var options = optionsMonitor.CurrentValue;
            if (!options.Enabled || !ValidBotToken(options.BotToken))
                throw new InvalidOperationException("Configure and enable CMC Telegram routing.");
            var test = requestAttempted is not null;
            var destinations = test ? TestDestination(options) : ResolveDestinations(options);
            if (destinations.Count == 0)
                throw new InvalidOperationException("No valid CMC Telegram destinations are enabled.");

            var existingResults = new List<string>();
            var maySend = false;
            foreach (var destination in destinations)
            {
                var existing = await deliveryStore.GetAsync(new(source, identity, destination.ChatId), ct);
                if (existing is null || existing.State == ScannerTelegramDeliveryState.Pending ||
                    (existing.State == ScannerTelegramDeliveryState.Failed &&
                     existing.NextAttemptAtUtc <= DateTimeOffset.UtcNow))
                    maySend = true;
                existingResults.Add($"{destination.Name}: {existing?.State ?? "pending"}");
            }
            if (!maySend) return new(existingResults);

            var provider = services.GetService<ICmcAlertContentProvider>()
                ?? throw new InvalidOperationException("No host alert content provider is configured.");
            var content = await provider.GetAsync(address, ct);
            if (content is null || !content.IsEligible || content.ImageBytes is not { Length: > 0 } ||
                TokenAddressNormalizer.NormalizeAddress(content.TokenAddress) != address ||
                content.AnalyzedAtUtc == default || content.AnalyzedAtUtc > DateTimeOffset.UtcNow)
                throw new InvalidOperationException("Eligible host analysis and nonempty alert content are required.");
            message += content.CaptionSuffix;
            if (message.Length > 1024)
                throw new InvalidOperationException("The photo caption exceeds 1024 characters.");

            var results = new List<string>();
            void Record(string result)
            {
                results.Add(result);
                onDestinationResult?.Invoke(result);
            }
            foreach (var destination in destinations)
            {
                ct.ThrowIfCancellationRequested();
                if (!allowSend())
                {
                    Record($"{destination.Name}: disabled");
                    continue;
                }
                if (offlineMode.IsOffline) throw new CmcOfflineException();
                options = optionsMonitor.CurrentValue;
                var current = test ? TestDestination(options) : ResolveDestinations(options);
                if (!options.Enabled || !current.Any(item => item.Name == destination.Name &&
                    NormalizeRouteChat(item.ChatId) == NormalizeRouteChat(destination.ChatId)))
                {
                    Record($"{destination.Name}: disabled or changed");
                    continue;
                }
                if (!ValidBotToken(options.BotToken))
                    throw new InvalidOperationException("The CMC Telegram bot token is invalid.");

                var key = new ScannerTelegramDeliveryKey(source, identity, destination.ChatId);
                var now = DateTimeOffset.UtcNow;
                await deliveryStore.TryEnqueueAsync(key, now, ct);
                var claim = await deliveryStore.TryClaimAsync(key, now, ct);
                if (claim is null)
                {
                    var existing = await deliveryStore.GetAsync(key, ct);
                    Record($"{destination.Name}: {existing?.State ?? "not eligible"}");
                    continue;
                }
                try
                {
                    using var body = new MultipartFormDataContent
                    {
                        { new StringContent(destination.ChatId), "chat_id" },
                        { new StringContent(message), "caption" },
                        { new ByteArrayContent(content.ImageBytes)
                            { Headers = { ContentType = new MediaTypeHeaderValue("image/png") } },
                            "photo", "buying-momentum.png" }
                    };
                    if (!allowSend())
                    {
                        await deliveryStore.MarkFailedAsync(key, claim, "Host authorization was revoked.",
                            null, DateTimeOffset.UtcNow, CancellationToken.None);
                        Record($"{destination.Name}: disabled");
                        continue;
                    }
                    requestAttempted?.Invoke();
                    if (test) _testRetryAtUtc = DateTimeOffset.UtcNow.AddSeconds(1);
                    using var response = await httpClient.PostAsync(
                        new Uri($"/bot{options.BotToken.Trim()}/sendPhoto", UriKind.Relative), body, ct);
                    var api = ParseApiResponse(await response.Content.ReadAsStringAsync(ct));
                    if (test && api.RetryAfterSeconds is > 0)
                        _testRetryAtUtc = DateTimeOffset.UtcNow.AddSeconds(Math.Min(api.RetryAfterSeconds.Value, 86400));
                    if (response.IsSuccessStatusCode && api.Ok && api.MessageId is > 0)
                    {
                        await deliveryStore.MarkSentAsync(key, claim, api.MessageId, DateTimeOffset.UtcNow, CancellationToken.None);
                        Record($"{destination.Name}: sent");
                    }
                    else if (!api.Ok && api.ErrorCode is >= 400 and < 500 &&
                        ((int)response.StatusCode is >= 400 and < 500 ||
                         (response.IsSuccessStatusCode && api.ErrorCode == 429)))
                    {
                        var retry = api.ErrorCode == 429
                            ? TimeSpan.FromSeconds(api.RetryAfterSeconds is > 0 ? Math.Min(api.RetryAfterSeconds.Value, 900) : 60)
                            : (TimeSpan?)null;
                        await deliveryStore.MarkFailedAsync(key, claim,
                            $"Telegram rejected the request (HTTP {(int)response.StatusCode}).",
                            retry, DateTimeOffset.UtcNow, CancellationToken.None);
                        Record($"{destination.Name}: rejected");
                    }
                    else
                    {
                        await deliveryStore.MarkUncertainAsync(key, claim,
                            "Telegram delivery could not be confirmed.", DateTimeOffset.UtcNow, CancellationToken.None);
                        Record($"{destination.Name}: uncertain");
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or
                    InvalidOperationException or OperationCanceledException)
                {
                    logger.LogWarning("CMC Telegram delivery was not confirmed for {Destination}: {FailureType}.",
                        destination.Name, ex.GetType().Name);
                    await deliveryStore.MarkUncertainAsync(key, claim,
                        "Telegram delivery could not be confirmed.", DateTimeOffset.UtcNow, CancellationToken.None);
                    if (ex is OperationCanceledException && ct.IsCancellationRequested) throw;
                    Record($"{destination.Name}: uncertain");
                }
            }
            return new(results);
        }
        finally { SendGate.Release(); }
    }

    private List<(string Name, string ChatId)> ResolveDestinations(CmcTelegramOptions options)
    {
        var candidates = new[] { ("Prod", options.Prod), ("Test", options.Test), ("Hackathon", options.Hackathon) };
        var result = new List<(string Name, string ChatId)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, destination) in candidates)
        {
            if (!destination.Enabled || !IsValidChatId(destination.ChatId)) continue;
            var chat = destination.ChatId.Trim();
            if (name == "Prod" && (!IsValidChatId(options.ProtectedProdChatId) ||
                NormalizeRouteChat(chat) != NormalizeRouteChat(options.ProtectedProdChatId)))
            {
                logger.LogWarning("CMC Prod destination does not match the protected production chat; skipping it.");
                continue;
            }
            if (seen.Add(NormalizeRouteChat(chat))) result.Add((name, chat));
        }
        return result;
    }

    private static List<(string Name, string ChatId)> TestDestination(CmcTelegramOptions options)
    {
        var test = options.Test.ChatId.Trim();
        if (!long.TryParse(test, out var testId) || testId == 0)
            throw new InvalidOperationException("A numeric nonzero test ChatId is required.");
        foreach (var chat in new[] { options.Prod.ChatId, options.ProtectedProdChatId, options.Hackathon.ChatId }
            .Where(value => !string.IsNullOrWhiteSpace(value)))
            if (!long.TryParse(chat.Trim(), out var id) || id == testId)
                throw new InvalidOperationException("Test and protected destinations must be numeric and distinct.");
        if (DateTimeOffset.UtcNow < _testRetryAtUtc)
            throw new InvalidOperationException("CMC test sending is cooling down.");
        return [("Test", test)];
    }

    private static bool ValidBotToken(string token) => !string.IsNullOrWhiteSpace(token) &&
        Regex.IsMatch(token.Trim(), @"\A[0-9]+:[A-Za-z0-9_-]+\z", RegexOptions.CultureInvariant);

    public static bool IsValidChatId(string? chatId)
    {
        var value = chatId?.Trim();
        return !string.IsNullOrEmpty(value) &&
            ((Regex.IsMatch(value, @"\A-?[0-9]+\z", RegexOptions.CultureInvariant) &&
              long.TryParse(value, out var id) && id != 0) ||
             Regex.IsMatch(value, @"\A@[A-Za-z][A-Za-z0-9_]{4,31}\z", RegexOptions.CultureInvariant));
    }

    private static string NormalizeRouteChat(string chat) =>
        long.TryParse(chat.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var numeric)
            ? numeric.ToString(CultureInfo.InvariantCulture) : chat.Trim().ToLowerInvariant();

    private static TelegramApiResult ParseApiResponse(string body)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        var ok = root.TryGetProperty("ok", out var success) && success.ValueKind == JsonValueKind.True;
        int? error = root.TryGetProperty("error_code", out var code) && code.ValueKind == JsonValueKind.Number &&
            code.TryGetInt32(out var parsedCode) ? parsedCode : null;
        int? retry = root.TryGetProperty("parameters", out var parameters) && parameters.ValueKind == JsonValueKind.Object &&
            parameters.TryGetProperty("retry_after", out var seconds) && seconds.ValueKind == JsonValueKind.Number &&
            seconds.TryGetInt32(out var parsedRetry) ? parsedRetry : null;
        long? id = null;
        if (root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object &&
            result.TryGetProperty("message_id", out var messageId) &&
            ((messageId.ValueKind == JsonValueKind.Number && messageId.TryGetInt64(out var number)) ||
             (messageId.ValueKind == JsonValueKind.String && long.TryParse(messageId.GetString(), out number))))
            id = number;
        return new(ok, id, error, retry);
    }

    private sealed record TelegramApiResult(bool Ok, long? MessageId, int? ErrorCode, int? RetryAfterSeconds);
}
