using SyncSamurai.Agent;

namespace SyncSamurai.Tests;

/// <summary>"Shut down / restart after a backup" and saving / importing jobs. One class: they share the settings folder.</summary>
[Collection("agent-folders")]
public sealed class AgentJobsAndPowerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ss-agent-" + Guid.NewGuid().ToString("N"));

    public AgentJobsAndPowerTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "docs"));
        Environment.SetEnvironmentVariable("SSAGENT_HOME", Path.Combine(_root, "home"));
        Environment.SetEnvironmentVariable("SSAGENT_JOBS_DIR", Path.Combine(_root, "jobs"));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("SSAGENT_HOME", null);
        Environment.SetEnvironmentVariable("SSAGENT_JOBS_DIR", null);
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private static BackupReport Report(int resources = 1, int errors = 0, params string[] warnings) =>
        new(resources, 5, 5, 100, errors, 0, warnings.ToList());

    [Theory]
    [InlineData("shutdown")]
    [InlineData("restart")]
    public void Power_action_follows_a_clean_backup_when_nobody_is_signed_in(string action) =>
        Assert.Null(PowerControl.WhyNot(action, true, Report(), () => false));

    [Fact]
    public void Power_action_is_held_back_when_it_could_hurt()
    {
        Assert.NotNull(PowerControl.WhyNot("none", false, Report(), () => false));
        Assert.NotNull(PowerControl.WhyNot("shutdown", false, Report(resources: 0), () => false));
        Assert.NotNull(PowerControl.WhyNot("shutdown", false, Report(errors: 1), () => false));
        Assert.NotNull(PowerControl.WhyNot("shutdown", false, Report(warnings: "PC is full"), () => false));
        Assert.NotNull(PowerControl.WhyNot("shutdown", true, Report(), () => true));
        Assert.Null(PowerControl.WhyNot("shutdown", false, Report(), () => true));
    }

    private ResourceConfig Job(string name) => new() { Name = name, Path = Path.Combine(_root, "docs"), Exclude = { "*.tmp" } };

    [Fact]
    public void Jobs_survive_a_reset_and_come_back_without_the_secret_or_a_power_action()
    {
        AgentConfig.Update(c =>
        {
            c.Resources = new() { Job("Documents"), new ResourceConfig { Name = "Gone", Path = Path.Combine(_root, "not-here") } };
            c.EveryHours = 24;
            c.AfterBackup = "shutdown";
            c.Server = "192.168.1.20:47321";
            c.Fingerprint = "ab";
            c.SetToken("very-secret-token");
        });
        string file = JobsBackup.Save()!;
        Assert.DoesNotContain("dpapi:", File.ReadAllText(file));
        Assert.DoesNotContain("very-secret-token", File.ReadAllText(file));

        File.Delete(AgentConfig.FileOf); // a fresh installation
        var found = Assert.Single(JobsBackup.List());
        Assert.Equal(new[] { "Documents", "Gone" }, found.Jobs);

        var missing = JobsBackup.Import(found.File);
        var c = AgentConfig.Load();
        Assert.Equal(2, c.Resources.Count);
        Assert.Equal(24, c.EveryHours);
        Assert.Equal("192.168.1.20:47321", c.Server);
        Assert.False(c.IsPaired);
        Assert.Equal("none", c.AfterBackup);
        Assert.EndsWith("not-here", Assert.Single(missing));
    }

    [Fact]
    public void Starting_fresh_saves_the_jobs_first_and_keeps_the_pairing()
    {
        AgentConfig.Update(c => { c.Resources = new() { Job("Documents") }; c.Server = "pc:1"; c.Fingerprint = "ab"; c.SetToken("t"); });
        Assert.NotNull(JobsBackup.StartFresh());
        Assert.Empty(AgentConfig.Load().Resources);
        Assert.True(AgentConfig.Load().IsPaired);
        Assert.Single(JobsBackup.List());
        Assert.Null(JobsBackup.Save()); // nothing left to save
    }

    [Fact]
    public void Only_saved_copies_can_be_deleted()
    {
        AgentConfig.Update(c => c.Resources = new() { Job("Documents") });
        string copy = JobsBackup.Save()!;
        Assert.Throws<InvalidOperationException>(() => JobsBackup.Delete(AgentConfig.FileOf));
        Assert.True(File.Exists(AgentConfig.FileOf));
        JobsBackup.Delete(copy);
        Assert.Empty(JobsBackup.List());
    }

    [Fact]
    public void A_file_with_unusable_jobs_is_refused_and_changes_nothing()
    {
        Directory.CreateDirectory(JobsBackup.Folder);
        string bad = Path.Combine(JobsBackup.Folder, "bad.json");
        File.WriteAllText(bad, """{"Resources":[{"Name":"..","Path":"relative"}]}""");
        AgentConfig.Update(c => c.Resources = new() { Job("Keep me") });
        Assert.Throws<InvalidOperationException>(() => JobsBackup.Import(bad));
        File.WriteAllText(bad, "not json");
        Assert.Throws<InvalidOperationException>(() => JobsBackup.Import(bad));
        Assert.Equal("Keep me", Assert.Single(AgentConfig.Load().Resources).Name);
    }
}
