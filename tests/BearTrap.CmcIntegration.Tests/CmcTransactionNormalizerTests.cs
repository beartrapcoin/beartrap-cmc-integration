using System.Text.Json;
using BearTrap.CmcIntegration.Infrastructure.MarketIntegrity;
using Xunit;

namespace BearTrap.CmcIntegration.Tests;

public sealed class CmcTransactionNormalizerTests
{
    private const string Token = "0xdd37bb28ae636f01f8e9953452bc82ee60524444";
    private const string Maker = "0x1111111111111111111111111111111111111111";
    private const string Native = "0xeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";
    private const string Wrapped = "0xbb4cdb9cbd36b01bd1cbaebf2de08d9173bc095c";
    private static readonly DateTimeOffset Acquired = DateTimeOffset.UnixEpoch;
    private readonly CmcTransactionNormalizer _normalizer = new();

    [Fact]
    public void SplitRouting_DeduplicatesAndUsesExactAmounts()
    {
        var first = Swap(2, 2000, log: "1", venue: 1, quote: Native,
            amount: "123456789012345678901234567890.1", usd: "0.1");
        var second = Swap(2, 2000, log: "2", venue: 2, quote: Wrapped,
            amount: "2e-2", usd: "2e-1");
        var result = _normalizer.Normalize(Evidence([Swap(1, 3000), first, second, first, Swap(3, 1000)]));
        var group = result.Transactions.Single(x => x.TransactionHash == Hash(2));
        Assert.Equal(CmcTransactionGroupKind.ProbableSplitRoute, group.Kind);
        Assert.Equal(2, group.UniqueEventCount);
        Assert.Equal(1, group.Observations[2].DuplicateOfEvidenceIndex);
        Assert.Equal("123456789012345678901234567890.12", group.EstimatedTokenAmount);
        Assert.Equal("2", group.EstimatedQuoteAmount);
        Assert.Equal("0.3", group.ReportedEventUsd);
        Assert.Equal("0.3", group.EstimatedEconomicUsd);
        Assert.False(group.RoundTripEligible);
        Assert.Contains(group.Uncertainties, text => text.Contains("estimates"));
    }

    [Fact]
    public void ConflictsMixedDirectionsAndUnprovenRoutes_AreNotEligible()
    {
        var result = _normalizer.Normalize(Evidence([
            Swap(1, 9000),
            Swap(2, 8000, log: "1", usd: "1"), Swap(2, 8000, log: "1", usd: "2"),
            Swap(3, 7000, log: "1"), Swap(3, 7000, log: "2", direction: "sell"),
            Swap(4, 6000, log: "1", venue: 1), Swap(4, 6000, log: "2", venue: 1),
            Swap(5, 5000, log: "1", venue: 1, quote: Native),
            Swap(5, 5000, log: "2", venue: 2, quote: Maker),
            Swap(6, 4000)
        ]));
        var conflict = result.Transactions.Single(x => x.TransactionHash == Hash(2));
        Assert.Equal(CmcTransactionGroupKind.Ambiguous, conflict.Kind);
        Assert.Equal(1, conflict.UniqueEventCount);
        Assert.Null(conflict.ReportedEventUsd);
        Assert.Null(conflict.EstimatedEconomicUsd);
        Assert.Contains(conflict.Uncertainties, x => x.Contains("Conflicting"));
        Assert.Equal(CmcTransactionGroupKind.MixedDirection, result.Transactions.Single(x => x.TransactionHash == Hash(3)).Kind);
        Assert.All(result.Transactions.Where(x => x.TransactionHash is var h && (h == Hash(4) || h == Hash(5))),
            group => Assert.Equal(CmcTransactionGroupKind.Ambiguous, group.Kind));
        Assert.All(result.Transactions.Where(x => x.UniqueEventCount > 1 || x.TransactionHash == Hash(2)),
            group => Assert.False(group.RoundTripEligible));
    }

    [Fact]
    public void SampleBoundariesAndBadPagination_DisableMatching()
    {
        var rows = new[] { Swap(1, 3000), Swap(2, 2000), Swap(3, 1000), Swap(4, 1000) };
        var result = _normalizer.Normalize(Evidence(rows));
        Assert.True(result.Transactions.Single(x => x.TransactionHash == Hash(1)).PotentiallyIncomplete);
        Assert.True(result.Transactions.Single(x => x.TransactionHash == Hash(3)).PotentiallyIncomplete);
        Assert.True(result.Transactions.Single(x => x.TransactionHash == Hash(4)).PotentiallyIncomplete);
        Assert.True(result.Transactions.Single(x => x.TransactionHash == Hash(2)).RoundTripEligible);
        Assert.Null(result.Transactions.Single(x => x.TransactionHash == Hash(3)).EstimatedEconomicUsd);

        var partial = _normalizer.Normalize(Evidence([
            Swap(1, 3000, log: "1", venue: 1), Swap(1, 3000, log: "2", venue: 2), Swap(2, 2000)]));
        var partialRoute = partial.Transactions.Single(x => x.TransactionHash == Hash(1));
        Assert.Equal(CmcTransactionGroupKind.ProbableSplitRoute, partialRoute.Kind);
        Assert.True(partialRoute.PotentiallyIncomplete);
        Assert.Null(partialRoute.EstimatedEconomicUsd);
        Assert.False(partialRoute.RoundTripEligible);

        var bad = Evidence(rows);
        bad = bad with { Metadata = bad.Metadata with { ReturnedCount = rows.Length + 1 } };
        var invalid = _normalizer.Normalize(bad);
        Assert.All(invalid.Transactions, group => Assert.True(group.PotentiallyIncomplete));
        Assert.Contains(invalid.ValidationErrors, error => error.Contains("Pagination"));

        var unordered = _normalizer.Normalize(Evidence([Swap(1, 3000), Swap(2, 1000), Swap(3, 2000)]));
        Assert.All(unordered.Transactions, group => Assert.True(group.PotentiallyIncomplete));
        Assert.Contains(unordered.ValidationErrors, error => error.Contains("newest-first"));
    }

    [Fact]
    public void MalformedRowsAndUnsupportedOrientation_ArePreservedWithoutEstimates()
    {
        var malformed = new CmcSwap { TransactionHash = "invalid", Timestamp = "bad", Type = "buy" };
        var unsupported = new CmcSwap
        {
            TransactionHash = Hash(2), LogId = "1", Timestamp = "1796339654000",
            Type = "buy", Maker = Maker, Token0Address = Wrapped, Token1Address = Token,
            Amount0 = Element("1"), Amount1 = Element("1"), ValueUsd = Element("1"), ExchangeId = 1
        };
        var invalidAmounts = Swap(3, 2000, amount: "-1", usd: "0");
        var result = _normalizer.Normalize(Evidence([Swap(1, 6000), unsupported, invalidAmounts, malformed, Swap(4, 1000)]));
        Assert.Same(malformed, Assert.Single(result.UnattributedObservations).Original);
        var orientation = result.Transactions.Single(x => x.TransactionHash == Hash(2));
        Assert.Equal(CmcTransactionGroupKind.Ambiguous, orientation.Kind);
        Assert.Contains(orientation.Observations[0].ValidationErrors, error => error.Contains("base token"));
        var invalid = result.Transactions.Single(x => x.TransactionHash == Hash(3));
        Assert.Null(invalid.EstimatedEconomicUsd);
        Assert.Contains(invalid.Observations[0].ValidationErrors, error => error.Contains("token amount"));
        Assert.Contains(invalid.Observations[0].ValidationErrors, error => error.Contains("USD value"));
        Assert.All(result.Transactions, group => Assert.False(group.RoundTripEligible));
    }

    [Fact]
    public void NonBnbEvidence_IsRejected()
    {
        var evidence = Evidence([Swap(1, 1000)]);
        Assert.Throws<ArgumentException>(() => _normalizer.Normalize(
            evidence with { Metadata = evidence.Metadata with { Platform = "ethereum" } }));
    }

    private static CmcEvidence<CmcSwap> Evidence(IReadOnlyList<CmcSwap> rows, string token = Token,
        IReadOnlyList<CmcEvidencePage>? pages = null)
    {
        pages ??= [new(Acquired, null, null, rows.Count, null, null)];
        var cursor = pages[^1].NextCursor;
        return new(new("1", "bsc", token, Acquired, rows.Count, rows.Count,
            cursor is null ? "CursorExhausted" : "RequestedLimitReached", cursor, pages, []), rows);
    }

    private static CmcSwap Swap(int hash, long offset, string log = "1", long venue = 1,
        string quote = Wrapped, string direction = "buy", string amount = "1", string usd = "1") =>
        new()
        {
            Timestamp = (1796339650000L + offset).ToString(), Type = direction,
            Token0Address = Token, Token1Address = quote, Maker = Maker, TransactionHash = Hash(hash),
            LogId = log, ExchangeId = venue, Amount0 = Element(amount), Amount1 = Element("1"),
            ValueUsd = Element(usd)
        };

    private static string Hash(int value) => "0x" + value.ToString("x64");
    private static JsonElement Element(string value) => JsonSerializer.SerializeToElement(value);

}
