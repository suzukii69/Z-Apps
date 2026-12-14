using SyncSamurai.Core;
using SyncSamurai.Core.Automation;
using SyncSamurai.Core.Execution;
using SyncSamurai.Core.Logging;
using SyncSamurai.Core.Models;
using SyncSamurai.Core.Planning;
using SyncSamurai.Core.Vault;

namespace SyncSamurai.Tests;

/// <summary>A user's files are never lost to the program's own temporary names, history, or timing.</summary>
public sealed class DataSafetyTests : IDisposable
{
    private readonly TestBed _bed = new(SyncDirection.LeftToRight);

    public void Dispose() => _bed.Dispose();

    private SyncResult SyncWhileCopying(Action meanwhile)
    {
        var analysis = _bed.Analyze();
        using var log = new JobLogger(null);
        bool done = false;
        var hooks = new ExecutionHooks { FileProgress = (_, _) => { if (!done) { done = true; meanwhile(); } } };
        return _bed.Engine.Sync(analysis, false, log, hooks: hooks);
    }

    [Fact]
    public void A_file_named_like_a_temporary_one_is_left_alone()
    {
        _bed.Write(Side.Left, "doc.txt", "new");
        _bed.Write(Side.Right, "doc.txt.ssync-tmp", "the user's own");
        _bed.Sync();
        Assert.Equal("new", _bed.Read(Side.Right, "doc.txt"));
        Assert.Equal("the user's own", _bed.Read(Side.Right, "doc.txt.ssync-tmp"));
    }

    [Fact]
    public void Quick_runs_keep_every_older_version()
    {
        _bed.Write(Side.Left, "a.txt", "one", 1);
        _bed.Sync();
        _bed.Write(Side.Left, "a.txt", "two!", 2);
        _bed.Sync();
        _bed.Write(Side.Left, "a.txt", "three", 3);
        _bed.Sync();
        var kept = _bed.FilesUnder(Side.Right, @"_ssync\History").Select(File.ReadAllText).Order().ToArray();
        Assert.Equal(new[] { "one", "two!" }, kept);
    }

    [Fact]
    public void A_source_that_changes_while_being_copied_is_not_committed_or_removed()
    {
        _bed.Job.MoveMode = true;
        _bed.Write(Side.Left, "a.txt", "first", 1);
        SyncWhileCopying(() => _bed.Write(Side.Left, "a.txt", "changed meanwhile", 9));
        Assert.Equal("changed meanwhile", _bed.Read(Side.Left, "a.txt"));
        _bed.Sync();
        Assert.Equal("changed meanwhile", _bed.Read(Side.Right, "a.txt"));
    }

    [Fact]
    public void A_destination_that_appears_while_copying_is_not_replaced()
    {
        _bed.Write(Side.Left, "a.txt", "from left", 1);
        SyncWhileCopying(() => _bed.Write(Side.Right, "a.txt", "somebody else's", 5));
        Assert.Equal("somebody else's", _bed.Read(Side.Right, "a.txt"));
    }

    [Fact]
    public void A_missing_key_file_does_not_make_a_new_key_for_an_encrypted_vault()
    {
        _bed.Job.Vault.Encrypt = true;
        _bed.Engine.VaultPassword = "pw";
        _bed.Write(Side.Left, "a.txt", "secret");
        _bed.Sync();
        string data = Path.Combine(_bed.Right, "_ssync");
        File.Delete(Path.Combine(data, VaultFile.KeyFileName));
        Assert.Throws<VaultException>(() => VaultFile.UnlockOrCreate(data, "pw"));
        Assert.False(File.Exists(Path.Combine(data, VaultFile.KeyFileName)));
    }

    [Fact]
    public void A_damaged_job_file_does_not_hide_the_others()
    {
        var store = new JobStore(_bed.Paths);
        store.Save(new JobDefinition { Name = "good", LeftPath = _bed.Left, RightPath = _bed.Right });
        File.WriteAllText(Path.Combine(_bed.Paths.JobsDir, "broken.json"), "{ \"Name\": ");
        Assert.Equal("good", Assert.Single(store.List()).Name);
    }

    [Fact]
    public void A_damaged_queue_is_set_aside_not_overwritten()
    {
        Directory.CreateDirectory(_bed.Paths.DataDir);
        string file = Path.Combine(_bed.Paths.DataDir, "pending-runs.json");
        File.WriteAllText(file, "[ damaged");
        PendingRuns.Add(_bed.Paths, "job", DateTime.UtcNow);
        Assert.Equal("[ damaged", File.ReadAllText(file + ".damaged"));
        Assert.Single(PendingRuns.List(_bed.Paths));
    }
}
