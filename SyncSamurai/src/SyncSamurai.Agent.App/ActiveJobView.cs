using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace SyncSamurai.AgentApp;

/// <summary>
/// How the user likes the Active Job panel: whether the list stays on the file being copied, and which columns it shows
/// in which order. Kept in view.json beside the agent's settings.
/// </summary>
public sealed class ActiveJobView
{
    public sealed record Choice(bool KeepInView = true, List<string>? Order = null, List<string>? Hidden = null);

    private readonly DataGrid _grid;
    private readonly List<DataGridColumn> _usual;
    private Choice _choice = new();

    private static string FileOf => Path.Combine(AgentLink.Folder, "view.json");

    public ActiveJobView(DataGrid grid, CheckBox keepInView, Button columns)
    {
        _grid = grid;
        _usual = grid.Columns.ToList();
        // The list's own layout runs the rows on underneath the sideways scroll bar, hiding the last one: end them above it.
        grid.TemplateApplied += (_, e) =>
        {
            if (e.NameScope.Find("PART_RowsPresenter") is Control rows) Grid.SetRowSpan(rows, 1);
        };
        try { _choice = JsonSerializer.Deserialize<Choice>(File.ReadAllText(FileOf)) ?? new(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        keepInView.IsChecked = _choice.KeepInView;
        keepInView.IsCheckedChanged += (_, _) => Save(_choice with { KeepInView = keepInView.IsChecked == true });
        Arrange();
        grid.ColumnReordered += (_, _) => Remember();
        grid.AddHandler(Control.ContextRequestedEvent, Header_ContextRequested);
        columns.Click += (_, _) => Menu(null).ShowAt(columns);
    }

    public bool KeepInView => _choice.KeepInView;

    private static string Name(DataGridColumn c) => c.Header as string ?? "";

    private IEnumerable<DataGridColumn> InOrder => _grid.Columns.OrderBy(c => c.DisplayIndex);

    /// <summary>Puts the columns as they were last left. A column the saved order doesn't know keeps its usual place.</summary>
    private void Arrange()
    {
        var order = _choice.Order ?? new();
        var wanted = _usual.OrderBy(c => order.IndexOf(Name(c)) is var i && i >= 0 ? i : _usual.IndexOf(c)).ToList();
        for (int i = 0; i < wanted.Count; i++) wanted[i].DisplayIndex = i;
        foreach (var c in _usual) c.IsVisible = c == _usual[0] || _choice.Hidden?.Contains(Name(c)) != true;
    }

    private void Remember() => Save(_choice with
    {
        Order = InOrder.Select(Name).ToList(),
        Hidden = InOrder.Where(c => !c.IsVisible).Select(Name).ToList(),
    });

    private void Save(Choice choice)
    {
        _choice = choice;
        try
        {
            Directory.CreateDirectory(AgentLink.Folder);
            File.WriteAllText(FileOf, JsonSerializer.Serialize(choice));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* kept until the window closes */ }
    }

    private void Header_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        var header = (e.Source as Avalonia.Visual)?.FindAncestorOfType<DataGridColumnHeader>(includeSelf: true);
        if (header is null) return;
        Menu(_usual.FirstOrDefault(c => Equals(c.Header, header.Content))).ShowAt(header, showAtPointer: true);
        e.Handled = true;
    }

    /// <summary>Moving and hiding the column that was right-clicked, then a tick for every column.</summary>
    private MenuFlyout Menu(DataGridColumn? clicked)
    {
        var menu = new MenuFlyout();
        void Item(string header, Action click, bool enabled = true, bool ticked = false)
        {
            var item = new MenuItem { Header = header, IsEnabled = enabled, Icon = ticked ? new TextBlock { Text = "✔" } : null };
            item.Click += (_, _) => { click(); Remember(); };
            menu.Items.Add(item);
        }
        var shown = InOrder.Where(c => c.IsVisible).ToList();
        if (clicked is not null)
        {
            int at = shown.IndexOf(clicked);
            Item($"Move {Name(clicked)} left", () => clicked.DisplayIndex = shown[at - 1].DisplayIndex, at > 0);
            Item($"Move {Name(clicked)} right", () => clicked.DisplayIndex = shown[at + 1].DisplayIndex, at >= 0 && at < shown.Count - 1);
            Item($"Hide {Name(clicked)}", () => clicked.IsVisible = false, clicked != _usual[0]);
            menu.Items.Add(new Separator());
        }
        // NAME stays: it is where the tree of jobs and folders is drawn.
        foreach (var c in InOrder.Where(c => c != _usual[0]))
            Item("Show " + Name(c), () => c.IsVisible = !c.IsVisible, ticked: c.IsVisible);
        menu.Items.Add(new Separator());
        var reset = new MenuItem { Header = "Put the columns back as they were" };
        reset.Click += (_, _) => { Save(_choice with { Order = null, Hidden = null }); Arrange(); };
        menu.Items.Add(reset);
        return menu;
    }
}
