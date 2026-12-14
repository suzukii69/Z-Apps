using System.Text.Json;
using SyncSamurai.Core;
using SyncSamurai.Core.Models;
using Xunit;

namespace SyncSamurai.Tests;

public class FiltersBackupTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ss-filters-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void Backup_keeps_the_filters_and_never_replaces_an_earlier_one()
    {
        var filters = new FilterOptions { Exclude = new() { "*.tmp", "/Cache/" }, ExcludeHidden = true };
        string folder = Path.Combine(_dir, FiltersBackup.FolderName);
        var when = new DateTime(2026, 12, 14, 4, 30, 0);

        string first = FiltersBackup.Save(filters, folder, when);
        string second = FiltersBackup.Save(new FilterOptions(), folder, when);

        Assert.NotEqual(first, second);
        var read = JsonSerializer.Deserialize<FilterOptions>(File.ReadAllText(first), JobStore.Json)!;
        Assert.True(FiltersBackup.Same(filters, read));
        Assert.False(FiltersBackup.Same(filters, new FilterOptions()));
    }

    [Fact]
    public void Backup_refuses_a_folder_that_is_not_a_whole_path() =>
        Assert.Throws<IOException>(() => FiltersBackup.Save(new FilterOptions(), "backups", DateTime.Now));

    [Fact]
    public void Choosing_the_first_target_numbers_the_kept_ones_from_two_and_allows_an_empty_source()
    {
        var picks = new TargetPicks("", new List<string> { @"G:\" }, first: 2);
        Assert.Equal("Already target 2", picks.WhyNot(@"G:\"));
        Assert.True(picks.Tick(@"H:\"));
    }
}
