using SyncSamurai.Agent;

namespace SyncSamurai.Tests;

public class RestoreDestinationTests
{
    private static AgentConfig Config(string path = "") => new()
    {
        Resources = path.Length == 0 ? new() : new() { new ResourceConfig { Name = "Documents", Path = path } },
    };

    private static RestoreOptions Opt(string where, string? custom = null, bool nameFolder = true, string resource = "Documents") =>
        new(resource, null, where, custom, nameFolder, "both");

    [Fact]
    public void New_folder_is_dated_and_named_after_the_item_inside_Documents()
    {
        string d = RestoreEngine.Destination(Config(), Opt("new"), new DateTime(2026, 12, 11, 18, 30, 0));
        Assert.Equal(Path.Combine(RestoreEngine.DocumentsFolder, "SyncSamurai Restore", "2026-12-11 1830", "Documents"), d);
    }

    [Fact]
    public void New_folder_name_cannot_hold_path_characters()
    {
        string d = RestoreEngine.Destination(Config(), Opt("new", resource: "a/b:c"), DateTime.Now);
        Assert.DoesNotContain("a/b", d.Replace('\\', '/').Split('/').Last());
        Assert.StartsWith(Path.Combine(RestoreEngine.DocumentsFolder, "SyncSamurai Restore"), d);
    }

    [Fact]
    public void Original_needs_a_current_job_and_returns_its_folder()
    {
        string folder = Path.Combine(Path.GetTempPath(), "ss-original");
        Assert.Equal(Path.GetFullPath(folder), RestoreEngine.Destination(Config(folder), Opt("original"), DateTime.Now));
        Assert.Throws<InvalidOperationException>(() => RestoreEngine.Destination(Config(), Opt("original"), DateTime.Now));
    }

    [Fact]
    public void Custom_folder_must_be_a_full_path_and_can_get_a_folder_named_after_the_item()
    {
        string custom = Path.Combine(Path.GetTempPath(), "ss-custom");
        Assert.Equal(Path.Combine(custom, "Documents"), RestoreEngine.Destination(Config(), Opt("custom", custom), DateTime.Now));
        Assert.Equal(custom, RestoreEngine.Destination(Config(), Opt("custom", custom, nameFolder: false), DateTime.Now));
        Assert.Throws<InvalidOperationException>(() => RestoreEngine.Destination(Config(), Opt("custom", "relative\\folder"), DateTime.Now));
        Assert.Throws<InvalidOperationException>(() => RestoreEngine.Destination(Config(), Opt("custom", ""), DateTime.Now));
    }
}
