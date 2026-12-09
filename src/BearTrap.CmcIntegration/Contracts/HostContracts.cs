using BearTrap.CmcIntegration.Infrastructure.CmcDiscovery;

namespace BearTrap.CmcIntegration.Contracts;

public interface ICmcAdminAccess
{
    bool IsAuthorized { get; }
}

public interface ICmcSavedScores
{
    Task<IReadOnlyDictionary<string, int>> GetSavedScoresAsync(
        IReadOnlyCollection<string> addresses, CancellationToken ct);
}

public interface ICmcAutomaticAnalysis
{
    Task AnalyzeAsync(BuyingMomentumScan scan, BuyingMomentumSignal signal, CancellationToken ct);
}

public sealed record CmcAlertContent(
    string TokenAddress, DateTimeOffset AnalyzedAtUtc, bool IsEligible, byte[] ImageBytes,
    string CaptionSuffix);

public interface ICmcAlertContentProvider
{
    Task<CmcAlertContent?> GetAsync(string tokenAddress, CancellationToken ct);
}

public interface ICmcCustodyRpc
{
    // Implementations must record each physical attempt using RpcRequestBudget.RecordAttempt().
    Task<long> GetBlockNumberAsync(CancellationToken ct);
    Task<string?> CallAsync(string address, string data, string blockTag, CancellationToken ct);
}

public sealed class CmcCustodyOptions
{
    public const string SectionName = "CmcCustody";
    public string PortalAddress { get; set; } = string.Empty;
}

public sealed class CmcAutomaticOptions
{
    public const string SectionName = "CmcAutomaticScanner";
    public bool Enabled { get; set; }
    public int IntervalMinutes { get; set; } = 5;
}
