using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace SyncSamurai.AgentApp;

public sealed record BackupItem(string Name, int Files, long Bytes, long NewestMs, string OriginalPath, bool OriginalExists);
public sealed record BackupEntry(string Name, string Path, bool IsFolder, int Files, long Bytes, long MtimeMs);
public sealed record RestoreOptions(string Resource, List<string>? Selected, string Where, string? Custom, bool NameFolder, string Conflict);
public sealed record RestorePlan(string Destination, int Files, long Bytes, int Identical, int Different, bool WholeItem);
public sealed record RestoreResult(int Restored, int Identical, int Skipped, int Renamed, string Destination, List<string> Failed);

/// <summary>Get files back from the PC: what, where to, and what to do about files already there.</summary>
public sealed class RestoreWindow : Window
{
    private readonly MainWindow _main;
    private readonly AgentLink _link;
    private readonly AgentState _state;
    private readonly ComboBox _items = new() { HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "Loading what the PC has stored for this computer…" };
    private readonly RadioButton _all = new() { GroupName = "what", Content = "Everything in it", IsChecked = true };
    private readonly RadioButton _some = new() { GroupName = "what", Content = "Only some of its folders or files" };
    private readonly StackPanel _tree = new() { Spacing = 2 };
    private readonly TextBlock _where = new() { Classes = { "caption" }, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _chosen = new() { Classes = { "caption" }, TextWrapping = TextWrapping.Wrap };
    private readonly Border _treeCard;
    private readonly RadioButton _new = new() { GroupName = "to", Content = "A new folder in Documents (safest)", IsChecked = true };
    private readonly RadioButton _original = new() { GroupName = "to", Content = "Back where it came from" };
    private readonly RadioButton _custom = new() { GroupName = "to", Content = "A folder I choose" };
    private readonly TextBox _customBox = new() { Watermark = "Full folder path", MinWidth = 360 };
    private readonly CheckBox _named = new() { Content = "put the files in a folder named after the item", IsChecked = true };
    private readonly ComboBox _conflict = new()
    {
        ItemsSource = new[] { "Keep both: the restored one gets “(restored date)” in its name", "Leave the file that is there alone", "Replace it with the backed-up version" },
        SelectedIndex = 0,
    };
    private readonly TextBlock _plan = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _status = new() { Classes = { "caption" }, TextWrapping = TextWrapping.Wrap };
    private readonly Button _restore = new() { Content = "Restore", Classes = { "primary" }, IsEnabled = false };
    private readonly Button _open = new() { Content = "Open the folder", IsVisible = false };
    private readonly HashSet<string> _selected = new(StringComparer.Ordinal);
    private List<BackupItem> _list = new();
    private RestorePlan? _last;
    private string _folder = "", _destination = "";
    private int _planNumber;
    private bool _busy;

    private BackupItem? Item => _items.SelectedIndex >= 0 && _items.SelectedIndex < _list.Count ? _list[_items.SelectedIndex] : null;

    public RestoreWindow(MainWindow main, AgentLink link, AgentState state)
    {
        _main = main;
        _link = link;
        _state = state;
        Title = $"Restore from {state.ServerName} — {App.Name}";
        Icon = App.Icon();
        Width = 700;
        Height = 700;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        static TextBlock Head(string t) => new() { Text = t, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 10, 0, 0) };
        _treeCard = new Border { Classes = { "card" }, IsVisible = false, Child = new StackPanel { Spacing = 4, Children = { _where, new ScrollViewer { MaxHeight = 220, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, Content = _tree }, _chosen } } };
        var browse = new Button { Content = "Browse…" };
        browse.Click += async (_, _) =>
        {
            var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Restore into" });
            if (picked.Count > 0 && picked[0].TryGetLocalPath() is { } p) _customBox.Text = p;
        };
        var customRow = new StackPanel { Spacing = 4, IsVisible = false, Margin = new Thickness(26, 0, 0, 0), Children = { new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _customBox, browse } }, _named } };

        Content = Scroll.Around(new StackPanel
            {
                Margin = new Thickness(18), Spacing = 6,
                Children =
                {
                    FromTargetRow(),
                    new TextBlock { Classes = { "caption" }, TextWrapping = TextWrapping.Wrap, Text = "Nothing on this computer changes until you press Restore, and unless you choose otherwise your files go into a new folder, so nothing is replaced." },
                    Head("1. What do you want back?"), _items, _all, _some, _treeCard,
                    Head("2. Where should it go?"), _new, _original, _custom, customRow,
                    Head("3. If a file with the same name is already there"), _conflict,
                    Head("Summary"), _plan,
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _restore, _open } }, _status,
                },
            }, 640);

        _items.SelectionChanged += (_, _) => Picked();
        _some.IsCheckedChanged += (_, _) => { _treeCard.IsVisible = _some.IsChecked == true; if (_treeCard.IsVisible) _ = OpenFolder(""); Plan(); };
        foreach (var r in new[] { _new, _original, _custom }) r.IsCheckedChanged += (_, _) => { customRow.IsVisible = _custom.IsChecked == true; Plan(); };
        _customBox.TextChanged += (_, _) => Plan();
        _named.IsCheckedChanged += (_, _) => Plan();
        _conflict.SelectionChanged += (_, _) => Plan();
        _restore.Click += async (_, _) => await Run();
        _open.Click += async (_, _) => await _main.Try(() => _link.PostAsync("/api/restore/open", new { path = _destination }));
        Opened += async (_, _) => await Load();
    }

    /// <summary>A multi-target job's copy on a drive or share can be restored without the PC, using the note left in it.</summary>
    private Control FromTargetRow()
    {
        var button = new Button { Content = "Restore from a target folder…" };
        button.Click += async (_, _) =>
        {
            var picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Open the SyncSamurai-backup-set file in the target folder",
                FileTypeFilter = new[] { new FilePickerFileType("Backup set") { Patterns = new[] { "SyncSamurai-backup-set.*.json" } } },
            });
            if (picked.Count == 0 || picked[0].TryGetLocalPath() is not { } file) return;
            string from = System.IO.Path.GetDirectoryName(file)!;
            string to = "";
            if (!await Dialogs.Confirm(this, $"Restore the files in\n{from}\n\nto the folder they were backed up from? Files that are already there are kept.",
                    "To the original folder", "Choose a folder…"))
            {
                var folder = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Restore into" });
                if (folder.Count == 0 || folder[0].TryGetLocalPath() is not { } chosen) return;
                to = chosen;
            }
            await _main.Try(async () =>
            {
                var done = await _link.PostAsync<TargetRestoreResult>("/api/targets/restore", new { setFile = file, to, overwrite = false });
                await Dialogs.Message(this, $"Restored {done.Restored:N0} file(s) to\n{done.To}" + (done.Skipped > 0 ? $"\n\n{done.Skipped:N0} were already there and were kept." : ""));
            });
        };
        return button;
    }

    private async Task Load() => await _main.Try(async () =>
    {
        _list = await _link.PostAsync<List<BackupItem>>("/api/restore/items", new { });
        _items.ItemsSource = _list.Select(i => $"{i.Name} — {i.Files:N0} files, {Text.Bytes(i.Bytes)}" + (i.NewestMs > 0 ? $", newest {Text.Date(i.NewestMs)}" : "")).ToArray();
        _items.PlaceholderText = _list.Count == 0 ? "The PC has nothing stored for this computer yet. Run a backup first." : "Choose an item";
        if (_list.Count == 1) _items.SelectedIndex = 0;
    });

    private void Picked()
    {
        _selected.Clear();
        _folder = "";
        _all.IsChecked = true;
        _original.IsEnabled = Item?.OriginalExists == true;
        _original.Content = "Back where it came from" + (Item?.OriginalPath is { Length: > 0 } p ? $"  ({p})" : "");
        if (!_original.IsEnabled && _original.IsChecked == true) _new.IsChecked = true;
        _open.IsVisible = false;
        Plan();
    }

    private async Task OpenFolder(string folder)
    {
        if (Item is not { } item) return;
        _folder = folder;
        await _main.Try(async () =>
        {
            var entries = await _link.PostAsync<List<BackupEntry>>("/api/restore/browse", new { resource = item.Name, folder });
            _where.Text = item.Name + (folder.Length > 0 ? " / " + folder.TrimEnd('/') : "");
            _tree.Children.Clear();
            if (folder.Length > 0)
            {
                string parent = folder.TrimEnd('/');
                parent = parent.Contains('/') ? parent[..(parent.LastIndexOf('/') + 1)] : "";
                var up = new Button { Content = "⬆ Up" };
                up.Click += async (_, _) => await OpenFolder(parent);
                _tree.Children.Add(up);
            }
            foreach (var e in entries)
            {
                bool covered = _selected.Any(s => s.EndsWith('/') && e.Path != s && e.Path.StartsWith(s, StringComparison.Ordinal));
                var box = new CheckBox { IsChecked = covered || _selected.Contains(e.Path), IsEnabled = !covered, MinWidth = 0 };
                box.IsCheckedChanged += (_, _) =>
                {
                    if (box.IsChecked == true)
                    {
                        if (e.IsFolder) _selected.RemoveWhere(s => s.StartsWith(e.Path, StringComparison.Ordinal));
                        _selected.Add(e.Path);
                    }
                    else _selected.Remove(e.Path);
                    Plan();
                };
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { box } };
                if (e.IsFolder)
                {
                    var open = new Button { Content = "📁 " + e.Name, Padding = new Thickness(6, 2), Background = Brushes.Transparent };
                    open.Click += async (_, _) => await OpenFolder(e.Path);
                    row.Children.Add(open);
                }
                else row.Children.Add(new TextBlock { Text = "📄 " + e.Name, VerticalAlignment = VerticalAlignment.Center });
                row.Children.Add(new TextBlock { Classes = { "caption" }, VerticalAlignment = VerticalAlignment.Center, Text = e.IsFolder ? $"{e.Files:N0} files · {Text.Bytes(e.Bytes)}" : $"{Text.Bytes(e.Bytes)} · {Text.Date(e.MtimeMs)}" });
                _tree.Children.Add(row);
            }
        });
    }

    private RestoreOptions Options(BackupItem item) => new(item.Name, _some.IsChecked == true ? _selected.ToList() : null,
        _custom.IsChecked == true ? "custom" : _original.IsChecked == true ? "original" : "new",
        (_customBox.Text ?? "").Trim(), _named.IsChecked == true, _conflict.SelectedIndex switch { 1 => "skip", 2 => "replace", _ => "both" });

    private async void Plan()
    {
        int mine = ++_planNumber;
        _restore.IsEnabled = false;
        _last = null;
        _chosen.Text = _selected.Count == 0 ? "Nothing chosen yet: tick the folders or files you want." : "Chosen: " + string.Join(", ", _selected);
        if (Item is not { } item) { _plan.Text = "Choose what to restore."; return; }
        var o = Options(item);
        if (o.Selected is { Count: 0 }) { _plan.Text = "Tick at least one folder or file above."; return; }
        if (o.Where == "custom" && o.Custom!.Length == 0) { _plan.Text = "Choose the folder to restore into."; return; }
        await Task.Delay(250);
        if (mine != _planNumber) return;
        try
        {
            var p = await _link.PostAsync<RestorePlan>("/api/restore/plan", o);
            if (mine != _planNumber) return;
            _last = p;
            string t = p.Files == 0 ? "There is nothing to restore with that choice." : $"{p.Files:N0} file(s), {Text.Bytes(p.Bytes)} will be put in {p.Destination}.";
            if (p.Files > 0 && o.Where == "new") t += " A new folder is made, so nothing there can be replaced.";
            else if (p.Identical + p.Different > 0)
                t += $" {p.Identical} already there and identical (skipped)." + (p.Different > 0 ? $" {p.Different} are there but different: " +
                     (o.Conflict == "both" ? "both versions will be kept." : o.Conflict == "skip" ? "they will be left alone." : "THEY WILL BE REPLACED.") : "");
            _plan.Text = t;
            _restore.IsEnabled = p.Files > 0 && !_busy;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException) { _plan.Text = ex.Message; }
    }

    private async Task Run()
    {
        if (Item is not { } item) return;
        var o = Options(item);
        if (o.Conflict == "replace" && o.Where != "new" && _last is { Different: > 0 } &&
            !await Dialogs.Confirm(this, $"{_last.Different} file(s) already on this computer will be replaced by the backed-up versions. Continue?", "Replace them")) return;
        _busy = true;
        _restore.IsEnabled = false;
        _status.Text = "Restoring…";
        var progress = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        progress.Tick += async (_, _) =>
        {
            try
            {
                var s = await _link.GetAsync<AgentState>("/api/state");
                if (_busy && s.RestoreStatus.Length > 0) _status.Text = s.RestoreStatus;
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException) { }
        };
        progress.Start();
        string message = "";
        await _main.Try(async () =>
        {
            var r = await _link.PostAsync<RestoreResult>("/api/restore", o);
            _destination = r.Destination;
            message = $"Restored {r.Restored:N0} file(s) into {r.Destination}."
                + (r.Identical > 0 ? $"\n{r.Identical} were already there and identical." : "")
                + (r.Skipped > 0 ? $"\n{r.Skipped} different file(s) were left alone." : "")
                + (r.Renamed > 0 ? $"\n{r.Renamed} restored file(s) were kept next to the existing ones." : "")
                + (r.Failed.Count > 0 ? $"\n{r.Failed.Count} could not be restored:\n" + string.Join("\n", r.Failed.Take(8)) : "");
            _open.IsVisible = true;
        });
        progress.Stop();
        _busy = false;
        _status.Text = message;
        _restore.IsEnabled = true;
    }
}
