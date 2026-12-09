using System.Globalization;
using System.Numerics;
using System.Text.Json;
using BearTrap.CmcIntegration.Domain;

namespace BearTrap.CmcIntegration.Infrastructure.MarketIntegrity;

public sealed class CmcHolderNormalizer
{
    public CmcHolderNormalizationResult Normalize(CmcHolderEvidenceSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var evidence = snapshot.ReadEvidence();
        var token = CmcEvidenceInput.Address(evidence.Metadata.Platform, evidence.Metadata.TokenAddress);
        var errors = new List<string>(evidence.Metadata.ValidationErrors);
        if (evidence.Metadata.ReturnedCount != evidence.Items.Count)
            errors.Add("Holder evidence count does not match acquisition metadata.");
        var observations = new List<CmcHolderObservation>(evidence.Items.Count);
        var signatures = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        for (var index = 0; index < evidence.Items.Count; index++)
        {
            var observation = Parse(index, evidence.Items[index], token, evidence.Metadata.AcquiredAtUtc);
            if (observation.WalletAddress is { } address)
            {
                var signature = Signature(observation);
                if (!signatures.TryGetValue(address, out var seen))
                    signatures.Add(address, seen = new(StringComparer.Ordinal));
                if (seen.TryGetValue(signature, out var first))
                    observation = observation with { DuplicateOfEvidenceIndex = first };
                else
                    seen.Add(signature, index);
            }
            observations.Add(observation);
            errors.AddRange(observation.ValidationErrors.Select(error => $"Holder {index}: {error}"));
        }

        var holders = observations.Where(item => item.WalletAddress is not null)
            .GroupBy(item => item.WalletAddress!, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group =>
            {
                var rows = group.ToArray();
                var conflicting = signatures[group.Key].Count > 1;
                var technical = snapshot.TechnicalExclusions.TryGetValue(group.Key, out var exclusionType);
                var source = conflicting ? null : rows[0].FundingSource;
                var sourceTechnical = source is not null && snapshot.TechnicalExclusions.TryGetValue(source, out _);
                var sourceKnown = source is not null && snapshot.KnownServices.TryGetValue(source, out _);
                snapshot.KnownServices.TryGetValue(group.Key, out var holderService);
                return new CmcNormalizedHolder(group.Key, rows, conflicting, technical, exclusionType,
                    !conflicting && !technical && rows[0].IdentityValid,
                    source is null ? null : sourceTechnical ? CmcFundingSourceKind.TechnicalAddress :
                        sourceKnown ? CmcFundingSourceKind.KnownSharedService : CmcFundingSourceKind.Unidentified,
                    sourceTechnical ? snapshot.TechnicalExclusions[source!] : null,
                    sourceKnown ? snapshot.KnownServices[source!] : null, holderService);
            }).ToArray();
        foreach (var holder in holders.Where(item => item.Conflicting))
            errors.Add($"Holder evidence for {holder.WalletAddress} conflicts and is excluded from funding groups.");

        var eligible = holders.Where(holder => holder.EligibleForFundingGroups).ToArray();
        var funding = eligible.Where(holder => holder.Observations[0].FundingSource is not null)
            .GroupBy(holder => holder.Observations[0].FundingSource!, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal).ToArray();
        var groups = funding.Where(group => group.Count() >= 2)
            .Select(group => BuildFundingGroup(group.Key, group.ToArray(), snapshot)).ToArray();
        foreach (var group in groups)
        {
            if (group.ObservedSupplySharePercent is { } share &&
                CmcExactAmount.TryParseNonNegative(share, out var amount) &&
                amount.Units > 100 * BigInteger.Pow(10, amount.Scale))
                errors.Add($"Observed supply shares for funding source {group.FundingSource} exceed 100 percentage points.");
        }
        var coverage = new CmcHolderCoverage(
            observations.Count, observations.Count(item => item.WalletAddress is null),
            observations.Count(item => item.DuplicateOfEvidenceIndex is not null), holders.Length,
            holders.Count(item => item.Conflicting), holders.Count(item => item.Technical),
            holders.Count(item => item.Observations.Any(row => !row.IdentityValid)), eligible.Length,
            eligible.Count(item => item.Observations[0].Balance is not null),
            eligible.Count(item => item.Observations[0].ActualBalance is not null),
            eligible.Count(item => item.Observations[0].SupplySharePercent is not null),
            eligible.Count(item => item.Observations[0].TotalSupply is not null),
            eligible.Count(item => item.Observations[0].FundingSource is not null),
            eligible.Count(item => item.Observations[0].FundingTimeUtc is not null),
            eligible.Count(item => item.Observations[0].FirstActiveTimeUtc is not null),
            eligible.Count(item => item.Observations[0].LastActiveTimeUtc is not null),
            eligible.Count(item => item.Observations[0].TagsStatus == CmcHolderTagsStatus.Valid),
            eligible.Count(item => item.Observations[0].TagsStatus == CmcHolderTagsStatus.Missing),
            eligible.Count(item => item.Observations[0].TagsStatus == CmcHolderTagsStatus.Invalid),
            eligible.Count(item => string.IsNullOrWhiteSpace(item.Observations[0].Original?.Percent)),
            eligible.Count(item => item.Observations[0].SupplySharePercent is null &&
                !string.IsNullOrWhiteSpace(item.Observations[0].Original?.Percent)),
            eligible.Count(item => string.IsNullOrWhiteSpace(item.Observations[0].Original?.FundingSource)),
            eligible.Count(item => item.Observations[0].FundingSource is null &&
                !string.IsNullOrWhiteSpace(item.Observations[0].Original?.FundingSource)),
            eligible.Count(item => string.IsNullOrWhiteSpace(item.Observations[0].Original?.FundingTime)),
            eligible.Count(item => item.Observations[0].FundingTimeUtc is null &&
                !string.IsNullOrWhiteSpace(item.Observations[0].Original?.FundingTime)),
            funding.Count(group => group.Count() == 1), groups.Length);
        return new("1", "CoinMarketCap holder evidence", "Caller-provided trusted address map",
            evidence.Metadata, snapshot.TechnicalExclusionSource,
            snapshot.TechnicalExclusionsCapturedAtUtc, snapshot.TechnicalExclusions, snapshot.KnownServices,
            observations, holders, groups, coverage, errors,
            [
                "Shared funding is an observation, not proof of common ownership or coordination.",
                "Holder evidence may be incomplete and represents the provider's acquisition time, not historical ownership.",
                "Group shares sum only available, valid provider-reported percentage points and may be incomplete or rounded.",
                "Field coverage counts apply to eligible, nonconflicting, nontechnical wallets only.",
                "Timestamps later than local acquisition time are invalid; provider or local clock skew may affect validation.",
                "Funding-source classification uses only the supplied technical exclusions and explicit known-service map.",
                "A provider-reported smart-contract tag alone does not establish a technical exclusion or service identity."
            ]);
    }

    private static CmcHolderObservation Parse(int index, CmcHolder? holder, string token, DateTimeOffset acquiredAtUtc)
    {
        var errors = new List<string>();
        if (holder is null)
            return new(index, null, null, null, false, null, null, null, null, null, null, null, null,
                CmcHolderTagsStatus.Missing, [], ["Holder is null."]);
        var wallet = Address(holder.WalletAddress, "wallet address", errors);
        var holderToken = Address(holder.TokenAddress, "token address", errors);
        var validIdentity = wallet is not null && holderToken == token && holder.PlatformId == 14;
        if (holderToken is not null && holderToken != token) errors.Add("Holder token does not match the evidence token.");
        if (holder.PlatformId != 14) errors.Add("Holder platform is not BNB Chain.");
        var balance = Amount(holder.Balance, "balance", errors, allowZero: true);
        var actualBalance = Amount(holder.ActualBalance, "actual balance", errors, allowZero: true);
        var share = Amount(holder.Percent, "supply share", errors, allowZero: true, maximum: 100);
        var supply = Amount(holder.TotalSupply, "total supply", errors, allowZero: false);
        var funding = string.IsNullOrWhiteSpace(holder.FundingSource)
            ? null : Address(holder.FundingSource, "funding source", errors);
        var fundingTime = Timestamp(holder.FundingTime, "funding timestamp", acquiredAtUtc, errors);
        var firstActive = Timestamp(holder.FirstActiveTime, "first-active timestamp", acquiredAtUtc, errors);
        var lastActive = Timestamp(holder.LastActiveTime, "last-active timestamp", acquiredAtUtc, errors);
        var (tagStatus, tags) = Tags(holder.Tags, errors);
        return new(index, holder, null, wallet, validIdentity, balance, actualBalance, share, supply,
            funding, fundingTime, firstActive, lastActive, tagStatus, tags, errors);
    }

    private static string? Address(string? value, string field, List<string> errors)
    {
        var normalized = TokenAddressNormalizer.NormalizeAddress(value);
        if (CmcEvidenceInput.IsAddress(normalized)) return normalized;
        errors.Add($"Invalid or missing {field}.");
        return null;
    }

    private static string? Amount(string? value, string field, List<string> errors, bool allowZero, int? maximum = null)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!CmcExactAmount.TryParseNonNegative(value, out var amount) ||
            !allowZero && amount.Units.IsZero ||
            maximum is { } limit && amount.Units > limit * BigInteger.Pow(10, amount.Scale))
        {
            errors.Add($"Invalid {field}.");
            return null;
        }
        return amount.ToString();
    }

    private static DateTimeOffset? Timestamp(string? value, string field, DateTimeOffset acquiredAtUtc, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var timestamp) &&
            timestamp > 0 && value.Length is 10 or 13)
        {
            var parsed = value.Length == 10
                ? DateTimeOffset.FromUnixTimeSeconds(timestamp)
                : DateTimeOffset.FromUnixTimeMilliseconds(timestamp);
            if (parsed <= acquiredAtUtc) return parsed;
            errors.Add($"{field} occurs after evidence acquisition.");
            return null;
        }
        errors.Add($"Invalid {field}; expected Unix seconds or milliseconds.");
        return null;
    }

    private static (CmcHolderTagsStatus, IReadOnlyList<CmcHolderTag>) Tags(string? value, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value)) return (CmcHolderTagsStatus.Missing, []);
        try
        {
            using var document = JsonDocument.Parse(value);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new JsonException();
            var tags = new SortedDictionary<string, CmcHolderTag>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (string.IsNullOrWhiteSpace(property.Name) ||
                    property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array ||
                    !tags.TryAdd(property.Name, new(property.Name, property.Value.GetRawText())))
                    throw new JsonException();
            }
            return (CmcHolderTagsStatus.Valid, tags.Values.ToArray());
        }
        catch (JsonException)
        {
            errors.Add("Provider tags are malformed or unsupported.");
            return (CmcHolderTagsStatus.Invalid, []);
        }
    }

    private static string Signature(CmcHolderObservation observation)
    {
        var fields = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in JsonSerializer.SerializeToElement(observation.Original).EnumerateObject())
        {
            var normalized = property.Name switch
            {
                "walletAddress" => observation.WalletAddress,
                "tokenAddress" => NormalizeAddress(observation.Original?.TokenAddress),
                "fundingSource" => observation.FundingSource,
                "balance" => observation.Balance,
                "actualBalance" => observation.ActualBalance,
                "percent" => observation.SupplySharePercent,
                "totalSupply" => observation.TotalSupply,
                "fundingTime" => observation.FundingTimeUtc?.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
                "firstActiveTime" => observation.FirstActiveTimeUtc?.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
                "lastActiveTime" => observation.LastActiveTimeUtc?.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
                "tags" when observation.TagsStatus == CmcHolderTagsStatus.Valid => JsonSerializer.Serialize(observation.Tags),
                _ => null
            };
            fields[property.Name] = normalized is null ? "raw:" + property.Value.GetRawText() : "normalized:" + normalized;
        }
        return JsonSerializer.Serialize(fields);
    }

    private static string? NormalizeAddress(string? value)
    {
        var address = TokenAddressNormalizer.NormalizeAddress(value);
        return CmcEvidenceInput.IsAddress(address) ? address : null;
    }

    private static CmcFundingGroup BuildFundingGroup(string source, CmcNormalizedHolder[] holders,
        CmcHolderEvidenceSnapshot snapshot)
    {
        var technical = snapshot.TechnicalExclusions.TryGetValue(source, out var exclusion);
        var known = snapshot.KnownServices.TryGetValue(source, out var service);
        var kind = technical ? CmcFundingSourceKind.TechnicalAddress :
            known ? CmcFundingSourceKind.KnownSharedService : CmcFundingSourceKind.Unidentified;
        var shares = holders.Select(item => item.Observations[0].SupplySharePercent).Where(value => value is not null).ToArray();
        var total = new CmcExactAmount(BigInteger.Zero, 0);
        foreach (var share in shares)
        {
            if (!CmcExactAmount.TryParseNonNegative(share, out var amount))
                throw new InvalidDataException("A normalized holder supply share is invalid.");
            total = total.Add(amount);
        }
        return new(source, kind, exclusion, service, holders.Select(item => item.WalletAddress).ToArray(),
            holders.Length, shares.Length, holders.Length - shares.Length, shares.Length == 0 ? null : total.ToString());
    }
}
