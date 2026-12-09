namespace BearTrap.CmcIntegration.Infrastructure.MarketIntegrity;

public enum CmcTransactionGroupKind
{
    SingleSwap,
    ProbableSplitRoute,
    MixedDirection,
    Ambiguous
}

public enum CmcTradeDirection { Buy, Sell }

public sealed record CmcNormalizedObservation(
    int EvidenceIndex,
    CmcSwap? Original,
    string? EventIdentity,
    int? DuplicateOfEvidenceIndex,
    DateTimeOffset? TimestampUtc,
    CmcTradeDirection? Direction,
    string? Maker,
    string? TokenAmount,
    string? QuoteAmount,
    string? ReportedUsd,
    IReadOnlyList<string> ValidationErrors);

public sealed record CmcNormalizedTransaction(
    string TransactionHash,
    CmcTransactionGroupKind Kind,
    IReadOnlyList<CmcNormalizedObservation> Observations,
    int UniqueEventCount,
    bool PotentiallyIncomplete,
    bool RoundTripEligible,
    string? ReportedEventUsd,
    string? EstimatedEconomicUsd,
    string? EstimatedTokenAmount,
    string? EstimatedQuoteAmount,
    IReadOnlyList<string> Uncertainties);

public sealed record CmcTransactionNormalizationResult(
    string NormalizerVersion,
    CmcEvidenceMetadata EvidenceMetadata,
    IReadOnlyList<CmcNormalizedTransaction> Transactions,
    IReadOnlyList<CmcNormalizedObservation> UnattributedObservations,
    IReadOnlyList<string> ValidationErrors);
