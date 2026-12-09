using System.Text.Json;
using System.Text.Json.Serialization;

namespace BearTrap.CmcIntegration.Infrastructure.MarketIntegrity;

public sealed record CmcTransactionsRequest(string Platform, string Address, int Limit, string? LastId = null);
public sealed record CmcHoldersRequest(string Platform, string TokenAddress, string Tag = "tag_all");

public sealed class CmcResponseStatus
{
    [JsonPropertyName("timestamp")] public DateTimeOffset? Timestamp { get; init; }
    [JsonPropertyName("error_code")] public int? ErrorCode { get; init; }
    [JsonPropertyName("credit_count")] public int? CreditCount { get; init; }
    [JsonPropertyName("total_count")] public long? TotalCount { get; init; }
}

public sealed class CmcResponse<T>
{
    [JsonPropertyName("status")] public CmcResponseStatus? Status { get; init; }
    [JsonPropertyName("data")] public T? Data { get; init; }
}

public sealed class CmcTransactionsData
{
    [JsonPropertyName("swaps")] public List<CmcSwap>? Swaps { get; init; }
    [JsonPropertyName("lastId")] public string? LastId { get; init; }
}

public sealed class CmcSwap
{
    [JsonPropertyName("ts")] public string? Timestamp { get; init; }
    [JsonPropertyName("tp")] public string? Type { get; init; }
    [JsonPropertyName("t0a")] public string? Token0Address { get; init; }
    [JsonPropertyName("t1a")] public string? Token1Address { get; init; }
    [JsonPropertyName("t0s")] public string? Token0Symbol { get; init; }
    [JsonPropertyName("t1s")] public string? Token1Symbol { get; init; }
    [JsonPropertyName("eid")] public long? ExchangeId { get; init; }
    [JsonPropertyName("en")] public string? ExchangeName { get; init; }
    [JsonPropertyName("f")] public string? Factory { get; init; }
    [JsonPropertyName("a0")] public JsonElement? Amount0 { get; init; }
    [JsonPropertyName("a1")] public JsonElement? Amount1 { get; init; }
    [JsonPropertyName("t0pu")] public JsonElement? Token0PriceUsd { get; init; }
    [JsonPropertyName("t1pu")] public JsonElement? Token1PriceUsd { get; init; }
    [JsonPropertyName("q")] public JsonElement? Price { get; init; }
    [JsonPropertyName("v")] public JsonElement? ValueUsd { get; init; }
    [JsonPropertyName("qi")] public int? QuoteIndex { get; init; }
    [JsonPropertyName("ma")] public string? Maker { get; init; }
    [JsonPropertyName("ex")] public bool? ExchangeFlag { get; init; }
    [JsonPropertyName("txtp")] public int? TransactionType { get; init; }
    [JsonPropertyName("tx")] public string? TransactionHash { get; init; }
    [JsonPropertyName("h")] public string? BlockHeight { get; init; }
    [JsonPropertyName("txId")] public string? TransactionId { get; init; }
    [JsonPropertyName("lgid")] public string? LogId { get; init; }
    [JsonPropertyName("t0t")] public bool? Token0Flag { get; init; }
    [JsonPropertyName("t1t")] public bool? Token1Flag { get; init; }
    [JsonPropertyName("tags")] public JsonElement? Tags { get; init; }
    [JsonPropertyName("tc")] public string? TransactionCount { get; init; }
    [JsonPropertyName("t0pt")] public string? Token0PositionType { get; init; }
    [JsonPropertyName("t1pt")] public string? Token1PositionType { get; init; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? AdditionalFields { get; init; }
}

public sealed class CmcHoldersData
{
    [JsonPropertyName("holders")] public List<CmcHolder>? Holders { get; init; }
}

public sealed class CmcHolder
{
    [JsonPropertyName("walletAddress")] public string? WalletAddress { get; init; }
    [JsonPropertyName("tokenAddress")] public string? TokenAddress { get; init; }
    [JsonPropertyName("platformId")] public int? PlatformId { get; init; }
    [JsonPropertyName("blockHeight")] public string? BlockHeight { get; init; }
    [JsonPropertyName("balance")] public string? Balance { get; init; }
    [JsonPropertyName("actualBalance")] public string? ActualBalance { get; init; }
    [JsonPropertyName("percent")] public string? Percent { get; init; }
    [JsonPropertyName("totalSupply")] public string? TotalSupply { get; init; }
    [JsonPropertyName("fundingSource")] public string? FundingSource { get; init; }
    [JsonPropertyName("fundingTime")] public string? FundingTime { get; init; }
    [JsonPropertyName("firstActiveTime")] public string? FirstActiveTime { get; init; }
    [JsonPropertyName("lastActiveTime")] public string? LastActiveTime { get; init; }
    [JsonPropertyName("tags")] public string? Tags { get; init; }
    [JsonPropertyName("publicName")] public string? PublicName { get; init; }
    [JsonPropertyName("buyCount")] public string? BuyCount { get; init; }
    [JsonPropertyName("sellCount")] public string? SellCount { get; init; }
    [JsonPropertyName("buyVolume")] public string? BuyVolume { get; init; }
    [JsonPropertyName("sellVolume")] public string? SellVolume { get; init; }
    [JsonPropertyName("buyUsd")] public string? BuyUsd { get; init; }
    [JsonPropertyName("sellUsd")] public string? SellUsd { get; init; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? AdditionalFields { get; init; }
}

public sealed record CmcEvidencePage(
    DateTimeOffset AcquiredAtUtc, DateTimeOffset? ProviderTimestampUtc, int? CreditCount,
    int ReturnedCount, string? NextCursor, long? ProviderTotalCount);

public sealed record CmcEvidenceMetadata(
    string ParserVersion, string Platform, string TokenAddress, DateTimeOffset AcquiredAtUtc,
    int RequestedCount, int ReturnedCount, string Completeness, string? NextCursor,
    IReadOnlyList<CmcEvidencePage> Pages, IReadOnlyList<string> ValidationErrors)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? FixtureLoadedAtUtc { get; init; }
    [JsonIgnore] public DateTimeOffset FreshnessAtUtc => FixtureLoadedAtUtc ?? AcquiredAtUtc;
}

public sealed record CmcEvidence<T>(CmcEvidenceMetadata Metadata, IReadOnlyList<T> Items);
