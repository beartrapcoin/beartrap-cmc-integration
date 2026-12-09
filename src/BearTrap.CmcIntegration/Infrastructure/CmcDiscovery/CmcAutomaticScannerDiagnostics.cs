using BearTrap.CmcIntegration.Infrastructure.MarketIntegrity;

namespace BearTrap.CmcIntegration.Infrastructure.CmcDiscovery;

public sealed record CmcAutomaticCycle(
    DateTimeOffset StartedAtUtc, DateTimeOffset NextScanUtc, DateTimeOffset? CompletedAtUtc,
    string Status, int? Scanned, int? Unique, int? Qualified,
    long? CycleCredits, long? DailyCredits, string BudgetDay,
    IReadOnlyList<string> Rejections, IReadOnlyList<string> Candidates);

public sealed record CmcAutomaticDiagnosticsSnapshot(
    long Version, string Status, IReadOnlyList<CmcAutomaticCycle> Cycles,
    CmcAutomaticBudgetStatus? Budget = null, DateTimeOffset? LastEnableRequestUtc = null);

public sealed class CmcAutomaticScannerDiagnostics
{
    private readonly object _gate = new();
    private readonly List<CmcAutomaticCycle> _cycles = [];
    private string _status = "Not observed";
    private long _version;
    private CmcAutomaticBudgetStatus? _budget;
    private DateTimeOffset? _lastEnableRequestUtc;

    public CmcAutomaticDiagnosticsSnapshot Snapshot()
    {
        lock (_gate) return new(_version, _status, _cycles.ToArray(), _budget, _lastEnableRequestUtc);
    }

    internal void RequestImmediateScan(DateTimeOffset requestedAt)
    {
        lock (_gate)
        {
            _lastEnableRequestUtc = requestedAt;
            if (_budget is not null)
                _budget = _budget with { NextScanUnix = Math.Min(_budget.NextScanUnix, requestedAt.ToUnixTimeSeconds()) };
            _version++;
        }
    }

    internal void ObserveBudget(CmcAutomaticBudgetStatus budget)
    {
        lock (_gate)
        {
            if (_budget == budget) return;
            _budget = budget;
            _version++;
        }
    }

    internal void Status(string status)
    {
        lock (_gate)
        {
            if (_status == status) return;
            _status = status;
            _version++;
        }
    }

    internal void Begin(DateTimeOffset started, TimeSpan interval, string day)
    {
        lock (_gate)
        {
            _cycles.Insert(0, new(started, started.Add(interval), null, "Scanning",
                null, null, null, 0, null, day, [], []));
            if (_cycles.Count > 12) _cycles.RemoveAt(12);
            _status = "Scanning";
            _version++;
        }
    }

    internal void Update(Func<CmcAutomaticCycle, CmcAutomaticCycle> update)
    {
        lock (_gate)
        {
            if (_cycles.Count == 0) return;
            _cycles[0] = update(_cycles[0]);
            _version++;
        }
    }

    internal void Rejection(string address, string reason)
        => Update(c => c with { Rejections = c.Rejections.Append($"{address}: {reason}").ToArray() });

    internal void Candidate(string text)
        => Update(c => c with { Candidates = c.Candidates.Append(text).ToArray() });

    internal void Complete(DateTimeOffset now, string status)
    {
        lock (_gate)
        {
            if (_cycles.Count == 0) return;
            _cycles[0] = _cycles[0] with { CompletedAtUtc = now, Status = status };
            _status = status;
            _version++;
        }
    }

    internal static string SafeException(Exception exception)
    {
        if (exception is HttpRequestException dns && CmcRequestUsageTracker.IsConfirmedPreRequestDnsFailure(dns))
            return "Confirmed pre-request DNS resolution failure.";
        if (exception is InvalidOperationException && exception.Message is
            "No host alert content provider is configured." or
            "Eligible host analysis and nonempty alert content are required." or
            "The photo caption exceeds 1024 characters.")
            return exception.Message;
        if (exception is HttpRequestException { StatusCode: not null } http)
            return $"HttpRequestException (HTTP {(int)http.StatusCode.Value})";
        if (exception is Microsoft.Data.Sqlite.SqliteException sqlite)
            return $"SQLite error {sqlite.SqliteErrorCode} (extended {sqlite.SqliteExtendedErrorCode})";
        return exception switch
        {
            HttpRequestException transport => $"HttpRequestException ({transport.HttpRequestError})",
            IOException => "IOException",
            InvalidOperationException => "InvalidOperationException",
            System.Text.Json.JsonException => "JsonException",
            System.Data.Common.DbException => "Database error",
            OperationCanceledException => "Operation cancelled or timed out; remote completion is not established.",
            _ => "Unexpected application error"
        };
    }
}
