using System.Windows;
using System.Windows.Controls;

namespace SyncSamurai.App.Views;

/// <summary>A small "type a name" dialog. Returns null if cancelled. <paramref name="check"/> returns a problem to show, or null.</summary>
public sealed class TextPrompt : Window
{
    private readonly TextBox _box = new() { Margin = new Thickness(0, 0, 0, 6) };
    private readonly TextBlock _problem = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10), Visibility = Visibility.Collapsed };
    private readonly Func<string, string?> _check;

    private TextPrompt(string title, string message, string text, string okText, Func<string, string?> check)
    {
        _check = check;
        Title = title;
        Width = 460;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "WindowBg");
        SetResourceReference(ForegroundProperty, "TextPrimary");
        _problem.SetResourceReference(TextBlock.ForegroundProperty, "ConflictBrush");
        _box.Text = text;

        var ok = new Button { Content = okText, IsDefault = true, MinWidth = 90, Margin = new Thickness(0, 0, 8, 0) };
        ok.SetResourceReference(StyleProperty, "PrimaryButton");
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 90 };
        ok.Click += (_, _) => Accept();
        _box.TextChanged += (_, _) => _problem.Visibility = Visibility.Collapsed;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 6, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        panel.Children.Add(_box);
        panel.Children.Add(_problem);
        panel.Children.Add(buttons);
        Content = panel;
        Loaded += (_, _) => { _box.Focus(); _box.SelectAll(); };
    }

    private void Accept()
    {
        string? problem = _check(_box.Text.Trim());
        if (problem is null) { DialogResult = true; return; }
        _problem.Text = problem;
        _problem.Visibility = Visibility.Visible;
        _box.Focus();
        _box.SelectAll();
    }

    public static string? Ask(Window? owner, string title, string message, string text, string okText, Func<string, string?> check)
    {
        var w = new TextPrompt(title, message, text, okText, check);
        owner ??= Application.Current.MainWindow;
        if (owner is { IsVisible: true }) w.Owner = owner; else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return w.ShowDialog() == true ? w._box.Text.Trim() : null;
    }
}
