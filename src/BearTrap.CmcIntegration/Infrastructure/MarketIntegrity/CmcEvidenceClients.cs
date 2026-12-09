using System.Net.Http.Json;
using BearTrap.CmcIntegration.Domain;
using BearTrap.CmcIntegration.Infrastructure.Cmc;
using Microsoft.Extensions.Options;

namespace BearTrap.CmcIntegration.Infrastructure.MarketIntegrity;

internal static class CmcEvidenceInput
{
    public static string Address(string platform, string address)
    {
        if (!string.Equals(platform, "bsc", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Only BNB Smart Chain is supported.", nameof(platform));
        var normalized = TokenAddressNormalizer.NormalizeAddress(address);
        if (!IsAddress(normalized))
            throw new ArgumentException("A valid BNB token address is required.", nameof(address));
        return normalized;
    }

    public static bool IsAddress(string? value) =>
        value is { Length: 42 } && value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
        value.AsSpan(2).ToString().All(Uri.IsHexDigit);

    public static string Key(IOptionsMonitor<CmcApiOptions> options)
    {
        var key = options.CurrentValue.ApiKey;
        if (string.IsNullOrWhiteSpace(key) || key.Any(char.IsControl))
            throw new InvalidOperationException("CMC API key is missing or invalid.");
        return key;
    }
}

public sealed class CmcTransactionsClient(CmcIntegrityTransport transport)
{
    internal async Task<CmcResponse<CmcTransactionsData>> GetPageAsync(
        CmcTransactionsRequest query, string apiKey, CancellationToken ct,
        CmcRequestUsageTracker? usage = null, CmcFixtureCaptureRequest? capture = null)
    {
        var address = CmcEvidenceInput.Address(query.Platform, query.Address);
        if (query.Limit is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(query), "Transaction page size must be between 1 and 100.");
        if (query.LastId is { Length: > 2048 } || query.LastId?.Any(char.IsControl) == true)
            throw new ArgumentException("Invalid transaction cursor.", nameof(query));
        var cursor = query.LastId is null ? "" : $"&lastId={Uri.EscapeDataString(query.LastId)}";
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"v1/dex/tokens/transactions?platform=bsc&address={address}&limit={query.Limit}{cursor}");
        return await transport.SendAsync<CmcTransactionsData>(request, apiKey, ct, usage, capture);
    }
}

public sealed class CmcHoldersClient(CmcIntegrityTransport transport)
{
    internal async Task<CmcResponse<CmcHoldersData>> GetAsync(
        CmcHoldersRequest query, string apiKey, CancellationToken ct,
        CmcRequestUsageTracker? usage = null, CmcFixtureCaptureRequest? capture = null)
    {
        var address = CmcEvidenceInput.Address(query.Platform, query.TokenAddress);
        if (query.Tag != "tag_all")
            throw new ArgumentException("Only tag_all is supported.", nameof(query));
        using var request = new HttpRequestMessage(HttpMethod.Post, "v1/dex/holders/list")
        {
            Content = JsonContent.Create(new CmcHoldersRequest("bsc", address))
        };
        return await transport.SendAsync<CmcHoldersData>(request, apiKey, ct, usage, capture);
    }
}
