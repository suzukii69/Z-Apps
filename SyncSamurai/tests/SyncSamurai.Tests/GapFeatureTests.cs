using System.Diagnostics;
using System.Net.Mail;
using System.Security.AccessControl;
using System.Security.Principal;
using SyncSamurai.Core;
using SyncSamurai.Core.Automation;
using SyncSamurai.Core.Execution;
using SyncSamurai.Core.Logging;
using SyncSamurai.Core.Models;
using SyncSamurai.Core.Scanning;
using SyncSamurai.Core.Vault;

namespace SyncSamurai.Tests;

/// <summary>Features added to close the gaps found against the reference app's job options.</summary>
public class GapFeatureTests
{
    private static SyncResult RunWith(TestBed t, ExecutionHooks? hooks = null)
    {
        var analysis = t.Engine.Analyze(t.Job);
        using var log = new JobLogger(null);
        return t.Engine.Sync(analysis, false, log, null, default, hooks);
    }

    // ---------- connection drop-outs ----------

    [Fact]
    public void Reconnect_SideDisappearsMidSync_WaitsAndFinishes()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        for (int i = 0; i < 8; i++) t.Write(Side.Left, $"f{i}.txt", new string('x', 1000 + i));
        t.Job.ParallelCopies = 1;
        t.Job.ReconnectSeconds = 15;
        string away = t.Right + "_away";
        int first = 0;
        var hooks = new ExecutionHooks
        {
            ActionCompleted = (_, _, _) =>
            {
                if (Interlocked.Exchange(ref first, 1) != 0) return;
                Directory.Move(t.Right, away); // the "NAS" goes offline after the first copy...
                Task.Run(async () => { await Task.Delay(1500); Directory.Move(away, t.Right); }); // ...and comes back
            },
        };

        var r = RunWith(t, hooks);

        Assert.Null(r.ConnectionLost);
        Assert.Equal(0, r.Errors);
        Assert.Equal(8, r.Copied);
        Assert.False(Directory.Exists(away));
        Assert.False(t.Analyze().Plan.Actions.Any());
    }

    [Fact]
    public void Reconnect_SideNeverReturns_StopsCleanly_WithoutRecreatingIt()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        for (int i = 0; i < 5; i++) t.Write(Side.Left, $@"sub\f{i}.txt", "data" + i);
        t.Job.ParallelCopies = 1;
        t.Job.ReconnectSeconds = 2;
        string away = t.Right + "_away";
        int first = 0;
        var hooks = new ExecutionHooks
        {
            ActionCompleted = (_, _, _) => { if (Interlocked.Exchange(ref first, 1) == 0) Directory.Move(t.Right, away); },
        };

        var r = RunWith(t, hooks);

        Assert.NotNull(r.ConnectionLost);
        Assert.False(Directory.Exists(t.Right), "the missing job folder must not be recreated");
        Directory.Move(away, t.Right);
    }

    // ---------- free space ----------

    [Fact]
    public void FreeSpace_TooLittle_IsASafetyStop()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        t.Write(Side.Left, "big.bin", new string('b', 5000));
        FreeSpace.Override = folder => folder.StartsWith(t.Root, StringComparison.OrdinalIgnoreCase) ? 1000 : null;
        try
        {
            var plan = t.Analyze().Plan;
            Assert.NotNull(plan.SafetyBlock);
            Assert.Contains("free space", plan.SafetyBlock);
            t.Job.CheckFreeSpace = false;
            Assert.Null(t.Analyze().Plan.SafetyBlock);
        }
        finally { FreeSpace.Override = null; }
    }

    // ---------- locked files ----------

    [Fact]
    public void LockedFile_OpenForWritingByAnotherProgram_IsStillCopied()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        t.Write(Side.Left, "open.log", "still being written");
        using (new FileStream(Path.Combine(t.Left, "open.log"), FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            var r = RunWith(t); // Windows' own copy routine already copes with this case
            Assert.Equal(1, r.Copied);
        }
        Assert.Equal("still being written", t.Read(Side.Right, "open.log"));
    }

    [Fact]
    public void LockedFile_OpenForWriting_StreamedCopy_UsesSharedRead()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        t.Write(Side.Left, "open.log", "still being written");
        UseVault(t, encrypt: false); // vault (and speed-limited) copies stream the bytes themselves
        using (new FileStream(Path.Combine(t.Left, "open.log"), FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            var r = RunWith(t);
            Assert.Equal(1, r.Copied);
            Assert.Equal(1, r.LockedCopied);
        }
        Assert.Equal("still being written",
            System.Text.Encoding.UTF8.GetString(Decode(Path.Combine(t.Right, "open.log" + VaultFile.Extension), null)));
    }

    [Fact]
    public void LockedFile_Exclusive_WithoutAdmin_IsSkippedWithAReason()
    {
        if (ShadowCopies.CanCreate) return; // as admin a snapshot would copy it; covered by the manual VSS check
        using var t = new TestBed(SyncDirection.LeftToRight);
        t.Write(Side.Left, "exclusive.db", "locked");
        using (new FileStream(Path.Combine(t.Left, "exclusive.db"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var r = RunWith(t);
            Assert.Equal(1, r.Skipped);
            Assert.Contains(r.SkipMessages, m => m.Contains("locked by another program") && m.Contains("administrator"));
        }
        Assert.Null(t.Read(Side.Right, "exclusive.db"));
    }

    [Fact]
    public void LockedFile_TurnedOff_IsSkipped()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        t.Write(Side.Left, "open.log", "x");
        UseVault(t, encrypt: false);
        t.Job.CopyLockedFiles = false;
        using (new FileStream(Path.Combine(t.Left, "open.log"), FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            var r = RunWith(t);
            Assert.Equal(1, r.Skipped);
            Assert.Contains(r.SkipMessages, m => m.Contains("copy locked files"));
        }
    }

    // ---------- vault (compressed + encrypted backup) ----------

    private static void UseVault(TestBed t, bool encrypt, string password = "correct horse")
    {
        t.Job.Vault.Compress = true;
        t.Job.Vault.Encrypt = encrypt;
        t.Engine.VaultPassword = encrypt ? password : null;
    }

    [Fact]
    public void Vault_BackupIsEncryptedAndCompressed_AndRestoresExactly()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        string text = string.Concat(Enumerable.Repeat("secret quarterly numbers ", 4000));
        t.Write(Side.Left, @"docs\report.txt", text);
        var random = new byte[3 * 1024 * 1024 + 17]; // spans several 1 MiB chunks
        new Random(7).NextBytes(random);
        File.WriteAllBytes(Path.Combine(t.Left, "photo.raw"), random);
        UseVault(t, encrypt: true);

        var r = RunWith(t);
        Assert.Equal(0, r.Errors);
        string vaultText = Path.Combine(t.Right, @"docs\report.txt" + VaultFile.Extension);
        Assert.True(File.Exists(vaultText));
        Assert.False(File.Exists(Path.Combine(t.Right, @"docs\report.txt")));
        byte[] stored = File.ReadAllBytes(vaultText);
        Assert.True(stored.Length < text.Length / 4, "should be compressed");
        Assert.DoesNotContain("secret", System.Text.Encoding.UTF8.GetString(stored));

        Assert.False(t.Analyze().Plan.Actions.Any(), "a second run has nothing to do");

        byte[] key = VaultFile.UnlockOrCreate(Path.Combine(t.Right, PathFilter.DataFolderName), "correct horse");
        Assert.Equal(text, System.Text.Encoding.UTF8.GetString(Decode(vaultText, key)));
        Assert.Equal(random, Decode(Path.Combine(t.Right, "photo.raw" + VaultFile.Extension), key));
    }

    private static byte[] Decode(string path, byte[]? key)
    {
        using var fs = File.OpenRead(path);
        using var plain = VaultFile.OpenRead(fs, key, out _);
        using var ms = new MemoryStream();
        plain.CopyTo(ms);
        return ms.ToArray();
    }

    [Fact]
    public void Vault_WrongPassword_IsRefusedBeforeWritingAnything()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        t.Write(Side.Left, "a.txt", "a");
        UseVault(t, encrypt: true, password: "right");
        RunWith(t);
        t.Write(Side.Left, "b.txt", "b");
        t.Engine.VaultPassword = "wrong";
        var analysis = t.Engine.Analyze(t.Job);
        using var log = new JobLogger(null);
        Assert.Throws<VaultException>(() => t.Engine.Sync(analysis, false, log));
        Assert.False(File.Exists(Path.Combine(t.Right, "b.txt" + VaultFile.Extension)));
    }

    [Fact]
    public void Vault_TamperedOrTruncatedFile_IsDetected()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        var data = new byte[2 * 1024 * 1024];
        new Random(1).NextBytes(data);
        File.WriteAllBytes(Path.Combine(t.Left, "x.bin"), data);
        UseVault(t, encrypt: true);
        RunWith(t);
        string vf = Path.Combine(t.Right, "x.bin" + VaultFile.Extension);
        byte[] key = VaultFile.UnlockOrCreate(Path.Combine(t.Right, PathFilter.DataFolderName), "correct horse");

        byte[] good = File.ReadAllBytes(vf);
        byte[] flipped = (byte[])good.Clone();
        flipped[flipped.Length / 2] ^= 1;
        File.WriteAllBytes(vf, flipped);
        Assert.ThrowsAny<Exception>(() => Decode(vf, key));

        File.WriteAllBytes(vf, good[..(good.Length - 1024 * 1024 + 10)]); // cut off the last chunk
        Assert.ThrowsAny<Exception>(() => Decode(vf, key));
    }

    [Fact]
    public void Vault_CompressOnly_NeedsNoPassword_AndUpdatesChangedFiles()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        t.Write(Side.Left, "notes.txt", "version one", 0);
        UseVault(t, encrypt: false);
        RunWith(t);
        t.Write(Side.Left, "notes.txt", "version two!", 10);
        var r = RunWith(t);
        Assert.Equal(1, r.Copied);
        Assert.Equal("version two!", System.Text.Encoding.UTF8.GetString(Decode(Path.Combine(t.Right, "notes.txt" + VaultFile.Extension), null)));
    }

    // ---------- one-way extras ----------

    [Fact]
    public void MoveMode_RemovesSourceAfterVerifiedCopy_AndNeverDeletesTheBackup()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        t.Write(Side.Left, @"in\a.txt", "A");
        t.Write(Side.Left, @"in\b.txt", "B");
        t.Job.MoveMode = true;

        var r = RunWith(t);
        Assert.Equal(2, r.SourcesRemoved);
        Assert.False(t.Exists(Side.Left, @"in\a.txt"));
        Assert.Equal("A", t.Read(Side.Right, @"in\a.txt"));

        var again = t.Analyze().Plan;
        Assert.DoesNotContain(again.Actions, a => a.Kind is Core.Planning.ActionKind.Delete);
    }

    [Fact]
    public void IgnoreDestinationChanges_LeavesEditedAndDeletedBackupFilesAlone()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        t.Write(Side.Left, "edit.txt", "orig");
        t.Write(Side.Left, "gone.txt", "orig");
        RunWith(t);
        t.Write(Side.Right, "edit.txt", "edited in backup", 30);
        t.Delete(Side.Right, "gone.txt");

        t.Job.IgnoreDestinationChanges = true;
        Assert.False(t.Analyze().Plan.Actions.Any());

        t.Job.IgnoreDestinationChanges = false;
        Assert.Equal(2, t.Analyze().Plan.Actions.Count); // normal backups put them back
    }

    // ---------- filters & safety ----------

    [Fact]
    public void ExcludeEmptyFolders_DoesNotCreateThem()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        Directory.CreateDirectory(Path.Combine(t.Left, @"empty\deeper"));
        t.Write(Side.Left, @"full\a.txt", "a");
        t.Job.Filters.ExcludeEmptyFolders = true;
        RunWith(t);
        Assert.False(Directory.Exists(Path.Combine(t.Right, "empty")));
        Assert.True(t.Exists(Side.Right, @"full\a.txt"));
    }

    [Fact]
    public void MaxChangePercent_StopsABigUnexpectedChange()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        for (int i = 0; i < 20; i++) t.Write(Side.Left, $"f{i}.txt", "v1", 0);
        RunWith(t);
        for (int i = 0; i < 12; i++) t.Write(Side.Left, $"f{i}.txt", "v2!", 10);
        t.Job.MaxChangePercent = 30;
        Assert.Contains("would change", t.Analyze().Plan.SafetyBlock);
    }

    [Fact]
    public void CreateMissingFolders_OnlyWhenTheParentExists()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        t.Write(Side.Left, "a.txt", "a");
        t.Job.CreateMissingFolders = true;

        t.Job.RightPath = Path.Combine(t.Root, "NewBackup");
        RunWith(t);
        Assert.True(File.Exists(Path.Combine(t.Root, @"NewBackup\a.txt")));

        t.Job.RightPath = Path.Combine(t.Root, @"Unplugged\Backup");
        Assert.Throws<SideUnavailableException>(() => t.Analyze());
        Assert.False(Directory.Exists(Path.Combine(t.Root, "Unplugged")));
    }

    // ---------- links ----------

    private static void Junction(string link, string target)
    {
        var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    [Fact]
    public void Links_SkipByDefault_FollowCopiesTheContent_AndLoopsAreCaught()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        string outside = Path.Combine(t.Root, "Outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "linked.txt"), "via link");
        t.Write(Side.Left, @"real\r.txt", "r");
        Junction(Path.Combine(t.Left, "toOutside"), outside);
        Junction(Path.Combine(t.Left, @"real\loop"), t.Left); // points back up: must not recurse forever

        RunWith(t);
        Assert.False(t.Exists(Side.Right, @"toOutside\linked.txt"));

        t.Job.Links = LinkHandling.Follow;
        var analysis = t.Engine.Analyze(t.Job);
        Assert.Contains(analysis.Left.Errors, e => e.Contains("loop"));
        using var log = new JobLogger(null);
        t.Engine.Sync(analysis, false, log);
        Assert.Equal("via link", t.Read(Side.Right, @"toOutside\linked.txt"));
    }

    // ---------- speed limit ----------

    [Fact]
    public void SpeedLimit_SlowsCopying()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        File.WriteAllBytes(Path.Combine(t.Left, "two-mb.bin"), new byte[2 * 1024 * 1024]);
        t.Job.SpeedLimitKBps = 1024;
        var sw = Stopwatch.StartNew();
        RunWith(t);
        Assert.True(sw.Elapsed.TotalSeconds >= 1.5, $"took {sw.Elapsed.TotalSeconds:N2}s");
        Assert.Equal(2 * 1024 * 1024, new FileInfo(Path.Combine(t.Right, "two-mb.bin")).Length);
    }

    // ---------- permissions ----------

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void CopyPermissions_CopiesAnExplicitRule()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var t = new TestBed(SyncDirection.LeftToRight);
        t.Write(Side.Left, "acl.txt", "x");
        var file = new FileInfo(Path.Combine(t.Left, "acl.txt"));
        var sec = file.GetAccessControl();
        var guests = new SecurityIdentifier(WellKnownSidType.BuiltinGuestsSid, null);
        sec.AddAccessRule(new FileSystemAccessRule(guests, FileSystemRights.Read, AccessControlType.Deny));
        file.SetAccessControl(sec);
        t.Job.CopyPermissions = true;

        var rr = RunWith(t);
        Assert.True(rr.Copied == 1, string.Join(" | ", rr.ErrorMessages.Concat(rr.SkipMessages)));
        var copied = new FileInfo(Path.Combine(t.Right, "acl.txt")).GetAccessControl()
            .GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>();
        Assert.Contains(copied, r => r.IdentityReference.Equals(guests) && r.AccessControlType == AccessControlType.Deny);
    }

    // ---------- job lock ----------

    [Fact]
    public void JobLock_SecondRunOfTheSameJobIsRefused()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        t.Write(Side.Left, "a.txt", "a");
        using var held = JobLock.TryAcquire(t.Paths, t.Job);
        Assert.NotNull(held);
        Assert.Throws<JobBusyException>(() => RunWith(t));
        var report = AutoRunner.Run(t.Engine, t.Job, "test", default);
        Assert.True(report.Busy);
    }

    // ---------- hooks ----------

    [Fact]
    public void Hooks_BeforeFailing_StopsTheRun()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        t.Write(Side.Left, "a.txt", "a");
        t.Job.Hooks.BeforeRun = "exit 3";
        var report = AutoRunner.Run(t.Engine, t.Job, "test", default);
        Assert.Contains("before-run", report.Error);
        Assert.False(t.Exists(Side.Right, "a.txt"));

        t.Job.Hooks.StopIfBeforeFails = false;
        AutoRunner.Run(t.Engine, t.Job, "test", default);
        Assert.True(t.Exists(Side.Right, "a.txt"));
    }

    [Fact]
    public void Hooks_After_RunsWithValues_AndErrorsOnlyPrefixWorks()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        t.Write(Side.Left, "a.txt", "a");
        string marker = Path.Combine(t.Root, "after.txt");
        t.Job.Hooks.AfterRun = $"echo {{Job}} {{Copied}} %SS_RESULT% > \"{marker}\"";
        AutoRunner.Run(t.Engine, t.Job, "test", default);
        string text = File.ReadAllText(marker);
        Assert.StartsWith("test 1 1 change synced", text);

        File.Delete(marker);
        t.Job.Hooks.AfterRun = $"errors: echo bad > \"{marker}\"";
        AutoRunner.Run(t.Engine, t.Job, "test", default); // nothing wrong: must not run
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public void Hooks_ValuesCannotInjectCommands()
    {
        var vars = new Dictionary<string, string> { ["Job"] = "x & del /q C:\\* | calc > out" };
        string expanded = RunHooks.Expand("echo {Job}", vars, forCommandLine: true);
        Assert.DoesNotContain("&", expanded);
        Assert.DoesNotContain("|", expanded);
        Assert.DoesNotContain(">", expanded);
        Assert.Equal("x & y", RunHooks.Expand("{Job}", new Dictionary<string, string> { ["Job"] = "x & y" }, forCommandLine: false));
    }

    [Fact]
    public void Hooks_EmailAfterProblems_IsSentWithTheLog()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        new MailSettings { Host = "smtp.example.test", From = "sync@example.test" }.Save(t.Paths);
        t.Job.Hooks.AfterRun = "errors: me@example.test";
        t.Job.RightPath = Path.Combine(t.Root, @"missing\nowhere"); // not connected = a problem worth mailing

        MailMessage? sent = null;
        RunHooks.SendOverride = (_, m) => sent = m;
        try { AutoRunner.Run(t.Engine, t.Job, "test", default); }
        finally { RunHooks.SendOverride = null; }

        Assert.NotNull(sent);
        Assert.Equal("me@example.test", sent!.To.Single().Address);
        Assert.Contains("needs attention", sent.Subject);
        Assert.Contains("Not connected", sent.Body);
    }

    [Theory]
    [InlineData("me@example.com", true)]
    [InlineData("a@b.co; c@d.org", true)]
    [InlineData("backup.cmd {Job}", false)]
    [InlineData("\"C:\\x@y.z\\run.bat\"", false)]
    public void Hooks_RecognisesEmailAddresses(string spec, bool isEmail) =>
        Assert.Equal(isEmail, RunHooks.LooksLikeEmail(spec));
}
