using Microsoft.Extensions.Options;

namespace BearTrap.CmcIntegration.Infrastructure.Cmc;

public sealed class CmcRequestRateLimitException(DateTimeOffset retryAtUtc)
    : InvalidOperationException($"CMC request limit reached. Try again at {retryAtUtc:O}.")
{
    public DateTimeOffset RetryAtUtc { get; } = retryAtUtc;
}

public sealed class CmcRequestRateLimiter(
    IOptionsMonitor<CmcApiOptions> options,
    TimeProvider? timeProvider = null)
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(60);
    private readonly object _gate = new();
    private readonly Queue<long> _requests = new();
    private TimeProvider Clock => timeProvider ?? TimeProvider.System;

    public void Acquire(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var limit = options.CurrentValue.RequestsPerMinute;
        if (limit <= 0)
            throw new OptionsValidationException(Options.DefaultName, typeof(CmcApiOptions),
                ["CMC RequestsPerMinute must be positive."]);
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            var now = Clock.GetTimestamp();
            while (_requests.Count > 0 && Clock.GetElapsedTime(_requests.Peek(), now) >= Window)
                _requests.Dequeue();
            if (_requests.Count >= limit)
            {
                var release = _requests.ElementAt(_requests.Count - limit);
                throw new CmcRequestRateLimitException(
                    Clock.GetUtcNow() + Window - Clock.GetElapsedTime(release, now));
            }
            _requests.Enqueue(now);
        }
    }
}
