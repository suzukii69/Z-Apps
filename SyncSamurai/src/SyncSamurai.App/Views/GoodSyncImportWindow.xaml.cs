using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using SyncSamurai.Core;
using SyncSamurai.Core.Import;
using SyncSamurai.Core.Models;

namespace SyncSamurai.App.Views;

/// <summary>Shows the jobs in a GoodSync export (.tix), what each becomes, and imports the ticked ones.</summary>
public partial class GoodSyncImportWindow : Window
{
    private readonly string _file;
    private readonly string _text;
    private readonly JobStore _store;
    private List<Row> _rows = new();

    /// <summary>The jobs that were saved (with their final names), once Import was pressed.</summary>
    public List<JobDefinition> Saved { get; } = new();

    private GoodSyncImportWindow(string file, string text, JobStore store)
    {
        InitializeComponent();
        _file = file;
        _text = text;
        _store = store;
        FileText.Text = file;
        Load(keepTicks: false);
    }

    /// <summary>Opens the window for a file; returns the saved jobs, or an empty list if nothing was imported.</summary>
    public static List<JobDefinition> Run(Window? owner, string file, JobStore store)
    {
        var w = new GoodSyncImportWindow(file, File.ReadAllText(file), store) { Owner = owner };
        w.ShowDialog();
        return w.Saved;
    }

    /// <summary>True if the file looks like a GoodSync export, whatever its extension.</summary>
    public static bool LooksLikeGoodSync(string file)
    {
        try
        {
            using var r = new StreamReader(file);
            var buf = new char[512];
            int n = r.Read(buf, 0, buf.Length);
            return new string(buf, 0, n).Contains("<GoodSyncSettings>", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private void Load(bool keepTicks)
    {
        var ticked = _rows.Where(r => r.Selected).Select(r => r.Name).ToHashSet();
        var result = GoodSyncImporter.Convert(_text, new GoodSyncImportOptions
        {
            MergeGlobalFilters = GlobalFilters.IsChecked == true,
            EnableAutomation = EnableAuto.IsChecked == true,
        });

        var secondary = (Brush)FindResource("TextSecondary");
        var problem = (Brush)FindResource("DeleteBrush");
        _rows = result.Jobs.Select(j => new Row(j, secondary, problem)).ToList();
        foreach (var r in _rows)
        {
            r.Selected = r.CanImport && (!keepTicks || ticked.Contains(r.Name));
            r.PropertyChanged += (_, _) => UpdateCount();
        }
        JobList.ItemsSource = _rows;
        NotesList.ItemsSource = result.Notes;

        int skipped = result.Jobs.Count - result.Importable;
        SummaryText.Text = $"{result.Jobs.Count} job(s) in this file. {result.Importable} can be imported" +
                           (skipped > 0 ? $"; {skipped} can't (the reason is shown under each)." : ".") +
                           " Nothing is copied or synced by importing; each job is only set up.";
        UpdateCount();
    }

    private void UpdateCount()
    {
        int n = _rows.Count(r => r.Selected);
        CountText.Text = $"{n} job(s) selected";
        ImportButton.IsEnabled = n > 0;
    }

    private void OptionsChanged(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) Load(keepTicks: true);
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var r in _rows) r.Selected = r.CanImport;
    }

    private void SelectNone_Click(object sender, RoutedEventArgs e)
    {
        foreach (var r in _rows) r.Selected = false;
    }

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        var choice = ExistingChoice.SelectedIndex switch
        {
            1 => ExistingJobChoice.Skip,
            2 => ExistingJobChoice.Replace,
            _ => ExistingJobChoice.KeepBoth,
        };
        try
        {
            var done = GoodSyncImporter.Save(_store, _rows.Where(r => r.Selected).Select(r => r.Item), choice);
            Saved.AddRange(done.Where(d => d.SavedAs is not null).Select(d => d.Item.Job!));
            int notSaved = done.Count(d => d.SavedAs is null);
            if (notSaved > 0)
                ThemedBox.Show(this, $"{notSaved} job(s) were skipped because a job with that name already exists.",
                    "Import GoodSync jobs", MessageBoxButton.OK, MessageBoxImage.Information);
            DialogResult = true;
        }
        catch (Exception ex)
        {
            ThemedBox.Show(this, "The jobs couldn't be saved:\n\n" + ex.Message, "Import GoodSync jobs",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private sealed class Row : INotifyPropertyChanged
    {
        private bool _selected;

        public Row(GoodSyncImportedJob item, Brush secondary, Brush problem)
        {
            Item = item;
            Name = item.SourceName;
            if (item.Job is { } j)
            {
                string arrow = j.Direction switch
                {
                    SyncDirection.LeftToRight => "→",
                    SyncDirection.RightToLeft => "←",
                    _ => "↔",
                };
                Paths = $"{j.LeftPath}   {arrow}   {j.RightPath}";
                if (j.Automation.HasAnyTrigger)
                {
                    bool was = j.Automation.Enabled;
                    j.Automation.Enabled = true;
                    Auto = "Automatic: " + j.Automation.Describe() + (was ? "" : "  (left off for now)");
                    j.Automation.Enabled = was;
                }
                Detail = string.Join("\n", item.Notes);
                DetailBrush = secondary;
            }
            else
            {
                Paths = "";
                Detail = "Can't be imported. " + item.SkipReason;
                DetailBrush = problem;
            }
        }

        public GoodSyncImportedJob Item { get; }
        public string Name { get; }
        public string Paths { get; }
        public string Auto { get; } = "";
        public string Detail { get; }
        public Brush DetailBrush { get; }
        public bool CanImport => Item.CanImport;
        public Visibility AutoVisibility => Auto.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        public Visibility DetailVisibility => Detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        public bool Selected
        {
            get => _selected;
            set
            {
                if (_selected == value) return;
                _selected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Selected)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
