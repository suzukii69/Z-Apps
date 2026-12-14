using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SyncSamurai.App.ViewModels;

namespace SyncSamurai.App.Views;

/// <summary>A remote device's backup, shown as a job is in the main window: its data context is a <see cref="RemoteRun"/>.</summary>
public partial class RemoteJobPanel : UserControl
{
    private RemoteRun? _run;

    public RemoteJobPanel()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Watch(IsLoaded ? DataContext as RemoteRun : null);
        // Lets go of the run when it leaves the screen, so a hidden panel is not held or scrolled.
        Loaded += (_, _) => Watch(DataContext as RemoteRun);
        Unloaded += (_, _) => Watch(null);
    }

    private void Watch(RemoteRun? run)
    {
        if (ReferenceEquals(run, _run)) return;
        if (_run is not null) { _run.Follow -= ScrollTo; _run.Log.CollectionChanged -= LogGrew; }
        _run = run;
        if (_run is not null) { _run.Follow += ScrollTo; _run.Log.CollectionChanged += LogGrew; }
    }

    private void ScrollTo(RemoteRow top, RemoteRow current) => Dispatcher.BeginInvoke(() =>
    {
        if (!FileGrid.Items.Contains(current)) return;
        if (FileGrid.Items.Contains(top)) FileGrid.ScrollIntoView(top);
        FileGrid.ScrollIntoView(current);
    }, System.Windows.Threading.DispatcherPriority.Background);

    private void LogGrew(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add)
            Dispatcher.BeginInvoke(() => { if (LogList.Items.Count > 0) LogList.ScrollIntoView(LogList.Items[^1]); },
                System.Windows.Threading.DispatcherPriority.Background);
    }

    private void Grid_Click(object sender, MouseButtonEventArgs e)
    {
        for (var at = e.OriginalSource as DependencyObject; at is Visual; at = VisualTreeHelper.GetParent(at))
            if (at is DataGridRow { Item: RemoteRow row }) { _run?.Toggle(row); return; }
    }

    private void Grid_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Space or Key.Enter) || FileGrid.SelectedItem is not RemoteRow { IsHeader: true } row) return;
        _run?.Toggle(row);
        e.Handled = true;
    }
}
