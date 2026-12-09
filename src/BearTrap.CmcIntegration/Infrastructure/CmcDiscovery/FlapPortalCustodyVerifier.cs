using System.Globalization;
using System.Numerics;
using System.Text.Json;
using BearTrap.CmcIntegration.Infrastructure.MarketIntegrity;
using BearTrap.CmcIntegration.Infrastructure.Rpc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace BearTrap.CmcIntegration.Infrastructure.CmcDiscovery;

public enum FlapPortalCustodyStatus { Unverified, NotPortalOnly, PortalOnly }

public sealed record FlapPortalCustodyVerification(
    FlapPortalCustodyStatus Status, long? BlockNumber = null,
    DateTimeOffset? ObservedAtUtc = null, string? Reason = null);

public sealed record FlapPortalCustodyScan(
    IReadOnlyDictionary<string, FlapPortalCustodyVerification> Verifications, int CacheHits, int RpcRequests)
{
    public int ExcludedCount => Verifications.Values.Count(value => value.Status == FlapPortalCustodyStatus.PortalOnly);
    public int UnverifiedCount => Verifications.Values.Count(value => value.Status == FlapPortalCustodyStatus.Unverified);
}

public sealed class FlapPortalCustodyVerifier(
    IServiceScopeFactory scopeFactory, IMemoryCache cache,
    ILogger<FlapPortalCustodyVerifier> logger, IOptionsMonitor<CmcCustodyOptions> options,
    TimeProvider? timeProvider = null)
{
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(60);
    private TimeProvider Clock => timeProvider ?? TimeProvider.System;

    public async Task<FlapPortalCustodyScan> VerifyAsync(IReadOnlyList<string> addresses, CancellationToken ct)
    {
        var results = new Dictionary<string, FlapPortalCustodyVerification>(StringComparer.Ordinal);
        var budget = new RpcRequestBudget(21);
        using var budgetScope = budget.BeginScope();
        await using var scope = scopeFactory.CreateAsyncScope();
        ICmcCustodyRpc? rpc = null;
        long? block = null;
        DateTimeOffset? observedAt = null;
        var blockAttempted = false;
        var candidates = 0;
        var hits = 0;
        foreach (var address in addresses.Distinct(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var key = new CacheKey(address);
            if (cache.TryGetValue(key, out CustodyEvidence? cached) && cached is not null &&
                IsFresh(cached.ObservedAtUtc) && IsValid(cached.Balance, cached.Supply))
            {
                hits++;
                results[address] = Verified(cached);
                continue;
            }

            if (candidates >= 10 || budget.Remaining < (blockAttempted ? 2 : 3))
            {
                results[address] = new(FlapPortalCustodyStatus.Unverified, Reason: "Scan verification limit reached.");
                continue;
            }
            candidates++;

            try
            {
                var portal = CmcEvidenceInput.Address("bsc", options.CurrentValue.PortalAddress);
                var balanceCall = "0x70a08231" + portal[2..].PadLeft(64, '0');
                rpc ??= scope.ServiceProvider.GetRequiredService<ICmcCustodyRpc>();
                if (!blockAttempted)
                {
                    blockAttempted = true;
                    var number = await rpc.GetBlockNumberAsync(ct);
                    if (number <= 0)
                        throw new InvalidOperationException("Invalid RPC block number.");
                    block = number;
                    observedAt = Clock.GetUtcNow();
                }
                if (block is null || observedAt is null)
                {
                    results[address] = new(FlapPortalCustodyStatus.Unverified, Reason: "Shared RPC block unavailable.");
                    continue;
                }
                if (!IsFresh(observedAt.Value))
                {
                    results[address] = new(FlapPortalCustodyStatus.Unverified, Reason: "Shared RPC observation expired.");
                    continue;
                }

                var blockTag = "0x" + block.Value.ToString("x", CultureInfo.InvariantCulture);
                var balanceRaw = await rpc.CallAsync(address, balanceCall, blockTag, ct);
                var supplyRaw = await rpc.CallAsync(address, "0x18160ddd", blockTag, ct);
                if (!TryReadUInt256(balanceRaw, out var balance) || !TryReadUInt256(supplyRaw, out var supply) ||
                    !IsValid(balance, supply))
                {
                    logger.LogWarning("Buying Momentum Flap custody response was invalid for {TokenAddress}.", address);
                    results[address] = new(FlapPortalCustodyStatus.Unverified, block, observedAt,
                        "Invalid Portal balance or total supply.");
                    continue;
                }
                if (!IsFresh(observedAt.Value))
                {
                    results[address] = new(FlapPortalCustodyStatus.Unverified, block, observedAt,
                        "Shared RPC observation expired.");
                    continue;
                }

                var evidence = new CustodyEvidence(balance, supply, block.Value, observedAt.Value);
                cache.Set(key, evidence, CacheLifetime);
                results[address] = Verified(evidence);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or
                InvalidOperationException or ArgumentException or FormatException or OverflowException or NotSupportedException or OperationCanceledException)
            {
                logger.LogWarning("Buying Momentum Flap custody verification failed for {TokenAddress}: {FailureType}.",
                    address, ex.GetType().Name);
                results[address] = new(FlapPortalCustodyStatus.Unverified, block, observedAt,
                    "RPC verification failed or is unavailable.");
            }
        }
        return new(results, hits, budget.Requests);
    }

    private bool IsFresh(DateTimeOffset observedAt)
    {
        var age = Clock.GetUtcNow() - observedAt;
        return age >= TimeSpan.Zero && age < CacheLifetime;
    }

    private static bool IsValid(BigInteger balance, BigInteger supply) =>
        supply > 0 && balance >= 0 && balance <= supply;

    private static FlapPortalCustodyVerification Verified(CustodyEvidence evidence) =>
        new(evidence.Balance == evidence.Supply ? FlapPortalCustodyStatus.PortalOnly : FlapPortalCustodyStatus.NotPortalOnly,
            evidence.BlockNumber, evidence.ObservedAtUtc);

    private static bool TryReadUInt256(string? raw, out BigInteger value)
    {
        value = default;
        return raw is { Length: 66 } && raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            raw.AsSpan(2).ToString().All(Uri.IsHexDigit) &&
            BigInteger.TryParse("0" + raw[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
    }

    private sealed record CacheKey(string Address);
    private sealed record CustodyEvidence(BigInteger Balance, BigInteger Supply, long BlockNumber, DateTimeOffset ObservedAtUtc);
}
