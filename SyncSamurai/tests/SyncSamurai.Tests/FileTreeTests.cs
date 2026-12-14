using SyncSamurai.Protocol;

namespace SyncSamurai.Tests;

/// <summary>The computer agent's tree of jobs, folders and files.</summary>
public class FileTreeTests
{
    private sealed record F(string Job, string Folder, string Name, int Rank = 1);

    private static string Draw(IReadOnlyList<F> files, F? current = null, params string[] closed) => string.Join(" ",
        FileTree.Build(files, f => f.Job, f => f.Folder, f => f.Name, f => f.Rank, null, closed.ToHashSet(), current)
            .Select(l => l.File is { } f ? f.Name : (l.Open ? "[" : "(") + l.Name + (l.Open ? "]" : ")")));

    private static readonly F[] Files =
    [
        new("A", "", "root"), new("A", "x", "x1", 2), new("A", "x/deep/er", "d1", 2),
        new("B", "y", "y1", 2), new("B", "y", "y2", 0), new("B", "y", "y3"), new("B", "z", "z1"),
    ];

    [Fact]
    public void Folders_sit_inside_one_another_listed_with_the_files_by_name() =>
        Assert.Equal("[A] root [x] [deep] [er] d1 x1 [B] [y] y1 y2 y3 [z] z1", Draw(Files));

    [Fact]
    public void A_closed_folder_or_job_hides_what_is_in_it() =>
        Assert.Equal("[A] root [x] (deep) x1 (B)", Draw(Files, null, "A\nx/deep", "B"));

    [Fact]
    public void The_file_being_copied_is_brought_to_the_top_and_finished_ones_go_down() =>
        Assert.Equal("[B] [y] y2 y3 y1 [z] z1 [A] root [x] [deep] [er] d1 x1", Draw(Files, Files[4]));

    [Fact]
    public void A_job_or_folder_holds_everything_under_it_at_any_depth()
    {
        var lines = FileTree.Build(Files, f => f.Job, f => f.Folder, f => f.Name, f => f.Rank, null, new HashSet<string>(), null);
        Assert.Equal(3, lines[0].Files.Count);
        Assert.Equal(2, lines.Single(l => l.Key == "A\nx").Files.Count);
        Assert.Equal(4, lines.Single(l => l.Name == "d1").Depth);
    }
}
