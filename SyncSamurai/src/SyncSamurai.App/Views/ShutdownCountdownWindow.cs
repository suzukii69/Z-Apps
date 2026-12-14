using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace SyncSamurai.App.Views;

/// <summary>"Shutting down in N seconds" with a big Cancel button. Shutdown only happens if the countdown runs out.</summary>
public sealed class ShutdownCountdownWindow : Window
{
    private int _left;
    private readonly TextBlock _text = new() { FontSize = 15, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16) };
    private readonly DispatcherTimer _timer;
    private readonly string _job;

    private ShutdownCountdownWindow(string job, int seconds)
    {
        _job = job;
        _left = seconds;
        Title = "SyncSamurai Pro";
        Width = 420;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Topmost = true;
        ShowActivated = true;

        var cancel = new Button { Content = "Cancel shutdown", IsCancel = true, IsDefault = true, Padding = new Thickness(16, 6, 16, 6), MinWidth = 140 };
        var now = new Button { Content = "Shut down now", Padding = new Thickness(16, 6, 16, 6), Margin = new Thickness(0, 0, 8, 0) };
        cancel.Click += (_, _) => DialogResult = false;
        now.Click += (_, _) => DialogResult = true;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(now);
        buttons.Children.Add(cancel);
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(_text);
        panel.Children.Add(buttons);
        Content = panel;
        SetResourceReference(BackgroundProperty, "WindowBg");
        SetResourceReference(ForegroundProperty, "TextPrimary");

        _timer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Normal, (_, _) => Tick(), Dispatcher);
        Update();
        Loaded += (_, _) => _timer.Start();
        Closed += (_, _) => _timer.Stop();
    }

    private void Tick()
    {
        if (--_left <= 0) { DialogResult = true; return; }
        Update();
    }

    private void Update() =>
        _text.Text = $"'{_job}' has finished.\n\nThe computer will shut down in {_left} second{(_left == 1 ? "" : "s")}, as set in the job's options.";

    /// <returns>true to shut down (the countdown ran out or the user chose to), false if cancelled.</returns>
    public static bool Confirm(string job, int seconds) => new ShutdownCountdownWindow(job, seconds).ShowDialog() == true;
}
