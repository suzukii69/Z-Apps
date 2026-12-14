using SyncSamurai.Core;

namespace SyncSamurai.Receiver;

/// <summary>
/// Keeps the receiver running when it's switched on (and this process is the one that should host it), and stopped
/// otherwise. Call <see cref="CheckAsync"/> every few seconds; it also picks up port changes.
/// </summary>
public sealed class ReceiverSupervisor : IAsyncDisposable
{
    private readonly AppPaths _paths;
    private readonly Action<string> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ReceiverHost? _host;
    private ReceiverLock? _lock;
    private int _runningPort;
    private DateTime _nextRetry = DateTime.MinValue;

    public ReceiverSupervisor(AppPaths paths, Action<string> log)
    {
        _paths = paths;
        _log = log;
    }

    public event Action<string, string, bool>? BackupFinished;

    public bool IsRunning => _host?.IsRunning == true;
    public string? Fingerprint => _host?.Fingerprint;
    public string? LastError { get; private set; }

    /// <param name="allowed">False when another host should run it (e.g. the app while the service is running).</param>
    public async Task CheckAsync(bool allowed)
    {
        if (!await _gate.WaitAsync(0)) return;
        try
        {
            var cfg = ReceiverConfig.Load(_paths);
            bool want = allowed && cfg.Enabled;
            if (_host is not null && (!want || cfg.Port != _runningPort)) await StopCoreAsync();
            if (!want || _host is not null || DateTime.UtcNow < _nextRetry) return;

            _lock = ReceiverLock.TryAcquire(_paths);
            if (_lock is null) { LastError = "another SyncSamurai Pro (app, service or 'ssync serve') is already running the receiver"; return; }
            var host = new ReceiverHost(_paths, _log);
            host.BackupFinished += (d, s, p) => BackupFinished?.Invoke(d, s, p);
            try
            {
                await host.StartAsync();
                _host = host;
                _runningPort = host.Port;
                LastError = null;
            }
            catch (Exception ex)
            {
                LastError = ex.Message.Contains("address already in use", StringComparison.OrdinalIgnoreCase) || ex is System.Net.Sockets.SocketException
                    ? $"port {cfg.Port} is in use by another program; choose another port"
                    : ex.Message;
                _log("The backup receiver could not start: " + LastError);
                _lock.Dispose();
                _lock = null;
                _nextRetry = DateTime.UtcNow.AddMinutes(1);
                await host.DisposeAsync();
            }
        }
        finally { _gate.Release(); }
    }

    /// <summary>Stops the receiver and starts it again, so it picks up a changed certificate or device list.</summary>
    public async Task RestartAsync(bool allowed)
    {
        await _gate.WaitAsync();
        try { await StopCoreAsync(); _nextRetry = DateTime.MinValue; }
        finally { _gate.Release(); }
        await CheckAsync(allowed);
    }

    private async Task StopCoreAsync()
    {
        if (_host is { } h) { _host = null; await h.StopAsync(); }
        _lock?.Dispose();
        _lock = null;
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try { await StopCoreAsync(); }
        finally { _gate.Release(); }
    }
}
