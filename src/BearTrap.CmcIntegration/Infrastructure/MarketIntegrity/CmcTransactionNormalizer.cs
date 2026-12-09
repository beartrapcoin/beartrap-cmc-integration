using System.Globalization;
using System.Numerics;
using System.Text.Json;

namespace BearTrap.CmcIntegration.Infrastructure.MarketIntegrity;

public sealed class CmcTransactionNormalizer
{
    private const string NativeBnb = "0xeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";
    private const string WrappedBnb = "0xbb4cdb9cbd36b01bd1cbaebf2de08d9173bc095c";
    private const string Version = "1";

    public CmcTransactionNormalizationResult Normalize(CmcEvidence<CmcSwap> evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(evidence.Metadata);
        ArgumentNullException.ThrowIfNull(evidence.Items);
        var metadata = evidence.Metadata;
        var token = CmcEvidenceInput.Address(metadata.Platform, metadata.TokenAddress);
        var errors = new List<string>(metadata.ValidationErrors);
        var paginationReliable = ValidatePagination(metadata, evidence.Items.Count, errors);
        var observations = new List<CmcNormalizedObservation>(evidence.Items.Count);
        var hashes = new string?[evidence.Items.Count];
        var identities = new Dictionary<string, (int Index, string Serialized)>(StringComparer.Ordinal);
        var conflictedIdentities = new HashSet<string>(StringComparer.Ordinal);

        for (var index = 0; index < evidence.Items.Count; index++)
        {
            var swap = evidence.Items[index];
            var observation = Parse(index, swap, token, out var hash);
            hashes[index] = hash;
            if (observation.EventIdentity is { } identity)
            {
                var serialized = JsonSerializer.Serialize(swap);
                if (identities.TryGetValue(identity, out var previous))
                {
                    if (serialized == previous.Serialized)
                        observation = observation with { DuplicateOfEvidenceIndex = previous.Index };
                    else
                        conflictedIdentities.Add(identity);
                }
                else
                    identities.Add(identity, (index, serialized));
            }
            observations.Add(observation);
        }

        if (observations.Any(item => item.TimestampUtc is null) ||
            observations.Zip(observations.Skip(1), (first, second) =>
                first.TimestampUtc < second.TimestampUtc).Any(outOfOrder => outOfOrder))
        {
            errors.Add("Transaction timestamps are invalid or not in newest-first order; sample boundaries are uncertain.");
            paginationReliable = false;
        }
        var unattributed = observations.Where(item => hashes[item.EvidenceIndex] is null).ToArray();
        var firstTime = observations.Count == 0 ? null : observations[0].TimestampUtc;
        var lastTime = observations.Count == 0 ? null : observations[^1].TimestampUtc;
        var unknownBoundary = observations.Count > 0 && (firstTime is null || lastTime is null);
        if (unknownBoundary)
            errors.Add("A sample boundary has an invalid timestamp; transaction boundary coverage is unknown.");

        var transactions = observations
            .Where(item => hashes[item.EvidenceIndex] is not null)
            .GroupBy(item => hashes[item.EvidenceIndex]!, StringComparer.Ordinal)
            .Select(group =>
            {
                var items = group.ToArray();
                var incomplete = !paginationReliable || unknownBoundary ||
                    items.Any(item => item.EvidenceIndex == 0 || item.EvidenceIndex == observations.Count - 1 ||
                        item.TimestampUtc == firstTime || item.TimestampUtc == lastTime);
                return BuildGroup(group.Key, items, incomplete, conflictedIdentities);
            })
            .ToArray();
        return new(Version, metadata, transactions, unattributed, errors);
    }

    private static CmcNormalizedObservation Parse(int index, CmcSwap? swap, string token, out string? hash)
    {
        hash = null;
        var errors = new List<string>();
        if (swap is null)
            return new(index, null, null, null, null, null, null, null, null, null, ["Swap is null."]);

        if (IsHex(swap.TransactionHash, 66))
            hash = swap.TransactionHash!.ToLowerInvariant();
        else
            errors.Add("Invalid transaction hash.");

        string? identity = null;
        if (swap.LogId is { Length: > 0 and <= 128 } log &&
            BigInteger.TryParse(log, NumberStyles.None, CultureInfo.InvariantCulture, out var logIndex) && logIndex >= 0)
        {
            if (hash is not null)
                identity = $"bsc:{hash}:{logIndex.ToString(CultureInfo.InvariantCulture)}";
        }
        else
            errors.Add("Invalid log identity.");

        DateTimeOffset? timestamp = null;
        if (long.TryParse(swap.Timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var milliseconds) &&
            milliseconds is >= 100_000_000_000 and <= 253_402_300_799_999)
            timestamp = DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
        else
            errors.Add("Invalid millisecond timestamp.");

        CmcTradeDirection? direction = swap.Type switch
        {
            "buy" => CmcTradeDirection.Buy,
            "sell" => CmcTradeDirection.Sell,
            _ => null
        };
        if (direction is null) errors.Add("Unsupported or missing trade direction.");
        var maker = CmcEvidenceInput.IsAddress(swap.Maker) ? swap.Maker!.ToLowerInvariant() : null;
        if (maker is null) errors.Add("Invalid maker address.");
        if (!string.Equals(swap.Token0Address, token, StringComparison.OrdinalIgnoreCase) ||
            !CmcEvidenceInput.IsAddress(swap.Token1Address) ||
            string.Equals(swap.Token1Address, token, StringComparison.OrdinalIgnoreCase))
            errors.Add("Requested token is not the validated base token with a distinct quote asset.");

        var tokenAmount = CmcExactAmount.TryParse(swap.Amount0, out var a0) ? a0.ToString() : null;
        var quoteAmount = CmcExactAmount.TryParse(swap.Amount1, out var a1) ? a1.ToString() : null;
        var usd = CmcExactAmount.TryParse(swap.ValueUsd, out var value) ? value.ToString() : null;
        if (tokenAmount is null) errors.Add("Invalid token amount.");
        if (quoteAmount is null) errors.Add("Invalid quote amount.");
        if (usd is null) errors.Add("Invalid USD value.");
        return new(index, swap, identity, null, timestamp, direction, maker, tokenAmount, quoteAmount, usd, errors);
    }

    private static CmcNormalizedTransaction BuildGroup(
        string hash, CmcNormalizedObservation[] all, bool incomplete, HashSet<string> conflicted)
    {
        var issues = new List<string>();
        if (incomplete) issues.Add("The transaction may extend beyond the observed sample or unreliable pagination.");
        var hasConflict = all.Any(item => item.EventIdentity is not null && conflicted.Contains(item.EventIdentity));
        if (hasConflict) issues.Add("Conflicting provider records share an event identity.");
        if (all.Any(item => item.ValidationErrors.Count > 0)) issues.Add("One or more events failed validation.");
        if (all.Any(item => item.EventIdentity is null))
            issues.Add("Some event identities are invalid; the unique-event count is a lower bound.");

        var unique = all.Where(item => item.DuplicateOfEvidenceIndex is null).ToArray();
        var uniqueCount = all.Where(item => item.EventIdentity is not null)
            .Select(item => item.EventIdentity).Distinct(StringComparer.Ordinal).Count();
        var valid = !hasConflict && all.All(item => item.ValidationErrors.Count == 0);
        CmcTransactionGroupKind kind;
        if (!valid)
            kind = CmcTransactionGroupKind.Ambiguous;
        else if (unique.Length == 1)
            kind = CmcTransactionGroupKind.SingleSwap;
        else if (unique.Select(item => item.Direction).Distinct().Count() > 1)
            kind = CmcTransactionGroupKind.MixedDirection;
        else if (IsProbableSplit(unique))
            kind = CmcTransactionGroupKind.ProbableSplitRoute;
        else
            kind = CmcTransactionGroupKind.Ambiguous;

        if (kind == CmcTransactionGroupKind.Ambiguous)
            issues.Add("The observed events cannot be attributed to a single economic trade.");
        if (kind == CmcTransactionGroupKind.MixedDirection)
            issues.Add("The transaction contains both buy and sell events.");

        var reportedUsd = !hasConflict && unique.All(item => item.EventIdentity is not null && item.ReportedUsd is not null)
            ? Sum(unique.Select(item => item.Original!.ValueUsd)) : null;
        string? economicUsd = null;
        string? tokenAmount = null;
        string? quoteAmount = null;
        if (!incomplete && kind is CmcTransactionGroupKind.SingleSwap or CmcTransactionGroupKind.ProbableSplitRoute)
        {
            economicUsd = reportedUsd;
            tokenAmount = Sum(unique.Select(item => item.Original!.Amount0));
            quoteAmount = Sum(unique.Select(item => item.Original!.Amount1));
            issues.Add("Economic volume and route interpretation are estimates, not verified execution.");
        }
        return new(hash, kind, all, uniqueCount, incomplete,
            !incomplete && kind == CmcTransactionGroupKind.SingleSwap, reportedUsd, economicUsd,
            tokenAmount, quoteAmount, issues);
    }

    private static bool IsProbableSplit(CmcNormalizedObservation[] rows)
    {
        if (rows.Select(item => item.Maker).Distinct(StringComparer.Ordinal).Count() != 1 ||
            rows.Select(item => item.TimestampUtc).Distinct().Count() != 1 ||
            rows.Select(item => QuoteKey(item.Original!.Token1Address!)).Distinct(StringComparer.Ordinal).Count() != 1)
            return false;
        var venues = rows.Select(item => item.Original!.ExchangeId).ToArray();
        return venues.All(venue => venue is > 0) && venues.Distinct().Count() == rows.Length;
    }

    private static string QuoteKey(string address)
    {
        var normalized = address.ToLowerInvariant();
        return normalized is NativeBnb or WrappedBnb ? "bnb" : normalized;
    }

    private static string? Sum(IEnumerable<JsonElement?> values)
    {
        CmcExactAmount? sum = null;
        foreach (var value in values)
        {
            if (!CmcExactAmount.TryParse(value, out var amount)) return null;
            sum = sum is null ? amount : sum.Value.Add(amount);
        }
        return sum?.ToString();
    }

    private static bool ValidatePagination(CmcEvidenceMetadata metadata, int count, List<string> errors)
    {
        var cursors = metadata.Pages.Select(page => page.NextCursor)
            .Where(cursor => !string.IsNullOrWhiteSpace(cursor)).ToArray();
        if (metadata.Pages.Count == 0 || metadata.ReturnedCount != count ||
            metadata.RequestedCount < count ||
            metadata.Pages.Any(page => page.ReturnedCount is < 0 or > 100 ||
                (page.ReturnedCount == 0 && !string.IsNullOrWhiteSpace(page.NextCursor))) ||
            metadata.Pages.Sum(page => (long)page.ReturnedCount) != count ||
            metadata.Pages.Take(metadata.Pages.Count - 1).Any(page => string.IsNullOrWhiteSpace(page.NextCursor)) ||
            cursors.Distinct(StringComparer.Ordinal).Count() != cursors.Length ||
            !string.Equals(metadata.NextCursor, metadata.Pages.LastOrDefault()?.NextCursor, StringComparison.Ordinal) ||
            (metadata.Completeness == "CursorExhausted" && !string.IsNullOrWhiteSpace(metadata.NextCursor)) ||
            (metadata.Completeness is "RequestedLimitReached" or "PageLimitReached" &&
                string.IsNullOrWhiteSpace(metadata.NextCursor)) ||
            (metadata.Completeness == "RequestedLimitReached" && metadata.RequestedCount != count) ||
            metadata.Completeness is not ("CursorExhausted" or "RequestedLimitReached" or "PageLimitReached"))
        {
            errors.Add("Pagination metadata is missing, inconsistent, or indicates invalid pagination.");
            return false;
        }
        return true;
    }

    private static bool IsHex(string? value, int length) =>
        value?.Length == length && value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
        value.AsSpan(2).ToString().All(Uri.IsHexDigit);
}
