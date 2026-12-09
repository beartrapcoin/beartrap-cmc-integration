using BearTrap.CmcIntegration.Infrastructure.Telegram;

namespace BearTrap.CmcIntegration.Infrastructure.CmcDiscovery;

public sealed class HostCandidateProcessor : ICmcAutomaticCandidateProcessor
{
    public bool IsAvailable(IServiceProvider services) =>
        services.GetService<ICmcAutomaticAnalysis>() is not null &&
        services.GetService<ICmcAlertContentProvider>() is not null;

    public async Task ProcessAsync(IServiceProvider services, CmcTelegramSender telegram,
        BuyingMomentumScan scan, BuyingMomentumSignal signal, CancellationToken ct,
        CmcAutomaticScannerDiagnostics? diagnostics = null, Func<bool>? allowSend = null)
    {
        await services.GetRequiredService<ICmcAutomaticAnalysis>().AnalyzeAsync(scan, signal, ct);
        ct.ThrowIfCancellationRequested();
        var result = await telegram.SendCmcRoutedPhotoAsync(
            $"{signal.Address}:{scan.Id:N}", signal.Address,
            BuyingMomentumScanner.BuildAlertMessage(scan, signal, test: false), ct,
            source: "cmc-auto", allowSend: allowSend,
            onDestinationResult: diagnostics is null ? null :
                result => diagnostics.Candidate($"{signal.Address}: delivery: {result}"));
        diagnostics?.Candidate($"{signal.Address}: delivery: {string.Join("; ", result.Destinations)}");
    }
}
