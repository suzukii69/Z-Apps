using System.Windows;
using System.Windows.Controls;

namespace SyncSamurai.App.Views;

/// <summary>A small "enter your password" dialog. Returns null if cancelled.</summary>
public sealed class PasswordPrompt : Window
{
    private readonly PasswordBox _box = new() { Padding = new Thickness(4, 3, 4, 3), Margin = new Thickness(0, 0, 0, 14) };

    private PasswordPrompt(string title, string message)
    {
        Title = title;
        Width = 440;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "WindowBg");
        SetResourceReference(ForegroundProperty, "TextPrimary");

        var ok = new Button { Content = "OK", IsDefault = true, MinWidth = 90, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 90, Padding = new Thickness(10, 4, 10, 4) };
        ok.Click += (_, _) => { if (_box.Password.Length > 0) DialogResult = true; };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        panel.Children.Add(_box);
        panel.Children.Add(buttons);
        Content = panel;
        Loaded += (_, _) => _box.Focus();
    }

    public static string? Ask(Window owner, string title, string message)
    {
        var w = new PasswordPrompt(title, message) { Owner = owner };
        return w.ShowDialog() == true ? w._box.Password : null;
    }
}
