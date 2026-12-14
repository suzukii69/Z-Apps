using SyncSamurai.Core;
using SyncSamurai.Protocol;

namespace SyncSamurai.Receiver;

/// <summary>
/// The folders on this PC that paired devices are working in. A device talks in many small requests, so its claim on a
/// folder is kept from the first one until it says it has finished, or has been silent for a while (switched off,
/// out of range).
/// </summary>
public sealed class FolderLeases : IDisposable
{
    public static readonly TimeSpan Silence = TimeSpan.FromMinutes(3);

    private sealed class Lease(FolderClaim claim, string deviceId)
    {
        public FolderClaim Claim { get; } = claim;
        public string DeviceId { get; } = deviceId;
        public int Active;
        public DateTime LastUsed = DateTime.UtcNow;
        public bool Finished;
    }

    private readonly AppPaths _paths;
    private readonly Dictionary<string, Lease> _leases = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _timer;

    public FolderLeases(AppPaths paths)
    {
        _paths = paths;
        _timer = new Timer(_ => Expire(DateTime.UtcNow), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
    }

    /// <summary>Takes or renews the folder for one request; dispose when the request is over. 409 if a job has it.</summary>
    public IDisposable Use(string deviceId, string owner, string folder)
    {
        lock (_leases)
        {
            string key = deviceId + "|" + folder;
            if (!_leases.TryGetValue(key, out var lease))
            {
                // All of one device's claims are one owner: its own jobs take turns on the device already.
                var claim = FolderClaim.TryAcquire(FolderGuard.LockDir(_paths), "device:" + deviceId, owner, new[] { folder }, out var inUse)
                            ?? throw new ReceiverException(409, $"'{inUse!.Owner}' is using {inUse.Folder} on the PC; it will be tried again later.");
                _leases[key] = lease = new Lease(claim, deviceId);
            }
            lease.Active++;
            lease.Finished = false;
            return new Request(this, lease);
        }
    }

    /// <summary>The device is done with this folder: let go as soon as its requests have ended.</summary>
    public void Finish(string deviceId, string folder)
    {
        lock (_leases)
        {
            if (_leases.TryGetValue(deviceId + "|" + folder, out var lease)) lease.Finished = true;
            Sweep(DateTime.UtcNow);
        }
    }

    public void Expire(DateTime nowUtc)
    {
        lock (_leases) Sweep(nowUtc);
    }

    private void Sweep(DateTime nowUtc)
    {
        foreach (var (key, lease) in _leases.ToList())
            if (lease.Active == 0 && (lease.Finished || nowUtc - lease.LastUsed > Silence))
            {
                lease.Claim.Dispose();
                _leases.Remove(key);
            }
    }

    private sealed class Request(FolderLeases owner, Lease lease) : IDisposable
    {
        private bool _ended;

        public void Dispose()
        {
            lock (owner._leases)
            {
                if (_ended) return;
                _ended = true;
                lease.Active--;
                lease.LastUsed = DateTime.UtcNow;
                owner.Sweep(DateTime.UtcNow);
            }
        }
    }

    public void Dispose()
    {
        _timer.Dispose();
        lock (_leases)
        {
            foreach (var lease in _leases.Values) lease.Claim.Dispose();
            _leases.Clear();
        }
    }
}
