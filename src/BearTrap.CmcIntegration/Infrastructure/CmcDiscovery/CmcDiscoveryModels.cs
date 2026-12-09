using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BearTrap.CmcIntegration.Infrastructure.CmcDiscovery;

public sealed class CmcDiscoveryQuery
{
    public string? NextPageIndex { get; init; }
    public int? PageSize { get; init; }
    public decimal? MinMarketCap { get; init; }
    public decimal? MaxMarketCap { get; init; }
    public decimal? MinLiquidity { get; init; }
    public decimal? MaxLiquidity { get; init; }
    public decimal? MinVolume5M { get; init; }
}

public sealed record CmcDiscoveryResult(
    HttpStatusCode HttpStatus,
    TimeSpan ResponseTime,
    CmcDiscoveryStatus? Status,
    CmcDiscoveryPage? Data,
    string? Error)
{
    public bool IsSuccess => Error is null;
    public int RejectedTokenCount { get; init; }
    public DateTimeOffset? RetryAfterUtc { get; init; }
    public DateTimeOffset? RetryAvailableAtUtc { get; init; }
}

public sealed class CmcDiscoveryStatus
{
    [JsonPropertyName("timestamp")] public string? Timestamp { get; init; }
    [JsonPropertyName("error_code")] public int? ErrorCode { get; init; }
    [JsonPropertyName("error_message")] public string? ErrorMessage { get; init; }
    [JsonPropertyName("elapsed")] public int? Elapsed { get; init; }
    [JsonPropertyName("credit_count")] public int? CreditCount { get; init; }
    [JsonPropertyName("notice")] public string? Notice { get; init; }
    [JsonPropertyName("total_count")] public long? TotalCount { get; init; }
}

public sealed class CmcDiscoveryPage
{
    [JsonPropertyName("leaderboardList")] public List<CmcDiscoveryToken>? LeaderboardList { get; init; }
    [JsonPropertyName("total")] public JsonElement? Total { get; init; }
    [JsonPropertyName("currentPage")] public int? CurrentPage { get; init; }
    [JsonPropertyName("pageSize")] public int? PageSize { get; init; }
    [JsonPropertyName("hasNextPage")] public bool? HasNextPage { get; init; }
    [JsonPropertyName("lastUpdateTime")] public string? LastUpdateTime { get; init; }
    [JsonPropertyName("nextPageIndex")] public string? NextPageIndex { get; init; }
    [JsonPropertyName("version")] public string? Version { get; init; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? AdditionalFields { get; init; }
}

public sealed class CmcDiscoveryToken
{
    [JsonPropertyName("n")] public string? Name { get; init; }
    [JsonPropertyName("sym")] public string? Symbol { get; init; }
    [JsonPropertyName("addr")] public string? Address { get; init; }
    [JsonPropertyName("plt")] public string? Platform { get; init; }
    [JsonPropertyName("pid")] public int? PlatformId { get; init; }
    [JsonPropertyName("pdex")] public string? PlatformDex { get; init; }
    [JsonPropertyName("pcid")] public long? PlatformCryptoId { get; init; }
    [JsonPropertyName("web")] public string? Website { get; init; }
    [JsonPropertyName("tw")] public string? Twitter { get; init; }
    [JsonPropertyName("tg")] public string? Telegram { get; init; }
    [JsonPropertyName("lg")] public string? Logo { get; init; }
    [JsonPropertyName("pubAt")] public string? PublishedAt { get; init; }
    [JsonPropertyName("lchAt")] public string? LaunchedAt { get; init; }
    [JsonPropertyName("fdv")] public string? FullyDilutedValue { get; init; }
    [JsonPropertyName("mcap")] public string? MarketCap { get; init; }
    [JsonPropertyName("liqUsd")] public string? LiquidityUsd { get; init; }
    [JsonPropertyName("liq")] public string? Liquidity { get; init; }
    [JsonPropertyName("hld")] public long? Holders { get; init; }
    [JsonPropertyName("p")] public string? Price { get; init; }
    [JsonPropertyName("v24h")] public string? Volume24H { get; init; }
    [JsonPropertyName("dec")] public int? Decimals { get; init; }
    [JsonPropertyName("tags")] public List<string>? Tags { get; init; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? AdditionalFields { get; init; }
}

public sealed record CmcDiscoveryActivitySnapshot(
    CmcDiscoveryToken Token, string? LastUpdateTime, string? ResponseTimestamp, DateTimeOffset CachedAtUtc);

public interface ICmcDiscoveryActivityCache
{
    CmcDiscoveryActivitySnapshot? GetCachedActivity(string tokenAddress);
}
