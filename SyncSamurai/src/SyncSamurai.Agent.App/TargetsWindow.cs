using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace SyncSamurai.AgentApp;

public sealed record TargetSpaceLine(string Target, long Need, long? Free, string Drive, bool Fits, double? Fill, bool Within);
public sealed record SpaceAnswer(List<TargetSpaceLine> Targets, long TotalNeed, bool AllFit, string Summary);
public sealed record TargetRestoreResult(int Restored, int Skipped, string To);

/// <summary>A job's extra targets: folders on this computer that get a copy besides the PC, with the room on each.</summary>
public sealed class TargetsWindow : Window
{
    private readonly AgentLink _link;
    private readonly Resource _job;
    private readonly List<string> _targets;
    private readonly ListBox _list = new() { MaxHeight = 150, MinHeight = 60 };
    private readonly TextBlock _space = new() { TextWrapping = TextWrapping.Wrap };
    private readonly NumericUpDown _limit = new() { Minimum = 50, Maximum = 99.5m, Increment = 0.5m, FormatString = "0.#", Width = 120 };
    private readonly Button _remove = new() { Content = "Remove", IsEnabled = false };
    private int _asked;

    /// <summary>The mark of a multi-target job: one source fanning out to several targets.</summary>
    public static Control FanOut() => new Avalonia.Controls.Shapes.Path
    {
        Data = Geometry.Parse("M2,8 L13,2 M2,8 L14,8 M2,8 L13,14 M2,6 A2,2 0 1 0 2,10 A2,2 0 1 0 2,6 Z M14,0.5 A1.6,1.6 0 1 0 14,3.7 " +
                              "A1.6,1.6 0 1 0 14,0.5 Z M15,6.4 A1.6,1.6 0 1 0 15,9.6 A1.6,1.6 0 1 0 15,6.4 Z M14,12.3 A1.6,1.6 0 1 0 14,15.5 A1.6,1.6 0 1 0 14,12.3 Z"),
        Stroke = Brush.Parse("#C026D3"), Fill = Brush.Parse("#C026D3"), StrokeThickness = 1.6, Width = 17, Height = 16,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private TargetsWindow(AgentLink link, AgentState state, Resource job)
    {
        _link = link;
        _job = job;
        _targets = job.ExtraTargets.ToList();
        _limit.Value = (decimal)Math.Clamp(job.MaxFillPercent, 50, 99.5);
        Title = $"Targets of “{job.Name}” — {App.Name}";
        Icon = App.Icon();
        Width = 640;
        SizeToContent = SizeToContent.Height;
        MaxHeight = 720;
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, Avalonia.Controls.Primitives.ScrollBarVisibility.Auto);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var add = new Button { Content = "Add target…" };
        add.Click += async (_, _) =>
        {
            var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = $"Target {_targets.Count + 2}: drive or folder" });
            if (picked.Count == 0 || picked[0].TryGetLocalPath() is not { } path || _targets.Contains(path)) return;
            _targets.Add(path);
            Show_();
            await CheckSpace();
        };
        _remove.Click += async (_, _) =>
        {
            if (_list.SelectedIndex < 0) return;
            _targets.RemoveAt(_list.SelectedIndex);
            Show_();
            await CheckSpace();
        };
        _list.SelectionChanged += (_, _) => _remove.IsEnabled = _list.SelectedIndex >= 0;
        var check = new Button { Content = "Check space" };
        check.Click += async (_, _) => await CheckSpace();
        var save = new Button { Content = "Save", Classes = { "primary" }, MinWidth = 90, IsDefault = true };
        save.Click += (_, _) => { _job.MaxFillPercent = Limit; Close(_targets); };
        var cancel = new Button { Content = "Cancel", MinWidth = 90, IsCancel = true };
        cancel.Click += (_, _) => Close(null);

        Content = new ScrollViewer { Content = new StackPanel
        {
            Margin = new Thickness(18), Spacing = 10,
            Children =
            {
                new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = $"Target 1 is {state.ServerName}. Add folders on this computer (a second drive, a USB stick, a network share) and each gets " +
                           "its own copy of the job's folder, also when the PC is away.",
                },
                _list,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { add, _remove, check } },
                _space,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 8,
                    Children =
                    {
                        new TextBlock { Text = "Never fill these drives beyond (%)", VerticalAlignment = VerticalAlignment.Center },
                        _limit,
                        new TextBlock { Text = "85 recommended, 99.5 at most", VerticalAlignment = VerticalAlignment.Center },
                    },
                },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, save } },
            },
        } };
        Show_();
        Opened += async (_, _) => await CheckSpace();
    }

    private double Limit => (double)(_limit.Value ?? 85);

    private void Show_()
    {
        _list.ItemsSource = _targets.Select((t, i) => $"Target {i + 2}:  {t}").ToArray();
        _remove.IsEnabled = false;
    }

    private async Task CheckSpace()
    {
        int mine = ++_asked;
        if (_targets.Count == 0) { _space.Text = ""; return; }
        _space.Text = "Measuring the folder…";
        try
        {
            var answer = await _link.PostAsync<SpaceAnswer>("/api/targets/space", new { name = _job.Name, path = _job.Path, exclude = _job.Exclude, extraTargets = _targets, maxFillPercent = Limit });
            if (mine != _asked) return;
            // The person making the job is told when a drive would end up more than 85% full, even if they allow it.
            var full = answer.Targets.Where(t => t.Fill > 85).Select(t => $"{t.Target} ({t.Fill:0.#}%)").ToList();
            _space.Text = string.Join("\n", answer.Targets.Select(t =>
                              $"{(t.Fits && t.Within ? "✔" : "✖")}  {t.Target}: needs {Text.Bytes(t.Need)}, " +
                              (t.Free is { } free ? $"{Text.Bytes(free)} free" + (t.Fits ? "" : " — NOT ENOUGH") +
                                  (t.Fill is { } fill ? $", {fill:0.#}% full afterwards" : "") : "free space unknown (not connected?)")))
                          + "\n" + answer.Summary
                          + (full.Count == 0 ? "" : $"\nSTORAGE WARNING: more than 85% full after this job: {string.Join(", ", full)}. Full drives get slower and a run can fail part way.");
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            if (mine == _asked) _space.Text = "The space can't be checked right now: " + ex.Message;
        }
    }

    /// <summary>The new list of extra targets, or null when nothing was saved.</summary>
    public static Task<List<string>?> Ask(Window owner, AgentLink link, AgentState state, Resource job) =>
        new TargetsWindow(link, state, job).ShowDialog<List<string>?>(owner);
}
