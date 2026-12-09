using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using BearTrap.CmcIntegration.Domain;
using BearTrap.CmcIntegration.Infrastructure.Cmc;
using BearTrap.CmcIntegration.Infrastructure.MarketIntegrity;
using BearTrap.CmcIntegration.Infrastructure.Telegram;

namespace BearTrap.CmcIntegration.Infrastructure.CmcDiscovery;

public sealed record BuyingMomentumThresholds
{
    public const string SectionName = "CmcBuyingMomentum";
    public decimal MinMarketCap { get; set; } = 10_000m;
    public decimal MaxMarketCap { get; set; } = 1_000_000m;
    public decimal MinVolume5M { get; set; } = 2_000m;
    public decimal MinBuyers5M { get; set; } = 10m;
    public decimal MinBuyPressurePercent { get; set; } = 65m;
    public decimal MinPriceChangePercent { get; set; } = 3m;
    public decimal MaxPriceChangePercent { get; set; } = 30m;

    public void Validate()
    {
        if (MinMarketCap < 0 || MaxMarketCap < MinMarketCap || MinVolume5M < 0 ||
            MinBuyers5M < 0 || decimal.Truncate(MinBuyers5M) != MinBuyers5M ||
            MinBuyPressurePercent is < 0 or > 100 || MinPriceChangePercent < 0 ||
            MaxPriceChangePercent < MinPriceChangePercent)
            throw new ArgumentException("Enter valid non-negative thresholds, whole buyer counts, ordered ranges and buy pressure between 0 and 100%.");
    }
}

public sealed record BuyingMomentumNavigationMetadata(
    string Address, string Name, string Symbol, string? ImageUrl,
    string? WebUrl, string? TelegramUrl, string? TwitterUrl,
    decimal? MarketCapUsd = null, decimal? LiquidityUsd = null, DateTimeOffset? PublishedAtUtc = null);

public sealed record BuyingMomentumSignal(
    string Address, string Name, string Symbol, DateTimeOffset? CreatedAtUtc,
    decimal MarketCap, decimal Liquidity, decimal Buyers, decimal Sellers,
    decimal Volume, decimal BuyVolume, decimal SellVolume, decimal BuyPressurePercent,
    decimal PriceChangePercent, string Source, string TokenSource, int? SavedRiskScore = null,
    FlapPortalCustodyVerification? FlapCustody = null,
    BuyingMomentumNavigationMetadata? NavigationMetadata = null);

public sealed record BuyingMomentumScan(
    Guid Id, DateTimeOffset ScannedAtUtc, int ScannedCount, int UniqueTokens,
    int HttpRequests, long? Credits, int SharedRequests, long? SharedCredits,
    IReadOnlyList<BuyingMomentumSignal> Signals, IReadOnlyList<string> Warnings, FlapPortalCustodyScan Custody);

public sealed class BuyingMomentumScanner(
    IHostEnvironment environment, CmcOfflineMode offlineMode, CmcDiscoveryService discovery,
    IServiceScopeFactory scopeFactory,
    ILogger<BuyingMomentumScanner> logger, FlapPortalCustodyVerifier custodyVerifier,
    CmcPublicScanBudgetStore publicBudget, TimeProvider? timeProvider = null)
{
    public const int BnbChainId = 56;
    private static readonly TimeSpan NavigationRetention = TimeSpan.FromMinutes(10);
    private sealed record NavigationEntry(BuyingMomentumNavigationMetadata Metadata, DateTimeOffset RetainedAtUtc);
    private readonly ConcurrentDictionary<(Guid ScanId, int ChainId, string Address), NavigationEntry> _navigation = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, string> _deliveries = new(StringComparer.Ordinal);
    private BuyingMomentumScan? _latest;
    private TimeProvider Clock => timeProvider ?? TimeProvider.System;

    public bool IsBusy => _gate.CurrentCount == 0;
    public BuyingMomentumScan? Latest => Volatile.Read(ref _latest);
    public string? DeliveryStatus(string address) => _deliveries.GetValueOrDefault(address);

    public BuyingMomentumNavigationMetadata? GetNavigationMetadata(Guid scanId, string address, int chainId = BnbChainId)
    {
        if (!IsAddress(address))
            throw new ArgumentException("A valid BNB token address is required.", nameof(address));
        var now = Clock.GetUtcNow();
        RemoveExpiredNavigationMetadata(now);
        if (chainId != BnbChainId)
            return null;
        var normalized = TokenAddressNormalizer.NormalizeAddress(address);
        return _navigation.TryGetValue((scanId, chainId, normalized), out var entry) &&
            now >= entry.RetainedAtUtc ? entry.Metadata : null;
    }

    private void RemoveExpiredNavigationMetadata(DateTimeOffset now)
    {
        foreach (var entry in _navigation)
            if (now - entry.Value.RetainedAtUtc >= NavigationRetention)
                _navigation.TryRemove(entry.Key, out _);
    }

    public Task<BuyingMomentumScan> ScanAsync(BuyingMomentumThresholds thresholds, CancellationToken ct = default)
        => ScanCoreAsync(thresholds, ct, isPublic: true);

    internal Task<BuyingMomentumScan> ScanAutomaticAsync(
        BuyingMomentumThresholds thresholds,
        Func<CmcDiscoveryCategory, CmcDiscoveryQuery, CmcAcquisitionObservation, Task<CmcDiscoveryResult>> acquire,
        CancellationToken ct, CmcAutomaticScannerDiagnostics? diagnostics = null)
        => ScanCoreAsync(thresholds, ct, acquire, diagnostics);

    private async Task<BuyingMomentumScan> ScanCoreAsync(
        BuyingMomentumThresholds thresholds, CancellationToken ct,
        Func<CmcDiscoveryCategory, CmcDiscoveryQuery, CmcAcquisitionObservation, Task<CmcDiscoveryResult>>? acquire = null,
        CmcAutomaticScannerDiagnostics? diagnostics = null, bool isPublic = false)
    {
        var limits = thresholds with { };
        limits.Validate();
        if (!await _gate.WaitAsync(0, ct))
            throw new InvalidOperationException("A Buying Momentum operation is already in progress.");
        try
        {
            using var operation = offlineMode.BeginOperation();
            if (offlineMode.IsOffline) throw new CmcOfflineException();
            using var publicScan = isPublic ? await publicBudget.AcquireAsync(ct) : null;
            var pages = new List<(CmcDiscoveryCategory Source, CmcDiscoveryResult Page)>();
            var observations = new List<CmcAcquisitionObservation>();
            var warnings = new List<string>();
            var query = new CmcDiscoveryQuery
            {
                PageSize = 100,
                MinMarketCap = limits.MinMarketCap,
                MaxMarketCap = limits.MaxMarketCap,
                MinVolume5M = limits.MinVolume5M
            };
            foreach (var category in new[] { CmcDiscoveryCategory.New, CmcDiscoveryCategory.Trending })
            {
                var observation = new CmcAcquisitionObservation();
                observations.Add(observation);
                try
                {
                    // Finish shared acquisitions before releasing the scan gate, even if the UI disconnects.
                    var page = acquire is null
                        ? await discovery.GetAsync(category, query,
                            ct: CancellationToken.None, observation: observation, publicScan: publicScan)
                        : await acquire(category, query, observation);
                    if (page.IsSuccess && page.Data?.LeaderboardList is not null)
                    {
                        pages.Add((category, page));
                        if (page.RejectedTokenCount > 0)
                            diagnostics?.Rejection(category.ToString(), $"{page.RejectedTokenCount} malformed or non-BNB tokens rejected by CMC response parsing");
                        if (diagnostics is not null)
                        {
                            var invalidAddresses = page.Data.LeaderboardList.Take(100).Count(token => !IsAddress(token.Address));
                            if (invalidAddresses > 0)
                                diagnostics.Rejection(category.ToString(), $"{invalidAddresses} invalid token addresses");
                        }
                    }
                    else
                    {
                        warnings.Add($"{category}: {page.Error ?? "CMC returned no token list."}");
                        diagnostics?.Candidate($"{category}: CMC response unavailable or invalid");
                    }
                }
                catch (CmcPublicScanLimitException) { throw; }
                catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or
                    InvalidOperationException or OperationCanceledException)
                {
                    logger.LogWarning("Buying Momentum {Source} acquisition failed: {FailureType}.", category, ex.GetType().Name);
                    warnings.Add($"{category}: unavailable; request failed, was rate-limited or blocked by configuration/offline safeguards.");
                    diagnostics?.Candidate($"{category}: acquisition failed: {CmcAutomaticScannerDiagnostics.SafeException(ex)}");
                }
            }

            var now = Clock.GetUtcNow();
            var groups = pages.SelectMany(page => page.Page.Data!.LeaderboardList!.Take(100)
                    .Select(token => (Token: token, page.Source,
                        Updated: ParseTimestamp(page.Page.Data.LastUpdateTime) ?? ParseTimestamp(page.Page.Status?.Timestamp))))
                .Where(row => row.Token.PlatformId == 14 && IsAddress(row.Token.Address))
                .GroupBy(row => TokenAddressNormalizer.NormalizeAddress(row.Token.Address), StringComparer.Ordinal)
                .ToArray();
            diagnostics?.Update(c => c with
            {
                Scanned = pages.Sum(page => Math.Min(100, page.Page.Data!.LeaderboardList!.Count + page.Page.RejectedTokenCount)),
                Unique = groups.Length
            });
            var signals = new List<BuyingMomentumSignal>();
            var flapCandidates = new List<string>();
            foreach (var group in groups)
            {
                var source = group.Select(row => row.Source).Distinct().Count() == 2 ? "Both" : group.First().Source.ToString();
                var latest = group.OrderByDescending(row => row.Updated).ThenByDescending(row => row.Source).First();
                var tokenSource = ReadTokenSource(latest.Token);
                if (tokenSource is null)
                {
                    diagnostics?.Rejection(group.Key, "Missing, invalid or blank token source");
                    continue;
                }
                var selected = Evaluate(latest.Token, group.Key, source, tokenSource, limits, now, out var rejection);
                if (selected is null && rejection is not null) diagnostics?.Rejection(group.Key, rejection);
                if (selected is not null)
                {
                    signals.Add(selected);
                    if (CmcDiscoveryService.GetSource(latest.Token) == CmcTokenSource.Flap)
                        flapCandidates.Add(group.Key);
                }
            }

            var custody = await custodyVerifier.VerifyAsync(flapCandidates, CancellationToken.None);
            if (diagnostics is not null)
                foreach (var verification in custody.Verifications)
                    if (verification.Value.Status == FlapPortalCustodyStatus.PortalOnly)
                        diagnostics.Rejection(verification.Key, "Flap Portal-only custody");
            signals = signals.Select(signal => custody.Verifications.TryGetValue(signal.Address, out var verification)
                    ? signal with { FlapCustody = verification } : signal)
                .Where(signal => signal.FlapCustody?.Status != FlapPortalCustodyStatus.PortalOnly).ToList();
            if (custody.UnverifiedCount > 0)
                warnings.Add($"Flap Portal custody: {custody.UnverifiedCount} candidate(s) Unverified; not excluded by the custody filter.");

            try
            {
                await using var scoreScope = scopeFactory.CreateAsyncScope();
                var snapshots = scoreScope.ServiceProvider.GetService<ICmcSavedScores>();
                if (snapshots is null)
                {
                    logger.LogInformation("Saved scores are unavailable: no host score provider is configured.");
                    warnings.Add("Saved Risk Scores unavailable: no host provider configured.");
                }
                else
                {
                    var scores = await snapshots.GetSavedScoresAsync(signals.Select(signal => signal.Address).ToArray(), CancellationToken.None);
                    signals = signals.Select(signal => scores.TryGetValue(signal.Address, out var score)
                        ? signal with { SavedRiskScore = score } : signal).ToList();
                }
            }
            catch (Exception ex) when (ex is System.Data.Common.DbException or JsonException or InvalidDataException)
            {
                logger.LogWarning("Buying Momentum saved risk scores unavailable: {FailureType}.", ex.GetType().Name);
                warnings.Add("Saved Risk Scores could not be loaded. No additional analysis was requested.");
            }

            var usages = observations.Select(observation => observation.Usage).ToArray();
            var result = new BuyingMomentumScan(Guid.NewGuid(), now,
                pages.Sum(page => Math.Min(100, page.Page.Data!.LeaderboardList!.Count + page.Page.RejectedTokenCount)),
                groups.Length, usages.Sum(usage => usage.AttributedRequests),
                SumCredits(usages.Select(usage => usage.AttributedCredits)),
                usages.Sum(usage => usage.SharedRequests), SumCredits(usages.Select(usage => usage.SharedCredits)),
                signals.OrderByDescending(signal => signal.BuyPressurePercent)
                    .ThenByDescending(signal => signal.BuyVolume).ToArray(), warnings.ToArray(), custody);
            var retainedAt = Clock.GetUtcNow();
            RemoveExpiredNavigationMetadata(retainedAt);
            foreach (var signal in result.Signals)
                if (signal.NavigationMetadata is { } metadata)
                    _navigation[(result.Id, BnbChainId, signal.Address)] = new(metadata, retainedAt);
            if (acquire is null) Volatile.Write(ref _latest, result);
            return result;
        }
        finally { _gate.Release(); }
    }

    public async Task<CmcTelegramSendResult> SendTestAsync(
        Guid scanId, string address, ICmcAdminAccess? access, CancellationToken ct = default)
    {
        EnsureAccess(access);
        EnsureDevelopment();
        if (!await _gate.WaitAsync(0, ct))
            throw new InvalidOperationException("A Buying Momentum operation is already in progress.");
        var attempted = false;
        string? claimedAddress = null;
        try
        {
            using var operation = offlineMode.BeginOperation();
            if (offlineMode.IsOffline) throw new CmcOfflineException();
            var scan = Latest;
            if (scan is null || scan.Id != scanId ||
                Clock.GetUtcNow() - scan.ScannedAtUtc > TimeSpan.FromMinutes(5))
                throw new InvalidOperationException("This scan is no longer current. Scan again before sending a test alert.");
            var signal = scan.Signals.SingleOrDefault(signal => signal.Address == address)
                ?? throw new InvalidOperationException("The selected signal is not part of the current scan.");
            if (!_deliveries.TryAdd(signal.Address, "Sending"))
                throw new InvalidOperationException("A test alert for this token was already attempted during this application session.");
            claimedAddress = signal.Address;
            await using var scope = scopeFactory.CreateAsyncScope();
            var telegram = scope.ServiceProvider.GetRequiredService<CmcTelegramSender>();
            var message = BuildAlertMessage(scan, signal, test: true);
            var result = await telegram.SendDevelopmentTestPhotoAsync(signal.Address, message, () =>
            {
                EnsureAccess(access);
                attempted = true;
            }, ct);
            if (attempted)
                _deliveries[signal.Address] = result.Status == "sent" ? "Sent" : "Attempted - delivery not confirmed; resend blocked";
            return result;
        }
        finally
        {
            if (claimedAddress is not null)
            {
                if (!attempted) _deliveries.TryRemove(claimedAddress, out _);
                else _deliveries.TryUpdate(claimedAddress, "Attempted - delivery not confirmed; resend blocked", "Sending");
            }
            _gate.Release();
        }
    }

    public async Task<CmcRoutedTelegramResult> SendRoutedAsync(
        Guid scanId, string address, ICmcAdminAccess? access, CancellationToken ct = default)
    {
        EnsureAccess(access);
        if (!await _gate.WaitAsync(0, ct))
            throw new InvalidOperationException("A Buying Momentum operation is already in progress.");
        try
        {
            using var operation = offlineMode.BeginOperation();
            if (offlineMode.IsOffline) throw new CmcOfflineException();
            var scan = Latest;
            if (scan is null || scan.Id != scanId ||
                Clock.GetUtcNow() < scan.ScannedAtUtc ||
                Clock.GetUtcNow() - scan.ScannedAtUtc > TimeSpan.FromMinutes(5))
                throw new InvalidOperationException("This scan is no longer current. Scan again before sending.");
            var signal = scan.Signals.SingleOrDefault(signal => signal.Address == address)
                ?? throw new InvalidOperationException("The selected signal is not part of the current scan.");
            var message = BuildAlertMessage(scan, signal, test: false);
            await using var scope = scopeFactory.CreateAsyncScope();
            var telegram = scope.ServiceProvider.GetRequiredService<CmcTelegramSender>();
            return await telegram.SendCmcRoutedPhotoAsync(
                $"{scan.Id:N}:{signal.Address}", signal.Address, message, ct,
                allowSend: () => access?.IsAuthorized == true);
        }
        finally { _gate.Release(); }
    }

    internal static string BuildAlertMessage(BuyingMomentumScan scan, BuyingMomentumSignal signal, bool test)
        => FormattableString.Invariant($"""
            {(test ? "TEST ONLY - " : "")}Buying Momentum (BNB Chain)
            {signal.Address}
            5m: buy pressure {signal.BuyPressurePercent:0.00}%, volume ${signal.Volume:0.00}, buyers {signal.Buyers:0}, sellers {signal.Sellers:0}, price +{signal.PriceChangePercent:0.00}%
            Market cap ${signal.MarketCap:0.00}; liquidity ${signal.Liquidity:0.00}; source {signal.Source}
            Observed {scan.ScannedAtUtc:O}. Derived heuristic, not a CMC buy recommendation.
            """);

    private void EnsureAccess(ICmcAdminAccess? access)
    {
        if (access?.IsAuthorized != true)
            throw new InvalidOperationException("Admin authorization is required for Buying Momentum.");
    }

    private void EnsureDevelopment()
    {
        if (!environment.IsDevelopment())
            throw new InvalidOperationException("Buying Momentum is available only in Development.");
    }

    private static string? ReadTokenSource(CmcDiscoveryToken token)
    {
        if (token.AdditionalFields is null ||
            !token.AdditionalFields.TryGetValue("tsrc", out var value) ||
            value.ValueKind != JsonValueKind.String)
            return null;
        var source = value.GetString();
        return string.IsNullOrWhiteSpace(source) ? null : source;
    }

    private static BuyingMomentumSignal? Evaluate(CmcDiscoveryToken token, string address, string source, string tokenSource,
        BuyingMomentumThresholds limits, DateTimeOffset now, out string? rejection)
    {
        rejection = null;
        var stats = CmcMarketActivityMetrics.FindInterval(token, "5m");
        var cap = CmcMarketActivityMetrics.Parse(token.MarketCap);
        var liquidity = CmcMarketActivityMetrics.Parse(token.LiquidityUsd);
        var volume = CmcMarketActivityMetrics.ReadValue(stats, "vu");
        var buys = CmcMarketActivityMetrics.ReadValue(stats, "bvu");
        var sells = CmcMarketActivityMetrics.ReadValue(stats, "svu");
        var buyers = CmcMarketActivityMetrics.ReadValue(stats, "but", count: true);
        var sellers = CmcMarketActivityMetrics.ReadValue(stats, "sut", count: true);
        var change = CmcMarketActivityMetrics.ReadPriceChangePercent(stats);
        if (cap is null || liquidity is null || volume is null || buys is null || sells is null ||
            buyers is null || sellers is null || change is null)
        {
            rejection = "Missing or invalid required market metrics";
            return null;
        }
        if (buys.Value > decimal.MaxValue - sells.Value || buys.Value + sells.Value <= 0)
            rejection = "Invalid buy/sell volume denominator";
        else if (cap < limits.MinMarketCap || cap > limits.MaxMarketCap)
            rejection = "Market cap outside configured range";
        else if (volume < limits.MinVolume5M)
            rejection = "Volume below configured minimum";
        else if (buyers < limits.MinBuyers5M)
            rejection = "Buyers below configured minimum";
        else if (change < limits.MinPriceChangePercent || change > limits.MaxPriceChangePercent)
            rejection = "Price change outside configured range";
        if (rejection is not null) return null;
        var pressure = buys.Value / (buys.Value + sells.Value) * 100m;
        if (pressure < limits.MinBuyPressurePercent)
        {
            rejection = "Buy pressure below configured minimum";
            return null;
        }
        var created = ParseTimestamp(token.LaunchedAt) ?? ParseTimestamp(token.PublishedAt);
        return new(address, token.Name ?? "Unknown", token.Symbol ?? "Unknown", created <= now ? created : null,
            cap.Value, liquidity.Value, buyers.Value, sellers.Value, volume.Value, buys.Value, sells.Value,
            pressure, change.Value, source, tokenSource, NavigationMetadata: new(address,
                string.IsNullOrWhiteSpace(token.Name) ? "Unknown" : token.Name.Trim(),
                string.IsNullOrWhiteSpace(token.Symbol) ? "Unknown" : token.Symbol.Trim(), token.Logo,
                token.Website, token.Telegram, token.Twitter, cap.Value,
                liquidity.Value >= 0 ? liquidity.Value : null,
                ParseTimestamp(token.PublishedAt) is { } published && published <= now ? published : null));
    }

    private static long? SumCredits(IEnumerable<long?> credits)
    {
        var values = credits.ToArray();
        return values.Any(value => value is null) ? null : values.Sum(value => value!.Value);
    }

    private static bool IsAddress(string? address)
    {
        var value = address?.Trim();
        return value is { Length: 42 } && value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            value.AsSpan(2).ToString().All(Uri.IsHexDigit);
    }

    private static DateTimeOffset? ParseTimestamp(string? value)
    {
        if (long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var epoch) && epoch > 0)
        {
            if (epoch <= 253402300799) return DateTimeOffset.FromUnixTimeSeconds(epoch);
            if (epoch <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()) return DateTimeOffset.FromUnixTimeMilliseconds(epoch);
            return null;
        }
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed) ? parsed : null;
    }
}
