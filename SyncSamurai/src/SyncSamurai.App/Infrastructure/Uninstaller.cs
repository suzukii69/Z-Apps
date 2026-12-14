using System.Diagnostics;
using System.IO;
using System.Windows;

namespace SyncSamurai.App.Infrastructure;

/// <summary>
/// "Uninstall SyncSamurai Pro…" (Settings and Preferences): with the user's OK, SyncSamurai stops its jobs, closes, and opens
/// Windows' uninstaller for it. The uninstaller then asks whether to keep or delete the jobs, settings and logs.
/// </summary>
public static class Uninstaller
{
    /// <summary>Set when the app should open the uninstaller as it exits (see App.OnExit).</summary>
    public static string? RunOnExit { get; private set; }

    /// <summary>The uninstaller Setup put next to the program, or null for a copy that wasn't installed with Setup.</summary>
    public static string? Find()
    {
        try
        {
            return Directory.GetFiles(AppContext.BaseDirectory, "unins*.exe")
                .Where(f => File.Exists(Path.ChangeExtension(f, ".dat")))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch { return null; }
    }

    public static void Start(Window? owner, bool jobsRunning)
    {
        owner ??= Application.Current.MainWindow;
        string? exe = Find();
        if (exe is null)
        {
            ThemedBox.Show(owner, "This copy of SyncSamurai Pro wasn't installed with Setup, so there is nothing to uninstall. " +
                                   "You can simply delete its folder.", "Uninstall SyncSamurai Pro", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        string msg =
            "SyncSamurai Pro will close and Windows' uninstaller for it will open.\n\n" +
            (jobsRunning ? "A sync is running right now: it will be stopped first. Files already copied are kept.\n\n" : "") +
            "The uninstaller will ask whether to keep or delete your jobs, settings and logs. " +
            "Your own files are never deleted: not the folders your jobs sync, not their backups and saved versions, " +
            "and not your device backups.\n\nNothing is removed until you confirm in the uninstaller.\n\nContinue?";
        if (ThemedBox.Show(owner, msg, "Uninstall SyncSamurai Pro", MessageBoxButton.YesNo, MessageBoxImage.Question,
                MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        RunOnExit = exe;
        if (Application.Current.MainWindow is MainWindow main) main.ExitForUpdate();
        else Application.Current.Shutdown();
    }

    /// <summary>Called as the app exits: opens the uninstaller (from outside the program folder, so it can be removed).</summary>
    public static void LaunchIfRequested()
    {
        if (RunOnExit is null) return;
        try
        {
            Process.Start(new ProcessStartInfo(RunOnExit, "/FROMAPP")
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetTempPath(),
            });
        }
        catch (Exception ex)
        {
            ThemedBox.Show("The uninstaller couldn't be started:\n\n" + ex.Message +
                            "\n\nYou can uninstall SyncSamurai Pro from Windows Settings → Apps → Installed apps.",
                "Uninstall SyncSamurai Pro", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
