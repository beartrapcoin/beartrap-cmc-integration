using BearTrap.CmcIntegration.Infrastructure.Cmc;
using Microsoft.Extensions.Options;

namespace BearTrap.CmcIntegration.Infrastructure.MarketIntegrity;

public sealed record CmcUsageBudget(DateOnly UtcDay, int Limit, long? Used, long? Remaining);
public sealed record CmcAnalysisUsage(CmcAcquisitionUsage Acquisition, TimeSpan Duration,
    CmcAcquisitionUsage? HolderAcquisition = null, CmcAcquisitionUsage? ActivityAcquisition = null)
{
    public CmcAcquisitionUsage Total
    {
        get
        {
            var acquisitions = new[] { Acquisition, HolderAcquisition, ActivityAcquisition }
                .Where(value => value is not null).Select(value => value!).ToArray();
            if (acquisitions.Length == 1) return acquisitions[0];
            var sources = acquisitions.Select(value => value.Source)
                .Where(source => source != CmcEvidenceSource.Unavailable).Distinct().ToArray();
            var source = sources.Length switch
            {
                0 => CmcEvidenceSource.Unavailable,
                1 => sources[0],
                _ => CmcEvidenceSource.Mixed
            };
            return new(source, acquisitions.Any(value => value.SharedInFlight),
                checked(acquisitions.Sum(value => value.AttributedRequests)),
                Sum(acquisitions.Select(value => value.AttributedCredits)),
                checked(acquisitions.Sum(value => value.SharedRequests)),
                Sum(acquisitions.Select(value => value.SharedCredits)));
        }
    }

    private static long? Sum(IEnumerable<long?> values)
    {
        var total = 0L;
        foreach (var value in values)
        {
            if (value is null) return null;
            total = checked(total + value.Value);
        }
        return total;
    }
}

public sealed class CmcUsageBudgetService(
    CmcBudgetCoordinator budget, IOptionsMonitor<MarketIntegrityOptions> options,
    IOptionsMonitor<CmcApiOptions> apiOptions)
{
    public async Task<CmcUsageBudget> GetSnapshotAsync(CancellationToken ct = default)
    {
        var key = CmcEvidenceInput.Key(apiOptions);
        var snapshot = await budget.GetSnapshotAsync(key, ct);
        if (CmcEvidenceInput.Key(apiOptions) != key)
            throw new InvalidOperationException("CMC credential changed while reading the budget.");
        var limit = MarketIntegrityOptionsValidator.GetValidated(options).DailyCreditLimit;
        return new(snapshot.UtcDay, limit, snapshot.UsageUnknown ? null : snapshot.CreditsUsed,
            snapshot.UsageUnknown ? null : Math.Max(0L, (long)limit - snapshot.CreditsUsed));
    }
}
