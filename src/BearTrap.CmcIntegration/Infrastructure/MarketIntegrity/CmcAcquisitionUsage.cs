using System.Net.Sockets;

namespace BearTrap.CmcIntegration.Infrastructure.MarketIntegrity;

public enum CmcEvidenceSource { Unavailable, LiveApi, Cache, Mixed, OfflineFixture }

public sealed record CmcAcquisitionUsage(
    CmcEvidenceSource Source, bool SharedInFlight, int AttributedRequests, long? AttributedCredits,
    int SharedRequests, long? SharedCredits);

public sealed class CmcAcquisitionObservation
{
    public bool CaptureRawResponse { get; set; }
    public CmcAcquisitionUsage Usage { get; internal set; } =
        new(CmcEvidenceSource.Unavailable, false, 0, 0, 0, 0);
}

internal sealed class CmcRequestUsageTracker
{
    internal static bool IsConfirmedPreRequestDnsFailure(HttpRequestException exception)
        => exception.HttpRequestError == HttpRequestError.NameResolutionError &&
            exception.StatusCode is null &&
            exception.InnerException is SocketException
            {
                SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or
                    SocketError.TryAgain or SocketError.NoRecovery
            };

    private readonly object _gate = new();
    private int _started;
    private int _completed;
    private long _credits;
    private bool _unknown;

    public void Start()
    {
        lock (_gate) _started++;
    }

    public void Complete(int? credits)
    {
        lock (_gate)
        {
            _completed++;
            if (credits is >= 0) _credits = checked(_credits + credits.Value);
            else _unknown = true;
        }
    }

    public (int Requests, long? Credits) Snapshot()
    {
        lock (_gate)
            return (_started, _unknown || _started != _completed ? null : _credits);
    }
}
