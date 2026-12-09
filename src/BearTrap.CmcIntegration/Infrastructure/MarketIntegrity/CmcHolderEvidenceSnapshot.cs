using System.Collections.ObjectModel;
using System.Text.Json;
using BearTrap.CmcIntegration.Domain;

namespace BearTrap.CmcIntegration.Infrastructure.MarketIntegrity;

public sealed class CmcHolderEvidenceSnapshot
{
    private readonly byte[] _evidence;
    public IReadOnlyDictionary<string, string> TechnicalExclusions { get; }
    public IReadOnlyDictionary<string, string> KnownServices { get; }
    public DateTimeOffset TechnicalExclusionsCapturedAtUtc { get; }
    public CmcTechnicalExclusionSource TechnicalExclusionSource { get; }

    public CmcHolderEvidenceSnapshot(CmcEvidence<CmcHolder> evidence,
        IReadOnlyDictionary<string, string> technicalExclusions, IReadOnlyDictionary<string, string> knownServices,
        DateTimeOffset technicalExclusionsCapturedAtUtc, CmcTechnicalExclusionSource technicalExclusionSource)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(evidence.Metadata);
        ArgumentNullException.ThrowIfNull(evidence.Items);
        CmcEvidenceInput.Address(evidence.Metadata.Platform, evidence.Metadata.TokenAddress);
        _evidence = JsonSerializer.SerializeToUtf8Bytes(evidence);
        TechnicalExclusions = CopyMap(technicalExclusions, nameof(technicalExclusions));
        KnownServices = CopyMap(knownServices, nameof(knownServices));
        TechnicalExclusionsCapturedAtUtc = technicalExclusionsCapturedAtUtc.ToUniversalTime();
        TechnicalExclusionSource = technicalExclusionSource;
    }

    internal CmcEvidence<CmcHolder> ReadEvidence() =>
        JsonSerializer.Deserialize<CmcEvidence<CmcHolder>>(_evidence)
        ?? throw new InvalidDataException("The holder evidence snapshot is invalid.");

    internal bool Matches(CmcEvidence<CmcHolder> evidence)
    {
        if (evidence.Metadata.FixtureLoadedAtUtc is not null)
            evidence = evidence with { Metadata = evidence.Metadata with { FixtureLoadedAtUtc = ReadEvidence().Metadata.FixtureLoadedAtUtc } };
        return _evidence.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(evidence));
    }

    internal CmcHolderEvidenceSnapshot WithFixtureLoadTime(CmcEvidence<CmcHolder> evidence) =>
        evidence.Metadata.FixtureLoadedAtUtc is null ? this :
        new(evidence, TechnicalExclusions, KnownServices, TechnicalExclusionsCapturedAtUtc, TechnicalExclusionSource);

    private static IReadOnlyDictionary<string, string> CopyMap(IReadOnlyDictionary<string, string> map, string parameter)
    {
        ArgumentNullException.ThrowIfNull(map, parameter);
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (address, label) in map)
        {
            var normalized = TokenAddressNormalizer.NormalizeAddress(address);
            if (!CmcEvidenceInput.IsAddress(normalized) || string.IsNullOrWhiteSpace(label))
                throw new ArgumentException("Address maps must contain valid BNB addresses and nonempty labels.", parameter);
            if (result.TryGetValue(normalized, out var existing) && !string.Equals(existing, label, StringComparison.Ordinal))
                throw new ArgumentException("Address maps contain conflicting labels for the same address.", parameter);
            result[normalized] = label;
        }
        return new ReadOnlyDictionary<string, string>(result);
    }
}
