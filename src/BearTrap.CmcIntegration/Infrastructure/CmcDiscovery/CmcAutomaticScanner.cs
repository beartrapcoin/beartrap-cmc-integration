using BearTrap.CmcIntegration.Infrastructure.MarketIntegrity;
using BearTrap.CmcIntegration.Infrastructure.Rpc;
using BearTrap.CmcIntegration.Infrastructure.Telegram;
using Microsoft.Extensions.Options;

namespace BearTrap.CmcIntegration.Infrastructure.CmcDiscovery;

public sealed record CmcAutomaticScannerSettings(bool Enabled, int IntervalMinutes)
{
    public static CmcAutomaticScannerSettings Load(IOptionsMonitor<CmcAutomaticOptions> options)
    {
        var current = options.CurrentValue;
        if (current.IntervalMinutes is < 1 or > 1440)
            throw new InvalidOperationException("CMC automatic scanner configuration is invalid.");
        return new(current.Enabled, current.IntervalMinutes);
    }
}

public sealed class CmcAutomaticScanner(
    IServiceScopeFactory scopes, BuyingMomentumScanner scanner, CmcDiscoveryService discovery,
    IOptionsMonitor<CmcAutomaticOptions> options,
    IOptionsMonitor<BuyingMomentumThresholds> thresholds,
    CmcAutomaticScanBudgetStore budget, ICmcAutomaticCandidateProcessor candidateProcessor,
    ILogger<CmcAutomaticScanner> logger, TimeProvider? timeProvider = null,
    CmcAutomaticScannerDiagnostics? diagnostics = null)
{
    private const int MaxCandidateAnalyses = 3;
    private const int MaxAnalysisRpcRequests = 60;
    private static readonly TimeSpan HolderAndAnalysisTimeout = TimeSpan.FromSeconds(60);
    private TimeProvider Clock => timeProvider ?? TimeProvider.System;

    public async Task RunOnceAsync(CancellationToken ct)
    {
        var started = Clock.GetUtcNow();
        if (diagnostics is not null)
            diagnostics.ObserveBudget(await budget.GetStatusAsync(started, ct));
        var settings = CmcAutomaticScannerSettings.Load(options);
        if (!settings.Enabled)
        {
            diagnostics?.Status("Disabled");
            return;
        }
        await using var scope = scopes.CreateAsyncScope();
        if (!candidateProcessor.IsAvailable(scope.ServiceProvider))
        {
            diagnostics?.Status("Automatic analysis and alert content require host providers.");
            logger.LogWarning("CMC automatic scanning is blocked: host analysis or alert content provider missing.");
            return;
        }
        var telegram = scope.ServiceProvider.GetRequiredService<CmcTelegramSender>();
        bool IsAllowed() => CmcAutomaticScannerSettings.Load(options).Enabled && telegram.HasCmcDestination();
        var destinationBlock = telegram.GetCmcDestinationBlockReason();
        if (destinationBlock is not null)
        {
            diagnostics?.Status(destinationBlock);
            return;
        }

        var interval = TimeSpan.FromMinutes(settings.IntervalMinutes);
        var (lease, blockReason) = await budget.TryAcquireWithReasonAsync(started, interval, ct);
        if (lease is null)
        {
            if (diagnostics is not null)
                diagnostics.ObserveBudget(await budget.GetStatusAsync(Clock.GetUtcNow(), ct));
            diagnostics?.Status(blockReason ?? throw new InvalidOperationException("The scan acquisition did not provide a blocking reason."));
            logger.LogInformation("CMC automatic scan skipped: {Reason}", blockReason);
            return;
        }
        diagnostics?.Begin(started, interval, lease.UtcDay);
        var outcome = "Completed";
        var requestErrorRecorded = false;
        try
        {
            async Task<CmcDiscoveryResult> Acquire(
                CmcDiscoveryCategory category, CmcDiscoveryQuery query, CmcAcquisitionObservation observation)
            {
                if (ct.IsCancellationRequested)
                    throw new CmcAutomaticScanStoppedException("CMC automatic scanning was cancelled.");
                if (!IsAllowed())
                    throw new CmcAutomaticScanStoppedException("CMC automatic scanning was disabled.");
                var startedAt = Clock.GetUtcNow();
                if (startedAt.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) != lease.UtcDay)
                    throw new CmcAutomaticScanStoppedException("The UTC budget day changed during the scan.");
                await budget.BeginRequestAsync(lease, startedAt, ct);
                string? requestError = null;
                try
                {
                    if (diagnostics is not null)
                        diagnostics.ObserveBudget(await budget.GetStatusAsync(Clock.GetUtcNow(), ct));
                    if (ct.IsCancellationRequested)
                        throw new CmcAutomaticScanStoppedException("CMC automatic scanning was cancelled.");
                    if (Clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) != lease.UtcDay)
                        throw new CmcAutomaticScanStoppedException("The UTC budget day changed before the request.");
                    var result = await discovery.GetAsync(category, query,
                        ct: CancellationToken.None, observation: observation);
                    if (ct.IsCancellationRequested)
                        throw new CmcAutomaticScanStoppedException("CMC automatic scanning was cancelled.");
                    if (!result.IsSuccess)
                        requestError = $"{category}: CMC response was unsuccessful or invalid (HTTP {(int)result.HttpStatus}).";
                    return result;
                }
                catch (Exception ex)
                {
                    requestError = $"{category}: {CmcAutomaticScannerDiagnostics.SafeException(ex)}";
                    if (ex is HttpRequestException dns && CmcRequestUsageTracker.IsConfirmedPreRequestDnsFailure(dns))
                    {
                        requestError = $"{category}: DNS resolution failed before the CMC request; zero credits charged.";
                        throw new CmcAutomaticScanStoppedException("CMC DNS resolution failed before the request; zero credits charged. Waiting for the next scheduled scan.");
                    }
                    throw;
                }
                finally
                {
                    var usage = observation.Usage;
                    long? credits = usage.AttributedCredits is null || usage.SharedCredits is null
                        ? null : checked(usage.AttributedCredits.Value + usage.SharedCredits.Value);
                    var requestCrossedUtcDay =
                        Clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) != lease.UtcDay &&
                        usage.AttributedRequests + usage.SharedRequests > 0;
                    var used = await budget.CompleteRequestAsync(lease, credits, CancellationToken.None,
                        requestError, Clock.GetUtcNow());
                    requestErrorRecorded |= requestError is not null || credits is null;
                    if (diagnostics is not null)
                        diagnostics.ObserveBudget(await budget.GetStatusAsync(Clock.GetUtcNow(), CancellationToken.None));
                    diagnostics?.Update(c => c with
                    {
                        CycleCredits = c.CycleCredits.HasValue && credits.HasValue
                            ? c.CycleCredits.Value + credits.Value : null,
                        DailyCredits = used
                    });
                    if (requestCrossedUtcDay)
                        throw new CmcAutomaticScanStoppedException("A CMC request crossed the UTC budget day.");
                    if (used is null || used >= CmcAutomaticScanBudgetStore.DailyCreditLimit)
                        throw new CmcAutomaticScanStoppedException(
                            used is null ? "CMC credit usage is unknown." : "The CMC automatic daily credit budget was reached.");
                }
            }

            var scan = await scanner.ScanAutomaticAsync(thresholds.CurrentValue, Acquire, ct, diagnostics);
            diagnostics?.Update(c => c with
            {
                Scanned = scan.ScannedCount, Unique = scan.UniqueTokens, Qualified = scan.Signals.Count
            });
            if (scan.Warnings.Count > 0)
                diagnostics?.Candidate($"Discovery or custody warnings: {scan.Warnings.Count}; see server logs for details");
            var deliveryStore = scope.ServiceProvider.GetRequiredService<ScannerTelegramDeliveryStore>();
            var rpcBudget = new RpcRequestBudget(MaxAnalysisRpcRequests);
            using var rpcScope = rpcBudget.BeginScope();
            var attempted = 0;
            for (var index = 0; index < scan.Signals.Count; index++)
            {
                var signal = scan.Signals[index];
                ct.ThrowIfCancellationRequested();
                if (!IsAllowed())
                    break;
                if (await deliveryStore.HasRecentAutomaticCmcDeliveryAsync(signal.Address,
                    DateTimeOffset.UtcNow.AddMinutes(-60), ct))
                {
                    diagnostics?.Rejection(signal.Address, "Global 60-minute sent/uncertain cooldown");
                    continue;
                }
                if (attempted++ >= MaxCandidateAnalyses)
                {
                    diagnostics?.Rejection(signal.Address, "Per-scan analysis limit reached");
                    if (diagnostics is not null)
                        foreach (var remaining in scan.Signals.Skip(index + 1))
                            diagnostics.Rejection(remaining.Address, "Not evaluated after per-scan analysis limit");
                    break;
                }
                diagnostics?.Candidate($"{signal.Name} ({signal.Address}): analysis started");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(HolderAndAnalysisTimeout);
                try
                {
                    await candidateProcessor.ProcessAsync(scope.ServiceProvider, telegram, scan, signal, timeout.Token, diagnostics, IsAllowed);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning("CMC automatic analysis timed out for {TokenAddress}.", signal.Address);
                    diagnostics?.Candidate($"{signal.Address}: analysis timed out after 60 seconds");
                    await budget.RecordErrorAsync(lease, Clock.GetUtcNow(),
                        $"{signal.Address}: analysis timed out after 60 seconds.", CancellationToken.None);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or
                    InvalidOperationException or System.Text.Json.JsonException or System.Data.Common.DbException)
                {
                    logger.LogWarning("CMC automatic candidate {TokenAddress} was skipped: {FailureType}.",
                        signal.Address, ex.GetType().Name);
                    diagnostics?.Candidate($"{signal.Address}: candidate failed: {CmcAutomaticScannerDiagnostics.SafeException(ex)}");
                    await budget.RecordErrorAsync(lease, Clock.GetUtcNow(),
                        $"{signal.Address}: candidate failed: {CmcAutomaticScannerDiagnostics.SafeException(ex)}", CancellationToken.None);
                }
            }
        }
        catch (Exception ex)
        {
            outcome = ex is CmcAutomaticScanStoppedException
                ? ex.Message : $"Failed: {CmcAutomaticScannerDiagnostics.SafeException(ex)}";
            if (!requestErrorRecorded || ex is not CmcAutomaticScanStoppedException)
                await budget.RecordErrorAsync(lease, Clock.GetUtcNow(), outcome, CancellationToken.None);
            throw;
        }
        finally
        {
            try { await budget.ReleaseAsync(lease, CancellationToken.None); }
            catch (Exception ex)
            {
                outcome = $"Budget lease release failed: {CmcAutomaticScannerDiagnostics.SafeException(ex)}";
                throw;
            }
            finally
            {
                diagnostics?.Complete(Clock.GetUtcNow(), outcome);
                if (diagnostics is not null)
                    diagnostics.ObserveBudget(await budget.GetStatusAsync(Clock.GetUtcNow(), CancellationToken.None));
            }
        }
    }

}

public interface ICmcAutomaticCandidateProcessor
{
    bool IsAvailable(IServiceProvider services);
    Task ProcessAsync(IServiceProvider services, CmcTelegramSender telegram,
        BuyingMomentumScan scan, BuyingMomentumSignal signal, CancellationToken ct,
        CmcAutomaticScannerDiagnostics? diagnostics = null, Func<bool>? allowSend = null);
}

public sealed class CmcAutomaticScanStoppedException(string message) : Exception(message);

public sealed class CmcAutomaticScannerHostedService(
    CmcAutomaticScanner scanner, CmcAutomaticScannerDiagnostics diagnostics,
    CmcAutomaticScanBudgetStore budget,
    ILogger<CmcAutomaticScannerHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        var nextTick = timer.WaitForNextTickAsync(stoppingToken).AsTask();
        var enabled = budget.WaitForEnableAsync(stoppingToken);
        do
        {
            try { await scanner.RunOnceAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (CmcAutomaticScanStoppedException ex)
            {
                logger.LogWarning("CMC automatic scan stopped: {Reason}", ex.Message);
                diagnostics.Status(ex.Message);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "CMC automatic scan failed.");
                diagnostics.Status($"Failed: {CmcAutomaticScannerDiagnostics.SafeException(ex)}");
            }
            await Task.WhenAny(nextTick, enabled);
            if (nextTick.IsCompleted)
            {
                if (!await nextTick) break;
                nextTick = timer.WaitForNextTickAsync(stoppingToken).AsTask();
            }
            if (enabled.IsCompleted)
            {
                await enabled;
                enabled = budget.WaitForEnableAsync(stoppingToken);
            }
        } while (!stoppingToken.IsCancellationRequested);
    }
}
