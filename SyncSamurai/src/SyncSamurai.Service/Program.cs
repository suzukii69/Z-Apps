using System.ServiceProcess;
using SyncSamurai.Core;
using SyncSamurai.Core.Automation;
using SyncSamurai.Service;

// SyncSamuraiService.exe
//   (no command)                  started by Windows as the service
//   run [--data-dir X]            run in this console until Ctrl+C (for testing)
//   install --data-dir X --account A --password-file F    (elevated; started by the app)
//   uninstall                     (elevated)
//   status [--data-dir X]

string? dataDir = Arg("--data-dir");
var paths = dataDir is null ? AppPaths.Default() : new AppPaths(dataDir);
string command = args.Where((a, i) => !a.StartsWith("--") && (i == 0 || !args[i - 1].StartsWith("--"))).FirstOrDefault() ?? "";
ServiceInstaller.ResultFile = Arg("--result-file");

try
{
    switch (command.ToLowerInvariant())
    {
        case "":
            if (Environment.UserInteractive)
            {
                Console.WriteLine("This is the SyncSamurai Pro background service. Install it from SyncSamurai Pro's Settings, " +
                                  "or try it here with: SyncSamuraiService run");
                return 64;
            }
            ServiceBase.Run(new SyncService(paths));
            return 0;

        case "run":
        {
            if (ServiceStatus.IsRunning(paths))
            {
                Console.Error.WriteLine("The service is already running for this data folder.");
                return 1;
            }
            using var host = new SyncHost(paths, line => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {line}"));
            var done = new ManualResetEventSlim();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.Set(); };
            host.Start();
            Console.WriteLine("Running. Press Ctrl+C to stop.");
            done.Wait();
            host.Stop();
            return 0;
        }

        case "install":
        {
            string account = Arg("--account") ?? throw new ArgumentException("--account is required");
            string pwFile = Arg("--password-file") ?? throw new ArgumentException("--password-file is required");
            if (dataDir is null) throw new ArgumentException("--data-dir is required");
            string password = ServiceInstaller.ReadPasswordFile(pwFile);
            ServiceInstaller.Install(account, password, paths.DataDir);
            Console.WriteLine("Installed and started.");
            return 0;
        }

        case "uninstall":
            ServiceInstaller.Uninstall();
            Console.WriteLine("Removed.");
            return 0;

        case "status":
            Console.WriteLine($"Installed: {ServiceInstaller.IsInstalled()}");
            Console.WriteLine($"Running for {paths.DataDir}: {ServiceStatus.IsRunning(paths)}");
            return 0;

        default:
            Console.Error.WriteLine($"Unknown command '{command}'.");
            return 64;
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine("Error: " + ex.Message);
    ServiceInstaller.ReportError(ex.Message);
    return 1;
}

string? Arg(string name)
{
    int i = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

internal sealed class SyncService : ServiceBase
{
    private readonly AppPaths _paths;
    private SyncHost? _host;

    public SyncService(AppPaths paths)
    {
        _paths = paths;
        ServiceName = ServiceStatus.ServiceName;
        CanShutdown = true;
        CanStop = true;
    }

    protected override void OnStart(string[] args)
    {
        _host = new SyncHost(_paths, Log);
        _host.Start();
    }

    protected override void OnStop() => _host?.Stop();
    protected override void OnShutdown() => _host?.Stop();

    private void Log(string line)
    {
        try
        {
            string dir = Path.Combine(_paths.LogsDir, "_service");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, $"{DateTime.Now:yyyy-MM}.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}");
        }
        catch { /* never let logging stop the service */ }
    }
}
