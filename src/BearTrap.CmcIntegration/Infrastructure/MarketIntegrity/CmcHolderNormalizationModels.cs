namespace BearTrap.CmcIntegration.Infrastructure.MarketIntegrity;

public enum CmcFundingSourceKind { KnownSharedService, TechnicalAddress, Unidentified }
public enum CmcHolderTagsStatus { Missing, Valid, Invalid }
public enum CmcTechnicalExclusionSource { CallerProvided, ConfiguredAndStored }

public sealed record CmcHolderTag(string Name, string ValueJson);

public sealed record CmcHolderObservation(
    int EvidenceIndex, CmcHolder? Original, int? DuplicateOfEvidenceIndex, string? WalletAddress,
    bool IdentityValid, string? Balance, string? ActualBalance, string? SupplySharePercent, string? TotalSupply,
    string? FundingSource, DateTimeOffset? FundingTimeUtc, DateTimeOffset? FirstActiveTimeUtc,
    DateTimeOffset? LastActiveTimeUtc, CmcHolderTagsStatus TagsStatus, IReadOnlyList<CmcHolderTag> Tags,
    IReadOnlyList<string> ValidationErrors);

public sealed record CmcNormalizedHolder(
    string WalletAddress, IReadOnlyList<CmcHolderObservation> Observations, bool Conflicting,
    bool Technical, string? TechnicalExclusionType, bool EligibleForFundingGroups,
    CmcFundingSourceKind? FundingSourceKind, string? FundingSourceTechnicalType, string? FundingSourceServiceName,
    string? KnownServiceName);

public sealed record CmcFundingGroup(
    string FundingSource, CmcFundingSourceKind SourceKind, string? TechnicalExclusionType, string? KnownServiceName,
    IReadOnlyList<string> WalletAddresses, int WalletCount, int KnownShareCount, int MissingOrInvalidShareCount,
    string? ObservedSupplySharePercent);

public sealed record CmcHolderCoverage(
    int ReturnedObservations, int UnattributedObservations, int DuplicateObservations, int UniqueWallets,
    int ConflictingWallets, int TechnicalWallets, int InvalidIdentityWallets, int EligibleWallets,
    int EligibleWithBalance, int EligibleWithActualBalance, int EligibleWithSupplyShare, int EligibleWithTotalSupply,
    int EligibleWithFundingSource, int EligibleWithFundingTime, int EligibleWithFirstActiveTime,
    int EligibleWithLastActiveTime, int EligibleWithValidTags, int MissingTags, int InvalidTags,
    int MissingSupplyShare, int InvalidSupplyShare, int MissingFundingSource, int InvalidFundingSource,
    int MissingFundingTime, int InvalidFundingTime, int SingletonFundedWallets, int SharedFundingGroups);

public sealed record CmcHolderNormalizationResult(
    string NormalizerVersion, string EvidenceSource, string KnownServicesSource, CmcEvidenceMetadata EvidenceMetadata,
    CmcTechnicalExclusionSource TechnicalExclusionSource, DateTimeOffset TechnicalExclusionsCapturedAtUtc,
    IReadOnlyDictionary<string, string> TechnicalExclusions, IReadOnlyDictionary<string, string> KnownServices,
    IReadOnlyList<CmcHolderObservation> Observations, IReadOnlyList<CmcNormalizedHolder> Holders,
    IReadOnlyList<CmcFundingGroup> FundingGroups, CmcHolderCoverage Coverage,
    IReadOnlyList<string> ValidationErrors, IReadOnlyList<string> Limitations);
