using System.IO;
using System.Windows;
using System.Text.Json;
using System.Windows.Controls;
using System.Windows.Threading;
using SyncSamurai.Core;
using SyncSamurai.Core.Execution;
using SyncSamurai.Core.Models;
using SyncSamurai.Core.Scanning;
using SyncSamurai.Protocol;

namespace SyncSamurai.App.Views;

/// <summary>
/// The targets and storage limit in New Job and Job Options: further drives or folders besides the first, how they are
/// used, how full a drive may get, and a check of whether there is room.
/// </summary>
public sealed class TargetsPanel : StackPanel
{
    private readonly JobDefinition _job;
    private readonly Func<string> _source;
    private readonly TextBox _first;
    private readonly TextBox _chain = new() { IsReadOnly = true, Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap,
        ToolTip = "All the targets of this job. Browse… changes target 1; remove the others below to type it here." };
    private readonly StackPanel _mode = new() { Margin = new Thickness(0, 4, 0, 0) };
    private readonly RadioButton _inOrder = new() { GroupName = "targetMode" };
    private readonly RadioButton _copies = new() { GroupName = "targetMode", Margin = new Thickness(0, 4, 0, 0) };
    private readonly ListBox _list = new() { MaxHeight = 96, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 6, 0, 0) };
    private readonly TextBlock _space = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 6, 0, 0) };
    private readonly Button _check;
    private readonly DispatcherTimer _later = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private int _asked;

    /// <param name="first">The box holding target 1. With more targets it gives way to one listing them all.</param>
    public TargetsPanel(JobDefinition job, Func<string> source, TextBox first)
    {
        (_job, _source, _first) = (job, source, first);
        if (job.ExtraTargets.Count == 0) job.FillInOrder = true; // the choice offered when targets are first added
        Children.Add(Secondary("Multi-target backup: add more drives or folders for a source that needs more than one."));
        BuildMode();
        _list.SetResourceReference(Control.BackgroundProperty, "PanelBg");
        _list.SetResourceReference(Control.ForegroundProperty, "TextPrimary");
        Children.Add(_list);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        row.Children.Add(Button("Add targets…", Add));
        var remove = Button("Remove", Remove);
        remove.IsEnabled = false;
        _list.SelectionChanged += (_, _) => remove.IsEnabled = _list.SelectedIndex >= 0;
        row.Children.Add(remove);
        _check = Button("Check space", () => _ = CheckSpaceAsync());
        row.Children.Add(_check);
        Children.Add(row);
        Children.Add(_space);
        BuildLimit();
        AddChain();
        _later.Tick += (_, _) => { _later.Stop(); _ = CheckSpaceAsync(); };
        Show();
    }

    /// <summary>Shows targets that were added from outside this panel (several ticked in the folder chooser).</summary>
    public void Refresh()
    {
        Show();
        if (_job.ExtraTargets.Count > 0) _ = CheckSpaceAsync();
    }

    private static TextBlock Secondary(string text)
    {
        var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        return t;
    }

    private void BuildMode()
    {
        _inOrder.Content = new TextBlock { Text = "Fill in order: target 1 up to the storage limit, then the next", TextWrapping = TextWrapping.Wrap };
        _copies.Content = new TextBlock { Text = "A full copy of the source on each target", TextWrapping = TextWrapping.Wrap };
        _inOrder.IsChecked = _job.FillInOrder;
        _copies.IsChecked = !_job.FillInOrder;
        _inOrder.Checked += (_, _) => { _job.FillInOrder = true; Show(); Recheck(); };
        _copies.Checked += (_, _) => { _job.FillInOrder = false; Show(); Recheck(); };
        _mode.Children.Add(_inOrder);
        _mode.Children.Add(_copies);
        Children.Add(_mode);
    }

    private void BuildLimit()
    {
        var row = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        row.Children.Add(new TextBlock { Text = "Storage limit: fill a target drive up to", VerticalAlignment = VerticalAlignment.Center });
        var slider = new Slider
        {
            Width = 150, Margin = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center,
            Minimum = StorageLimit.Floor, Maximum = StorageLimit.Ceiling, TickFrequency = 0.5, IsSnapToTickEnabled = true,
            LargeChange = 5, Value = StorageLimit.Percent(_job.MaxFillPercent),
        };
        System.Windows.Automation.AutomationProperties.SetName(slider, "Storage limit percent");
        var value = new TextBlock { Text = $"{slider.Value:0.#}%", Width = 44, VerticalAlignment = VerticalAlignment.Center };
        slider.ValueChanged += (_, e) =>
        {
            _job.MaxFillPercent = e.NewValue;
            value.Text = $"{e.NewValue:0.#}%";
            Recheck();
        };
        row.Children.Add(slider);
        row.Children.Add(value);
        Children.Add(row);
        Children.Add(Secondary($"{StorageLimit.Default}% is recommended and {StorageLimit.Ceiling}% the most. " +
                               "Drives that are nearly full get slower, and a run can fail part way."));
    }

    private void AddChain()
    {
        if (_first.Parent is not Grid grid) return;
        Grid.SetRow(_chain, Grid.GetRow(_first));
        Grid.SetColumn(_chain, Grid.GetColumn(_first));
        _chain.Margin = _first.Margin;
        grid.Children.Add(_chain);
        _first.TextChanged += (_, _) => ShowChain();
    }

    private void ShowChain()
    {
        bool many = _job.ExtraTargets.Count > 0;
        _chain.Text = string.Join(_job.FillInOrder ? "  →  " : "  +  ", _job.ExtraTargets.Prepend(_first.Text));
        _chain.Visibility = many ? Visibility.Visible : Visibility.Collapsed;
        _first.Visibility = many ? Visibility.Hidden : Visibility.Visible;
    }

    /// <summary>Checks again shortly, once a choice stops changing, if there is something on screen to correct.</summary>
    private void Recheck()
    {
        if (_job.ExtraTargets.Count == 0 || _space.Text.Length == 0) return;
        _later.Stop();
        _later.Start();
    }

    private static Button Button(string text, Action act)
    {
        var b = new Button { Content = text, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(12, 3, 12, 3) };
        b.SetResourceReference(StyleProperty, "SoftButton");
        b.Click += (_, _) => act();
        return b;
    }

    private void Show()
    {
        _list.ItemsSource = null;
        _list.ItemsSource = _job.ExtraTargets.Select((t, i) => $"Target {i + 2}:  {t}").ToList();
        _list.Visibility = _job.ExtraTargets.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _check.Visibility = _list.Visibility;
        _mode.Visibility = _list.Visibility;
        ShowChain();
    }

    private void Add()
    {
        var owner = Window.GetWindow(this);
        string source = JobRules.CleanPath(_source());
        var existing = _job.ExtraTargets.Prepend(JobRules.CleanPath(_first.Text)).ToList();
        if (source.Length == 0 || existing[0].Length == 0)
        {
            Warn(owner, "Choose the source folder and the first target folder before adding more targets.");
            return;
        }
        var chosen = FolderBrowserWindow.ChooseTargets(owner, source, existing);
        if (chosen is null) return;
        // A path typed on the left hasn't been through the tick boxes, so everything is checked again here.
        var picks = new TargetPicks(source, existing);
        foreach (var folder in chosen)
        {
            if (picks.WhyNot(folder) is { } why) { Warn(owner, $"{folder}\n\n{why}."); return; }
            picks.Tick(folder);
        }
        if (MultiTarget.Check(source, existing.Concat(chosen).ToList()) is { } problem) { Warn(owner, problem); return; }
        _job.ExtraTargets.AddRange(chosen);
        Show();
        _ = CheckSpaceAsync();
    }

    private static void Warn(Window? owner, string text) =>
        ThemedBox.Show(owner, text, "SyncSamurai Pro", MessageBoxButton.OK, MessageBoxImage.Warning);

    private void Remove()
    {
        if (_list.SelectedIndex < 0) return;
        _job.ExtraTargets.RemoveAt(_list.SelectedIndex);
        Show();
        if (_job.ExtraTargets.Count > 0) _ = CheckSpaceAsync(); else _space.Text = "";
    }

    private async Task CheckSpaceAsync()
    {
        int mine = ++_asked;
        string source = JobRules.CleanPath(_source());
        string first = JobRules.CleanPath(_first.Text);
        if (source.Length == 0 || first.Length == 0 || _job.ExtraTargets.Count == 0) return;
        _space.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        _space.Text = "Measuring the source…";
        // The job as it stands in the window, which may not be saved yet.
        var asked = JsonSerializer.Deserialize<JobDefinition>(JsonSerializer.Serialize(_job, JobStore.Json), JobStore.Json)!;
        (asked.LeftPath, asked.RightPath, asked.Direction) = (source, first, SyncDirection.LeftToRight);
        try
        {
            var report = await Task.Run(() => MultiTarget.ForJob(asked));
            if (mine != _asked) return;
            _space.SetResourceReference(TextBlock.ForegroundProperty, report.AllFit ? "TextPrimary" : "StopBrush");
            _space.Text = Describe(report);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SideUnavailableException or ArgumentException)
        {
            if (mine == _asked) _space.Text = "The space can't be checked right now: " + ex.Message;
        }
    }

    public static string Describe(SpaceReport report) =>
        string.Join("\n", report.Targets.Select((t, i) =>
            $"{(t.Fits && t.Within(report.Limit) ? "✔" : "✖")}  Target {i + 1} ({t.Target}): " +
            $"{(report.FillInOrder ? "gets" : "needs")} {Sizes.Bytes(t.Need)}, " +
            (t.Free is { } free ? $"{Sizes.Bytes(free)} free" + (t.Fits ? "" : " — NOT ENOUGH") +
                (t.Fill is { } fill ? $", {fill:0.#}% full afterwards" : "") : "free space unknown (not connected?)"))) +
        "\n" + report.Summary();
}
