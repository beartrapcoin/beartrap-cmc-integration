namespace BearTrap.CmcIntegration.Infrastructure.Rpc;

public sealed class RpcRequestBudget(int maximumRequests)
{
    private static readonly AsyncLocal<RpcRequestBudget?> Current = new();
    private readonly int _maximumRequests = maximumRequests >= 0
        ? maximumRequests : throw new ArgumentOutOfRangeException(nameof(maximumRequests));
    private int _requests;

    public int Requests => Volatile.Read(ref _requests);
    public int Remaining => Math.Max(0, _maximumRequests - Requests);

    public IDisposable BeginScope()
    {
        var previous = Current.Value;
        Current.Value = this;
        return new Scope(previous);
    }

    public static void RecordAttempt()
    {
        var budget = Current.Value;
        if (budget is null) return;
        var current = budget.Requests;
        while (current < budget._maximumRequests)
        {
            var observed = Interlocked.CompareExchange(ref budget._requests, current + 1, current);
            if (observed == current) return;
            current = observed;
        }
        throw new RpcRequestBudgetExceededException();
    }

    private sealed class Scope(RpcRequestBudget? previous) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            Current.Value = previous;
            _disposed = true;
        }
    }
}

public sealed class RpcRequestBudgetExceededException()
    : InvalidOperationException("The physical RPC request budget is exhausted.");
