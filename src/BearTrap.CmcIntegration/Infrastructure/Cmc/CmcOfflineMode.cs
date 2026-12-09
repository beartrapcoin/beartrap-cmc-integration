using BearTrap.CmcIntegration.Infrastructure.MarketIntegrity;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace BearTrap.CmcIntegration.Infrastructure.Cmc;

public sealed class CmcOfflineException() : HttpRequestException("CMC is unavailable in Offline Mode.") { }

public sealed class CmcOfflineMode
{
    private readonly IHostEnvironment _environment;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _changes = new(1, 1);
    private readonly string? _path;
    private TaskCompletionSource? _drained;
    private int _active;
    private bool _changing;
    private bool _offline;

    public CmcOfflineMode(IHostEnvironment environment, IOptionsMonitor<MarketIntegrityOptions> options)
        : this(environment, options, null) { }

    internal CmcOfflineMode(
        IHostEnvironment environment, IOptionsMonitor<MarketIntegrityOptions> options, string? stateFilePath)
    {
        _environment = environment;
        if (!environment.IsDevelopment()) return;

        if (stateFilePath is null)
        {
            var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localData))
                throw new InvalidOperationException("The local application data directory is unavailable.");
            stateFilePath = Path.Combine(localData, "BearTrap.CmcIntegration", "cmc-offline-mode.txt");
        }
        _path = stateFilePath;
        string saved;
        try { saved = File.ReadAllText(_path).Trim(); }
        catch (FileNotFoundException)
        {
            _offline = options.CurrentValue.OfflineFixtures?.Enabled == true;
            return;
        }
        catch (DirectoryNotFoundException)
        {
            _offline = options.CurrentValue.OfflineFixtures?.Enabled == true;
            return;
        }
        if (!bool.TryParse(saved, out _offline))
            throw new InvalidDataException("The saved CMC Offline Mode state is invalid.");
    }

    public bool IsOffline
    {
        get { lock (_gate) return _environment.IsDevelopment() && _offline; }
    }

    public IDisposable BeginOperation() => Begin(allowOffline: true);

    public IDisposable BeginRequest() => Begin(allowOffline: false);

    private IDisposable Begin(bool allowOffline)
    {
        if (!_environment.IsDevelopment()) return EmptyLease.Instance;
        lock (_gate)
        {
            if (_changing || (!allowOffline && _offline))
                throw new CmcOfflineException();
            _active++;
            return new Lease(this);
        }
    }

    public async Task SetOfflineAsync(bool offline, CancellationToken ct = default)
    {
        if (!_environment.IsDevelopment())
            throw new InvalidOperationException("CMC Offline Mode is development-only.");

        await _changes.WaitAsync(ct);
        try
        {
            Task wait;
            lock (_gate)
            {
                if (_offline == offline) return;
                _changing = true;
                _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
                if (_active == 0) _drained.TrySetResult();
                wait = _drained.Task;
            }

            try
            {
                await wait.WaitAsync(ct);
                var path = _path ?? throw new InvalidOperationException("CMC Offline Mode storage is unavailable.");
                var directory = Path.GetDirectoryName(path) ?? throw new InvalidOperationException("CMC Offline Mode storage is invalid.");
                Directory.CreateDirectory(directory);
                var temporary = Path.Combine(directory, $".cmc-offline-mode-{Guid.NewGuid():N}.tmp");
                try
                {
                    await File.WriteAllTextAsync(temporary, offline.ToString(), ct);
                    File.Move(temporary, path, overwrite: true);
                }
                finally
                {
                    if (File.Exists(temporary)) File.Delete(temporary);
                }
                lock (_gate) _offline = offline;
            }
            finally
            {
                lock (_gate)
                {
                    _changing = false;
                    _drained = null;
                }
            }
        }
        finally { _changes.Release(); }
    }

    private void End()
    {
        lock (_gate)
        {
            _active--;
            if (_active == 0) _drained?.TrySetResult();
        }
    }

    private sealed class Lease(CmcOfflineMode owner) : IDisposable
    {
        private CmcOfflineMode? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.End();
    }

    private sealed class EmptyLease : IDisposable
    {
        public static readonly EmptyLease Instance = new();
        public void Dispose() { }
    }
}
