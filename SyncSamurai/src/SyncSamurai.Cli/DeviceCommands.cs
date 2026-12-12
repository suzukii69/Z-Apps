using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using SyncSamurai.Core;
using SyncSamurai.Protocol;
using SyncSamurai.Receiver;

namespace SyncSamurai.Cli;

/// <summary>"ssync serve" (run the backup receiver) and "ssync devices ..." (pairing and the device list).</summary>
internal static class DeviceCommands
{
    public static int Serve(Args args, AppPaths paths)
    {
        int? port = args.Option("--port") is { } p ? int.Parse(p) : null;
        args.EnsureAllUsed();
        using var claim = ReceiverLock.TryAcquire(paths);
        if (claim is null)
        {
            Console.Error.WriteLine("The backup receiver is already running for this data folder (in the app or the service).");
            return 1;
        }
        var host = new ReceiverHost(paths, line => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {line}"));
        host.StartAsync(port).GetAwaiter().GetResult();
        PrintAddresses(host.Port, host.Fingerprint);
        Console.WriteLine("Running. Press Ctrl+C to stop.");
        var done = new ManualResetEventSlim();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.Set(); };
        done.Wait();
        host.StopAsync().GetAwaiter().GetResult();
        return 0;
    }

    public static int Devices(Args args, AppPaths paths)
    {
        string sub = args.Next() ?? "list";
        switch (sub)
        {
            case "list":
            {
                args.EnsureAllUsed();
                var cfg = ReceiverConfig.Load(paths);
                Console.WriteLine($"Receiver: {(cfg.Enabled ? "on" : "off")}, port {cfg.Port}, backups in {cfg.BackupRoot}");
                if (cfg.Devices.Count == 0) { Console.WriteLine("No devices paired yet. Use 'ssync devices pair'."); return 0; }
                foreach (var d in cfg.Devices)
                {
                    Console.WriteLine($"- {d.Name} ({d.Platform}, agent {d.AgentVersion})  folder: {d.Folder}");
                    Console.WriteLine($"    last seen {Ago(d.LastSeenUtc)}, last backup {Ago(d.LastBackupUtc)}{(d.LastResult.Length > 0 ? ": " + d.LastResult : "")}");
                    if (d.Resources.Count > 0) Console.WriteLine($"    backs up: {string.Join(", ", d.Resources)}");
                }
                return 0;
            }
            case "pair":
            {
                args.EnsureAllUsed();
                string code = ReceiverConfig.StartPairing(paths);
                var cfg = ReceiverConfig.Load(paths);
                string fp = Api.Fingerprint(ReceiverCertificate.LoadOrCreate(paths).RawData);
                Console.WriteLine($"Pairing code: {code[..3]} {code[3..]}   (valid for {ReceiverConfig.PairingLifetime.TotalMinutes:N0} minutes, one device)");
                PrintAddresses(cfg.Port, fp);
                if (!cfg.Enabled) Console.WriteLine("Note: the receiver is off. Turn it on in the app (Device backups) or run 'ssync serve'.");
                return 0;
            }
            case "remove":
            {
                string name = args.Next() ?? throw new UsageException("Usage: ssync devices remove <name>");
                args.EnsureAllUsed();
                bool removed = false;
                ReceiverConfig.Update(paths, c => removed = c.Devices.RemoveAll(d => d.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) > 0);
                Console.WriteLine(removed ? $"Removed '{name}'. Its backup files stay on disk; the device can no longer upload." : $"No device called '{name}'.");
                return removed ? 0 : 1;
            }
            case "config":
            {
                bool? enable = args.Flag("--on") ? true : args.Flag("--off") ? false : null;
                string? root = args.Option("--folder");
                string? port = args.Option("--port");
                string? keep = args.Option("--keep-days");
                args.EnsureAllUsed();
                var cfg = ReceiverConfig.Update(paths, c =>
                {
                    if (enable is { } e) c.Enabled = e;
                    if (root is not null) c.BackupRoot = Path.GetFullPath(root);
                    if (port is not null) c.Port = int.Parse(port);
                    if (keep is not null) c.KeepDays = int.Parse(keep);
                });
                Console.WriteLine($"Receiver: {(cfg.Enabled ? "on" : "off")}, port {cfg.Port}, backups in {cfg.BackupRoot}, old versions kept {cfg.KeepDays} days");
                return 0;
            }
            default:
                throw new UsageException("Usage: ssync devices list | pair | remove <name> | config [--on|--off] [--folder F] [--port N] [--keep-days N]");
        }
    }

    private static string Ago(DateTime? utc) => utc is { } t ? $"{t.ToLocalTime():yyyy-MM-dd HH:mm}" : "never";

    private static void PrintAddresses(int port, string fingerprint)
    {
        Console.WriteLine("On the device, enter this PC's address:");
        Console.WriteLine($"    {Environment.MachineName}:{port}");
        foreach (var ip in LocalAddresses()) Console.WriteLine($"    {ip}:{port}");
        Console.WriteLine($"and check that it shows this certificate: {Api.ShortFingerprint(fingerprint)}");
    }

    /// <summary>The PC's LAN IPv4 addresses (skips loopback and virtual adapters that are down).</summary>
    public static IEnumerable<string> LocalAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is not NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a) && !a.ToString().StartsWith("169.254."))
            .Select(a => a.ToString())
            .Distinct();
}
