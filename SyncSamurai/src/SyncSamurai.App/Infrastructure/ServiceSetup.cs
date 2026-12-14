using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using Microsoft.Win32;
using SyncSamurai.App.Views;
using SyncSamurai.Core;
using SyncSamurai.Core.Automation;

namespace SyncSamurai.App.Infrastructure;

/// <summary>
/// "Start SyncSamurai Pro with Windows, before anyone signs in": installs or removes the background service. A window can't
/// be shown before sign-in, so the service is what runs the automatic jobs and device backups then. Used by Settings and
/// by the quick setup guide.
/// </summary>
public static class ServiceSetup
{
    public const string Title = "Start before sign-in";

    private static string ServiceExe => Path.Combine(AppContext.BaseDirectory, "SyncSamuraiService.exe");

    public static bool Available => File.Exists(ServiceExe);

    public static bool IsInstalled()
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{ServiceStatus.ServiceName}");
        return key is not null;
    }

    public static string Describe(AppPaths paths)
    {
        if (!Available) return "The service program wasn't found next to SyncSamurai Pro, so this can't be turned on from this copy.";
        var status = ServiceStatus.Read(paths);
        return ServiceStatus.IsRunning(paths) ? $"On: running as {status?.Account}, since {status?.StartedUtc.ToLocalTime():g}. Automatic jobs run there."
            : IsInstalled() ? "On, but not running for this data folder right now. Automatic jobs run from this window while it's open."
            : "Off. Automatic jobs run only while SyncSamurai Pro is open (or in the tray).";
    }

    /// <summary>Asks for the Windows password and administrator approval. True when the service is installed.</summary>
    public static bool Install(Window owner, AppPaths paths)
    {
        string account = $@"{Environment.UserDomainName}\{Environment.UserName}";
        var mapped = MappedDriveJobs(paths);
        if (mapped.Count > 0 && ThemedBox.Show(owner,
                "These jobs use mapped network drive letters, which can't be seen before sign-in:\n\n" + string.Join("\n", mapped) +
                "\n\nChange them to the full network path (like \\\\NAS\\Share\\Folder). Turn this on anyway?",
                Title, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return false;

        string? password = PasswordPrompt.Ask(owner, Title,
            $"Before anyone signs in, SyncSamurai Pro runs as you ({account}), so it can reach the same folders and NAS shares you can.\n\n" +
            "Enter your Windows password. Windows keeps it for the service; SyncSamurai Pro doesn't store it.");
        if (password is null) return false;
        if (!CheckPassword(account, password))
        {
            ThemedBox.Show(owner, "Windows didn't accept that password. If you sign in with a PIN, enter your account password " +
                                   "(for a Microsoft account, its online password).", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        string handOff = ServiceStatus.WritePasswordHandOff(password);
        try
        {
            return RunElevated(owner, ["install", "--data-dir", paths.DataDir, "--account", account, "--password-file", handOff],
                "SyncSamurai Pro will now start with Windows, before anyone signs in.");
        }
        finally { try { File.Delete(handOff); } catch { } }
    }

    public static bool Remove(Window owner)
    {
        if (ThemedBox.Show(owner, "Stop starting SyncSamurai Pro before sign-in? Automatic jobs will then run only while SyncSamurai Pro is open.",
                Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return false;
        return RunElevated(owner, ["uninstall"], "SyncSamurai Pro no longer starts before sign-in.");
    }

    private static bool RunElevated(Window owner, string[] args, string done)
    {
        string resultFile = Path.Combine(Path.GetTempPath(), $"ss-svc-result-{Guid.NewGuid():N}.txt");
        try
        {
            var psi = new ProcessStartInfo(ServiceExe) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
            foreach (var a in args) psi.ArgumentList.Add(a);
            psi.ArgumentList.Add("--result-file");
            psi.ArgumentList.Add(resultFile);
            using var p = Process.Start(psi)!;
            owner.Cursor = System.Windows.Input.Cursors.Wait;
            p.WaitForExit(120_000);
            if (p.HasExited && p.ExitCode == 0)
            {
                ThemedBox.Show(owner, done, Title, MessageBoxButton.OK, MessageBoxImage.Information);
                return true;
            }
            string why = File.Exists(resultFile) ? File.ReadAllText(resultFile) : "it didn't finish in time";
            ThemedBox.Show(owner, "That didn't work: " + why, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return false; // the user said No to the administrator prompt
        }
        finally
        {
            owner.Cursor = null;
            try { File.Delete(resultFile); } catch { }
        }
    }

    private static List<string> MappedDriveJobs(AppPaths paths)
    {
        var list = new List<string>();
        foreach (var job in new JobStore(paths).List())
            foreach (var path in new[] { job.LeftPath, job.RightPath })
            {
                if (path.StartsWith(@"\\")) continue;
                try
                {
                    if (new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network) list.Add($"{job.Name}: {path}");
                }
                catch { /* not a drive path */ }
            }
        return list;
    }

    private static bool CheckPassword(string account, string password)
    {
        int slash = account.IndexOf('\\');
        string domain = slash > 0 ? account[..slash] : Environment.MachineName;
        string user = slash > 0 ? account[(slash + 1)..] : account;
        if (!LogonUser(user, domain, password, 3 /* network */, 0, out IntPtr token)) return false;
        CloseHandle(token);
        return true;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LogonUser(string user, string domain, string password, int type, int provider, out IntPtr token);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr h);
}
