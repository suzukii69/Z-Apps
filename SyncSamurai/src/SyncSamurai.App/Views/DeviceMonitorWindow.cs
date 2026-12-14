using System.Windows;
using System.Windows.Controls;

namespace SyncSamurai.App.Views;

/// <summary>The Device Monitor in a window of its own (the main window is minimized while it is open).</summary>
public sealed class DeviceMonitorWindow : Window
{
    public DeviceMonitorWindow(DeviceMonitorView view)
    {
        Title = "SyncSamurai Pro Device Monitor";
        Width = 1100;
        Height = 700;
        MinWidth = 640;
        MinHeight = 380;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Icon = Application.Current.MainWindow?.Icon;
        SetResourceReference(BackgroundProperty, "WindowBg");
        SetResourceReference(ForegroundProperty, "TextPrimary");
        Content = new ContentControl { Content = view, IsTabStop = false };
    }

    /// <summary>Lets go of the monitor so it can be shown somewhere else.</summary>
    public DeviceMonitorView? Release()
    {
        if (Content is ContentControl { Content: DeviceMonitorView v } host) { host.Content = null; return v; }
        return null;
    }
}
