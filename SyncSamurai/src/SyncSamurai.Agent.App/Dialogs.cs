using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace SyncSamurai.AgentApp;

public static class Dialogs
{
    private static async Task<bool> Show(Window owner, string title, string text, string yes, string? no)
    {
        var w = new Window
        {
            Title = title, Width = 480, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false, Icon = App.Icon(),
        };
        var ok = new Button { Content = yes, MinWidth = 90, IsDefault = true, Classes = { "primary" } };
        ok.Click += (_, _) => w.Close(true);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { ok } };
        if (no is not null)
        {
            var cancel = new Button { Content = no, MinWidth = 90, IsCancel = true };
            cancel.Click += (_, _) => w.Close(false);
            buttons.Children.Add(cancel);
        }
        w.Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 18,
            Children = { new ScrollViewer { MaxHeight = 420, Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap } }, buttons },
        };
        if (owner.IsVisible) return await w.ShowDialog<bool>(owner);
        w.Show();
        return false;
    }

    public static Task<bool> Confirm(Window owner, string text, string yes = "Yes", string no = "Cancel") => Show(owner, App.Name, text, yes, no);

    public static Task Message(Window owner, string text) => Show(owner, App.Name, text, "OK", null);
}

/// <summary>The notification bubble by the tray icon (bottom right; top right on a Mac). It leaves by itself.</summary>
public sealed class Bubble : Window
{
    public Bubble(string title, string text, Action open)
    {
        Title = title;
        Width = 340;
        SizeToContent = SizeToContent.Height;
        SystemDecorations = SystemDecorations.None;
        CanResize = false;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        var close = new Button { Content = "✕", Padding = new Thickness(7, 2), VerticalAlignment = VerticalAlignment.Top };
        close.Click += (_, e) => { e.Handled = true; Close(); };
        DockPanel.SetDock(close, Dock.Right);
        var card = new Border
        {
            Classes = { "card" },
            Child = new DockPanel
            {
                Children =
                {
                    close,
                    new StackPanel
                    {
                        Spacing = 4,
                        Children =
                        {
                            new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                            new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxLines = 5 },
                        },
                    },
                },
            },
        };
        card.PointerPressed += (_, _) => { open(); Close(); };
        Content = card;
        Opened += (_, _) => Dispatcher.UIThread.Post(Place, DispatcherPriority.Background);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        timer.Tick += (_, _) => { timer.Stop(); Close(); };
        timer.Start();
        Closed += (_, _) => timer.Stop();
    }

    private void Place()
    {
        var screen = Screens.Primary;
        if (screen is null) return;
        var area = screen.WorkingArea;
        int w = (int)(Bounds.Width * screen.Scaling), h = (int)(Bounds.Height * screen.Scaling), gap = (int)(12 * screen.Scaling);
        Position = new PixelPoint(area.Right - w - gap, OperatingSystem.IsMacOS() ? area.Y + gap : area.Bottom - h - gap);
    }
}
