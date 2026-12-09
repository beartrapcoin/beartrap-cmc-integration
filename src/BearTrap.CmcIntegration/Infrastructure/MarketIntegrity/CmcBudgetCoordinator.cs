using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace BearTrap.CmcIntegration.Infrastructure.MarketIntegrity;

public sealed record CmcBudgetSnapshot(DateOnly UtcDay, long CreditsUsed, bool UsageUnknown, DateTimeOffset? RetryAtUtc);

public sealed class CmcBudgetCoordinator(
    IOptionsMonitor<MarketIntegrityOptions> options,
    TimeProvider? timeProvider = null)
{
    private readonly ConcurrentDictionary<string, State> _states = new();
    private TimeProvider Clock => timeProvider ?? TimeProvider.System;

    internal static string Fingerprint(string key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    public async Task<Lease> AcquireAsync(string apiKey, CancellationToken ct)
    {
        var state = _states.GetOrAdd(Fingerprint(apiKey), _ => new State());
        await state.Gate.WaitAsync(ct);
        try
        {
            var now = Clock.GetUtcNow();
            ResetDay(state, now);
            if (state.RetryAtUtc > now)
                throw new InvalidOperationException($"CMC credential is cooling down until {state.RetryAtUtc:O}.");
            if (state.UsageUnknown)
                throw new InvalidOperationException("CMC credit usage is unknown after an incomplete response; acquisition is blocked until the next UTC day.");
            if (state.CreditsUsed >= MarketIntegrityOptionsValidator.GetValidated(options).DailyCreditLimit)
                throw new InvalidOperationException("The Market Integrity daily CMC credit limit has been reached.");
            return new Lease(this, state);
        }
        catch
        {
            state.Gate.Release();
            throw;
        }
    }

    public async Task<CmcBudgetSnapshot> GetSnapshotAsync(string apiKey, CancellationToken ct = default)
    {
        var state = _states.GetOrAdd(Fingerprint(apiKey), _ => new State());
        await state.Gate.WaitAsync(ct);
        try
        {
            ResetDay(state, Clock.GetUtcNow());
            return new(state.Day, state.CreditsUsed, state.UsageUnknown, state.RetryAtUtc);
        }
        finally { state.Gate.Release(); }
    }

    private static void ResetDay(State state, DateTimeOffset now)
    {
        var day = DateOnly.FromDateTime(now.UtcDateTime);
        if (state.Day == day) return;
        state.Day = day;
        state.CreditsUsed = 0;
        state.UsageUnknown = false;
    }

    internal sealed class State
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public DateOnly Day;
        public long CreditsUsed;
        public bool UsageUnknown;
        public DateTimeOffset? RetryAtUtc;
    }

    public sealed class Lease : IDisposable
    {
        private readonly CmcBudgetCoordinator _owner;
        private readonly State _state;
        private bool _started;
        private bool _recorded;
        private bool _disposed;

        internal Lease(CmcBudgetCoordinator owner, State state) { _owner = owner; _state = state; }
        internal void MarkStarted() => _started = true;

        internal void SetCooldown(DateTimeOffset retryAtUtc)
        {
            if (_state.RetryAtUtc is null || retryAtUtc > _state.RetryAtUtc)
                _state.RetryAtUtc = retryAtUtc;
        }

        internal void RecordCredits(int? credits)
        {
            ResetDay(_state, _owner.Clock.GetUtcNow());
            if (credits is >= 0)
                _state.CreditsUsed = checked(_state.CreditsUsed + credits.Value);
            else
                _state.UsageUnknown = true;
            _recorded = true;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_started && !_recorded) RecordCredits(null);
            _state.Gate.Release();
        }
    }
}
