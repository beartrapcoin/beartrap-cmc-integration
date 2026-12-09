using BearTrap.CmcIntegration.Infrastructure.Cmc;
using BearTrap.CmcIntegration.Infrastructure.CmcDiscovery;
using Microsoft.Extensions.Options;

namespace BearTrap.CmcIntegration.Infrastructure.MarketIntegrity;

public sealed class CmcTokenDetailClient(CmcIntegrityTransport transport, IOptionsMonitor<CmcApiOptions> apiOptions)
{
    internal async Task<CmcResponse<CmcDiscoveryToken>> GetAsync(
        string platform, string tokenAddress, CancellationToken ct,
        CmcRequestUsageTracker? usage = null, CmcFixtureCaptureRequest? capture = null)
    {
        var address = CmcEvidenceInput.Address(platform, tokenAddress);
        var apiKey = CmcEvidenceInput.Key(apiOptions);
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"v1/dex/token?platform=bsc&address={Uri.EscapeDataString(address)}");
        var response = await transport.SendAsync<CmcDiscoveryToken>(request, apiKey, ct, usage, capture);
        if (!CmcFixtureResponseValidation.MatchingAddress(response.Data?.Address, address))
            throw new InvalidDataException("CMC token detail did not match the requested BNB token address.");
        return response;
    }
}
