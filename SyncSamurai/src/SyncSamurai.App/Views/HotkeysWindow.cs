using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SyncSamurai.App.Infrastructure;
using SyncSamurai.App.ViewModels;
using SyncSamurai.Core.Hotkeys;

namespace SyncSamurai.App.Views;

/// <summary>
/// Preferences &gt; Keyboard shortcuts. Every command has up to two shortcuts: click one, then press the keys you want.
/// A new shortcut is checked straight away (Windows' own keys, keys used for typing, another command, another program),
/// and "Check for conflicts" goes through the whole list. Nothing is saved until "Save".
/// </summary>
public sealed class HotkeysWindow : Window
{
    private static HotkeysWindow? _open;

    private readonly MainViewModel _vm;
    private readonly HotkeyMap _map;
    private readonly Dictionary<(string Id, int Slot), Button> _slots = new();
    private readonly Dictionary<string, TextBlock> _notes = new();
    private readonly TextBlock _report = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private (string Id, int Slot)? _capturing;

    private HotkeysWindow(MainViewModel vm)
    {
        _vm = vm;
        _map = new HotkeyMap(vm.Hotkeys.ToOverrides());
        Title = "Keyboard shortcuts";
        Width = 760;
        Height = 700;
        MinWidth = 640;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "WindowBg");
        SetResourceReference(ForegroundProperty, "TextPrimary");

        var intro = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = "Like GoodSync, the shortcuts act on the job selected in the left panel. Click a shortcut box, then press the keys you want " +
                   "(Esc cancels). Each command can have two shortcuts.",
        };

        var list = CommandList();
        var bar = ButtonBar();

        var top = new StackPanel { Margin = new Thickness(20, 16, 20, 0) };
        top.Children.Add(intro);
        top.Children.Add(_report);

        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Bottom);
        root.Children.Add(bar);
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);
        root.Children.Add(new ScrollViewer
        {
            Content = list,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(20, 0, 20, 0),
        });
        Content = root;

        PreviewKeyDown += OnKey;
        PreviewMouseDown += (_, _) => { if (_capturing is not null) EndCapture(); };
        RefreshAll();
    }

    private StackPanel CommandList()
    {
        var list = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        string? group = null;
        foreach (var c in HotkeyCatalog.All)
        {
            if (c.Group != group)
            {
                group = c.Group;
                list.Children.Add(new TextBlock { Text = group, FontWeight = FontWeights.SemiBold, FontSize = 14, Margin = new Thickness(0, list.Children.Count == 0 ? 0 : 16, 0, 4) });
            }
            list.Children.Add(Row(c));
        }
        return list;
    }

    private DockPanel ButtonBar()
    {
        var check = new Button { Content = "Check for conflicts", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 8, 0) };
        var reset = new Button { Content = "Reset all to defaults", Padding = new Thickness(12, 5, 12, 5) };
        var save = new Button { Content = "Save", MinWidth = 90, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", MinWidth = 90, IsCancel = true };
        check.SetResourceReference(StyleProperty, "SoftButton");
        reset.SetResourceReference(StyleProperty, "SoftButton");
        save.SetResourceReference(StyleProperty, "PrimaryButton");
        cancel.SetResourceReference(StyleProperty, "SoftButton");
        check.Click += (_, _) => CheckAll(announce: true);
        reset.Click += (_, _) =>
        {
            if (ThemedBox.Show(this, "Put every shortcut back to its default?", "Keyboard shortcuts", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            _map.ResetAll();
            RefreshAll();
            _report.Text = "";
        };
        save.Click += (_, _) => Save();
        cancel.Click += (_, _) => Close();

        var left = new StackPanel { Orientation = Orientation.Horizontal };
        left.Children.Add(check);
        left.Children.Add(reset);
        var right = new StackPanel { Orientation = Orientation.Horizontal };
        right.Children.Add(save);
        right.Children.Add(cancel);
        var bar = new DockPanel { Margin = new Thickness(20, 10, 20, 14) };
        DockPanel.SetDock(right, Dock.Right);
        bar.Children.Add(right);
        bar.Children.Add(left);
        return bar;
    }

    public static void Show(Window owner, MainViewModel vm)
    {
        if (_open is not null) { _open.Activate(); return; }
        _open = new HotkeysWindow(vm);
        if (owner.IsVisible) _open.Owner = owner;
        _open.Closed += (_, _) => _open = null;
        _open.Show();
    }

    private UIElement Row(HotkeyCommand c)
    {
        var grid = new Grid { Margin = new Thickness(0, 3, 0, 3) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var name = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        name.Children.Add(new TextBlock { Text = c.Title, TextWrapping = TextWrapping.Wrap });
        var note = new TextBlock { Text = c.Explain, FontSize = 11, TextWrapping = TextWrapping.Wrap };
        note.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        name.Children.Add(note);
        _notes[c.Id] = note;
        grid.Children.Add(name);

        for (int slot = 0; slot < HotkeyMap.Slots; slot++)
        {
            var key = new Button { MinWidth = 130, Margin = new Thickness(0, 0, 6, 0), Padding = new Thickness(8, 5, 8, 5), Tag = (c.Id, slot) };
            key.SetResourceReference(StyleProperty, "SoftButton");
            AutomationProperties.SetName(key, $"{c.Title}: shortcut {slot + 1}");
            int s = slot;
            key.Click += (_, _) => BeginCapture(c.Id, s);
            key.PreviewMouseRightButtonUp += (_, e) => { _map.Set(c.Id, s, null); RefreshAll(); e.Handled = true; };
            Grid.SetColumn(key, slot + 1);
            grid.Children.Add(key);
            _slots[(c.Id, slot)] = key;
        }
        var back = new Button { Content = "Default", Padding = new Thickness(8, 5, 8, 5), ToolTip = "Put this command's shortcuts back to the defaults (right-click a shortcut box to clear it)" };
        back.SetResourceReference(StyleProperty, "SoftButton");
        AutomationProperties.SetName(back, $"{c.Title}: default shortcuts");
        back.Click += (_, _) => { _map.Reset(c.Id); RefreshAll(); };
        Grid.SetColumn(back, 3);
        grid.Children.Add(back);
        return grid;
    }

    private void RefreshAll()
    {
        foreach (var ((id, slot), button) in _slots)
        {
            bool capturing = _capturing == (id, slot);
            button.Content = capturing ? "Press the keys…" : _map.Get(id, slot)?.ToString() ?? "(none)";
            button.FontWeight = capturing ? FontWeights.SemiBold : FontWeights.Normal;
        }
        foreach (var c in HotkeyCatalog.All)
        {
            var note = _notes[c.Id];
            var text = c.Explain;
            if (!_map.IsDefault(c.Id)) text += "  ·  changed";
            note.Text = text;
        }
    }

    private void BeginCapture(string id, int slot)
    {
        _capturing = (id, slot);
        RefreshAll();
        _slots[(id, slot)].Focus();
    }

    private void EndCapture()
    {
        _capturing = null;
        RefreshAll();
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (_capturing is not { } target) return;
        var real = e.Key == Key.System ? e.SystemKey : e.Key;
        if (HotkeyKeys.IsModifier(real))
        {
            // Show what is held so far: "Ctrl+Alt+…"
            _slots[target].Content = HotkeyKeys.ModifierText(Keyboard.Modifiers) + "…";
            e.Handled = true;
            return;
        }
        e.Handled = true;
        if (real == Key.Escape && Keyboard.Modifiers == ModifierKeys.None) { EndCapture(); return; }
        if (HotkeyKeys.FromEvent(e) is not { } chord)
        {
            _report.Text = "That key can't be used for a shortcut. Try a letter, number, F key, or Del/Home/End/arrows with Ctrl or Alt.";
            EndCapture();
            return;
        }
        EndCapture();
        Assign(target.Id, target.Slot, chord);
    }

    /// <summary>Checks a new shortcut first, tells what is wrong, and only then sets it.</summary>
    private void Assign(string id, int slot, KeyChord chord)
    {
        var title = HotkeyCatalog.Find(id)!.Title;
        if (_map.Get(id, slot) == chord) { _report.Text = ""; return; }

        var problems = HotkeyRules.Check(chord);
        var blocked = problems.FirstOrDefault(p => p.Level == ProblemLevel.Blocked);
        if (blocked is not null)
        {
            Say(ProblemLevel.Blocked, $"{chord} can't be used: {blocked.Text}");
            return;
        }

        var warnings = problems.Where(p => p.Level == ProblemLevel.Warning).Select(p => p.Text).ToList();
        if (HotkeyKeys.TakenByAnotherProgram(chord) == true)
            warnings.Add("Another program (or Windows) has registered this combination for the whole computer, so it may go there instead of SyncSamurai Pro.");
        if (warnings.Count > 0 &&
            ThemedBox.Show(this, $"{chord} for \"{title}\":\n\n• " + string.Join("\n• ", warnings) + "\n\nUse it anyway?", "Keyboard shortcuts",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        if (_map.OwnerOf(chord, id) is { } other)
        {
            var otherTitle = HotkeyCatalog.Find(other)!.Title;
            if (ThemedBox.Show(this, $"{chord} is already used by \"{otherTitle}\".\n\nTake it away from \"{otherTitle}\" and give it to \"{title}\"?",
                    "Keyboard shortcuts", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
            for (int i = 0; i < HotkeyMap.Slots; i++)
                if (_map.Get(other, i) == chord) _map.Set(other, i, null);
        }
        _map.Set(id, slot, chord);
        RefreshAll();
        Say(ProblemLevel.Note, $"{title}: {chord}. No conflicts found. Press Save to keep the changes.");
    }

    /// <summary>The whole list: shortcuts used twice, shortcuts Windows or typing needs, and shortcuts another program holds.</summary>
    private void CheckAll(bool announce)
    {
        var problems = _map.FindProblems();
        var taken = new List<string>();
        foreach (var c in HotkeyCatalog.All)
            foreach (var chord in _map.Chords(c.Id).Distinct())
                if (HotkeyKeys.TakenByAnotherProgram(chord) == true)
                    taken.Add($"{c.Title}: {chord} is also registered system-wide by another program, so it may go there first.");
        var lines = problems.Where(p => p.Level != ProblemLevel.Note).Select(p => p.Text).Concat(taken).Distinct().ToList();
        if (lines.Count == 0)
        {
            if (announce) Say(ProblemLevel.Note, "Checked every shortcut: no conflicts. None is used twice, none is kept by Windows, none is taken by another program.");
            return;
        }
        Say(problems.Any(p => p.Level == ProblemLevel.Blocked) ? ProblemLevel.Blocked : ProblemLevel.Warning,
            $"{lines.Count} problem{(lines.Count == 1 ? "" : "s")} found:\n• " + string.Join("\n• ", lines));
    }

    private void Say(ProblemLevel level, string text)
    {
        _report.Text = text;
        _report.SetResourceReference(TextBlock.ForegroundProperty, level == ProblemLevel.Note ? "TextPrimary" : "Accent");
    }

    private void Save()
    {
        var blocked = _map.FindProblems().Where(p => p.Level == ProblemLevel.Blocked).ToList();
        if (blocked.Count > 0)
        {
            Say(ProblemLevel.Blocked, "Can't save yet:\n• " + string.Join("\n• ", blocked.Select(p => p.Text)));
            return;
        }
        var merged = _vm.Hotkeys;
        foreach (var c in HotkeyCatalog.All)
            for (int i = 0; i < HotkeyMap.Slots; i++)
                merged.Set(c.Id, i, _map.Get(c.Id, i));
        _vm.SaveHotkeys();
        Close();
    }
}
