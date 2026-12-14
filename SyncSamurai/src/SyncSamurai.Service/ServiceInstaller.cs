using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.ServiceProcess;
using SyncSamurai.Core.Automation;

namespace SyncSamurai.Service;

/// <summary>
/// Installs the service to run as the user's own account (not LocalSystem), so it reaches the same files and
/// NAS shares the user can, and nothing more. Needs administrator rights.
/// </summary>
internal static class ServiceInstaller
{
    /// <summary>Where an elevated install writes its error message for the app to show (set from --result-file).</summary>
    public static string? ResultFile { get; set; }

    public static void ReportError(string message)
    {
        if (ResultFile is null) return;
        try { File.WriteAllText(ResultFile, message); } catch { }
    }

    public static string ReadPasswordFile(string file) => ServiceStatus.ReadPasswordHandOff(file);

    public static bool IsInstalled() =>
        ServiceController.GetServices().Any(s => s.ServiceName.Equals(ServiceStatus.ServiceName, StringComparison.OrdinalIgnoreCase));

    public static void Install(string account, string password, string dataDir)
    {
        RequireAdmin();
        if (!LogonUser(UserPart(account), DomainPart(account), password, LOGON32_LOGON_NETWORK, 0, out var token))
            throw new InvalidOperationException("Windows did not accept that password for " + account + ".");
        CloseHandle(token);

        if (IsInstalled()) Uninstall();
        GrantLogonAsService(account);

        string exe = Environment.ProcessPath ?? throw new InvalidOperationException("can't find the service program");
        string binPath = $"\"{exe}\" --data-dir \"{dataDir}\"";

        IntPtr scm = OpenSCManager(null, null, SC_MANAGER_ALL_ACCESS);
        if (scm == IntPtr.Zero) throw new Win32Exception();
        try
        {
            IntPtr svc = CreateService(scm, ServiceStatus.ServiceName, ServiceStatus.DisplayName, SERVICE_ALL_ACCESS,
                SERVICE_WIN32_OWN_PROCESS, SERVICE_AUTO_START, SERVICE_ERROR_NORMAL, binPath, null, IntPtr.Zero, null,
                account.StartsWith(@".\") || account.Contains('\\') ? account : @".\" + account, password);
            if (svc == IntPtr.Zero) throw new Win32Exception();
            try
            {
                var desc = new SERVICE_DESCRIPTION { lpDescription = "Runs SyncSamurai Pro's automatic sync and backup jobs, also when nobody is signed in." };
                ChangeServiceConfig2(svc, SERVICE_CONFIG_DESCRIPTION, ref desc);
                var delayed = new SERVICE_DELAYED_AUTO_START_INFO { fDelayedAutostart = true };
                ChangeServiceConfig2(svc, SERVICE_CONFIG_DELAYED_AUTO_START_INFO, ref delayed);
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }

        // Restart after a crash: 1 minute, then 5 minutes (no secrets on this command line).
        Run("sc.exe", ["failure", ServiceStatus.ServiceName, "reset=", "86400", "actions=", "restart/60000/restart/300000//"]);

        using var sc = new ServiceController(ServiceStatus.ServiceName);
        sc.Start();
        sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
    }

    public static void Uninstall()
    {
        RequireAdmin();
        if (!IsInstalled()) return;
        using (var sc = new ServiceController(ServiceStatus.ServiceName))
        {
            if (sc.Status is not ServiceControllerStatus.Stopped and not ServiceControllerStatus.StopPending) sc.Stop();
            try { sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(60)); } catch (System.ServiceProcess.TimeoutException) { }
        }
        IntPtr scm = OpenSCManager(null, null, SC_MANAGER_ALL_ACCESS);
        if (scm == IntPtr.Zero) throw new Win32Exception();
        try
        {
            IntPtr svc = OpenService(scm, ServiceStatus.ServiceName, DELETE);
            if (svc == IntPtr.Zero) throw new Win32Exception();
            try { if (!DeleteService(svc)) throw new Win32Exception(); }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    private static void RequireAdmin()
    {
        using var id = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException("installing or removing the service needs administrator rights");
    }

    private static string UserPart(string account) => account.Contains('\\') ? account[(account.IndexOf('\\') + 1)..] : account;
    private static string DomainPart(string account) =>
        account.Contains('\\') ? account[..account.IndexOf('\\')] is "." ? Environment.MachineName : account[..account.IndexOf('\\')] : Environment.MachineName;

    private static void Run(string exe, string[] args)
    {
        var psi = new ProcessStartInfo(exe, args) { CreateNoWindow = true, UseShellExecute = false };
        using var p = Process.Start(psi);
        p?.WaitForExit(15000);
    }

    // ---------- "Log on as a service" right ----------

    private static void GrantLogonAsService(string account)
    {
        string name = account.StartsWith(@".\") ? Environment.MachineName + account[1..] : account;
        var sid = (SecurityIdentifier)new NTAccount(name).Translate(typeof(SecurityIdentifier));
        byte[] sidBytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(sidBytes, 0);

        var attrs = new LSA_OBJECT_ATTRIBUTES();
        uint status = LsaOpenPolicy(IntPtr.Zero, ref attrs, POLICY_CREATE_ACCOUNT | POLICY_LOOKUP_NAMES, out IntPtr policy);
        if (status != 0) throw new Win32Exception((int)LsaNtStatusToWinError(status));
        try
        {
            var right = new LSA_UNICODE_STRING("SeServiceLogonRight");
            var pin = GCHandle.Alloc(sidBytes, GCHandleType.Pinned);
            try
            {
                status = LsaAddAccountRights(policy, pin.AddrOfPinnedObject(), new[] { right }, 1);
                if (status != 0) throw new Win32Exception((int)LsaNtStatusToWinError(status));
            }
            finally { pin.Free(); right.Dispose(); }
        }
        finally { LsaClose(policy); }
    }

    // ---------- native ----------

    private const uint SC_MANAGER_ALL_ACCESS = 0xF003F, SERVICE_ALL_ACCESS = 0xF01FF, DELETE = 0x10000;
    private const uint SERVICE_WIN32_OWN_PROCESS = 0x10, SERVICE_AUTO_START = 2, SERVICE_ERROR_NORMAL = 1;
    private const uint SERVICE_CONFIG_DESCRIPTION = 1, SERVICE_CONFIG_DELAYED_AUTO_START_INFO = 3;
    private const int LOGON32_LOGON_NETWORK = 3;
    private const uint POLICY_CREATE_ACCOUNT = 0x10, POLICY_LOOKUP_NAMES = 0x800;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SERVICE_DESCRIPTION { public string lpDescription; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_DELAYED_AUTO_START_INFO { [MarshalAs(UnmanagedType.Bool)] public bool fDelayedAutostart; }

    [StructLayout(LayoutKind.Sequential)]
    private struct LSA_OBJECT_ATTRIBUTES
    {
        public int Length; public IntPtr RootDirectory; public IntPtr ObjectName; public uint Attributes;
        public IntPtr SecurityDescriptor; public IntPtr SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LSA_UNICODE_STRING : IDisposable
    {
        public ushort Length; public ushort MaximumLength; public IntPtr Buffer;
        public LSA_UNICODE_STRING(string s)
        {
            Buffer = Marshal.StringToHGlobalUni(s);
            Length = (ushort)(s.Length * 2);
            MaximumLength = (ushort)(Length + 2);
        }
        public void Dispose() { if (Buffer != IntPtr.Zero) Marshal.FreeHGlobal(Buffer); Buffer = IntPtr.Zero; }
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManager(string? machine, string? db, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateService(IntPtr scm, string name, string display, uint access, uint type, uint start,
        uint errorControl, string binPath, string? group, IntPtr tagId, string? deps, string? account, string? password);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenService(IntPtr scm, string name, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DeleteService(IntPtr svc);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr h);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "ChangeServiceConfig2W")]
    private static extern bool ChangeServiceConfig2(IntPtr svc, uint level, ref SERVICE_DESCRIPTION info);

    [DllImport("advapi32.dll", SetLastError = true, EntryPoint = "ChangeServiceConfig2W")]
    private static extern bool ChangeServiceConfig2(IntPtr svc, uint level, ref SERVICE_DELAYED_AUTO_START_INFO info);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LogonUser(string user, string domain, string password, int type, int provider, out IntPtr token);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr h);

    [DllImport("advapi32.dll")]
    private static extern uint LsaOpenPolicy(IntPtr system, ref LSA_OBJECT_ATTRIBUTES attrs, uint access, out IntPtr policy);

    [DllImport("advapi32.dll")]
    private static extern uint LsaAddAccountRights(IntPtr policy, IntPtr sid, LSA_UNICODE_STRING[] rights, uint count);

    [DllImport("advapi32.dll")]
    private static extern uint LsaClose(IntPtr policy);

    [DllImport("advapi32.dll")]
    private static extern uint LsaNtStatusToWinError(uint status);
}
