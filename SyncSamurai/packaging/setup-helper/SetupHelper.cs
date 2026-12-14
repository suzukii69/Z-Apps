// ssupdate.exe: used by SyncSamurai's Setup and uninstaller (packaging\SyncSamurai.iss).
// Built by tools\Build-Dist.ps1 with the .NET Framework compiler, so it runs on any Windows 10/11 without .NET 8.
//
//   ssupdate status <install folder>
//       Exit code is a set of flags:  1 = SyncSamurai is open      2 = it is running a job
//                                     4 = ssync (command line) is running   8 = the service is running a job
//                                    16 = the service is running
//       It also prints one line per finding, for the setup log.
//   ssupdate stop <install folder> [seconds]
//       Asks every SyncSamurai to stop its jobs and close (v1.1 and later listen for this), waits, and ends whatever
//       from that folder is still running after the wait (v1.0 can't be asked). Exit code 0 when nothing is left.
//   ssupdate waitservice [seconds]
//       Waits for the SyncSamurai service to reach "stopped". Exit code 0 if it did (or isn't installed).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

internal static class SetupHelper
{
    private const string BusyName = @"Local\SyncSamurai.JobsRunning";
    private const string QuitName = @"Local\SyncSamurai.QuitForUpdate";
    private const string ServiceName = "SyncSamuraiService";
    private static readonly string[] Programs = { "SyncSamurai.exe", "ssync.exe" };

    private static int Main(string[] args)
    {
        try
        {
            string cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            switch (cmd)
            {
                case "status": return Status(Folder(args));
                case "stop": return Stop(Folder(args), args.Length > 2 ? int.Parse(args[2]) : 60);
                case "waitservice": return WaitService(args.Length > 1 ? int.Parse(args[1]) : 60);
                default:
                    Console.WriteLine("Usage: ssupdate status <folder> | stop <folder> [seconds] | waitservice [seconds]");
                    return 64;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("ssupdate: " + ex.Message);
            return 255;
        }
    }

    private static string Folder(string[] args)
    {
        if (args.Length < 2) throw new ArgumentException("the install folder is missing");
        return Path.GetFullPath(args[1]).TrimEnd('\\') + "\\";
    }

    private static int Status(string folder)
    {
        int flags = 0;
        foreach (var p in Running(folder))
        {
            string name = Path.GetFileName(p.Value);
            if (name.Equals("SyncSamurai.exe", StringComparison.OrdinalIgnoreCase)) flags |= 1;
            else flags |= 4;
            Console.WriteLine("running: " + p.Value + " (pid " + p.Key + ")");
        }
        if ((flags & 1) != 0 && Signalled(BusyName)) { flags |= 2; Console.WriteLine("SyncSamurai Pro is running a job"); }

        try
        {
            using (var sc = new ServiceController(ServiceName))
                if (sc.Status != ServiceControllerStatus.Stopped) { flags |= 16; Console.WriteLine("service: " + sc.Status); }
        }
        catch (InvalidOperationException) { /* not installed */ }
        if ((flags & 16) != 0 && ServiceRunningJobs() > 0) { flags |= 8; Console.WriteLine("the service is running a job"); }
        return flags;
    }

    private static int Stop(string folder, int seconds)
    {
        // 1. Ask nicely: v1.1+ stops its jobs and exits.
        IntPtr quit = CreateEvent(IntPtr.Zero, true, false, QuitName);
        try
        {
            if (quit != IntPtr.Zero) SetEvent(quit);
            var until = DateTime.UtcNow.AddSeconds(Math.Max(5, seconds));
            while (DateTime.UtcNow < until && Running(folder).Count > 0) Thread.Sleep(500);

            // 2. Whatever is left (v1.0, a hung copy, a command-line sync) is ended.
            foreach (var p in Running(folder))
            {
                try
                {
                    using (var proc = Process.GetProcessById(p.Key))
                    {
                        Console.WriteLine("ending: " + p.Value + " (pid " + p.Key + ")");
                        proc.Kill();
                        proc.WaitForExit(10000);
                    }
                }
                catch (Exception ex) { Console.WriteLine("could not end pid " + p.Key + ": " + ex.Message); }
            }
        }
        finally
        {
            if (quit != IntPtr.Zero) { ResetEvent(quit); CloseHandle(quit); } // so a fresh start isn't told to quit
        }
        int left = Running(folder).Count;
        Console.WriteLine(left == 0 ? "SyncSamurai Pro is closed." : left + " program(s) are still running.");
        return left == 0 ? 0 : 1;
    }

    private static int WaitService(int seconds)
    {
        try
        {
            using (var sc = new ServiceController(ServiceName))
            {
                sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(Math.Max(1, seconds)));
                return 0;
            }
        }
        catch (InvalidOperationException) { return 0; } // not installed
        catch (System.ServiceProcess.TimeoutException) { return 1; }
    }

    /// <summary>SyncSamurai programs running from the install folder: pid → full path.</summary>
    private static Dictionary<int, string> Running(string folder)
    {
        var found = new Dictionary<int, string>();
        foreach (string exe in Programs)
        {
            foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)))
            {
                using (p)
                {
                    string path = ImagePath(p.Id);
                    if (path != null && path.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) found[p.Id] = path;
                }
            }
        }
        return found;
    }

    private static string ImagePath(int pid)
    {
        IntPtr h = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : null;
        }
        finally { CloseHandle(h); }
    }

    private static bool Signalled(string name)
    {
        IntPtr h = OpenEvent(0x00100000 /* SYNCHRONIZE */, false, name);
        if (h == IntPtr.Zero) return false;
        try { return WaitForSingleObject(h, 0) == 0; }
        finally { CloseHandle(h); }
    }

    /// <summary>RunningJobs from the service's heartbeat file, if the heartbeat is fresh.</summary>
    private static int ServiceRunningJobs()
    {
        try
        {
            string file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SyncSamurai", "service.json");
            if (!File.Exists(file) || DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > TimeSpan.FromMinutes(2)) return 0;
            var m = Regex.Match(File.ReadAllText(file), "\"RunningJobs\"\\s*:\\s*(\\d+)");
            return m.Success ? int.Parse(m.Groups[1].Value) : 0;
        }
        catch { return 0; }
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr OpenEvent(int access, bool inherit, string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateEvent(IntPtr attrs, bool manualReset, bool initialState, string name);
    [DllImport("kernel32.dll")] private static extern bool SetEvent(IntPtr h);
    [DllImport("kernel32.dll")] private static extern bool ResetEvent(IntPtr h);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
}
