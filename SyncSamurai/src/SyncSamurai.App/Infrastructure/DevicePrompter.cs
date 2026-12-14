using System.Windows;
using SyncSamurai.Core;
using SyncSamurai.Receiver;

namespace SyncSamurai.App.Infrastructure;

/// <summary>
/// With "watch my paired devices" on: when a device that is online needs backing up, asks the user, and on "Yes" leaves
/// the request for the device to pick up. Asks about one device at a time and not again for four hours.
/// </summary>
public sealed class DevicePrompter
{
    private static readonly TimeSpan Again = TimeSpan.FromHours(4);

    private readonly AppPaths _paths;
    private readonly Action<string, string> _balloon;
    private readonly Action<string> _log;
    private readonly Dictionary<string, DateTime> _asked = new();
    private bool _asking;

    public DevicePrompter(AppPaths paths, Action<string, string> balloon, Action<string> log)
    {
        _paths = paths;
        _balloon = balloon;
        _log = log;
    }

    /// <summary>Call on the UI thread now and then.</summary>
    public void Check()
    {
        if (_asking) return;
        var cfg = ReceiverConfig.Load(_paths);
        if (!cfg.Enabled || !cfg.MonitorDevices) return;
        var now = DateTime.UtcNow;
        foreach (var device in cfg.Devices)
        {
            if (_asked.TryGetValue(device.Id, out var when) && now - when < Again) continue;
            if (DeviceMonitor.IsRequested(_paths, device.Id)) continue;
            if (DeviceMonitor.WhyBackUp(device, DeviceMonitor.Load(_paths, device.Id), cfg.OverdueAfter, now) is not { } why) continue;

            _asked[device.Id] = now;
            _asking = true;
            // After the timer tick, so the question's own message loop doesn't run inside it.
            Application.Current.Dispatcher.BeginInvoke(() =>
            {
                try
                {
                    _balloon("SyncSamurai Pro", $"{device.Name} needs backing up: {why}.");
                    var answer = ThemedBox.Show(null,
                        $"{device.Name} is online and {why}.\n\nBack it up now?\n\n(\"No\" asks again in 4 hours. To stop asking, see Preferences > Mobile & Remote Devices.)",
                        "Back up this device?", MessageBoxButton.YesNo, MessageBoxImage.Question);
                    if (answer != MessageBoxResult.Yes) return;
                    DeviceMonitor.RequestBackup(_paths, device.Id);
                    _log($"[{device.Name}] asked to back up.");
                }
                finally { _asking = false; }
            });
            return;
        }
    }
}
