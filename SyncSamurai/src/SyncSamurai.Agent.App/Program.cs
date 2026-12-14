using Avalonia;

namespace SyncSamurai.AgentApp;

/// <summary>
/// SyncSamurai Pro - Sync Backup Agent: the window and tray icon.
///   (no argument)   open the window
///   --background    what runs at sign-in: tray icon only
///   --settings      open the window with Settings showing
///   --demo FILE     (testing) draw the window with made-up progress and save a picture of it
/// Only one runs per account; starting it again just brings its window forward.
/// </summary>
internal static class Program
{
    internal static bool Background;
    internal static string? Demo;
    internal static bool ShowSettings;

    internal static string ShowFile => Path.Combine(AgentLink.Folder, "app.show");

    [STAThread]
    public static int Main(string[] args)
    {
        Background = args.Contains("--background");
        ShowSettings = args.Contains("--settings");
        int demo = Array.IndexOf(args, "--demo");
        if (demo >= 0 && demo + 1 < args.Length) Demo = args[demo + 1];

        using var one = new Mutex(true, @"Local\SyncSamuraiAgentTray" + Environment.GetEnvironmentVariable("SSAGENT_INSTANCE"), out bool first);
        if (!first)
        {
            if (!Background)
            {
                Directory.CreateDirectory(AgentLink.Folder);
                File.WriteAllText(ShowFile, "show");
            }
            return 0;
        }
        return AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
    }
}
